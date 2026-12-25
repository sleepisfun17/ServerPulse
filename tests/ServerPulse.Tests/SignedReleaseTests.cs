using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using ServerPulse.Contracts;

namespace ServerPulse.Tests;

public sealed class SignedReleaseTests
{
    private static readonly byte[] Zip = "pretend zip"u8.ToArray();
    private static readonly byte[] Valid = TestRelease.Manifest("9.9.9", TestRelease.File("Hub", "9.9.9", Zip), TestRelease.File("Agent", "9.9.9", Zip));

    [Fact]
    public void AManifestSignedWithAnyOfTheKeysIsRead()
    {
        var manifest = SignedRelease.Open(Valid, TestRelease.Sign(Valid), [.. TestRelease.OtherKeys, .. TestRelease.Keys]);
        Assert.Equal("9.9.9", manifest?.Version);
        Assert.Equal(TestRelease.Hex(Zip), manifest!.File("Agent")?.Sha256);
        Assert.Null(manifest.File("AgentSetup"));
    }

    [Fact]
    public void MissingWrongAndChangedSignaturesAreRefused()
    {
        var signature = TestRelease.Sign(Valid);
        Assert.Null(SignedRelease.Open(Valid, null, TestRelease.Keys));
        Assert.Null(SignedRelease.Open(Valid, "", TestRelease.Keys));
        Assert.Null(SignedRelease.Open(Valid, "not base64!", TestRelease.Keys));
        Assert.Null(SignedRelease.Open(null, signature, TestRelease.Keys));
        Assert.Null(SignedRelease.Open(Valid, TestRelease.Sign(Valid, wrongKey: true), TestRelease.Keys));
        Assert.Null(SignedRelease.Open(TestRelease.Tamper(Valid, "9.9.9", "9.9.8"), signature, TestRelease.Keys));
        Assert.Null(SignedRelease.Open([.. Valid, (byte)' '], signature, TestRelease.Keys));
        // Without a key in the build nothing is accepted.
        Assert.Null(SignedRelease.Open(Valid, signature, []));
    }

