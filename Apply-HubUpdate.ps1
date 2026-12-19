#Requires -Version 5.1
<#
Applies a Hub update the Hub itself prepared. It is run once a minute by the "ServerPulse Hub Updater" scheduled task (SYSTEM),
registered by Install-ServerPulse.ps1, and does nothing unless the Hub left a request in <data>\updates.

Trust: the Hub service account can write the request and the zip, so this script treats both as untrusted. It checks the file
name, location, age and SHA-256, refuses zip entries that could escape the folder, and copies ONLY ServerPulse.Hub.exe into the
install folder: never scripts (which this task would later run as SYSTEM), settings or data. Scripts are updated by the setup wizard.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $InstallDirectory,
    [Parameter(Mandatory)] [string] $DataDirectory,
    [string] $ServiceName = 'ServerPulse.Hub'
)

$ErrorActionPreference = 'Stop'
$updates = [IO.Path]::Combine([IO.Path]::GetFullPath($DataDirectory), 'updates')
$request = [IO.Path]::Combine($updates, 'hub-update.request.json')
if (![IO.File]::Exists($request)) { return }

$resultFile = [IO.Path]::Combine($updates, 'hub-update.result.json')
$logFile = [IO.Path]::Combine($env:ProgramData, 'ServerPulse', 'update.log')
function Write-Log([string] $Text) {
    try {
        $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($logFile))
        [IO.File]::AppendAllText($logFile, "$(Get-Date -Format s) [hub] $Text`r`n")
    } catch { }
}
function Write-Result([string] $State, [string] $Version, [string] $Message) {
    $json = @{ state = $State; version = $Version; message = $Message; finishedUtc = [DateTime]::UtcNow.ToString('o') } | ConvertTo-Json -Compress
    [IO.File]::WriteAllText($resultFile, $json)
    Write-Log "$State $Version $Message"
}

# Windows reports the service as stopped a moment before its process lets go of the exe; copying then fails.
function Wait-ForExit($processId) {
    if (-not $processId) { return }
    $process = Get-Process -Id $processId -ErrorAction SilentlyContinue
    if ($process -and -not $process.WaitForExit(30000)) { Stop-Process -Id $processId -Force -ErrorAction SilentlyContinue; Start-Sleep -Seconds 2 }
}
function Copy-WithRetry([string] $From, [string] $To) {
    for ($attempt = 1; ; $attempt++) {
        try { [IO.File]::Copy($From, $To, $true); return }
        catch { if ($attempt -ge 15) { throw }; Start-Sleep -Seconds 1 }
    }
}

$version = ''
$running = $request + '.running'
$backup = [IO.Path]::Combine($updates, 'hub-backup')
$staging = [IO.Path]::Combine($updates, 'hub-staging')
$targetExe = [IO.Path]::Combine($InstallDirectory, 'ServerPulse.Hub.exe')
$stopped = $false
$replaced = $false
try {
    # Take the request so a failure cannot repeat every minute.
    [IO.File]::Move($request, $running)
    $data = [IO.File]::ReadAllText($running) | ConvertFrom-Json
    $version = [string] $data.version
    if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'The update request has no valid version.' }
    if (([DateTime]::UtcNow - [DateTime]::Parse($data.requestedUtc).ToUniversalTime()).TotalMinutes -gt 60) { throw 'The update request is older than an hour.' }
    $zip = [IO.Path]::GetFullPath([string] $data.zip)
    if (!$zip.StartsWith($updates + '\', [StringComparison]::OrdinalIgnoreCase) -or [IO.Path]::GetFileName($zip) -ne "ServerPulse-Hub-$version-win-x64.zip") {
        throw 'The update package is not where the Hub puts it.'
    }
    if (([string] $data.sha256) -notmatch '^[0-9a-fA-F]{64}$') { throw 'The update request has no valid checksum.' }
    $actual = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash
    if ($actual -ne ([string] $data.sha256).ToUpperInvariant()) { throw 'The update package does not match its checksum.' }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead($zip)
    try {
        foreach ($entry in $archive.Entries) {
            $name = $entry.FullName
            if ($name.StartsWith('/') -or $name.StartsWith('\') -or $name.Contains(':') -or ($name -split '[\\/]') -contains '..') { throw "The update package contains an unsafe path ($name)." }
        }
    } finally { $archive.Dispose() }
    if ([IO.Directory]::Exists($staging)) { [IO.Directory]::Delete($staging, $true) }
    [IO.Compression.ZipFile]::ExtractToDirectory($zip, $staging)
    $newExe = [IO.Path]::Combine($staging, 'ServerPulse.Hub.exe')
    if (![IO.File]::Exists($newExe)) { throw 'The update package does not contain ServerPulse.Hub.exe.' }

    Write-Log "Updating $ServiceName in $InstallDirectory to $version"
    if ([IO.Directory]::Exists($backup)) { [IO.Directory]::Delete($backup, $true) }
    $null = [IO.Directory]::CreateDirectory($backup)
    [IO.File]::Copy($targetExe, [IO.Path]::Combine($backup, 'ServerPulse.Hub.exe'))

    $service = Get-Service -Name $ServiceName
    $servicePid = (Get-CimInstance Win32_Service -Filter "Name='$ServiceName'").ProcessId
    if ($service.Status -ne 'Stopped') {
        Stop-Service -Name $ServiceName -Force
        $stopped = $true
        $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(40))
    }
    Wait-ForExit $servicePid
    Copy-WithRetry $newExe $targetExe
    $replaced = $true
    Start-Service -Name $ServiceName
    (Get-Service -Name $ServiceName).WaitForStatus('Running', [TimeSpan]::FromSeconds(30))
    # The new version must keep running for a while, or the old one comes back.
    Start-Sleep -Seconds 25
    if ((Get-Service -Name $ServiceName).Status -ne 'Running') { throw 'The new version did not stay running.' }
    Write-Result 'ok' $version 'Hub updated.'
}
catch {
    $reason = $_.Exception.Message
    if ($replaced -or $stopped) {
        try {
            try { Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue } catch { }
            Wait-ForExit $servicePid
            $previous = [IO.Path]::Combine($backup, 'ServerPulse.Hub.exe')
            if ([IO.File]::Exists($previous)) { Copy-WithRetry $previous $targetExe }
            Start-Service -Name $ServiceName
            Write-Result 'restored' $version "The update failed ($reason). The previous version was put back."
        } catch {
            Write-Result 'failed' $version "The update failed ($reason) and the previous version could not be restored: $($_.Exception.Message)"
            try { Start-Service -Name $ServiceName -ErrorAction SilentlyContinue } catch { }
        }
    }
    else { Write-Result 'failed' $version "The update was not applied: $reason" }
}
finally {
    foreach ($path in $running) { if ([IO.File]::Exists($path)) { Remove-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue } }
    if ([IO.Directory]::Exists($staging)) { Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue }
}
