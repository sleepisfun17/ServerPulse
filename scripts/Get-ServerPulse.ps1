#Requires -Version 5.1
<#
Downloads a ServerPulse release from GitHub, checks its signature and installs or updates a component.
  -Action Install  download, write settings (Agent: -InstallCodeFile or -InstallCode from the Hub, or -HubUrl and -ApiKey; the Hub generates a key if none), run Install-ServerPulse.ps1 (elevated)
  -Action Check    only report whether a newer release exists                                         (no elevation)
  -Action Update   download the newer release and run Install-ServerPulse.ps1 over the old install     (elevated)
Updates keep the installed appsettings.json; the installer rolls back if the new version fails to start.
The release manifest must be signed with one of the keys in this file, and the package must match the manifest; releases up to 3.5.0 are
not signed and are refused. This protects against a changed release only when this script itself came from a source you trust.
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
    # Agent only: whether the Hub may update this Agent. Without it an installed Agent keeps its setting and a new one allows it.
    [ValidateSet('Allow', 'Block')][string] $RemoteUpdates,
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

#region Release signature
# The public keys that may sign a release (RSA modulus, base64). scripts/New-SigningKey.ps1 writes them here and into
# src/ServerPulse.Contracts/release-keys.txt. The same lines are in every script that needs them; a test compares them.
$releaseKeys = @(
    '0Rsd77ThqkAF4/LFDUhe/lDVdDi9VQl3mPhaNh9udp6YSZyFJ8OFM/EKAhQ1Mzt4ptrzJEi/wQgusVH4EKlmldEkZ9chK3xnROCo6gPG220WQ62h9Hv4WFjLDtwfkVDoPUtIMkZAE9N5yRpWHwLYyIS7OD2q9ZRBzeB9h4m8VC2/it475ILziX4zikTkVXqXnmayv7Y+QiqXFJ7uGVtkCsXVkCrGMVMZTkBYnbOv0Gggz0ZuqbGEYxCjo9ciACg5X/69ihQFJauMixuWJ/9ky0//mK++Eq2EIFHA/4botkEkcnHinFpFd1QLqe9bwOLRCyGlJ6PEe2qjwUVZfKWinVRYJFTqvALdtJ4+saNYHqEmStnz3sgYe255UMsV9oQPVQDbk/hW5/bsfLY1g2BmDK8V+y2szHsZDvNtkMwdDRaw1OvfbY0wL2rVHdGwv0lCSV/cv0DmhixRuvpApS2dS+gL+uHlVm9uZVEuGZFZTsF91mdCc/TLM6Sr8fHPOJtR'
    '1o18GFzZLE48ZW0aFdX4TtoACB+0SP6DgZumf52e9FDOUPFtbmzChBH08Bg9q+RO+F+Z2JvwYesXaoFcosF+brf9V7+XQu/6FBRGXi4+qbK3xQ2mFCoTPQSOpdgdRUnr0Cfk0OP8OlKQfnHSDWZEzVMBxyG7ZfPUEB2K040VO7kxg4z176cTcSVKwgkzyyW+zSj4XQMysjnXaFhvzJpKo15+GKm+W5VzmUbkYk7uEgwsTtbGsQyiopxNMDPfqKf6O6Wn06aOB96nLoLRdRgyzVqnjz63ZHcCp33YmeKTBYD2s63/qp/iFXd8lVTMG2GibjxAyAcfgc/W/IGc/KoIbH4YnYkxVWJx+XEWvwCpXMVU1+6geKX4zMPrn5IiMjzw6WbK5+cc7exlBFcFK863CA4MdPVnuO4f1RxfJc2bf0gBKXvZu9f51KNSxHaGoaFe9kpFgh1Go7TTcbKgQmQ4KLwi6WWR5Hr3lAQMVwkaD3lfSRFA3KyK9OjuzS8HWkTx'
)

