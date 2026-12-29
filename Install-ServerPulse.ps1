#Requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('Hub', 'Agent')]
    [string] $Component,
    [string] $PublishDirectory,
    [string] $InstallDirectory,
    [uri] $HubUrl,
    [pscredential] $Credential,
    # Agent only: the code the Hub writes to data\install-code.txt (carries the Hub address, key and certificate fingerprint).
    [string] $InstallCode,
    # Agent only: a file that holds the install code, so it never appears on a command line. The file is deleted after reading.
    [string] $InstallCodeFile,
    # Agent only: whether the Hub may update this Agent (Agent:AllowRemoteUpdates). Without it the current setting stays.
    [ValidateSet('Allow', 'Block')] [string] $RemoteUpdates,
    # Hub only: write these into the settings before installing. -Nodes are Windows computer names, each given the General role.
    [string] $HubApiKey,
    [string[]] $Nodes,
    # Hub only: the name or IP address Agents use to reach this Hub; it goes into the install code (Hub:Tls:Host).
    [string] $HubHost,
    # Hub only: TCP port for the Hub's self-signed HTTPS listener (Hub:Tls:Port, default 7043).
    [int] $HubPort,
    # Hub only: also allow inbound connections from Tailscale's CGNAT range (100.64.0.0/10) in Windows Firewall.
    [switch] $AllowTailscale,
    # Prompt asks for a Windows account; the others use a built-in account and need no password.
    [ValidateSet('Prompt', 'LocalSystem', 'NetworkService', 'LocalService')]
    [string] $ServiceAccount = 'Prompt',
    [string] $ProgressFile,
    # Agent only: also install the PawnIO driver (the official signed setup from namazso/PawnIO.Setup, checked against a pinned SHA-256),
    # which lets the Agent read CPU temperatures. If this fails the Agent is still installed, just without CPU temperature.
    [switch] $InstallPawnIO,
    # Used by the setup wizards: only makes the log folder safe to write to and removes secrets from older logs.
    [switch] $PrepareLogs,
    [switch] $CheckOnly
)

$ErrorActionPreference = 'Stop'

function Write-ProgressStep([int] $Percent, [string] $Message) {
    if (!$ProgressFile) { return }
    try {
        $dir = [IO.Path]::GetDirectoryName($ProgressFile)
        if ($dir -and ![IO.Directory]::Exists($dir)) { $null = [IO.Directory]::CreateDirectory($dir) }
        # Plain ASCII without a byte order mark: the wizard reads this file with the computer's own code page, where the three BOM bytes
        # became stray characters and shifted the text (the first letters of each step went missing).
        $text = ($Message -replace '[^\x20-\x7E]', '-')
        [IO.File]::WriteAllText($ProgressFile, "$Percent|$text", [Text.Encoding]::ASCII)
    }
    catch { }
}
# One plain sentence in the log instead of PowerShell's line, character and category details.
trap {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 1
}
$serviceName = "ServerPulse.$Component"
if (!$PublishDirectory) {
    $PublishDirectory = [IO.Path]::Combine($PSScriptRoot, 'artifacts', 'publish', $Component)
}
if (!$InstallDirectory) {
    $InstallDirectory = [IO.Path]::Combine([Environment]::GetFolderPath('ProgramFiles'), 'ServerPulse', $Component)
}

$source = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($PublishDirectory)
$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($InstallDirectory)
$sourceExe = [IO.Path]::Combine($source, "$serviceName.exe")
$targetExe = [IO.Path]::Combine($destination, "$serviceName.exe")
$sourceSettings = [IO.Path]::Combine($source, 'appsettings.json')
$targetSettings = [IO.Path]::Combine($destination, 'appsettings.json')
$settingsPath = if ([IO.File]::Exists($targetSettings)) { $targetSettings } else { $sourceSettings }

#region Protected folders
# Folders only SYSTEM and Administrators can open. C:\ProgramData lets every user create files and folders, so a folder that is
# already there may belong to someone else or be a link. The same lines are in every script that needs them; a test compares them.
$trustedSids = @('S-1-5-18', 'S-1-5-32-544')

function Get-PathAttributes([string] $Path) {
    # Unlike Test-Path and Exists, this also sees a link whose target is gone. Null when there is nothing at all.
    try { [IO.File]::GetAttributes($Path) }
    catch [IO.FileNotFoundException], [IO.DirectoryNotFoundException] { $null }
}

function Test-TrustedOwner([string] $Path) {
    (Get-Acl -LiteralPath $Path).GetOwner([Security.Principal.SecurityIdentifier]).Value -in $trustedSids
}

function Test-ProtectedFolder([string] $Path) {
    $attributes = Get-PathAttributes $Path
    if ($null -eq $attributes -or !($attributes -band [IO.FileAttributes]::Directory) -or ($attributes -band [IO.FileAttributes]::ReparsePoint)) { return $false }
    $acl = Get-Acl -LiteralPath $Path
    if (!$acl.AreAccessRulesProtected -or !(Test-TrustedOwner $Path)) { return $false }
    foreach ($rule in $acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])) {
        if ($rule.AccessControlType -eq 'Allow' -and $rule.IdentityReference.Value -notin $trustedSids) { return $false }
    }
    $true
}

function New-ProtectedFolder([string] $Path) {
    if ($null -ne (Get-PathAttributes $Path)) { throw "'$Path' already exists." }
    $security = [Security.AccessControl.DirectorySecurity]::new()
    $security.SetAccessRuleProtection($true, $false)
    foreach ($sid in $trustedSids) {
        $security.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]::new($sid),
            'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
    }
    $security.SetOwner([Security.Principal.SecurityIdentifier]::new($trustedSids[-1]))
    # The permissions are part of the creation, so there is no moment in which others can get in.
    if ($PSVersionTable.PSEdition -eq 'Core') { $null = [IO.FileSystemAclExtensions]::CreateDirectory($security, $Path) }
    else { $null = [IO.Directory]::CreateDirectory($Path, $security) }
    if (!(Test-ProtectedFolder $Path)) { throw "'$Path' could not be limited to administrators." }
}

function Hide-InstallCode([string] $Text) { $Text -replace 'SP1\.[A-Za-z0-9_-]+', 'SP1.(removed)' }

