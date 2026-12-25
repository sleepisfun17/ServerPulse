#Requires -Version 7.0
<#
.SYNOPSIS
  Creates the two keys that sign ServerPulse releases (main and spare) and puts their public halves into the source code.
.DESCRIPTION
  Run this yourself, on your own computer, in PowerShell 7. The private keys are written to -Directory, encrypted with a passphrase you
  type. They must never be in the repository or on GitHub. Keep copies away from this computer, in a
  password manager or private cloud storage, and never keep the passphrase in the same place.
  Only the public keys go into the repository: src/ServerPulse.Contracts/release-keys.txt, Apply-HubUpdate.ps1 and
  scripts/Get-ServerPulse.ps1. Review and commit those three files.
.PARAMETER Add
  The repository already has keys: keep them and add new ones. An installed Hub or Agent learns new keys only from a release that was
  signed with a key it already has, so sign that release with an old key.
.PARAMETER Passphrase
  Only for tests with throwaway keys; without it the script asks.
#>
[CmdletBinding()]
param(
    [string] $Directory = (Join-Path $HOME 'ServerPulse-signing'),
    [switch] $Add,
    [securestring] $Passphrase,
    [string] $Repository = (Split-Path $PSScriptRoot -Parent)
)

$ErrorActionPreference = 'Stop'
$Directory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Directory)
$keyList = Join-Path $Repository 'src/ServerPulse.Contracts/release-keys.txt'
$scripts = 'Apply-HubUpdate.ps1', 'scripts/Get-ServerPulse.ps1' | ForEach-Object { Join-Path $Repository $_ }

function Get-Text([securestring] $Value) { [Net.NetworkCredential]::new('', $Value).Password }

for ($folder = $Directory; $folder; $folder = Split-Path $folder -Parent) {
    if (Test-Path -LiteralPath (Join-Path $folder '.git')) { throw "'$Directory' is inside a Git repository. Choose a folder outside of it." }
}
$names = 'main', 'spare'
foreach ($name in $names) {
    if (Test-Path -LiteralPath (Join-Path $Directory "$name.pem")) { throw "'$Directory' already holds signing keys. They are not replaced; choose another folder." }
}
$existing = @(Get-Content -LiteralPath $keyList | Where-Object { $_.Trim() -and !$_.StartsWith('#') } | ForEach-Object Trim)
if ($existing -and !$Add) { throw 'The repository already has release keys. Use -Add to add new ones next to them.' }

if (!$Passphrase) {
    $Passphrase = Read-Host 'Passphrase for the signing keys (at least 12 characters)' -AsSecureString
    if ((Get-Text $Passphrase) -cne (Get-Text (Read-Host 'Type it again' -AsSecureString))) { throw 'The two passphrases are different. Nothing was created.' }
}
if ($Passphrase.Length -lt 12) { throw 'Use a passphrase of at least 12 characters. Nothing was created.' }

$null = New-Item -ItemType Directory -Force -Path $Directory
$me = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$null = & (Join-Path $env:SystemRoot 'System32\icacls.exe') $Directory /inheritance:r /grant:r "*${me}:(OI)(CI)F"
if ($LASTEXITCODE -ne 0) { throw "'$Directory' could not be limited to your account. Nothing was created." }

$protection = [Security.Cryptography.PbeParameters]::new('Aes256Cbc', 'SHA256', 600000)
$public = foreach ($name in $names) {
    $rsa = [Security.Cryptography.RSA]::Create(3072)
    try {
        $file = Join-Path $Directory "$name.pem"
        [IO.File]::WriteAllText($file, $rsa.ExportEncryptedPkcs8PrivateKeyPem((Get-Text $Passphrase), $protection))
        # Read it back, so a key that cannot be opened is noticed now and not at the first release.
        $check = [Security.Cryptography.RSA]::Create()
        try {
            $check.ImportFromEncryptedPem([IO.File]::ReadAllText($file), (Get-Text $Passphrase))
            [Convert]::ToBase64String($check.ExportParameters($false).Modulus)
        }
        finally { $check.Dispose() }
    }
    finally { $rsa.Dispose() }
}

$all = @($existing) + @($public) | Where-Object { $_ }
$text = [IO.File]::ReadAllText($keyList)
$newLine = if ($text.Contains("`r`n")) { "`r`n" } else { "`n" }
$comments = $text -split '\r?\n' | Where-Object { $_.StartsWith('#') }
[IO.File]::WriteAllText($keyList, ((@($comments) + $all) -join $newLine) + $newLine)
foreach ($script in $scripts) {
    $bytes = [IO.File]::ReadAllBytes($script)
    $hasMark = $bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF
    $text = [IO.File]::ReadAllText($script)
    $newLine = if ($text.Contains("`r`n")) { "`r`n" } else { "`n" }
    $block = '$releaseKeys = @(' + $newLine + (($all | ForEach-Object { "    '$_'" }) -join $newLine) + $newLine + ')'
    $pattern = [regex] '(?m)^\$releaseKeys = @\([^)]*^\)'
    if ($pattern.Matches($text).Count -ne 1) { throw "'$script' has no single `$releaseKeys list." }
    [IO.File]::WriteAllText($script, $pattern.Replace($text, [Text.RegularExpressions.MatchEvaluator] { $block }), [Text.UTF8Encoding]::new($hasMark))
}

Write-Host "Private keys: $Directory (main.pem and spare.pem, encrypted with your passphrase)."
Write-Host 'Now: 1. keep the passphrase in your password manager; 2. copy both .pem files to a safe place away from this computer, not together with the passphrase, and delete spare.pem here;'
Write-Host '     3. commit release-keys.txt, Apply-HubUpdate.ps1 and scripts/Get-ServerPulse.ps1. Never commit a .pem file.'
