#Requires -Version 7.0
<#
.SYNOPSIS
  Writes manifest.json (version, component, name, size and SHA-256 of each release file) and its signature manifest.json.sig.
.DESCRIPTION
  Used by Sign-Release.ps1. The format is described in src/ServerPulse.Contracts/SignedRelease.cs. The result is checked with the public
  keys in the repository, so a release signed with the wrong key is noticed before it leaves this computer.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Directory,
    [Parameter(Mandatory)] [ValidatePattern('\A\d{1,5}\.\d{1,5}\.\d{1,5}\z')] [string] $Version,
    [Parameter(Mandatory)] [string] $KeyFile,
    [securestring] $Passphrase,
    [string] $Repository = (Split-Path $PSScriptRoot -Parent)
)

$ErrorActionPreference = 'Stop'
$files = [ordered] @{
    Hub = "ServerPulse-Hub-$Version-win-x64.zip"; Agent = "ServerPulse-Agent-$Version-win-x64.zip"
    HubSetup = "ServerPulse-Hub-Setup-$Version.exe"; AgentSetup = "ServerPulse-Agent-Setup-$Version.exe"
}
$entries = foreach ($component in $files.Keys) {
    $file = Get-Item -LiteralPath (Join-Path $Directory $files[$component])
    [ordered] @{ component = $component; name = $file.Name; size = $file.Length; sha256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant() }
}
$json = [ordered] @{ product = 'ServerPulse'; format = 1; version = $Version; files = @($entries) } | ConvertTo-Json -Depth 5
$manifest = [Text.UTF8Encoding]::new($false).GetBytes($json)

$rsa = [Security.Cryptography.RSA]::Create()
try {
    for ($attempt = 1; ; $attempt++) {
        $secret = $Passphrase ? $Passphrase : (Read-Host "Passphrase for $KeyFile" -AsSecureString)
        try { $rsa.ImportFromEncryptedPem([IO.File]::ReadAllText($KeyFile), [Net.NetworkCredential]::new('', $secret).Password); break }
        catch [Security.Cryptography.CryptographicException] {
            if ($Passphrase -or $attempt -ge 3) { throw 'The key could not be opened with that passphrase. Nothing was signed.' }
            Write-Host 'That passphrase does not open the key. Try again.'
        }
    }
    $signature = [Convert]::ToBase64String($rsa.SignData($manifest, 'SHA256', [Security.Cryptography.RSASignaturePadding]::Pkcs1))
}
finally { $rsa.Dispose() }

# The same check, with the same keys, that an installed Hub makes.
$source = [IO.File]::ReadAllText((Join-Path $Repository 'Apply-HubUpdate.ps1'))
$region = [regex]::Match($source, '(?s)#region Release signature.*?#endregion')
if (!$region.Success) { throw 'Apply-HubUpdate.ps1 has no release signature check.' }
. ([scriptblock]::Create($region.Value))
try { $null = Read-SignedManifest $manifest $signature $releaseKeys }
catch { throw "The signature does not pass the check with the public keys in this repository: $($_.Exception.Message) Nothing was written." }

[IO.File]::WriteAllBytes((Join-Path $Directory 'manifest.json'), $manifest)
[IO.File]::WriteAllText((Join-Path $Directory 'manifest.json.sig'), $signature)
Write-Host "Signed the manifest of version $Version."
