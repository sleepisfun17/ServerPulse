#Requires -Version 5.1
<#
Applies a Hub update the Hub itself prepared. It is run once a minute by the "ServerPulse Hub Updater" scheduled task (SYSTEM),
registered by Install-ServerPulse.ps1, and does nothing unless the Hub left a new request in <data>\updates.

Trust: the Hub service account controls everything in the data folder, including links. This script therefore only reads there, and
never writes, renames or deletes. The version, name and hash of the package come from the release manifest, and only after its signature
was checked with the keys in this file, which the Hub account cannot change. It copies the package into a folder only administrators can
open, compares that copy with the manifest, and takes ONLY
ServerPulse.Hub.exe out of it: never scripts (which this task would later run as SYSTEM), settings or data. The outcome is written
next to the installed Hub, where the Hub can read but not change it. Scripts are updated by the setup wizard.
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
$resultFile = [IO.Path]::Combine($InstallDirectory, 'hub-update.result.json')
if (![IO.File]::Exists($request)) { return }

function Copy-Limited([string] $From, [IO.Stream] $To, [long] $Limit) {
    $source = [IO.FileStream]::new($From, 'Open', 'Read', 'ReadWrite,Delete')
    try {
        $buffer = [byte[]]::new(1MB)
        $total = 0L
        while (($read = $source.Read($buffer, 0, $buffer.Length)) -gt 0) {
            $total += $read
            if ($total -gt $Limit) { throw 'The file is too large.' }
            $To.Write($buffer, 0, $read)
        }
    }
    finally { $source.Dispose() }
}

# The request stays where it is, so remember which one was handled: the SHA-256 of its content is kept with the result.
$memory = [IO.MemoryStream]::new()
try { Copy-Limited $request $memory 256KB } catch { return }
$sha = [Security.Cryptography.SHA256]::Create()
$requestId = [BitConverter]::ToString($sha.ComputeHash($memory.ToArray())).Replace('-', '').ToLowerInvariant()
$sha.Dispose()
if ([IO.File]::Exists($resultFile)) {
    try { $handled = ([IO.File]::ReadAllText($resultFile) | ConvertFrom-Json).request } catch { $handled = $null }
    if ($handled -eq $requestId) { return }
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

#region Executable swap
# Replaces one service executable and puts the old one back if the new version does not keep running. The same lines are in both
# update scripts; a test compares them.
function Get-ServiceProcessId([string] $Name) { (Get-CimInstance Win32_Service -Filter "Name='$Name'").ProcessId }

function Stop-ServiceAndWait([string] $Name) {
    $processId = Get-ServiceProcessId $Name
    if ((Get-Service -Name $Name).Status -ne 'Stopped') {
        Stop-Service -Name $Name -Force
        (Get-Service -Name $Name).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(40))
    }
    # Windows reports the service as stopped a moment before its process lets go of the exe; copying then fails.
    if (!$processId) { return }
    $process = Get-Process -Id $processId -ErrorAction SilentlyContinue
    if ($process -and !$process.WaitForExit(30000)) { Stop-Process -Id $processId -Force -ErrorAction SilentlyContinue; Start-Sleep -Seconds 2 }
}

function Copy-WithRetry([string] $From, [string] $To) {
    for ($attempt = 1; ; $attempt++) {
        try { [IO.File]::Copy($From, $To, $true); return }
        catch { if ($attempt -ge 15) { throw }; Start-Sleep -Seconds 1 }
    }
}

function Update-Executable([string] $Name, [string] $NewExe, [string] $TargetExe, [string] $BackupExe) {
    $touched = $false
    try {
        [IO.File]::Copy($TargetExe, $BackupExe)
        $touched = $true
        Stop-ServiceAndWait $Name
        Copy-WithRetry $NewExe $TargetExe
        Start-Service -Name $Name
        (Get-Service -Name $Name).WaitForStatus('Running', [TimeSpan]::FromSeconds(30))
        # Windows restarts a crashed service after a few seconds, so "Running" alone is not enough: it must still be the same process.
        $processId = Get-ServiceProcessId $Name
        Start-Sleep -Seconds 25
        if (!$processId -or (Get-Service -Name $Name).Status -ne 'Running' -or (Get-ServiceProcessId $Name) -ne $processId) { throw 'The new version did not stay running.' }
        @{ State = 'ok'; Message = 'Update finished.' }
    }
    catch {
        $reason = $_.Exception.Message
        if (!$touched) { return @{ State = 'failed'; Message = "The update was not applied: $reason" } }
        try {
            try { Stop-ServiceAndWait $Name } catch { }
            Copy-WithRetry $BackupExe $TargetExe
            Start-Service -Name $Name
            (Get-Service -Name $Name).WaitForStatus('Running', [TimeSpan]::FromSeconds(30))
            @{ State = 'restored'; Message = "The update failed ($reason). The previous version was put back." }
        }
        catch {
            $problem = $_.Exception.Message
            # Whatever happened above, the service must not be left stopped.
            try { Start-Service -Name $Name -ErrorAction SilentlyContinue } catch { }
            @{ State = 'failed'; Message = "The update failed ($reason) and the previous version could not be restored: $problem. It is kept in '$BackupExe'." }
        }
    }
}
#endregion

