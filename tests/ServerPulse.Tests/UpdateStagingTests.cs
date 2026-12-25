extern alias AgentApp;
using System.IO.Compression;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using AgentApp::ServerPulse.Agent;

namespace ServerPulse.Tests;

public sealed class UpdateStagingTests : IDisposable
{
    private static readonly SecurityIdentifier[] Trusted = [new("S-1-5-18"), new(ScriptSandbox.AdministratorSid)];
    private readonly ScriptSandbox _sandbox = new();

    public void Dispose() => _sandbox.Dispose();

    [Fact]
    public void EveryUpdateGetsItsOwnFolderThatOnlyAdministratorsCanOpen()
    {
        var first = UpdateStaging.Create(_sandbox.ProgramData, Trusted);
        var second = UpdateStaging.Create(_sandbox.ProgramData, Trusted);
        Assert.NotEqual(first, second);
        InstallerSecretTests.AssertRestricted(first);
        File.WriteAllText(Path.Combine(first, "file"), "x");
        Assert.All(new FileInfo(Path.Combine(first, "file")).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>(),
            rule => Assert.Contains((SecurityIdentifier)rule.IdentityReference, Trusted));
    }

    [Fact]
    public void AnExistingFolderOrLinkIsRefused()
    {
        var folder = Path.Combine(_sandbox.Root, "taken");
        Directory.CreateDirectory(folder);
        Assert.Throws<IOException>(() => UpdateStaging.CreateProtected(folder, Trusted));

        var link = Path.Combine(_sandbox.Root, "link");
        var target = UpdateStaging.Create(_sandbox.ProgramData, Trusted);
        ScriptSandbox.Junction(link, target);
        Assert.Throws<IOException>(() => UpdateStaging.CreateProtected(link, Trusted));
        Assert.False(UpdateStaging.IsProtected(link, Trusted));
        Assert.True(UpdateStaging.IsProtected(target, Trusted));
        Directory.Delete(link);
    }

    [Fact]
    public void AFolderOthersCanOpenDoesNotCountAsProtected()
    {
        var folder = UpdateStaging.Create(_sandbox.ProgramData, Trusted);
        var security = new DirectoryInfo(folder).GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Write, AccessControlType.Allow));
        new DirectoryInfo(folder).SetAccessControl(security);
        Assert.False(UpdateStaging.IsProtected(folder, Trusted));
        Assert.False(UpdateStaging.IsProtected(_sandbox.ProgramData, Trusted));
    }

    [Fact]
    public void OnlyTheProgramIsTakenFromThePackage()
    {
        var zip = Path.Combine(_sandbox.Root, "agent.zip");
        ScriptSandbox.Zip(zip, ("ServerPulse.Agent.exe", "new"), ("appsettings.json", "{}"), ("version.dll", "planted"), ("../outside.txt", "planted"));
        var folder = UpdateStaging.Create(_sandbox.ProgramData, Trusted);
        Assert.True(UpdateStaging.ExtractExecutable(zip, folder));
        Assert.Equal(["ServerPulse.Agent.exe"], Directory.GetFileSystemEntries(folder).Select(Path.GetFileName));

        ScriptSandbox.Zip(zip, ("sub/ServerPulse.Agent.exe", "new"));
        Assert.False(UpdateStaging.ExtractExecutable(zip, folder));
        ScriptSandbox.Zip(zip, ("ServerPulse.Agent.exe", "one"), ("ServerPulse.Agent.exe", "two"));
        Assert.False(UpdateStaging.ExtractExecutable(zip, folder));
    }

    [Fact]
    public void TheKeyAnOlderUpdateLeftInTheTempFolderIsRemovedWithoutFollowingLinks()
    {
        var root = Path.Combine(_sandbox.Root, "ServerPulse-update");
        var backup = Directory.CreateDirectory(Path.Combine(root, "files.backup")).FullName;
        File.WriteAllText(Path.Combine(backup, "appsettings.json"), "key");
        File.WriteAllText(Path.Combine(root, "agent.zip"), "zip");
        UpdateStaging.RemoveLegacy(_sandbox.Root, Trusted);
        Assert.False(Directory.Exists(root));

        var target = Directory.CreateDirectory(Path.Combine(_sandbox.Root, "elsewhere")).FullName;
        File.WriteAllText(Path.Combine(target, "appsettings.json"), "someone else's");
        Directory.CreateDirectory(root);
        ScriptSandbox.Junction(backup, target);
        UpdateStaging.RemoveLegacy(_sandbox.Root, Trusted);
        Assert.True(File.Exists(Path.Combine(target, "appsettings.json")));
    }

    [Fact]
    public void ForgottenFoldersGoAfterAWeek()
    {
        var folder = UpdateStaging.Create(_sandbox.ProgramData, Trusted);
        UpdateStaging.RemoveOld(_sandbox.ProgramData, DateTime.UtcNow, Trusted);
        Assert.True(Directory.Exists(folder));
        UpdateStaging.RemoveOld(_sandbox.ProgramData, DateTime.UtcNow.AddDays(8), Trusted);
        Assert.False(Directory.Exists(folder));
    }
}
