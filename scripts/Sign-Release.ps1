#Requires -Version 7.0
<#
.SYNOPSIS
  Tests, builds and signs a release on this computer and uploads it to GitHub as a draft that only you can see.
.DESCRIPTION
  GitHub never has the signing key and builds nothing that gets installed. Before running this: set <Version> in Directory.Build.props, add
  a "## [x.y.z]" section to CHANGELOG.md, commit, push to main, and wait until CI is green. Needs PowerShell 7, the .NET SDK, Inno Setup 6
  and a signed-in GitHub CLI. Publishing the draft on GitHub creates the tag; from then on Hubs offer the version.
.PARAMETER NoUpload
  Builds and signs, but uploads nothing and does not ask GitHub what main is. For trying it out; the files are not meant to be published.
#>
[CmdletBinding()]
param(
    [string] $KeyFile = (Join-Path $HOME 'ServerPulse-signing/main.pem'),
    [switch] $NoUpload,
    [securestring] $Passphrase
)

$ErrorActionPreference = 'Stop'
$repository = Split-Path $PSScriptRoot -Parent
Set-Location -LiteralPath $repository

function Invoke-Checked([string] $What, [scriptblock] $Command) {
    & $Command
    if ($LASTEXITCODE -ne 0) { throw "$What failed (exit code $LASTEXITCODE). Nothing was uploaded." }
}

$version = ([xml] (Get-Content Directory.Build.props -Raw)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
$tag = "v$version"
$null = ./scripts/release-notes.ps1 -Version $version
if (!(Test-Path -LiteralPath $KeyFile)) { throw "There is no signing key at '$KeyFile'. Pass -KeyFile, or create the keys once with scripts/New-SigningKey.ps1." }
if (!(Get-Content src/ServerPulse.Contracts/release-keys.txt | Where-Object { $_.Trim() -and !$_.StartsWith('#') })) { throw 'The repository has no public release keys yet. Run scripts/New-SigningKey.ps1 and commit what it changes.' }
$iscc = "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe" | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (!$iscc) { throw 'Inno Setup 6 was not found. Install it from jrsoftware.org.' }

# What is signed must be exactly what is public on main.
if (git status --porcelain) { throw 'There are uncommitted or untracked files. Commit them or move them away first.' }
$commit = (git rev-parse HEAD).Trim()
if (!$NoUpload) {
    Invoke-Checked 'git fetch' { git fetch --quiet --tags origin main }
    if ($commit -ne (git rev-parse origin/main).Trim()) { throw 'This is not the commit that is on main at GitHub. Check out main, pull and push first.' }
    if (git tag --list $tag) { throw "The tag $tag already exists. Set a new <Version>." }
    if ((gh release list --limit 100 --json tagName --jq '.[].tagName') -contains $tag) { throw "GitHub already has a release or draft $tag. Delete the draft there first if you want to build it again." }
    if ($LASTEXITCODE -ne 0) { throw 'GitHub CLI could not list the releases. Run: gh auth status' }
}
$last = git describe --tags --abbrev=0 --match 'v*' 2>$null
Write-Host "Version $version, commit $commit. Commits since ${last}:"
git --no-pager log --oneline "$last..HEAD"
if (!$NoUpload -and (Read-Host 'Do you know all of these commits, and is CI green? Type yes to build and sign') -ne 'yes') { throw 'Stopped. Nothing was built.' }

$output = Join-Path $repository "artifacts/release/$version"
$publish = Join-Path $repository "artifacts/release/publish-$version"
foreach ($folder in $output, $publish) { if (Test-Path -LiteralPath $folder) { Remove-Item -LiteralPath $folder -Recurse -Force } }
$null = New-Item -ItemType Directory -Force -Path $output
$env:RestoreLockedMode = 'true'
Invoke-Checked 'The restore' { dotnet restore ServerPulse.slnx --force }
Invoke-Checked 'The test run' { dotnet test ServerPulse.slnx -c Release --no-restore }
./Publish.ps1 -OutputDirectory $publish

foreach ($component in 'Hub', 'Agent') {
    $folder = Join-Path $publish $component
    $exe = Join-Path $folder "ServerPulse.$component.exe"
    $built = [Diagnostics.FileVersionInfo]::GetVersionInfo($exe)
    if ("$($built.FileMajorPart).$($built.FileMinorPart).$($built.FileBuildPart)" -ne $version) { throw "ServerPulse.$component.exe does not have version $version." }
    Copy-Item Install-ServerPulse.ps1 $folder
    if ($component -eq 'Hub') { Copy-Item Apply-HubUpdate.ps1 $folder }
    Compress-Archive -Path "$folder/*" -DestinationPath (Join-Path $output "ServerPulse-$component-$version-win-x64.zip")
    Invoke-Checked "The $component setup wizard" { & $iscc /Q "/DComponent=$component" "/DVersion=$version" "/DSourceDir=$folder" "/DOutputDir=$output" installer/ServerPulse.iss }
}
if (git status --porcelain) { throw 'The build changed files in the repository. Nothing was signed.' }

$manifestArguments = @{ Directory = $output; Version = $version; KeyFile = $KeyFile }
if ($Passphrase) { $manifestArguments.Passphrase = $Passphrase }
./scripts/New-ReleaseManifest.ps1 @manifestArguments

# Hubs up to 3.5 need this file. It is not signed and newer versions ignore it.
Get-ChildItem -LiteralPath $output -File | Where-Object Extension -in '.zip', '.exe' | Sort-Object Name |
    ForEach-Object { '{0}  {1}' -f (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $_.Name } |
    Set-Content -Encoding ascii (Join-Path $output 'SHA256SUMS.txt')
$assets = @((Get-ChildItem -LiteralPath $output -File).FullName) + (Join-Path $repository 'scripts/Get-ServerPulse.ps1')
if ($NoUpload) { Write-Host "Nothing was uploaded. The files are in $output."; return }

$notes = Join-Path $publish 'release-notes.md'
./scripts/release-notes.ps1 -Version $version -Files ($assets | Where-Object { $_ -match '\.(zip|exe)$' }) | Set-Content -Encoding utf8 $notes
Invoke-Checked 'The upload' { gh release create $tag @assets --draft --target $commit --title "ServerPulse $version" --notes-file $notes }
Write-Host "Draft $tag is on GitHub and nobody else can see it. Try the setup files from $output, then publish the draft on the releases page."
