using System.IO.Compression;
using System.Security.AccessControl;
using System.Security.Principal;

namespace ServerPulse.Agent;

/// <summary>
/// The folder an update is prepared in. The Agent runs as LocalSystem and later executes what is in there, so only SYSTEM and
/// Administrators may open it, from the moment it exists.
/// </summary>
internal static class UpdateStaging
{
    public const string Prefix = "ServerPulse-Agent-update-";
    public const string Executable = "ServerPulse.Agent.exe";
    private const long MaxExecutableBytes = 500L * 1024 * 1024;
    private static readonly SecurityIdentifier[] Administrators =
        [new(WellKnownSidType.LocalSystemSid, null), new(WellKnownSidType.BuiltinAdministratorsSid, null)];

    /// <summary>Creates a new folder with a random name. It sits beside, not inside, the install folder.</summary>
    public static string Create(string parent, SecurityIdentifier[]? trusted = null)
    {
        var path = Path.Combine(parent, Prefix + Guid.NewGuid().ToString("N"));
        CreateProtected(path, trusted);
        return path;
    }

    internal static void CreateProtected(string path, SecurityIdentifier[]? trusted = null)
    {
        trusted ??= Administrators;
        if (Attributes(path) is not null)
            throw new IOException("The update folder already exists.");
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in trusted)
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        security.SetOwner(trusted[^1]);
        new DirectoryInfo(path).Create(security);
        // Creating succeeds silently when someone else was faster, so look at what is really there.
        if (!IsProtected(path, trusted))
            throw new IOException("The update folder could not be limited to administrators.");
    }

    /// <summary>True for a real folder, not a link, that only trusted accounts own and can open.</summary>
    internal static bool IsProtected(string path, SecurityIdentifier[]? trusted = null)
    {
        trusted ??= Administrators;
        if (Attributes(path) is not { } attributes || !attributes.HasFlag(FileAttributes.Directory) || attributes.HasFlag(FileAttributes.ReparsePoint))
            return false;
        var security = new DirectoryInfo(path).GetAccessControl();
        return security.AreAccessRulesProtected && trusted.Contains(security.GetOwner(typeof(SecurityIdentifier)))
            && security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
                .All(rule => rule.AccessControlType != AccessControlType.Allow || trusted.Contains(rule.IdentityReference));
    }

    /// <summary>Takes only the Agent program out of the package. Anything else in there is ignored. False when it is missing or listed twice.</summary>
    public static bool ExtractExecutable(string zip, string folder)
    {
        using var archive = ZipFile.OpenRead(zip);
        var entries = archive.Entries.Where(entry => entry.FullName.Equals(Executable, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (entries is not [{ Length: > 0 and <= MaxExecutableBytes } entry])
            return false;
        entry.ExtractToFile(Path.Combine(folder, Executable));
        return true;
    }

    /// <summary>Removes folders an interrupted update left behind. A week leaves time to rescue a backup by hand.</summary>
    public static void RemoveOld(string parent, DateTime utcNow, SecurityIdentifier[]? trusted = null)
    {
        foreach (var path in Directory.GetDirectories(parent, Prefix + "*"))
        {
            if (utcNow - Directory.GetLastWriteTimeUtc(path) > TimeSpan.FromDays(7) && IsProtected(path, trusted))
                Directory.Delete(path, recursive: true);
        }
    }

    /// <summary>
    /// Up to 3.5.0 the update left a copy of appsettings.json, with the API key, in the temp folder. Other users may be able to add files
    /// there, so this deletes known files by name in folders that administrators own and never walks through whatever else it finds.
    /// </summary>
    public static void RemoveLegacy(string temporaryFolder, SecurityIdentifier[]? trusted = null)
    {
        trusted ??= Administrators;
        var root = Path.Combine(temporaryFolder, "ServerPulse-update");
        string[] program = [Executable, "appsettings.json", "Install-ServerPulse.ps1"];
        foreach (var (folder, files) in new (string, string[])[]
            { (Path.Combine(root, "files.backup"), program), (Path.Combine(root, "files"), program), (root, ["agent.zip", "apply-update.ps1"]) })
        {
            if (!IsOwned(root, trusted) || !IsOwned(folder, trusted))
                continue;
            foreach (var file in files)
                File.Delete(Path.Combine(folder, file));
            if (!Directory.EnumerateFileSystemEntries(folder).Any())
                Directory.Delete(folder);
        }
    }

    private static bool IsOwned(string path, SecurityIdentifier[] trusted) =>
        Attributes(path) is { } attributes && attributes.HasFlag(FileAttributes.Directory) && !attributes.HasFlag(FileAttributes.ReparsePoint)
        && trusted.Contains(new DirectoryInfo(path).GetAccessControl().GetOwner(typeof(SecurityIdentifier)));

    /// <summary>Also sees a link whose target is gone. Null when there is nothing.</summary>
    private static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }
}