$logFolder = [IO.Path]::Combine($env:ProgramData, 'ServerPulse')
$canLog = $false
try { Initialize-LogFolder $logFolder; $canLog = $true } catch { }
function Write-Log([string] $Text) {
    if ($canLog) { try { [IO.File]::AppendAllText([IO.Path]::Combine($logFolder, 'update.log'), "$(Get-Date -Format s) [hub] $Text`r`n") } catch { } }
}
function Write-Result([string] $State, [string] $Version, [string] $Message) {
    $json = @{ state = $State; version = $Version; message = $Message; finishedUtc = [DateTime]::UtcNow.ToString('o'); request = $requestId } | ConvertTo-Json -Compress
    [IO.File]::WriteAllText($resultFile, $json)
    Write-Log "$State $Version $Message"
}

$version = ''
$work = [IO.Path]::Combine($env:ProgramData, "ServerPulse-Hub-update-$([Guid]::NewGuid().ToString('N'))")
$backup = [IO.Path]::Combine($work, 'previous.exe')
$keepWork = $false
# Written before anything else, so a crash cannot repeat the same request every minute.
Write-Result 'working' '' 'The update is being applied.'
try {
    try {
        $data = [Text.Encoding]::UTF8.GetString($memory.ToArray()) | ConvertFrom-Json
        $requested = ([DateTime] $data.requestedUtc).ToUniversalTime()
    }
    catch { throw 'The update request could not be read.' }
    try { $manifestBytes = [Convert]::FromBase64String([string] $data.manifest) } catch { throw 'The release is not signed.' }
    $manifest = Read-SignedManifest $manifestBytes ([string] $data.signature) $releaseKeys
    # From here on only the signed values are used, not what else the request says.
    $version = [string] $manifest.version
    $package = Get-ManifestFile $manifest 'Hub'
    $installed = [Diagnostics.FileVersionInfo]::GetVersionInfo([IO.Path]::Combine($InstallDirectory, 'ServerPulse.Hub.exe'))
    if ([version] $version -le [version]::new($installed.FileMajorPart, $installed.FileMinorPart, $installed.FileBuildPart)) {
        throw 'That version is not newer than the installed one.'
    }
    if ([Math]::Abs(([DateTime]::UtcNow - $requested).TotalMinutes) -gt 60) { throw 'The update request is older than an hour.' }

    New-ProtectedFolder $work
    $zip = [IO.Path]::Combine($work, 'hub.zip')
    try {
        $target = [IO.File]::Create($zip)
        try { Copy-Limited ([IO.Path]::Combine($updates, $package.name)) $target ([long] $package.size) } finally { $target.Dispose() }
    }
    catch { throw 'The update package could not be copied, or it is larger than the signed release manifest says.' }
    if ([IO.FileInfo]::new($zip).Length -ne [long] $package.size -or (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash -ne [string] $package.sha256) {
        throw 'The update package does not match the signed release manifest.'
    }

    Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
    $newExe = [IO.Path]::Combine($work, 'ServerPulse.Hub.exe')
    $archive = [IO.Compression.ZipFile]::OpenRead($zip)
    try {
        $entries = @($archive.Entries | Where-Object { $_.FullName -eq 'ServerPulse.Hub.exe' })
        if ($entries.Count -ne 1 -or $entries[0].Length -gt 500MB) { throw 'The update package does not contain exactly one ServerPulse.Hub.exe.' }
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entries[0], $newExe)
    }
    finally { $archive.Dispose() }

    Write-Log "Updating $ServiceName in $InstallDirectory to $version"
    $result = Update-Executable $ServiceName $newExe ([IO.Path]::Combine($InstallDirectory, 'ServerPulse.Hub.exe')) $backup
    # After a failed restore the backup is the only good copy, so the folder stays.
    $keepWork = $result.State -eq 'failed' -and [IO.File]::Exists($backup)
    Write-Result $result.State $version $result.Message
}
catch { Write-Result 'failed' $version "The update was not applied: $($_.Exception.Message)" }
finally {
    if (!$keepWork -and (Test-ProtectedFolder $work)) { [IO.Directory]::Delete($work, $true) }
}