# Reads a release manifest, but only when one of the keys signed exactly these bytes (RSA, SHA-256, PKCS#1 v1.5).
function Read-SignedManifest([byte[]] $Manifest, [string] $Signature, [string[]] $Keys) {
    if (!$Keys) { throw 'This copy has no release keys, so it cannot accept any release.' }
    if (!$Manifest -or !$Signature) { throw 'The release is not signed.' }
    if ($Manifest.Length -gt 64KB) { throw 'The release manifest is too large.' }
    $valid = $false
    try { $signatureBytes = [Convert]::FromBase64String($Signature.Trim()) } catch { throw 'The signature of the release is not valid.' }
    foreach ($key in $Keys) {
        $rsa = [Security.Cryptography.RSACryptoServiceProvider]::new()
        try {
            $rsa.PersistKeyInCsp = $false
            $parameters = [Security.Cryptography.RSAParameters]::new()
            $parameters.Modulus = [Convert]::FromBase64String($key)
            $parameters.Exponent = [byte[]] (1, 0, 1)
            $rsa.ImportParameters($parameters)
            if ($rsa.VerifyData($Manifest, 'SHA256', $signatureBytes)) { $valid = $true; break }
        }
        catch [Security.Cryptography.CryptographicException] { }
        finally { $rsa.Dispose() }
    }
    if (!$valid) { throw 'The signature of the release is not valid.' }
    $content = [Text.Encoding]::UTF8.GetString($Manifest) | ConvertFrom-Json
    if ($content.product -cne 'ServerPulse' -or $content.format -ne 1 -or [string] $content.version -notmatch '\A\d{1,5}\.\d{1,5}\.\d{1,5}\z') {
        throw 'The signed text is not a ServerPulse release manifest.'
    }
    $content
}

# The one file of a component, with the name it must have for this version.
function Get-ManifestFile($Manifest, [string] $Component) {
    $files = @($Manifest.files | Where-Object { $_.component -ceq $Component })
    if ($files.Count -ne 1 -or $files[0].name -cne "ServerPulse-$Component-$($Manifest.version)-win-x64.zip" -or
        [string] $files[0].sha256 -notmatch '\A[0-9a-fA-F]{64}\z' -or [long] $files[0].size -le 0) {
        throw "The signed release manifest has no valid $Component package."
    }
    $files[0]
}
#endregion

function Save-Asset([string] $Name, [string] $Path) {
    $asset = $release.assets | Where-Object name -eq $Name
    if (!$asset) { throw "Release v$latest has no asset named $Name." }
    Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $Path -UseBasicParsing -Headers @{ 'User-Agent' = 'ServerPulse-Updater' }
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
if (!($release.assets | Where-Object name -eq 'manifest.json.sig')) { throw "Release v$latest is not signed; refusing to install it." }

# Not the temp folder: programs of this user that are not elevated could swap the files there after they were checked.
$work = [IO.Path]::Combine([Environment]::GetFolderPath('CommonApplicationData'), 'ServerPulse-setup-' + [guid]::NewGuid().ToString('N'))
New-ProtectedFolder $work
try {
    foreach ($name in 'manifest.json', 'manifest.json.sig') { Save-Asset $name ([IO.Path]::Combine($work, $name)) }
    $manifest = Read-SignedManifest ([IO.File]::ReadAllBytes([IO.Path]::Combine($work, 'manifest.json'))) ([IO.File]::ReadAllText([IO.Path]::Combine($work, 'manifest.json.sig'))) $releaseKeys
    if ($manifest.version -ne $latest) { throw "The signed manifest is for version $($manifest.version), not $latest; refusing to install." }
    $expected = Get-ManifestFile $manifest $Component
    $zip = [IO.Path]::Combine($work, $assetName)
    Write-Host "Downloading $assetName ..."
    Save-Asset $assetName $zip
    if ((Get-FileHash -Algorithm SHA256 -LiteralPath $zip).Hash -ne $expected.sha256) { throw "$assetName does not match the signed release manifest." }
    Write-Host 'The release is signed and the package matches it.'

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
    if ($RemoteUpdates) { $arguments.RemoteUpdates = $RemoteUpdates }
    if ($ServiceAccount -ne 'Prompt') { $arguments.ServiceAccount = $ServiceAccount }
    if ($Component -eq 'Hub' -and $HubUrl) { $arguments.HubUrl = $HubUrl }
    & $installer @arguments
}
finally {
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}
