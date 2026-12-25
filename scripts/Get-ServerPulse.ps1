#Requires -Version 5.1
<#
Downloads a ServerPulse release from GitHub, checks its SHA-256 and installs or updates a component.
  -Action Install  download, write settings (Agent: -InstallCodeFile or -InstallCode from the Hub, or -HubUrl and -ApiKey; the Hub generates a key if none), run Install-ServerPulse.ps1 (elevated)
  -Action Check    only report whether a newer release exists                                         (no elevation)
  -Action Update   download the newer release and run Install-ServerPulse.ps1 over the old install     (elevated)
Updates keep the installed appsettings.json; the installer rolls back if the new version fails to start.
The hash comes from the release notes on the same GitHub release, so it detects a damaged download,
not a compromised repository. Executables are unsigned.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Hub', 'Agent')][string] $Component,
    [ValidateSet('Install', 'Check', 'Update')][string] $Action = 'Install',
    [string] $Repository = 'sleepisfun17/ServerPulse',
    [string] $Version,
    [uri] $HubUrl,
    [string] $ApiKey,
    [string] $HubCertificateSha256,
    [string] $InstallCode,
    # A file that holds the install code, so it does not stay in the command history. It is deleted after reading.
    [string] $InstallCodeFile,
    [ValidateSet('Prompt', 'LocalSystem', 'NetworkService', 'LocalService')][string] $ServiceAccount = 'Prompt',
    [pscredential] $Credential
)

$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$serviceName = "ServerPulse.$Component"
$installDirectory = [IO.Path]::Combine([Environment]::GetFolderPath('ProgramFiles'), 'ServerPulse', $Component)
$installedExe = [IO.Path]::Combine($installDirectory, "$serviceName.exe")

function Get-Release {
    $uri = if ($Version) { "https://api.github.com/repos/$Repository/releases/tags/v$($Version.TrimStart('v'))" }
           else { "https://api.github.com/repos/$Repository/releases/latest" }
    Invoke-RestMethod -Uri $uri -Headers @{ 'User-Agent' = 'ServerPulse-Updater'; Accept = 'application/vnd.github+json' }
}

function Get-InstalledVersion {
    if (![IO.File]::Exists($installedExe)) { return $null }
    $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($installedExe)
    '{0}.{1}.{2}' -f $info.FileMajorPart, $info.FileMinorPart, $info.FileBuildPart
}

function Test-Elevated {
    ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)
}

$release = Get-Release
$latest = $release.tag_name.TrimStart('v')
$installed = Get-InstalledVersion
Write-Host "Installed $Component version: $(if ($installed) { $installed } else { 'none' }). Release: $latest."

if ($Action -eq 'Check') {
    if (!$installed) { Write-Host 'Not installed.' }
    elseif ([version] $latest -gt [version] $installed) { Write-Host "Update available. Run: -Action Update" }
    else { Write-Host 'Up to date.' }
    return
}

if (!(Test-Elevated)) { throw 'Run this from an elevated (Administrator) PowerShell prompt.' }
if ($Action -eq 'Update') {
    if (!$installed) { throw "$Component is not installed. Use -Action Install." }
    if ([version] $latest -le [version] $installed) { Write-Host 'Already up to date.'; return }
}
if ($Action -eq 'Install' -and $installed) {
    throw "$Component $installed is already installed. Use -Action Update."
}
if ($Action -eq 'Install' -and $Component -eq 'Agent' -and !$InstallCode -and !$InstallCodeFile -and (!$HubUrl -or !$ApiKey)) {
    throw 'Installing the Agent needs -InstallCodeFile (a copy of install-code.txt from the Hub data folder), -InstallCode (its contents) or both -HubUrl and -ApiKey.'
}

$assetName = "ServerPulse-$Component-$latest-win-x64.zip"
$asset = $release.assets | Where-Object name -eq $assetName
if (!$asset) { throw "Release v$latest has no asset named $assetName." }
$match = [regex]::Match([string] $release.body, [regex]::Escape($assetName) + '`: `([0-9a-f]{64})`')
if (!$match.Success) { throw "Release v$latest lists no SHA-256 for $assetName; refusing to install." }

$work = [IO.Path]::Combine([IO.Path]::GetTempPath(), 'ServerPulse-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
try {
    $zip = [IO.Path]::Combine($work, $assetName)
    Write-Host "Downloading $assetName ..."
    Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $zip -UseBasicParsing -Headers @{ 'User-Agent' = 'ServerPulse-Updater' }
    $hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $zip).Hash.ToLowerInvariant()
    if ($hash -ne $match.Groups[1].Value) { throw "SHA-256 mismatch for $assetName. Expected $($match.Groups[1].Value), got $hash." }
    Write-Host 'SHA-256 matches the release notes.'

    $package = [IO.Path]::Combine($work, 'package')
    Expand-Archive -LiteralPath $zip -DestinationPath $package

    if ($Action -eq 'Install') {
        $settingsPath = [IO.Path]::Combine($package, 'appsettings.json')
        $settings = Get-Content -Raw -LiteralPath $settingsPath | ConvertFrom-Json
        if ($Component -eq 'Agent' -and ($InstallCode -or $InstallCodeFile)) { }
        elseif ($Component -eq 'Agent') {
            $settings.Agent.HubUrl = $HubUrl.AbsoluteUri.TrimEnd('/')
            $settings.Agent.ApiKey = $ApiKey
            if ($HubCertificateSha256) { $settings.Agent.HubCertificateSha256 = $HubCertificateSha256 }
        }
        else {
            if (!$ApiKey) {
                $bytes = [byte[]]::new(24)
                $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
                $rng.GetBytes($bytes)
                $ApiKey = [Convert]::ToBase64String($bytes).Replace('+', 'A').Replace('/', 'B').Replace('=', '')
                Write-Host "Generated Hub:ApiKey. It is saved in '$([IO.Path]::Combine($installDirectory, 'appsettings.json'))'; Agents get it from the install code."
            }
            $settings.Hub.ApiKey = $ApiKey
            Write-Host 'Edit Hub:Nodes in the installed appsettings.json to list your real machines, then restart the service.'
        }
        $settings | ConvertTo-Json -Depth 10 | Set-Content -Encoding UTF8 -LiteralPath $settingsPath
    }

    $installer = [IO.Path]::Combine($package, 'Install-ServerPulse.ps1')
    $arguments = @{ Component = $Component; PublishDirectory = $package }
    if ($Credential) { $arguments.Credential = $Credential }
    if ($InstallCode) { $arguments.InstallCode = $InstallCode }
    if ($InstallCodeFile) { $arguments.InstallCodeFile = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($InstallCodeFile) }
    if ($ServiceAccount -ne 'Prompt') { $arguments.ServiceAccount = $ServiceAccount }
    if ($Component -eq 'Hub' -and $HubUrl) { $arguments.HubUrl = $HubUrl }
    & $installer @arguments
}
finally {
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}