# Makes the ServerPulse log folder safe to write to. A folder with other permissions, a link or a file in its place is moved aside
# and never written to. Logs come along only from a folder that administrators own, without the install codes older versions wrote.
function Initialize-LogFolder([string] $Path) {
    if (Test-ProtectedFolder $Path) { return }
    $previous = $null
    if ($null -ne (Get-PathAttributes $Path)) {
        $previous = "$Path.old-$([Guid]::NewGuid().ToString('N'))"
        [IO.Directory]::Move($Path, $previous)
    }
    New-ProtectedFolder $Path
    if (!$previous) { return }
    $attributes = Get-PathAttributes $previous
    if (!($attributes -band [IO.FileAttributes]::Directory) -or ($attributes -band [IO.FileAttributes]::ReparsePoint) -or !(Test-TrustedOwner $previous)) {
        Write-Warning "'$Path' was not created by an administrator. It was moved to '$previous' and is not used; look at it and delete it."
        return
    }
    $latin1 = [Text.Encoding]::GetEncoding(28591)
    foreach ($name in 'setup-Hub.log', 'setup-Agent.log', 'check-Hub.log', 'check-Agent.log', 'update.log') {
        $file = [IO.Path]::Combine($previous, $name)
        $attributes = Get-PathAttributes $file
        if ($null -eq $attributes) { continue }
        # A link or folder with a log's name is not a log.
        if ($attributes -band ([IO.FileAttributes]::ReparsePoint -bor [IO.FileAttributes]::Directory)) { continue }
        if ([IO.FileInfo]::new($file).Length -le 20MB) {
            [IO.File]::WriteAllText([IO.Path]::Combine($Path, $name), (Hide-InstallCode ([IO.File]::ReadAllText($file, $latin1))), $latin1)
        }
        [IO.File]::Delete($file)
    }
    if (![IO.Directory]::GetFileSystemEntries($previous)) { [IO.Directory]::Delete($previous) }
    else { Write-Warning "Unexpected files were left in '$previous'; look at them and delete the folder." }
}
#endregion

# Older versions wrote the install code to the setup log. Protects the folder first, then also removes this computer's keys.
function Protect-Logs {
    $folder = [IO.Path]::Combine([Environment]::GetFolderPath('CommonApplicationData'), 'ServerPulse')
    Initialize-LogFolder $folder
    $programs = [IO.Path]::Combine([Environment]::GetFolderPath('ProgramFiles'), 'ServerPulse')
    $keys = foreach ($path in $targetSettings, "$programs\Hub\appsettings.json", "$programs\Agent\appsettings.json") {
        if (![IO.File]::Exists($path)) { continue }
        try { $saved = Read-Settings $path } catch { continue }
        $saved.Hub.ApiKey
        $saved.Agent.ApiKey
        if ($saved.Hub.NodeKeys) { $saved.Hub.NodeKeys.PSObject.Properties.Value }
    }
    $keys = @($keys | Where-Object { $_ -is [string] -and $_.Length -ge 16 } | Select-Object -Unique)
    $latin1 = [Text.Encoding]::GetEncoding(28591)
    foreach ($file in [IO.Directory]::GetFiles($folder, '*.log')) {
        try {
            # The wizard may be writing one of these right now.
            $stream = [IO.FileStream]::new($file, 'Open', 'Read', 'ReadWrite,Delete')
            try { $text = [IO.StreamReader]::new($stream, $latin1).ReadToEnd() } finally { $stream.Dispose() }
            $clean = Hide-InstallCode $text
            foreach ($key in $keys) { $clean = $clean.Replace($key, '(removed)') }
            if ($clean -cne $text) { [IO.File]::WriteAllText($file, $clean, $latin1) }
        }
        catch { Write-Warning "Could not check '$file' for old install codes. Delete it." }
    }
}

function Read-Settings([string] $Path) {
    try { Get-Content -Raw -LiteralPath $Path | ConvertFrom-Json }
    catch { throw "Cannot read the JSON settings file at '$Path'." }
}

function Set-InstallCode([string] $Code, [string] $Path) {
    if ($Code -notmatch '^SP1\.([A-Za-z0-9_-]+)$') { throw 'The install code is not valid. Copy it again from the Hub (data\install-code.txt).' }
    $text = $Matches[1].Replace('-', '+').Replace('_', '/')
    $text = $text.PadRight($text.Length + (4 - $text.Length % 4) % 4, '=')
    try { $values = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($text)) | ConvertFrom-Json }
    catch { throw 'The install code is damaged. Copy it again from the Hub.' }
    if (!$values.url -or !$values.key) { throw 'The install code is incomplete.' }
    $settings = Read-Settings $Path
    $settings.Agent.HubUrl = [string] $values.url
    $settings.Agent.ApiKey = [string] $values.key
    $settings.Agent.HubCertificateSha256 = if ($values.pin) { [string] $values.pin } else { '' }
    $settings | ConvertTo-Json -Depth 10 | Set-Content -Encoding UTF8 -LiteralPath $Path
}

# Returns whether anything changed. Settings files from before 3.6 do not have the entry, which means "allowed".
function Set-RemoteUpdates([bool] $Allowed, [string] $Path) {
    $settings = Read-Settings $Path
    $current = $settings.Agent.AllowRemoteUpdates
    if ($current -is [bool] -and $current -eq $Allowed) { return $false }
    $settings.Agent | Add-Member -NotePropertyName AllowRemoteUpdates -NotePropertyValue $Allowed -Force
    $settings | ConvertTo-Json -Depth 10 | Set-Content -Encoding UTF8 -LiteralPath $Path
    $true
}

function Set-HubSettings([string] $Key, [string[]] $Computers, [string] $Path, [string] $Address, [int] $Port) {
    $settings = Read-Settings $Path
    if (!$Key -and !$settings.Hub.ApiKey) {
        $bytes = [byte[]]::new(24)
        $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
        $rng.GetBytes($bytes)
        $Key = [Convert]::ToBase64String($bytes).Replace('+', 'A').Replace('/', 'B').Replace('=', '')
    }
    if ($Key) { $settings.Hub.ApiKey = $Key }
    if ($Address -or $Port) {
        if (!$settings.Hub.Tls) { $settings.Hub | Add-Member -NotePropertyName Tls -NotePropertyValue ([pscustomobject] @{ SelfSigned = $true; Port = 7043 }) }
    }
    if ($Address) {
        if ($Address -notmatch '^[A-Za-z0-9][A-Za-z0-9.-]{0,251}$') { throw "'$Address' is not a valid Hub name or IP address." }
        $settings.Hub.Tls | Add-Member -NotePropertyName Host -NotePropertyValue $Address -Force
    }
    if ($Port) {
        if ($Port -lt 1 -or $Port -gt 65535) { throw "Hub port '$Port' must be between 1 and 65535." }
        $settings.Hub.Tls | Add-Member -NotePropertyName Port -NotePropertyValue $Port -Force
    }    # powershell -File passes "a,b" as one string; accept comma, semicolon or space separated names.
    $Computers = @($Computers -split '[,;\s]+' | Where-Object { $_ })
    if ($Computers) {
        $roster = [ordered] @{}
        foreach ($name in $Computers) {
            if ($name -notmatch '^[A-Za-z0-9][A-Za-z0-9._-]{0,62}$') { throw "'$name' is not a valid Windows computer name." }
            $roster[$name] = 'General'
        }
        $settings.Hub.Nodes = [pscustomobject] $roster
    }
    $settings | ConvertTo-Json -Depth 10 | Set-Content -Encoding UTF8 -LiteralPath $Path
}

