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
    # Hub only: write these into the settings before installing. -Nodes are Windows computer names, each given the General role.
    [string] $HubApiKey,
    [string[]] $Nodes,
    # Hub only: the name or IP address Agents use to reach this Hub; it goes into the install code (Hub:Tls:Host).
    [string] $HubHost,
    # Prompt asks for a Windows account; the others use a built-in account and need no password.
    [ValidateSet('Prompt', 'LocalSystem', 'NetworkService', 'LocalService')]
    [string] $ServiceAccount = 'Prompt',
    [switch] $CheckOnly
)

$ErrorActionPreference = 'Stop'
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

function Set-HubSettings([string] $Key, [string[]] $Computers, [string] $Path, [string] $Address) {
    $settings = Read-Settings $Path
    if (!$Key -and !$settings.Hub.ApiKey) {
        $bytes = [byte[]]::new(24)
        $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
        $rng.GetBytes($bytes)
        $Key = [Convert]::ToBase64String($bytes).Replace('+', 'A').Replace('/', 'B').Replace('=', '')
    }
    if ($Key) { $settings.Hub.ApiKey = $Key }
    if ($Address) {
        if ($Address -notmatch '^[A-Za-z0-9][A-Za-z0-9.-]{0,251}$') { throw "'$Address' is not a valid Hub name or IP address." }
        if (!$settings.Hub.Tls) { $settings.Hub | Add-Member -NotePropertyName Tls -NotePropertyValue ([pscustomobject] @{ SelfSigned = $true; Port = 7043 }) }
        $settings.Hub.Tls | Add-Member -NotePropertyName Host -NotePropertyValue $Address -Force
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
        if ($message) { Write-Output $message }
        if ($errorMessage) { Write-Output $errorMessage }
        if ($process.ExitCode -ne 0) {
            throw "Agent setup check failed with exit code $($process.ExitCode). See the Agent message above."
        }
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
    $result = Invoke-RestMethod -Uri ($Address.AbsoluteUri.TrimEnd('/') + '/api/nodes') `
        -UseBasicParsing -TimeoutSec 3
    if (!$result -or ($result | Where-Object { !$_.hostname -or $_.status -notin @('ONLINE', 'OFFLINE') })) {
        throw 'The Hub returned an unexpected roster response.'
    }
    $result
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
    try {
        [IO.File]::WriteAllBytes($temporaryPath, [byte[]]::new(0))
        $acl = Get-Acl -LiteralPath $temporaryPath
        $acl.SetAccessRuleProtection($true, $false)
        foreach ($sid in @('S-1-5-18', 'S-1-5-32-544')) {
            $trusted = [Security.Principal.SecurityIdentifier]::new($sid)
            $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($trusted, 'FullControl', 'Allow'))
        }
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($ServiceSid, 'ReadAndExecute', 'Allow'))
        Set-Acl -LiteralPath $temporaryPath -AclObject $acl
        [IO.File]::WriteAllBytes($temporaryPath, [IO.File]::ReadAllBytes($From))
        [IO.File]::Move($temporaryPath, $To)
    }
    finally {
        if ([IO.File]::Exists($temporaryPath)) { [IO.File]::Delete($temporaryPath) }
    }
}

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
}

function Wait-ForApplication([uri] $Address, $PreviousReport) {
    $deadline = [DateTimeOffset]::UtcNow.AddSeconds(30)
    do {
        try {
            if ($Component -eq 'Hub') {
                $null = Get-ServerPulseNodes $Address
                return
            }

            $node = Get-LocalNode $Address
            if ($node.status -eq 'ONLINE' -and $node.lastSeenUtc -and $node.lastSeenUtc -ne $PreviousReport) {
                return
            }
        }
        catch {
            if ((Get-Service -Name $serviceName).Status -ne 'Running') { throw }
        }
        Start-Sleep -Milliseconds 500
    } while ([DateTimeOffset]::UtcNow -lt $deadline)

    if ($Component -eq 'Agent') {
        throw 'The Hub received no fresh report from the Agent service within 30 seconds. Check the Agent Application log and service identity.'
    }
    throw "The Hub did not answer at '$Address'. Check the listener, certificate and Windows Application log."
}

if (!$CheckOnly) {
    $principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
    if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Run service installation from an elevated Windows PowerShell prompt.'
    }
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
if (($HubApiKey -or $Nodes -or $HubHost) -and !$CheckOnly) {
    if ($Component -ne 'Hub') { throw '-HubApiKey and -Nodes apply to the Hub only.' }
    if ($settingsPath -eq $targetSettings) { throw 'The Hub is already installed; edit its appsettings.json instead of passing -HubApiKey or -Nodes.' }
    Set-HubSettings $HubApiKey $Nodes $settingsPath $HubHost
}
$settings = Read-Settings $settingsPath

if ($Component -eq 'Agent') {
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
    if (!$CheckOnly) {
        $key = if ($serviceOverrides.ContainsKey('Hub__ApiKey')) { $serviceOverrides['Hub__ApiKey'] }
        else { $settings.Hub.ApiKey }
        $hasRoster = $settings.Hub.Nodes -and @($settings.Hub.Nodes.PSObject.Properties).Count
        if ($key -cnotmatch '^[!-~]+\z' -or (!$hasRoster -and !($serviceOverrides.Keys -match '^Hub__Nodes__'))) {
            throw 'Set a printable Hub API key and configure the Windows computer names under Hub:Nodes.'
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
        $members = @(Get-ServerPulseNodes $probeAddress)
        Write-Output "Hub responded at $probeAddress with $($members.Count) roster entries."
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
        [IO.File]::Copy($sourceExe, $newFile)
        if ($registration -and (Get-Service -Name $serviceName).Status -ne 'Stopped') {
            Stop-Service -Name $serviceName
            $stoppedService = $true
            Wait-ForServiceStatus 'Stopped'
        }

        if ([IO.File]::Exists($targetExe)) { [IO.File]::Replace($newFile, $targetExe, $backup) }
        else { [IO.File]::Move($newFile, $targetExe) }
        $replacedBinary = $true
    }

    if (!$registration) {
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

    $priorReport = if ($Component -eq 'Agent') { (Get-LocalNode $probeAddress).lastSeenUtc }
    if ((Get-Service -Name $serviceName).Status -ne 'Running') {
        $startedService = $true
        Start-Service -Name $serviceName
    }
    Wait-ForServiceStatus 'Running'
    Wait-ForApplication $probeAddress $priorReport
    Set-ServiceRecovery
    Set-Service -Name $serviceName -StartupType Automatic
    Write-Output "$serviceName is running and verified at $probeAddress."
}
catch {
    $failure = $_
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

if ($Component -eq 'Hub' -and $settings.Hub.Tls -and $settings.Hub.Tls.SelfSigned -and !$settings.Kestrel.Endpoints -and !$settings.Urls) {
    $tlsPort = if ($settings.Hub.Tls.Port) { [int] $settings.Hub.Tls.Port } else { 7043 }
    $ruleName = "ServerPulse Hub (TCP $tlsPort)"
    if (!(Get-NetFirewallRule -DisplayName $ruleName -ErrorAction SilentlyContinue)) {
        # Local subnet only: the dashboard has no login, so it is not opened to other networks.
        $null = New-NetFirewallRule -DisplayName $ruleName -Direction Inbound -Action Allow -Protocol TCP `
            -LocalPort $tlsPort -RemoteAddress LocalSubnet -Profile Domain, Private
        Write-Output "Allowed inbound TCP $tlsPort from the local subnet in Windows Firewall ('$ruleName')."
    }
    $fingerprintFile = [IO.Path]::Combine($destination, 'data', 'hub-certificate.sha256')
    if ([IO.File]::Exists($fingerprintFile)) {
        Write-Output "Hub certificate fingerprint (give it to each Agent as Agent:HubCertificateSha256): $((Get-Content -LiteralPath $fingerprintFile -TotalCount 1).Trim())"
    }
    $codeFile = [IO.Path]::Combine($destination, 'data', 'install-code.txt')
    if ([IO.File]::Exists($codeFile)) {
        Write-Output "Agent install code (paste into the Agent installer; it contains the API key, keep it private): $((Get-Content -LiteralPath $codeFile -TotalCount 1).Trim())"
    }
}