    [Fact]
    public void SignedTextThatIsNotAUsableManifestIsRefused()
    {
        foreach (var text in new[] { "", "[]", "{}", "nonsense", """{"product":"Other","format":1,"version":"9.9.9","files":[]}""",
            """{"product":"ServerPulse","format":2,"version":"9.9.9","files":[]}""", """{"product":"ServerPulse","format":1,"version":"..\\x","files":[]}""" })
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            Assert.Null(SignedRelease.Open(bytes, TestRelease.Sign(bytes), TestRelease.Keys));
        }
    }

    [Fact]
    public void AFileMustHaveTheNameOfItsComponentAndVersion()
    {
        var hub = TestRelease.File("Hub", "9.9.9", Zip);
        Assert.Null(new ReleaseManifest("ServerPulse", 1, "9.9.9", [hub with { Component = "Agent" }]).File("Agent"));
        Assert.Null(new ReleaseManifest("ServerPulse", 1, "9.9.8", [hub]).File("Hub"));
        Assert.Null(new ReleaseManifest("ServerPulse", 1, "9.9.9", [hub, hub]).File("Hub"));
        Assert.Null(new ReleaseManifest("ServerPulse", 1, "9.9.9", [hub with { Sha256 = "abc" }]).File("Hub"));
        Assert.NotNull(new ReleaseManifest("ServerPulse", 1, "9.9.9", [hub]).File("Hub"));
    }

    [Fact]
    public void TheScriptsCheckSignaturesWithTheSameLinesAndTheSameKeysAsThePrograms()
    {
        var hub = Region("Apply-HubUpdate.ps1");
        Assert.Equal(hub, Region("scripts/Get-ServerPulse.ps1"));
        Assert.Equal(SignedRelease.Keys, Keys(hub));
    }

    /// <summary>The way a release is really signed: the key script on a copy of the repository files, then the manifest script.</summary>
    [Fact]
    public void KeysAndManifestsFromTheReleaseScriptsAreAccepted()
    {
        using var folder = new ScriptSandbox();
        var repository = Path.Combine(folder.Root, "repo");
        string[] files = ["Apply-HubUpdate.ps1", "scripts/Get-ServerPulse.ps1", "scripts/New-SigningKey.ps1", "scripts/New-ReleaseManifest.ps1", "src/ServerPulse.Contracts/release-keys.txt"];
        foreach (var file in files)
        {
            var target = Path.Combine(repository, file);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, Regex.Replace(ScriptSandbox.Source(file), @"(?m)^\$releaseKeys = @\([^)]*^\)", "$$releaseKeys = @(\n)"));
        }
        File.WriteAllText(Path.Combine(repository, files[4]), "# comment\n");
        var release = Directory.CreateDirectory(Path.Combine(folder.Root, "release")).FullName;
        foreach (var component in new[] { "Hub", "Agent", "HubSetup", "AgentSetup" })
            File.WriteAllBytes(Path.Combine(release, SignedRelease.FileName(component, "9.9.9")!), Zip);
        var keys = Path.Combine(folder.Root, "keys");
        var scripts = Path.Combine(repository, "scripts");
        const string secret = "$secret = ConvertTo-SecureString 'throwaway passphrase' -AsPlainText -Force; ";
        string Sign(string key) => secret + $"& '{scripts}/New-ReleaseManifest.ps1' -Directory '{release}' -Version 9.9.9 -KeyFile '{Path.Combine(keys, key)}' -Passphrase $secret";

        var (exitCode, output) = PowerShell7(secret + $"& '{scripts}/New-SigningKey.ps1' -Directory '{keys}' -Passphrase $secret");
        Assert.True(exitCode == 0, output);
        var published = File.ReadAllLines(Path.Combine(repository, files[4])).Where(line => !line.StartsWith('#')).ToArray();
        Assert.Equal(2, published.Length);
        Assert.Equal(published, Keys(File.ReadAllText(Path.Combine(repository, files[0]))));
        Assert.Equal(published, Keys(File.ReadAllText(Path.Combine(repository, files[1]))));
        Assert.All(Directory.GetFiles(keys), file => Assert.StartsWith("-----BEGIN ENCRYPTED PRIVATE KEY-----", File.ReadAllText(file)));

        foreach (var key in new[] { "main.pem", "spare.pem" })
        {
            (exitCode, output) = PowerShell7(Sign(key));
            Assert.True(exitCode == 0, output);
            var manifest = SignedRelease.Open(File.ReadAllBytes(Path.Combine(release, "manifest.json")), File.ReadAllText(Path.Combine(release, "manifest.json.sig")), published);
            Assert.All(new[] { "Hub", "Agent", "HubSetup", "AgentSetup" }, component => Assert.Equal(TestRelease.Hex(Zip), manifest!.File(component)?.Sha256));
        }

        // Existing keys are never replaced, and a key whose public half is not in the repository cannot sign.
        Assert.NotEqual(0, PowerShell7(secret + $"& '{scripts}/New-SigningKey.ps1' -Directory '{keys}' -Add -Passphrase $secret").ExitCode);
        File.Delete(Path.Combine(release, "manifest.json"));
        File.WriteAllText(Path.Combine(repository, files[0]), ScriptSandbox.Replace(File.ReadAllText(Path.Combine(repository, files[0])), $"'{published[0]}'", $"'{TestRelease.Keys[0]}'"));
        Assert.NotEqual(0, PowerShell7(Sign("main.pem")).ExitCode);
        Assert.False(File.Exists(Path.Combine(release, "manifest.json")));
    }

    private static string Region(string script) =>
        Regex.Match(ScriptSandbox.Source(script), "#region Release signature\n.*?\n#endregion", RegexOptions.Singleline) is { Success: true } match ? match.Value : script;

    private static string[] Keys(string script) =>
        [.. Regex.Matches(Regex.Match(script, @"(?ms)^\$releaseKeys = @\((.*?)^\)").Groups[1].Value, "'([^']+)'").Select(match => match.Groups[1].Value)];

    private static (int ExitCode, string Output) PowerShell7(string command)
    {
        using var process = Process.Start(new ProcessStartInfo("pwsh.exe", ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", "$ErrorActionPreference = 'Stop'; " + command])
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        })!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(90_000), "PowerShell 7 did not finish in 90 seconds.");
        return (process.ExitCode, output.Result + error.Result);
    }
}
