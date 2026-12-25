# Writes the release notes for one version: its CHANGELOG.md section, install notes and the SHA-256 of each zip.
# Used by scripts/Sign-Release.ps1; preview locally: pwsh scripts/release-notes.ps1 -Version 2.0.0
param([Parameter(Mandatory)][string]$Version, [string[]]$Files = @())
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$lines = Get-Content (Join-Path $repo 'CHANGELOG.md')
$start = [Array]::FindIndex($lines, [Predicate[string]]{ param($l) $l -eq "## [$Version]" })
if ($start -lt 0) { throw "CHANGELOG.md has no '## [$Version]' section." }
$end = [Array]::FindIndex($lines, $start + 1, [Predicate[string]]{ param($l) $l -like '## *' })
if ($end -lt 0) { $end = $lines.Count }
$section = ($lines[($start + 1)..($end - 1)] -join "`n").Trim()
$out = @(
    $section
    ''
    '**Installing:** run `ServerPulse-Hub-Setup-<version>.exe` on the Hub machine, then `ServerPulse-Agent-Setup-<version>.exe` on each monitored machine and paste the install code the Hub produces. Or unzip the Hub and Agent packages on the target machines, edit `appsettings.json`, then run `Install-ServerPulse.ps1` from an elevated Windows PowerShell prompt. See the [README](https://github.com/sleepisfun17/ServerPulse#run-as-windows-services). The packages are signed with the ServerPulse release key (`manifest.json.sig`), which Hubs and Agents check before an update. The executables themselves are self-contained win-x64 and have no Windows (Authenticode) signature.'
)
foreach ($file in $Files) {
    $hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $file).Hash.ToLowerInvariant()
    $out += @('', "SHA-256 of ``$(Split-Path $file -Leaf)``: ``$hash``")
}
$out -join "`n"