function Get-ServiceOverrides {
    $prefix = if ($Component -eq 'Agent') { '^Agent(__|:)' } else { '^Hub(__|:)|^Kestrel(__|:)|^(ASPNETCORE_URLS|DOTNET_URLS|URLS)$' }
    $overrides = @{}
    $machineVariables = [Environment]::GetEnvironmentVariables('Machine')
    foreach ($entry in $machineVariables.GetEnumerator()) {
        if ($entry.Key -match $prefix) { $overrides[$entry.Key -replace ':', '__'] = $entry.Value }
    }

    $registryPath = "Registry::HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\$serviceName"
    $serviceVariables = (Get-ItemProperty -LiteralPath $registryPath -Name Environment -ErrorAction SilentlyContinue).Environment
    foreach ($variable in $serviceVariables) {
        $parts = $variable -split '=', 2
        if ($parts.Count -eq 2 -and $parts[0] -match $prefix) {
            $overrides[$parts[0] -replace ':', '__'] = $parts[1]
        }
    }
    $overrides
}

function Test-AgentConfiguration([string] $Executable, [string] $Path, [hashtable] $ServiceOverrides) {
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $Executable
    $start.Arguments = '--check --check-config "' + $Path + '"'
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    if ($null -ne $ServiceOverrides) {
        foreach ($name in @($start.EnvironmentVariables.Keys)) {
            if ($name -match '^Agent(__|:)') { $start.EnvironmentVariables.Remove($name) }
        }
        foreach ($entry in $ServiceOverrides.GetEnumerator()) {
            $start.EnvironmentVariables[$entry.Key] = $entry.Value
        }
    }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(20000)) {
            $process.Kill()
            throw 'Agent setup check timed out after 20 seconds.'
        }
        $message = $stdout.GetAwaiter().GetResult().TrimEnd()
        $errorMessage = $stderr.GetAwaiter().GetResult().TrimEnd()
        if ($process.ExitCode -eq 2) {
            # The Hub accepted the key but an administrator still has to approve this computer.
            $script:AgentPending = $true
            if ($message) { Write-Output $message }
            return
        }
        if ($process.ExitCode -ne 0) {
            $reason = if ($errorMessage) { $errorMessage } elseif ($message) { $message } else { "The Agent setup check failed with exit code $($process.ExitCode)." }
            throw $reason
        }
        if ($message) { Write-Output $message }
    }
    finally { $process.Dispose() }
}

