extern alias AgentApp;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentApp::ServerPulse.Agent;

namespace ServerPulse.Tests;

/// <summary>
/// Runs both update scripts with a fake service that starts real programs: a copy of ping.exe is a version that keeps running, a copy
/// of hostname.exe is a broken build that exits immediately.
/// </summary>
public abstract class UpdateScripts : IDisposable
{
    protected static readonly string Works = Path.Combine(Environment.SystemDirectory, "PING.EXE");
    protected static readonly string Broken = Path.Combine(Environment.SystemDirectory, "HOSTNAME.EXE");
    private protected readonly ScriptSandbox _sandbox = new();
    protected readonly string _install;
    protected readonly string _updates;
    protected bool _noKeys;
    private const string KeyList = @"(?m)^\$releaseKeys = @\([^)]*^\)";

    protected UpdateScripts()
    {
        _install = Directory.CreateDirectory(Path.Combine(_sandbox.ProgramFiles, "app")).FullName;
        _updates = Directory.CreateDirectory(Path.Combine(_sandbox.Root, "data", "updates")).FullName;
    }

    public void Dispose() => _sandbox.Dispose();

    protected string Exe(string component) => Path.Combine(_install, $"ServerPulse.{component}.exe");

    protected static string Hash(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    protected static string Append(string file, string mark) { File.AppendAllText(file, mark); return file; }

    protected (int ExitCode, string Output) Run(string script, string arguments)
    {
        var path = _sandbox.Prepare(script);
        File.WriteAllText(path, ScriptSandbox.Replace(File.ReadAllText(path), "Start-Sleep -Seconds 25", "Start-Sleep -Seconds 2"));
        if (script.Contains("Hub"))
        {
            var text = File.ReadAllText(path);
            Assert.Matches(KeyList, text);
            // Only one of the two known keys signed the tests' releases, like a main and a spare key.
            var unknown = Convert.ToBase64String(System.Security.Cryptography.RSA.Create(2048).ExportParameters(false).Modulus!);
            File.WriteAllText(path, Regex.Replace(text, KeyList, _noKeys ? "$releaseKeys = @(\n)" : $"$releaseKeys = @(\n'{unknown}'\n'{TestRelease.Keys[0]}'\n)"));
        }
        var component = script.Contains("Hub") ? "Hub" : "Agent";
        return _sandbox.Run($$"""
            $global:target = '{{Exe(component)}}'
            $global:process = $null
            function global:Get-CimInstance { [pscustomobject] @{ ProcessId = $(if ($global:process -and !$global:process.HasExited) { $global:process.Id } else { 0 }) } }
            function global:Get-Service {
                $result = [pscustomobject] @{ Status = $(if ($global:process -and !$global:process.HasExited) { 'Running' } else { 'Stopped' }) }
                $result | Add-Member ScriptMethod WaitForStatus { param($status, $time) if ("$status" -ne $this.Status) { throw 'The service did not get there in time.' } } -PassThru
            }
            function global:Start-Service {
                if ($global:process -and !$global:process.HasExited) { return }
                $global:process = Start-Process -FilePath $global:target -ArgumentList '-n 60 127.0.0.1' -PassThru -WindowStyle Hidden
                Start-Sleep -Milliseconds 700
                if ($global:process.HasExited) { throw 'The service could not be started.' }
            }
            function global:Stop-Service { if ($global:process -and !$global:process.HasExited) { $global:process.Kill(); $global:process.WaitForExit() } }
            Start-Service
            & '{{path}}' {{arguments}}
            "running: $((Get-Service).Status)"
            Stop-Service
            $LASTEXITCODE = 0
            """);
    }
}

public sealed class AgentUpdateScriptTests : UpdateScripts
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheAgentKeepsAWorkingVersionAndPutsTheOldOneBackAfterABrokenOne(bool works)
    {
        File.Copy(Works, Exe("Agent"));
        File.WriteAllText(Path.Combine(_install, "appsettings.json"), "settings");
        var old = Hash(Exe("Agent"));
        var work = UpdateStaging.Create(_sandbox.ProgramData, [new("S-1-5-18"), new(ScriptSandbox.AdministratorSid)]);
        var next = Path.Combine(work, "ServerPulse.Agent.exe");
        File.Copy(works ? Works : Broken, next);
        Append(next, "new");
        File.WriteAllText(Path.Combine(work, "version.dll"), "planted");
        var expected = works ? Hash(next) : old;

        var (_, output) = Run("src/ServerPulse.Agent/Apply-AgentUpdate.ps1", $"-InstallDirectory '{_install}' -Work '{work}' -ServiceName ServerPulse.Agent");

        Assert.Contains("running: Running", output);
        Assert.Equal(expected, Hash(Exe("Agent")));
        Assert.Contains(works ? "Update finished." : "The previous version was put back.", File.ReadAllText(Path.Combine(_sandbox.Logs, "update.log")));
        Assert.Equal(["appsettings.json", "ServerPulse.Agent.exe"], Directory.GetFiles(_install).Select(Path.GetFileName).Order(StringComparer.OrdinalIgnoreCase));
        Assert.False(Directory.Exists(work));
    }

