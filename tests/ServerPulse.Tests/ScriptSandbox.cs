using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Security.Principal;
using System.Text;

namespace ServerPulse.Tests;

/// <summary>
/// Runs the real PowerShell scripts in Windows PowerShell 5.1 without touching this computer: services, scheduled tasks and firewall
/// rules are fakes, the Windows folders point into a temp folder, and the owner of new files (the current user, or Administrators when elevated)
/// stands in for the Administrators group.
/// </summary>
internal sealed class ScriptSandbox : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("serverpulse-scripts-");

    public ScriptSandbox()
    {
        Directory.CreateDirectory(ProgramData);
        Directory.CreateDirectory(ProgramFiles);
    }

    public string Root => _root.FullName;
    public string ProgramData => Path.Combine(Root, "ProgramData");
    public string ProgramFiles => Path.Combine(Root, "ProgramFiles");
    public string Logs => Path.Combine(ProgramData, "ServerPulse");
    public static string AdministratorSid => WindowsIdentity.GetCurrent().Owner!.Value;

    public static string Repository([CallerFilePath] string file = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "..", ".."));

    public static string Source(string relativePath) => File.ReadAllText(Path.Combine(Repository(), relativePath)).ReplaceLineEndings("\n");

    private const string Fakes = """
        Add-Type -AssemblyName System.ServiceProcess
        $global:service = @{ Exists = $false; Status = 'Stopped' }
        function global:Get-Service {
            param($Name, $ErrorAction)
            if (!$global:service.Exists) { return }
            $result = [pscustomobject] @{ Status = $global:service.Status }
            $result | Add-Member ScriptMethod WaitForStatus { param($status, $time) if ("$status" -ne $global:service.Status) { throw 'The service did not get there in time.' } }
            $result
        }
        function global:New-Service { $global:service.Exists = $true }
        function global:Start-Service { $global:service.Status = 'Running' }
        function global:Stop-Service { $global:service.Status = 'Stopped' }
        function global:Restart-Service { }
        function global:Set-Service { }
        function global:Get-CimInstance { }
        function global:Get-NetFirewallRule { }
        function global:New-NetFirewallRule { }
        function global:New-ScheduledTaskAction { }
        function global:New-ScheduledTaskTrigger { }
        function global:New-ScheduledTaskPrincipal { }
        function global:New-ScheduledTaskSettingsSet { }
        function global:Register-ScheduledTask { }

        """;

    /// <summary>Copies a script from the repository, pointed at the temp folders. Fails when a line it has to replace is gone.</summary>
    public string Prepare(string script)
    {
        var text = Source(script);
        text = Replace(text, "'S-1-5-32-544'", $"'{AdministratorSid}'");
        text = text.Replace("[Environment]::GetFolderPath('CommonApplicationData')", $"'{ProgramData}'").Replace("$env:ProgramData", $"'{ProgramData}'")
            .Replace("[Environment]::GetFolderPath('ProgramFiles')", $"'{ProgramFiles}'");
        if (script == "Install-ServerPulse.ps1")
        {
            text = Replace(text, "!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)", "$false");
            text = Replace(text, "![Diagnostics.EventLog]::SourceExists($serviceName)", "$false");
            text = Replace(text, "[Diagnostics.EventLog]::LogNameFromSourceName($serviceName, '.')", "'Application'");
            text = Replace(text, "    Set-ServiceRecovery\n", "");
            text = Replace(text, "{ Set-HubUnpackFolder }", "{ Write-Output 'Set-HubUnpackFolder' }");
        }
        var path = Path.Combine(Root, Path.GetFileName(script));
        File.WriteAllText(path, text, new UTF8Encoding(true));
        return path;
    }

    public static string Replace(string text, string from, string to)
    {
        Assert.Contains(from, text);
        return text.Replace(from, to);
    }

    /// <summary>Runs a command line in Windows PowerShell with the fakes loaded and returns everything it printed.</summary>
    public (int ExitCode, string Output) Run(string command)
    {
        var harness = Path.Combine(Root, $"run-{Guid.NewGuid():N}.ps1");
        File.WriteAllText(harness, Fakes + command + "\nexit $LASTEXITCODE\n", new UTF8Encoding(true));
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            ArgumentList = { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", harness },
            // A PowerShell 7 parent would otherwise hand its own modules to Windows PowerShell.
            Environment = { ["PSModulePath"] = null },
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        })!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(90_000))
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail("The script did not finish in 90 seconds.");
        }
        return (process.ExitCode, output.Result + error.Result);
    }

    public static void Zip(string path, params (string Name, string Content)[] entries) =>
        Zip(path, entries.Select(entry => (entry.Name, Encoding.UTF8.GetBytes(entry.Content))).ToArray());

    public static void Zip(string path, params (string Name, byte[] Content)[] entries)
    {
        using var archive = new ZipArchive(File.Create(path), ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            using var stream = archive.CreateEntry(name).Open();
            stream.Write(content);
        }
    }

    public static void Junction(string link, string target)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target]) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    public void Dispose()
    {
        // Links first and by themselves, so nothing behind them is touched.
        foreach (var directory in _root.EnumerateDirectories("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
            .Where(directory => directory.Attributes.HasFlag(FileAttributes.ReparsePoint)).ToArray())
            directory.Delete();
        _root.Delete(recursive: true);
    }
}