function Initialize-CertificateTrust([string] $Pin) {
    if (!('ServerPulseTrust' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

public static class ServerPulseTrust
{
    public static string Pin;
    public static readonly RemoteCertificateValidationCallback Callback = Check;

    private static bool Check(object sender, X509Certificate certificate, X509Chain chain, SslPolicyErrors errors)
    {
        if (certificate == null) return false;
        if (!string.IsNullOrEmpty(Pin))
        {
            using (var sha = SHA256.Create())
                return string.Equals(BitConverter.ToString(sha.ComputeHash(certificate.GetRawCertData())).Replace("-", ""),
                    Pin, StringComparison.OrdinalIgnoreCase);
        }
        if (errors == SslPolicyErrors.None) return true;
        // The installer only talks to a Hub that has no pin on this same computer: accept its self-signed certificate.
        var request = sender as HttpWebRequest;
        return request != null && request.RequestUri.IsLoopback;
    }
}
'@
    }
    $normalized = if ($Pin) { $Pin -replace '[:\s-]', '' }
    if ($normalized -and $normalized -notmatch '^[0-9A-Fa-f]{64}$') { throw 'The Hub certificate fingerprint must be 64 hexadecimal digits.' }
    [ServerPulseTrust]::Pin = $normalized
    [Net.ServicePointManager]::ServerCertificateValidationCallback = [ServerPulseTrust]::Callback
}

function Get-ServerPulseNodes([uri] $Address) {
    $response = Invoke-WebRequest -Uri ($Address.AbsoluteUri.TrimEnd('/') + '/api/nodes') `
        -UseBasicParsing -TimeoutSec 3
    $text = ([string] $response.Content).Trim()
    # A new Hub has no computers yet, so an empty list is a valid answer.
    # Windows PowerShell 5.1 hands a JSON list of two or more items over as one object; ForEach-Object unrolls it.
    $result = @($text | ConvertFrom-Json | ForEach-Object { $_ })
    if ($text -notmatch '^\[' -or ($result | Where-Object { !$_.hostname -or $_.status -notin @('ONLINE', 'OFFLINE') })) {
        throw 'The Hub returned an unexpected roster response.'
    }
    $result
}

function Test-SignInRequired($Failure) {
    $response = $Failure.Exception.Response
    $response -and [int] $response.StatusCode -eq 401
}

# A Hub that requires a sign-in does not show its list to this script. Its sign-in state is public and proves that it is a Hub.
function Get-HubAnswer([uri] $Address) {
    try { return "with $(@(Get-ServerPulseNodes $Address).Count) roster entries" }
    catch { if (!(Test-SignInRequired $_)) { throw } }
    $response = Invoke-WebRequest -Uri ($Address.AbsoluteUri.TrimEnd('/') + '/api/auth/state') -UseBasicParsing -TimeoutSec 3
    try { $state = [string] $response.Content | ConvertFrom-Json } catch { $state = $null }
    if ($state.requireViewerLogin -isnot [bool]) { throw 'The address asks for a sign-in but does not answer like a ServerPulse Hub.' }
    'and asks for a sign-in'
}

function Get-LocalNode([uri] $Address) {
    Get-ServerPulseNodes $Address | Where-Object { $_.hostname -ieq [Environment]::MachineName }
}

function Wait-ForServiceStatus([string] $Status) {
    $service = Get-Service -Name $serviceName
    $service.WaitForStatus([ServiceProcess.ServiceControllerStatus] $Status, [TimeSpan]::FromSeconds(30))
}

function Invoke-ServiceControl([string[]] $Arguments) {
    & ([IO.Path]::Combine($env:SystemRoot, 'System32', 'sc.exe')) @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "Windows Service Control Manager returned exit code $LASTEXITCODE."
    }
}

function Set-ServiceRecovery {
    if (!('ServerPulseServiceRecovery' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

public static class ServerPulseServiceRecovery
{
    private const int ConfigureFailureActions = 2;
    private const int ConfigureFailureFlag = 4;
    private const uint Restart = 1;
    private const uint None = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct Action
    {
        public uint Type;
        public uint DelayMs;
        public Action(uint type, uint delayMs) { Type = type; DelayMs = delayMs; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FailureActions
    {
        public uint ResetAfterSeconds;
        public IntPtr RebootMessage;
        public IntPtr Command;
        public uint ActionCount;
        public IntPtr Actions;
    }

    [DllImport("advapi32.dll", EntryPoint = "ChangeServiceConfig2W", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetActions(SafeHandle service, int level, ref FailureActions actions);

    [DllImport("advapi32.dll", EntryPoint = "ChangeServiceConfig2W", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFailureFlag(SafeHandle service, int level, ref int enabled);

    public static void Configure(SafeHandle service)
    {
        var actions = new[] { new Action(Restart, 5000), new Action(Restart, 15000),
            new Action(Restart, 60000), new Action(None, 0) };
        var pinned = GCHandle.Alloc(actions, GCHandleType.Pinned);
        try
        {
            var failureActions = new FailureActions
            {
                ResetAfterSeconds = 86400,
                ActionCount = (uint)actions.Length,
                Actions = pinned.AddrOfPinnedObject()
            };
            var enabled = 1;
            if (!SetFailureFlag(service, ConfigureFailureFlag, ref enabled) ||
                !SetActions(service, ConfigureFailureActions, ref failureActions))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally { pinned.Free(); }
    }
}
'@
    }
    $service = Get-Service -Name $serviceName
    try { [ServerPulseServiceRecovery]::Configure($service.ServiceHandle) }
    finally { $service.Dispose() }
}

function Resolve-AccountSid([string] $Account) {
    if ($Account -ieq 'LocalSystem') { return [Security.Principal.SecurityIdentifier]::new('S-1-5-18') }
    if ($Account.StartsWith('.\')) { $Account = [Environment]::MachineName + $Account.Substring(1) }
    [Security.Principal.NTAccount]::new($Account).Translate([Security.Principal.SecurityIdentifier])
}

function Copy-ProtectedSettings([string] $From, [string] $To, [Security.Principal.SecurityIdentifier] $ServiceSid) {
    $temporaryPath = "$To.$([Guid]::NewGuid().ToString('N')).tmp"
    $content = [IO.File]::ReadAllBytes($From)
    $security = [Security.AccessControl.FileSecurity]::new()
    $security.SetAccessRuleProtection($true, $false)
    foreach ($sid in $trustedSids) {
        $security.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]::new($sid), 'FullControl', 'Allow'))
    }
    $security.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($ServiceSid, 'ReadAndExecute', 'Allow'))
    try {
        # The permissions are part of the creation, so nobody can open the file before they apply and then read the key.
        if ($PSVersionTable.PSEdition -eq 'Core') {
            $stream = [IO.FileSystemAclExtensions]::Create([IO.FileInfo]::new($temporaryPath), 'CreateNew', 'Write', 'None', 4096, 'None', $security)
        }
        else { $stream = [IO.FileStream]::new($temporaryPath, 'CreateNew', [Security.AccessControl.FileSystemRights]::Write, 'None', 4096, 'None', $security) }
        try { $stream.Write($content, 0, $content.Length) } finally { $stream.Dispose() }
        [IO.File]::Move($temporaryPath, $To)
    }
    finally {
        if ([IO.File]::Exists($temporaryPath)) { [IO.File]::Delete($temporaryPath) }
    }
}

# The Hub program unpacks its database library when it starts. LocalSystem's temp folder is open to every user on older Windows, so a Hub
# that runs as LocalSystem gets a folder beside the program instead. Every other account has a temp folder of its own.
function Set-HubUnpackFolder {
    $path = "Registry::HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\$serviceName"
    $variables = @((Get-ItemProperty -LiteralPath $path -Name Environment -ErrorAction SilentlyContinue).Environment | Where-Object { $_ })
    if ($variables -like 'DOTNET_BUNDLE_EXTRACT_BASE_DIR=*') { return }
    $variables += 'DOTNET_BUNDLE_EXTRACT_BASE_DIR=' + [IO.Path]::Combine($destination, 'runtime')
    $null = New-ItemProperty -LiteralPath $path -Name Environment -PropertyType MultiString -Value ([string[]] $variables) -Force
}

#region Install folder
# Who, apart from Windows and its administrators, could replace a program in this folder. The service runs it, the Agent even as LocalSystem,
# so that person would get the same rights. The folders above count too: whoever can rename one can put another in its place.
function Get-UnsafeFolderAccess([string] $Folder) {
    # SYSTEM, Administrators, TrustedInstaller, and the two placeholders for whoever creates or owns a file.
    $administrators = [Security.Principal.SecurityIdentifier]::new([Security.Principal.WellKnownSidType]::BuiltinAdministratorsSid, $null).Value
    $safe = $trustedSids + $administrators, 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464', 'S-1-3-0', 'S-1-3-4'
    # Delete, delete children, change permissions, take ownership, and the generic "all"; for the folder itself also creating and writing files.
    $replace = 0x10000 -bor 0x40 -bor 0x40000 -bor 0x80000 -bor 0x10000000
    $write = $replace -bor 0x2 -bor 0x4 -bor 0x40000000
    for ($path = [IO.Path]::GetFullPath($Folder).TrimEnd('\'); [IO.Path]::GetDirectoryName($path); $path = [IO.Path]::GetDirectoryName($path)) {
        if ([IO.File]::GetAttributes($path) -band [IO.FileAttributes]::ReparsePoint) { return "'$path' is a link." }
        $acl = Get-Acl -LiteralPath $path
        $mask = if ($path -eq [IO.Path]::GetFullPath($Folder).TrimEnd('\')) { $write } else { $replace }
        $sids = @($acl.GetOwner([Security.Principal.SecurityIdentifier]).Value)
        $sids += foreach ($rule in $acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])) {
            $onlyBelow = $rule.PropagationFlags -band [Security.AccessControl.PropagationFlags]::InheritOnly
            if ($rule.AccessControlType -eq 'Allow' -and ([int] $rule.FileSystemRights -band $mask) -and ($mask -eq $write -or !$onlyBelow)) { $rule.IdentityReference.Value }
        }
        foreach ($sid in $sids) {
            if ($sid -in $safe) { continue }
            $name = try { [Security.Principal.SecurityIdentifier]::new($sid).Translate([Security.Principal.NTAccount]).Value } catch { $sid }
            return "'$name' can change '$path'."
        }
    }
}
#endregion

function Initialize-HubDataDirectory([string] $ConfiguredPath, [Security.Principal.SecurityIdentifier] $ServiceSid) {
    $defaultDirectory = [IO.Path]::Combine($destination, 'data')
    $historyFile = if ([string]::IsNullOrWhiteSpace($ConfiguredPath)) {
        [IO.Path]::Combine($defaultDirectory, 'hourly-peaks.json')
    }
    else { [IO.Path]::GetFullPath([IO.Path]::Combine($destination, $ConfiguredPath)) }
    $dataDirectory = [IO.Path]::GetDirectoryName($historyFile)
    if ($dataDirectory -ine $defaultDirectory) {
        if (![IO.Directory]::Exists($dataDirectory)) {
            throw "Create the custom history directory '$dataDirectory' and grant the Hub service account Modify access."
        }
        Write-Warning "Verify the Hub service account has Modify access to custom history directory '$dataDirectory'."
        return
    }

    $directory = [IO.Directory]::CreateDirectory($defaultDirectory)
    if ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw 'The default history directory must be a local directory. Use Hub:HistoryPath for a custom location.'
    }
    $acl = Get-Acl -LiteralPath $defaultDirectory
    $rule = [Security.AccessControl.FileSystemAccessRule]::new($ServiceSid, 'Modify',
        'ContainerInherit,ObjectInherit', 'None', 'Allow')
    $acl.AddAccessRule($rule)
    Set-Acl -LiteralPath $defaultDirectory -AclObject $acl

    # install-code.txt has inheritance disabled; ensure the Hub service account can overwrite it after manual runs or upgrades.
    $savedCode = [IO.Path]::Combine($defaultDirectory, 'install-code.txt')
    if ([IO.File]::Exists($savedCode) -and !([IO.File]::GetAttributes($savedCode) -band [IO.FileAttributes]::ReparsePoint)) {
        $fileAcl = Get-Acl -LiteralPath $savedCode
        $fileAcl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($ServiceSid, 'FullControl', 'Allow'))
        Set-Acl -LiteralPath $savedCode -AclObject $fileAcl
    }
}

function Wait-ForApplication([uri] $Address, $PreviousReport) {
    $deadline = [DateTimeOffset]::UtcNow.AddSeconds(30)
    do {
        try {
            if ($Component -eq 'Hub') {
                $null = Get-HubAnswer $Address
                return
            }

            if ($script:AgentPending) {
                # Nothing reports until an administrator approves this computer; the service staying up is the check.
                Start-Sleep -Seconds 3
                if ((Get-Service -Name $serviceName).Status -eq 'Running') { return }
                throw 'The Agent service stopped. Check the Windows Application log.'
            }
            $node = Get-LocalNode $Address
            if ($node.status -eq 'ONLINE' -and $node.lastSeenUtc -and $node.lastSeenUtc -ne $PreviousReport) {
                return
            }
        }
        catch {
            if ((Get-Service -Name $serviceName).Status -ne 'Running') { throw }
            # The dashboard asks for a sign-in, so this script cannot see the report. The Hub accepted the key before the installation;
            # what is left to check is that the Agent keeps running.
            if ($Component -eq 'Agent' -and (Test-SignInRequired $_)) {
                Start-Sleep -Seconds 3
                if ((Get-Service -Name $serviceName).Status -eq 'Running') { $script:ReportUnseen = $true; return }
            }
        }
        Start-Sleep -Milliseconds 500
    } while ([DateTimeOffset]::UtcNow -lt $deadline)

    if ($Component -eq 'Agent') {
        throw 'The Hub received no fresh report from this computer within 30 seconds. If you have not approved it on the Hub page yet, do that; otherwise check the Agent entries in the Windows Application log.'
    }
    throw "The Hub did not answer at '$Address'. Check the listener, certificate and Windows Application log."
}

if ($InstallCodeFile) {
    if ($InstallCode) { throw 'Use either -InstallCode or -InstallCodeFile.' }
    $InstallCodeFile = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($InstallCodeFile)
    try { $InstallCode = [IO.File]::ReadAllText($InstallCodeFile).Trim() }
    catch { throw 'The file with the install code could not be read.' }
    finally { try { [IO.File]::Delete($InstallCodeFile) } catch { Write-Warning 'Delete the file with the install code; it contains the API key.' } }
    if (!$InstallCode) { throw 'The file with the install code is empty.' }
}

if (!$CheckOnly) {
    $principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
    if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Run service installation from an elevated Windows PowerShell prompt.'
    }
    if ($PrepareLogs) {
        Protect-Logs
        return
    }
    try { Protect-Logs }
    catch { Write-Warning "The ServerPulse log folder could not be protected: $($_.Exception.Message)" }
}
$checkExe = if ($CheckOnly -and ![IO.File]::Exists($sourceExe)) { $targetExe } else { $sourceExe }
if ((!$CheckOnly -or $Component -eq 'Agent') -and ![IO.File]::Exists($checkExe)) {
    throw "Executable '$checkExe' is missing. Run Publish.ps1 or provide the publish directory."
}
$serviceOverrides = if (!$CheckOnly) { Get-ServiceOverrides }
if ($InstallCode) {
    if ($Component -ne 'Agent') { throw '-InstallCode applies to the Agent only.' }
    if (!$CheckOnly -or $settingsPath -ne $targetSettings) { Set-InstallCode $InstallCode $settingsPath }
}
$remoteUpdatesChanged = $false
if ($RemoteUpdates) {
    if ($Component -ne 'Agent') { throw '-RemoteUpdates applies to the Agent only.' }
    if (!$CheckOnly) { $remoteUpdatesChanged = Set-RemoteUpdates ($RemoteUpdates -eq 'Allow') $settingsPath }
}
if (($HubApiKey -or $Nodes -or $HubHost -or $HubPort) -and !$CheckOnly) {
    if ($Component -ne 'Hub') { throw '-HubApiKey, -Nodes, -HubHost and -HubPort apply to the Hub only.' }
    if ($settingsPath -eq $targetSettings -and ($HubApiKey -or $Nodes)) { throw 'The Hub is already installed; edit its appsettings.json instead of passing -HubApiKey or -Nodes.' }
    # On an installed Hub only the address and port can be changed; the key and the machine list stay.
    Set-HubSettings $HubApiKey $Nodes $settingsPath $HubHost $HubPort
}
$settings = Read-Settings $settingsPath

if ($Component -eq 'Agent') {
    Write-ProgressStep 10 'Checking Agent settings and Hub connection...'
    if ($HubUrl) { throw 'Set the URL in Agent:HubUrl when installing the Agent.' }
    Test-AgentConfiguration $checkExe $settingsPath $serviceOverrides
    if (!$CheckOnly) {
        $probeAddress = if ($serviceOverrides.ContainsKey('Agent__HubUrl')) {
            [uri] $serviceOverrides['Agent__HubUrl']
        }
        else { [uri] $settings.Agent.HubUrl }
        $pin = if ($serviceOverrides.ContainsKey('Agent__HubCertificateSha256')) { $serviceOverrides['Agent__HubCertificateSha256'] } else { $settings.Agent.HubCertificateSha256 }
        Initialize-CertificateTrust $pin
    }
}
else {
    Write-ProgressStep 10 'Checking Hub settings...'
    if (!$CheckOnly) {
        $key = if ($serviceOverrides.ContainsKey('Hub__ApiKey')) { $serviceOverrides['Hub__ApiKey'] }
        else { $settings.Hub.ApiKey }
        if ($key -cnotmatch '^[!-~]+\z') {
            throw 'Set a printable Hub API key under Hub:ApiKey.'
        }
    }
    if (!$HubUrl) {
        $configuredListener = if ($CheckOnly) { $env:ASPNETCORE_URLS -or $env:DOTNET_URLS -or $env:URLS }
        else { $serviceOverrides.Keys -match '^(ASPNETCORE_URLS|DOTNET_URLS|URLS|Kestrel__Endpoints__)' }
        if ($settings.Kestrel.Endpoints -or $settings.Urls -or $configuredListener) {
            throw 'Pass -HubUrl with the address clients use for the configured Hub listener.'
        }
        $selfSigned = $settings.Hub.Tls -and $settings.Hub.Tls.SelfSigned
        if ($selfSigned) {
            $port = if ($settings.Hub.Tls.Port) { $settings.Hub.Tls.Port } else { 7043 }
            $HubUrl = [uri] "https://localhost:$port"
        }
        else { $HubUrl = [uri] 'http://127.0.0.1:5080' }
    }
    if (!$HubUrl.IsAbsoluteUri -or $HubUrl.UserInfo -or $HubUrl.Query -or $HubUrl.Fragment -or
        ($HubUrl.Scheme -ne 'https' -and ($HubUrl.Scheme -ne 'http' -or !$HubUrl.IsLoopback))) {
        throw 'HubUrl must be HTTPS or HTTP on loopback, without credentials, query or fragment.'
    }
    $probeAddress = $HubUrl
    Initialize-CertificateTrust $null
}

if ($CheckOnly) {
    if ($Component -eq 'Hub') {
        Write-Output "Hub responded at $probeAddress $(Get-HubAnswer $probeAddress)."
    }
    return
}

$registration = Get-CimInstance Win32_Service -Filter "Name='$serviceName'"
if ($registration) {
    $escaped = [Regex]::Escape($targetExe)
    $matchesPath = $registration.PathName -match ('^\s*"' + $escaped + '"(\s|$)') -or
        ($targetExe -notmatch '\s' -and $registration.PathName -match ('^\s*' + $escaped + '(\s|$)'))
    if (!$matchesPath) { throw "$serviceName is registered at a different executable path. Use its existing install directory." }
    $accountSid = Resolve-AccountSid $registration.StartName
}
else {
    if ($ServiceAccount -eq 'Prompt') {
        if (!$Credential) { $Credential = Get-Credential -Message "Windows service account for $serviceName" }
        if (!$Credential) { throw 'A service account is required for a new installation.' }
        $accountSid = Resolve-AccountSid $Credential.UserName
    }
    else {
        $builtInAccount = @{ LocalSystem = 'LocalSystem'; NetworkService = 'NT AUTHORITY\NetworkService'; LocalService = 'NT AUTHORITY\LocalService' }[$ServiceAccount]
        $accountSid = Resolve-AccountSid $builtInAccount
    }
}

function Install-PawnIO {
    if (Get-Service -Name PawnIO -ErrorAction SilentlyContinue) { Write-Output 'PawnIO is already installed.'; return }
    Write-ProgressStep 20 'Installing the PawnIO driver (CPU temperature)...'
    $version = '2.2.0'
    $url = "https://github.com/namazso/PawnIO.Setup/releases/download/$version/PawnIO_setup.exe"
    $expected = '1f519a22e47187f70a1379a48ca604981c4fcf694f4e65b734aaa74a9fba3032'
    # Not the temp folder: programs of this user that are not elevated could swap the file there after it was checked.
    $folder = [IO.Path]::Combine([Environment]::GetFolderPath('CommonApplicationData'), 'ServerPulse-PawnIO-' + [guid]::NewGuid().ToString('N'))
    $file = [IO.Path]::Combine($folder, 'PawnIO_setup.exe')
    # The Hub-pinning callback set earlier would reject GitHub's certificate; use normal validation for this one download.
    $savedCallback = [Net.ServicePointManager]::ServerCertificateValidationCallback
    try {
        New-ProtectedFolder $folder
        [Net.ServicePointManager]::ServerCertificateValidationCallback = $null
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        Invoke-WebRequest -Uri $url -OutFile $file -UseBasicParsing -TimeoutSec 180
        $actual = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -ne $expected) { throw 'the downloaded PawnIO setup did not match its published checksum' }
        $signature = Get-AuthenticodeSignature -LiteralPath $file
        if ($signature.Status -ne 'Valid') { throw 'the PawnIO setup is not validly signed' }
        $process = Start-Process -FilePath $file -ArgumentList '-install', '-silent' -Wait -PassThru
        if ($process.ExitCode -notin 0, 3010) { throw "the PawnIO setup exited with code $($process.ExitCode)" }
        if ($process.ExitCode -eq 3010) { Write-Output 'PawnIO is installed; restart Windows for CPU temperature to appear.' }
        else { Write-Output 'PawnIO installed.' }
    }
    catch {
        Write-Output "Skipped the PawnIO driver: $($_.Exception.Message). The Agent is installed without CPU temperature."
    }
    finally {
        [Net.ServicePointManager]::ServerCertificateValidationCallback = $savedCallback
        if (Test-ProtectedFolder $folder) { Remove-Item -LiteralPath $folder -Recurse -Force -ErrorAction SilentlyContinue }
    }
}

# Windows protects Program Files itself, so only another folder has to be checked. The check comes before anything is installed.
$programFiles = [Environment]::GetFolderPath('ProgramFiles').TrimEnd('\') + '\'
if (![IO.Path]::GetFullPath($destination).StartsWith($programFiles, [StringComparison]::OrdinalIgnoreCase)) {
    $isNew = ![IO.Directory]::Exists($destination)
    $null = [IO.Directory]::CreateDirectory($destination)
    $unsafe = Get-UnsafeFolderAccess $destination
    if ($unsafe -and !$registration) {
        if ($isNew) { [IO.Directory]::Delete($destination) }
        throw "ServerPulse was not installed: $unsafe Whoever can change this folder could replace the program that the service runs. Leave out -InstallDirectory to use Program Files, or choose a folder that only administrators can change."
    }
    if ($unsafe) { Write-Warning "$unsafe Whoever can change this folder could replace the program that the service runs. Limit it to administrators, or uninstall and install in Program Files." }
}

if ($InstallPawnIO -and $Component -eq 'Agent') { Install-PawnIO }

Write-ProgressStep 25 'Preparing install folder and permissions...'
$null = [IO.Directory]::CreateDirectory($destination)
if (![IO.File]::Exists($targetSettings)) { Copy-ProtectedSettings $sourceSettings $targetSettings $accountSid }
if ($Component -eq 'Hub') {
    $historyPath = if ($serviceOverrides.ContainsKey('Hub__HistoryPath')) { $serviceOverrides['Hub__HistoryPath'] }
    else { $settings.Hub.HistoryPath }
    Initialize-HubDataDirectory $historyPath $accountSid
}
if (![Diagnostics.EventLog]::SourceExists($serviceName)) {
    [Diagnostics.EventLog]::CreateEventSource($serviceName, 'Application')
}
elseif ([Diagnostics.EventLog]::LogNameFromSourceName($serviceName, '.') -ne 'Application') {
    throw "Event Log source '$serviceName' already belongs to a different log."
}

$wasRunning = $registration -and (Get-Service -Name $serviceName).Status -eq 'Running'
$needsCopy = ![IO.File]::Exists($targetExe) -or ((Get-FileHash -LiteralPath $sourceExe).Hash -ne (Get-FileHash -LiteralPath $targetExe).Hash)
$swapId = [Guid]::NewGuid().ToString('N')
$newFile = "$targetExe.$swapId.new"
$backup = "$targetExe.$swapId.previous"
$rejected = "$targetExe.$swapId.failed"
$createdService = $false
$replacedBinary = $false
$stoppedService = $false
$startedService = $false

try {
    if ($needsCopy) {
        Write-ProgressStep 40 'Copying new executable...'
        [IO.File]::Copy($sourceExe, $newFile)
        if ($registration -and (Get-Service -Name $serviceName).Status -ne 'Stopped') {
            Write-ProgressStep 50 "Stopping existing $serviceName service..."
            Stop-Service -Name $serviceName
            $stoppedService = $true
            Wait-ForServiceStatus 'Stopped'
        }

        Write-ProgressStep 60 'Updating installed files...'
        if ([IO.File]::Exists($targetExe)) { [IO.File]::Replace($newFile, $targetExe, $backup) }
        else { [IO.File]::Move($newFile, $targetExe) }
        $replacedBinary = $true
    }

    if ($registration -and !$stoppedService -and ($InstallCode -or $remoteUpdatesChanged -or $HubHost -or $HubPort) -and (Get-Service -Name $serviceName).Status -eq 'Running') {
        # New settings only take effect when the service starts again.
        Write-ProgressStep 70 "Restarting $serviceName service..."
        Restart-Service -Name $serviceName -Force
        Wait-ForServiceStatus 'Running'
    }

    if (!$registration) {
        Write-ProgressStep 70 "Registering $serviceName service..."
        if ($ServiceAccount -eq 'Prompt') {
            $null = New-Service -Name $serviceName -DisplayName "ServerPulse $Component" `
                -BinaryPathName ('"' + $targetExe + '"') -StartupType Automatic -Credential $Credential
        }
        else {
            $null = New-Service -Name $serviceName -DisplayName "ServerPulse $Component" `
                -BinaryPathName ('"' + $targetExe + '"') -StartupType Automatic
            if ($ServiceAccount -ne 'LocalSystem') {
                $createdService = $true
                Invoke-ServiceControl @('config', $serviceName, 'obj=', $builtInAccount)
            }
        }
        $createdService = $true
    }

    if ($Component -eq 'Hub' -and $accountSid.Value -eq 'S-1-5-18') { Set-HubUnpackFolder }

    $priorReport = if ($Component -eq 'Agent' -and !$script:AgentPending) { try { (Get-LocalNode $probeAddress).lastSeenUtc } catch { $null } }
    if ((Get-Service -Name $serviceName).Status -ne 'Running') {
        Write-ProgressStep 75 "Starting $serviceName service..."
        $startedService = $true
        Start-Service -Name $serviceName
    }
    Wait-ForServiceStatus 'Running'
    if ($Component -eq 'Agent') {
        Write-ProgressStep 85 'Waiting for the Agent to report to the Hub...'
    }
    else {
        Write-ProgressStep 85 'Waiting for the Hub to answer...'
    }
    Wait-ForApplication $probeAddress $priorReport
    Write-ProgressStep 92 'Configuring service recovery...'
    Set-ServiceRecovery
    Set-Service -Name $serviceName -StartupType Automatic
    if ($script:ReportUnseen) { Write-Output "$serviceName is running. The dashboard requires a sign-in, so sign in at $probeAddress to see its reports." }
    else { Write-Output "$serviceName is running and verified at $probeAddress." }
}
catch {
    $failure = $_
    Write-ProgressStep 0 'Install failed — restoring previous version...'
    try {
        if (($createdService -or $replacedBinary -or ($startedService -and !$wasRunning)) -and
            (Get-Service -Name $serviceName -ErrorAction SilentlyContinue)) {
            if ((Get-Service -Name $serviceName).Status -ne 'Stopped') {
                Stop-Service -Name $serviceName
                Wait-ForServiceStatus 'Stopped'
            }
        }
        if ($createdService) { Invoke-ServiceControl @('delete', $serviceName) }
        if ([IO.File]::Exists($backup)) {
            [IO.File]::Replace($backup, $targetExe, $rejected)
            [IO.File]::Delete($rejected)
        }
        if ($registration -and $wasRunning -and ($stoppedService -or $replacedBinary)) {
            Start-Service -Name $serviceName
        }
    }
    catch { Write-Warning "Automatic rollback needs attention. $($_.Exception.Message) Backup path '$backup'." }
    throw $failure
}
finally {
    if ([IO.File]::Exists($newFile)) { [IO.File]::Delete($newFile) }
}

if ([IO.File]::Exists($backup)) {
    try { [IO.File]::Delete($backup) }
    catch { Write-Warning "Remove the previous executable at '$backup' when convenient." }
}

# The Hub runs as an account that may not replace its own files or restart its own service, so updating it from the dashboard
# is done by a small SYSTEM task that only acts when the Hub leaves a verified request in its data folder (see Apply-HubUpdate.ps1).
function Register-HubUpdater {
    $source = [IO.Path]::Combine($PSScriptRoot, 'Apply-HubUpdate.ps1')
    if (![IO.File]::Exists($source)) { Write-Output 'Apply-HubUpdate.ps1 was not found next to the installer; updating the Hub from the dashboard stays off.'; return }
    Write-ProgressStep 94 'Registering the Hub updater task...'
    $target = [IO.Path]::Combine($destination, 'Apply-HubUpdate.ps1')
    if ($source -ine $target) { [IO.File]::Copy($source, $target, $true) }
    $configured = if ($serviceOverrides.ContainsKey('Hub__DataPath')) { $serviceOverrides['Hub__DataPath'] } else { $settings.Hub.DataPath }
    $dataDirectory = if ([string]::IsNullOrWhiteSpace($configured)) { [IO.Path]::Combine($destination, 'data') } else { [IO.Path]::GetFullPath([IO.Path]::Combine($destination, $configured)) }
    # Nothing is written to the data folder here: the Hub account controls it. The Hub makes its own "updates" folder there.
    $arguments = '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "{0}" -InstallDirectory "{1}" -DataDirectory "{2}" -ServiceName {3}' -f $target, $destination, $dataDirectory, $serviceName
    $action = New-ScheduledTaskAction -Execute ([IO.Path]::Combine($env:SystemRoot, 'System32', 'WindowsPowerShell', 'v1.0', 'powershell.exe')) -Argument $arguments
    $trigger = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(1) -RepetitionInterval (New-TimeSpan -Minutes 1) -RepetitionDuration (New-TimeSpan -Days 3650)
    $principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
    $taskSettings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit (New-TimeSpan -Minutes 20) -MultipleInstances IgnoreNew -StartWhenAvailable
    $null = Register-ScheduledTask -TaskName 'ServerPulse Hub Updater' -Action $action -Trigger $trigger -Principal $principal -Settings $taskSettings -Force
    # Tells the Hub which updater is installed (UpdaterVersion in UpdateService.cs).
    [IO.File]::WriteAllText([IO.Path]::Combine($destination, 'hub-updater.txt'), '2')
    Write-Output 'Registered the "ServerPulse Hub Updater" task (runs as SYSTEM, acts only on a request from the Hub).'
}

if ($Component -eq 'Hub' -and !$CheckOnly) {
    try { Register-HubUpdater }
    catch { Write-Output "The Hub updater task could not be registered: $($_.Exception.Message). Updating the Hub from the dashboard stays off." }
}

if ($Component -eq 'Hub' -and $settings.Hub.Tls -and $settings.Hub.Tls.SelfSigned -and !$settings.Kestrel.Endpoints -and !$settings.Urls) {
    Write-ProgressStep 96 'Configuring Windows Firewall...'
    $tlsPort = if ($settings.Hub.Tls.Port) { [int] $settings.Hub.Tls.Port } else { 7043 }
    $ruleName = "ServerPulse Hub (TCP $tlsPort)"
    if (!(Get-NetFirewallRule -DisplayName $ruleName -ErrorAction SilentlyContinue)) {
        $null = New-NetFirewallRule -DisplayName $ruleName -Direction Inbound -Action Allow -Protocol TCP `
            -LocalPort $tlsPort -RemoteAddress LocalSubnet -Profile Domain, Private
        Write-Output "Allowed inbound TCP $tlsPort from the local subnet in Windows Firewall ('$ruleName')."
    }
    if ($AllowTailscale) {
        $tailscaleRule = "ServerPulse Hub Tailscale (TCP $tlsPort)"
        if (!(Get-NetFirewallRule -DisplayName $tailscaleRule -ErrorAction SilentlyContinue)) {
            $null = New-NetFirewallRule -DisplayName $tailscaleRule -Direction Inbound -Action Allow -Protocol TCP `
                -LocalPort $tlsPort -RemoteAddress '100.64.0.0/10' -Profile Any
            Write-Output "Allowed inbound TCP $tlsPort from Tailscale (100.64.0.0/10) in Windows Firewall ('$tailscaleRule')."
        }
    }
    $fingerprintFile = [IO.Path]::Combine($destination, 'data', 'hub-certificate.sha256')
    if ([IO.File]::Exists($fingerprintFile)) {
        Write-Output "Hub certificate fingerprint (give it to each Agent as Agent:HubCertificateSha256): $((Get-Content -LiteralPath $fingerprintFile -TotalCount 1).Trim())"
    }
    $codeFile = [IO.Path]::Combine($destination, 'data', 'install-code.txt')
    if ([IO.File]::Exists($codeFile)) {
        # Never print the code itself: this output ends up in a log.
        Write-Output "The Agent install code is in '$codeFile'. It contains the API key, so keep it private."
    }
}