    [Fact]
    public void TheAgentScriptRefusesAFolderOthersCanWriteTo()
    {
        File.Copy(Works, Exe("Agent"));
        var old = Hash(Exe("Agent"));
        var work = Directory.CreateDirectory(Path.Combine(_sandbox.Root, "open")).FullName;
        File.Copy(Broken, Path.Combine(work, "ServerPulse.Agent.exe"));
        Run("src/ServerPulse.Agent/Apply-AgentUpdate.ps1", $"-InstallDirectory '{_install}' -Work '{work}' -ServiceName ServerPulse.Agent");
        Assert.Equal(old, Hash(Exe("Agent")));
        Assert.Contains("is not limited to administrators", File.ReadAllText(Path.Combine(_sandbox.Logs, "update.log")));
    }
}

public sealed class HubUpdateScriptTests : UpdateScripts
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheHubKeepsAWorkingVersionAndPutsTheOldOneBackAfterABrokenOne(bool works)
    {
        File.Copy(Works, Exe("Hub"));
        var old = Hash(Exe("Hub"));
        var next = Path.Combine(_sandbox.Root, "next.exe");
        File.Copy(works ? Works : Broken, next);
        Append(next, "new");
        Request(next);
        var before = Directory.GetFileSystemEntries(_updates).Order().ToArray();

        var (_, output) = RunHub();

        Assert.Contains("running: Running", output);
        Assert.Equal(works ? Hash(next) : old, Hash(Exe("Hub")));
        Assert.Equal(works ? "ok" : "restored", Result("state"));
        Assert.Equal("99.9.9", Result("version"));
        // Nothing is written where the Hub account could have placed a link, and nothing but the program is installed.
        Assert.Equal(before, Directory.GetFileSystemEntries(_updates).Order());
        Assert.Equal(["hub-update.result.json", "ServerPulse.Hub.exe"], Directory.GetFiles(_install).Select(Path.GetFileName).Order(StringComparer.OrdinalIgnoreCase));
        Assert.Empty(Directory.GetDirectories(_sandbox.ProgramData, "ServerPulse-Hub-update-*"));

        // The request is still there, but it is not carried out twice.
        var result = File.ReadAllText(Path.Combine(_install, "hub-update.result.json"));
        RunHub();
        Assert.Equal(result, File.ReadAllText(Path.Combine(_install, "hub-update.result.json")));
    }

    [Theory]
    [InlineData("unsigned", "is not signed")]
    [InlineData("wrongkey", "signature of the release is not valid")]
    [InlineData("changedmanifest", "signature of the release is not valid")]
    [InlineData("changedzip", "does not match the signed release manifest")]
    [InlineData("largerzip", "larger than the signed release manifest")]
    [InlineData("component", "no valid Hub package")]
    [InlineData("older", "not newer than the installed one")]
    [InlineData("notamanifest", "not a ServerPulse release manifest")]
    [InlineData("nokeys", "no release keys")]
    [InlineData("old", "older than an hour")]
    [InlineData("garbage", "could not be read")]
    [InlineData("noexe", "does not contain exactly one")]
    public void TheHubScriptRefusesABadRequest(string problem, string message)
    {
        File.Copy(Works, Exe("Hub"));
        var old = Hash(Exe("Hub"));
        Request(Broken, problem);
        _noKeys = problem == "nokeys";
        RunHub();
        Assert.Equal("failed", Result("state"));
        Assert.Contains(message, Result("message"));
        Assert.Equal(old, Hash(Exe("Hub")));
        // An error must not quote a file the script was tricked into reading.
        Assert.DoesNotContain("secret-content", File.ReadAllText(Path.Combine(_install, "hub-update.result.json")));
    }

    [Fact]
    public void SharedFunctionsAreTheSameInEveryScript()
    {
        string[] scripts = ["Install-ServerPulse.ps1", "Apply-HubUpdate.ps1", "src/ServerPulse.Agent/Apply-AgentUpdate.ps1"];
        Assert.Single(scripts.Append("scripts/Get-ServerPulse.ps1").Select(script => Region(script, "Protected folders")).Distinct());
        Assert.Single(scripts[1..].Select(script => Region(script, "Executable swap")).Distinct());
        Assert.Equal(ScriptSandbox.Source(scripts[2]), UpdateWorker.ApplyScript.ReplaceLineEndings("\n"));

        static string Region(string script, string name) =>
            Regex.Match(ScriptSandbox.Source(script), $"#region {name}\n.*?\n#endregion", RegexOptions.Singleline) is { Success: true } match ? match.Value : script;
    }

    private (int, string) RunHub() => Run("Apply-HubUpdate.ps1", $"-InstallDirectory '{_install}' -DataDirectory '{Path.GetDirectoryName(_updates)}'");

    private string? Result(string name) => JsonDocument.Parse(File.ReadAllText(Path.Combine(_install, "hub-update.result.json"))).RootElement.GetProperty(name).GetString();

    // The installed "Hub" is a copy of a Windows program with version 10.x, so versions here are far above or below that.
    private void Request(string exe, string? problem = null)
    {
        var version = problem == "older" ? "9.9.9" : "99.9.9";
        var zip = Path.Combine(_updates, $"ServerPulse-Hub-{version}-win-x64.zip");
        ScriptSandbox.Zip(zip, (problem == "noexe" ? "other.exe" : "ServerPulse.Hub.exe", File.ReadAllBytes(exe)), ("Apply-HubUpdate.ps1", "planted"u8.ToArray()));
        var content = File.ReadAllBytes(zip);
        var file = TestRelease.File("Hub", version, content);
        var manifest = TestRelease.Manifest(version, problem == "component" ? file with { Component = "Agent" } : file);
        if (problem == "notamanifest")
            manifest = TestRelease.Tamper(manifest, "ServerPulse\"", "Other\"");
        var signature = problem == "unsigned" ? "" : TestRelease.Sign(manifest, wrongKey: problem == "wrongkey");
        if (problem == "changedmanifest")
            manifest = TestRelease.Tamper(manifest, version, "99.9.8");
        if (problem == "changedzip")
        {
            content[^1] ^= 1;
            File.WriteAllBytes(zip, content);
        }
        if (problem == "largerzip")
            File.WriteAllBytes(zip, [.. content, 0]);
        File.WriteAllText(Path.Combine(_updates, "hub-update.request.json"), problem == "garbage" ? "secret-content" : JsonSerializer.Serialize(new
        {
            // The updater must take these three from the manifest, not from here.
            version = "99.9.9",
            zip,
            sha256 = Hash(zip),
            requestedUtc = DateTimeOffset.UtcNow.AddHours(problem == "old" ? -2 : 0).ToString("o"),
            manifest = Convert.ToBase64String(manifest),
            signature
        }));
    }
}
