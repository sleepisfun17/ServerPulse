using System.Net;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ServerPulse.Hub;

namespace ServerPulse.Tests;

/// <summary>The setup must not show or keep the API key, and its log folder is for administrators only.</summary>
public sealed class InstallerSecretTests : IDisposable
{
    private const string Key = "dummy-key-0123456789abcdef";
    private static readonly string Code = InstallCode.Create("https://hub-pc:7043", Key, new string('a', 64));
    private readonly ScriptSandbox _sandbox = new();

    public void Dispose() => _sandbox.Dispose();

    private string HubPackage()
    {
        var package = Path.Combine(_sandbox.Root, "package");
        Directory.CreateDirectory(package);
        File.WriteAllText(Path.Combine(package, "ServerPulse.Hub.exe"), "not a real program");
        File.WriteAllText(Path.Combine(package, "appsettings.json"),
            JsonSerializer.Serialize(new { Hub = new { ApiKey = Key, Tls = new { SelfSigned = true, Port = 7043 }, NodeKeys = new { }, Nodes = new { } } }));
        return package;
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public void InstallingTheHubPrintsWhereTheCodeIsButNeverTheCodeOrKey(HttpStatusCode nodes)
    {
        using var hub = new FakeHub(nodes);
        var install = Path.Combine(_sandbox.ProgramFiles, "ServerPulse", "Hub");
        Directory.CreateDirectory(Path.Combine(install, "data"));
        File.WriteAllText(Path.Combine(install, "data", "install-code.txt"), Code + "\n");

        var (exitCode, output) = _sandbox.Run($"& '{_sandbox.Prepare("Install-ServerPulse.ps1")}' -Component Hub -PublishDirectory '{HubPackage()}' " +
            $"-InstallDirectory '{install}' -HubUrl '{hub.Url}' -ServiceAccount LocalSystem *>&1 | Out-String -Width 4000");

        Assert.True(exitCode == 0, output);
        Assert.Contains("is running and verified", output);
        Assert.Contains(Path.Combine(install, "data", "install-code.txt"), output);
        Assert.DoesNotContain("SP1.", output);
        Assert.DoesNotContain(Key, output);
        // LocalSystem's temp folder is open to everyone on older Windows, so this Hub must not unpack its library there.
        Assert.Contains("Set-HubUnpackFolder", output);
        var settings = new FileInfo(Path.Combine(install, "appsettings.json"));
        Assert.Contains(Key, File.ReadAllText(settings.FullName));
        Assert.True(settings.GetAccessControl().AreAccessRulesProtected);
        Assert.All(settings.GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>(),
            rule => Assert.Contains(rule.IdentityReference.Value, new[] { "S-1-5-18", ScriptSandbox.AdministratorSid }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFolderOthersCanChangeIsRefusedForANewServiceAndNamedForAnExistingOne(bool registered)
    {
        using var hub = new FakeHub(HttpStatusCode.OK);
        var install = Path.Combine(_sandbox.Root, "Tools", "Hub");
        var tools = Directory.CreateDirectory(Path.GetDirectoryName(install)!);
        var security = tools.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Modify,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        tools.SetAccessControl(security);
        var service = registered
            ? $"function global:Get-CimInstance {{ [pscustomobject] @{{ PathName = '\"{install}\\ServerPulse.Hub.exe\"'; StartName = 'LocalSystem' }} }}; $global:service.Exists = $true; " : "";

        var (exitCode, output) = _sandbox.Run($"{service}& '{_sandbox.Prepare("Install-ServerPulse.ps1")}' -Component Hub -PublishDirectory '{HubPackage()}' " +
            $"-InstallDirectory '{install}' -HubUrl '{hub.Url}' -ServiceAccount LocalSystem *>&1 | Out-String -Width 4000");

        Assert.Contains("could replace the program", output);
        Assert.Equal(registered, exitCode == 0);
        Assert.Equal(registered, output.Contains("is running and verified", StringComparison.Ordinal));
        Assert.Equal(registered, Directory.Exists(install));
    }

    [Theory]
    [InlineData("ProgramFiles", true)]
    [InlineData("SystemRoot", true)]
    [InlineData("PUBLIC", false)]
    public void TheFolderCheckKnowsWhatWindowsProtects(string variable, bool safe)
    {
        var script = ScriptSandbox.Source("Install-ServerPulse.ps1");
        string Region(string name) => Regex.Match(script, $"#region {name}\n.*?\n#endregion", RegexOptions.Singleline).Value;
        var (_, output) = _sandbox.Run($"{Region("Protected folders")}\n{Region("Install folder")}\n\"result: [$(Get-UnsafeFolderAccess $env:{variable})]\"; $LASTEXITCODE = 0");
        Assert.Contains("result: [", output);
        Assert.True(safe == output.Contains("result: []", StringComparison.Ordinal), output);
    }

    [Theory]
    [InlineData(200, true, "with 0 roster entries")]
    [InlineData(401, true, "and asks for a sign-in")]
    [InlineData(401, false, "does not answer like a ServerPulse Hub")]
    [InlineData(500, true, "500")]
    public void CheckOnlyAcceptsAHubThatAsksForASignIn(int nodes, bool isHub, string expected)
    {
        using var hub = new FakeHub((HttpStatusCode)nodes, isHub ? """{"requireViewerLogin":true}""" : "<html>");
        var (exitCode, output) = _sandbox.Run($"$LASTEXITCODE = 0; & '{_sandbox.Prepare("Install-ServerPulse.ps1")}' -Component Hub -CheckOnly -PublishDirectory '{HubPackage()}' -HubUrl '{hub.Url}'");
        Assert.Contains(expected, output);
        Assert.Equal(isHub && nodes != 500, exitCode == 0);
    }

    [Fact]
    public void OldLogsLoseTheirCodesAndKeysAndTheFolderIsRestricted()
    {
        var installed = Directory.CreateDirectory(Path.Combine(_sandbox.ProgramFiles, "ServerPulse", "Hub"));
        File.WriteAllText(Path.Combine(installed.FullName, "appsettings.json"), JsonSerializer.Serialize(new { Hub = new { ApiKey = Key } }));
        Directory.CreateDirectory(_sandbox.Logs);
        var log = Path.Combine(_sandbox.Logs, "setup-Hub.log");
        File.WriteAllText(log, $"first line\r\nAgent install code (keep it private): {Code}\r\nkey {Key}\r\nlast line\r\n");

        var (exitCode, output) = PrepareLogs();

        Assert.True(exitCode == 0, output);
        var text = File.ReadAllText(log);
        Assert.Contains("first line", text);
        Assert.Contains("last line", text);
        Assert.DoesNotContain(Code[4..], text + output);
        Assert.DoesNotContain(Key, text + output);
        AssertRestricted(_sandbox.Logs);
        Assert.Empty(Directory.GetDirectories(_sandbox.ProgramData, "ServerPulse.old-*"));
    }

    [Fact]
    public void ALinkInPlaceOfTheLogFolderIsNotFollowed()
    {
        var target = Directory.CreateDirectory(Path.Combine(_sandbox.Root, "elsewhere"));
        File.WriteAllText(Path.Combine(target.FullName, "setup-Hub.log"), Code);
        ScriptSandbox.Junction(_sandbox.Logs, target.FullName);

        var (exitCode, output) = PrepareLogs();

        Assert.True(exitCode == 0, output);
        AssertRestricted(_sandbox.Logs);
        Assert.Empty(Directory.GetFileSystemEntries(_sandbox.Logs));
        Assert.Equal(Code, File.ReadAllText(Path.Combine(target.FullName, "setup-Hub.log")));
        Assert.False(target.GetAccessControl().AreAccessRulesProtected);
    }

    [Fact]
    public void AFolderAnotherUserMadeIsMovedAsideAndNotUsed()
    {
        Directory.CreateDirectory(_sandbox.Logs);
        File.WriteAllText(Path.Combine(_sandbox.Logs, "update.log"), "planted");
        var script = _sandbox.Prepare("Install-ServerPulse.ps1");
        // The current user owns the folder, so nobody but SYSTEM counts as trusted until the new folder is made.
        File.WriteAllText(script, ScriptSandbox.Replace(File.ReadAllText(script), "!(Test-TrustedOwner $previous)", "$true"), new UTF8Encoding(true));

        var (exitCode, output) = _sandbox.Run($"& '{script}' -Component Hub -PrepareLogs");

        Assert.True(exitCode == 0, output);
        AssertRestricted(_sandbox.Logs);
        Assert.Empty(Directory.GetFileSystemEntries(_sandbox.Logs));
        var moved = Assert.Single(Directory.GetDirectories(_sandbox.ProgramData, "ServerPulse.old-*"));
        Assert.Equal("planted", File.ReadAllText(Path.Combine(moved, "update.log")));
    }

    [Fact]
    public void TheInstallCodeFileIsDeletedEvenWhenTheCheckFails()
    {
        var file = Path.Combine(_sandbox.Root, "code.tmp");
        File.WriteAllText(file, Code);
        var package = Directory.CreateDirectory(Path.Combine(_sandbox.Root, "empty"));

        var (exitCode, output) = _sandbox.Run($"& '{_sandbox.Prepare("Install-ServerPulse.ps1")}' -Component Agent -CheckOnly -PublishDirectory '{package.FullName}' -InstallCodeFile '{file}'");

        Assert.NotEqual(0, exitCode);
        Assert.False(File.Exists(file));
        Assert.DoesNotContain(Code[4..], output);
        Assert.DoesNotContain(Key, output);
    }

    [Fact]
    public void NeitherTheWizardNorTheDownloaderPutsASecretOnACommandLineOrTheScreen()
    {
        var wizard = ScriptSandbox.Source("installer/ServerPulse.iss");
        Assert.DoesNotContain("-InstallCode '", wizard);
        Assert.Contains("-InstallCodeFile", wizard);
        foreach (var script in new[] { "Install-ServerPulse.ps1", "scripts/Get-ServerPulse.ps1", "Apply-HubUpdate.ps1" })
            Assert.DoesNotContain(ScriptSandbox.Source(script).Split('\n'), line =>
                line.Contains("Write-", StringComparison.Ordinal) && (line.Contains("$ApiKey", StringComparison.OrdinalIgnoreCase) || line.Contains("$InstallCode)", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("Get-Content -LiteralPath $codeFile", StringComparison.Ordinal)));
    }

    private (int ExitCode, string Output) PrepareLogs() => _sandbox.Run($"& '{_sandbox.Prepare("Install-ServerPulse.ps1")}' -Component Hub -PrepareLogs");

    internal static void AssertRestricted(string folder)
    {
        var info = new DirectoryInfo(folder);
        Assert.False(info.Attributes.HasFlag(FileAttributes.ReparsePoint));
        var security = info.GetAccessControl();
        Assert.True(security.AreAccessRulesProtected);
        var allowed = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Select(rule => rule.IdentityReference.Value).Distinct().Order();
        Assert.Equal(new[] { "S-1-5-18", ScriptSandbox.AdministratorSid }.Order(), allowed);
    }
}

/// <summary>Answers like a Hub on a loopback port, with an open dashboard (200) or one that asks for a sign-in (401).</summary>
internal sealed class FakeHub : IDisposable
{
    private readonly HttpListener _listener = new();

    public FakeHub(HttpStatusCode nodes, string state = """{"setupRequired":true,"signedIn":false,"requireViewerLogin":true}""")
    {
        for (var attempt = 0; ; attempt++)
        {
            Url = $"http://127.0.0.1:{Random.Shared.Next(20000, 48000)}";
            _listener.Prefixes.Clear();
            _listener.Prefixes.Add(Url + "/");
            try { _listener.Start(); break; }
            catch (HttpListenerException) when (attempt < 20) { }
        }
        _ = Task.Run(async () =>
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); }
                catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException) { return; }
                var isState = context.Request.Url!.AbsolutePath == "/api/auth/state";
                context.Response.StatusCode = isState ? 200 : (int)nodes;
                context.Response.ContentType = "application/json";
                context.Response.Close(Encoding.UTF8.GetBytes(isState ? state : nodes == HttpStatusCode.OK ? "[]" : ""), false);
            }
        });
    }

    public string Url { get; private set; } = "";

    public void Dispose() => _listener.Close();
}
