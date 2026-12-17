<#
.SYNOPSIS
  Checks the Markdown documentation: every relative link in a tracked .md file must point to a file or folder in the
  repository. Web links (http, https, mailto) and in-page anchors are not followed, so the check needs no network.
.PARAMETER DiffBase
  Optional commit to compare with: when given, `git diff --check <DiffBase> HEAD` also reports whitespace errors in the change.
#>
param([string]$DiffBase = "")

$ErrorActionPreference = 'Stop'
$root = (git rev-parse --show-toplevel).Trim()
Set-Location $root

$problems = [System.Collections.Generic.List[string]]::new()
$linkPattern = [regex]'(?<!!)\[[^\]]*\]\(([^)\s]+)(?:\s+"[^"]*")?\)|!\[[^\]]*\]\(([^)\s]+)(?:\s+"[^"]*")?\)'
$files = git ls-files -- '*.md' | Where-Object { $_ -and (Test-Path -LiteralPath $_) }

foreach ($file in $files) {
    $dir = Split-Path -Parent (Join-Path $root $file)
    $inFence = $false
    $lineNo = 0
    foreach ($line in Get-Content -LiteralPath $file -Encoding utf8) {
        $lineNo++
        if ($line -match '^\s*(```|~~~)') { $inFence = -not $inFence; continue }
        if ($inFence) { continue }
        # Inline code may show link syntax as an example; ignore it.
        $text = [regex]::Replace($line, '`[^`]*`', '')
        foreach ($m in $linkPattern.Matches($text)) {
            $target = if ($m.Groups[1].Success) { $m.Groups[1].Value } else { $m.Groups[2].Value }
            if ($target -match '^(?i)(https?:|mailto:|#)') { continue }
            $path = ($target -split '#')[0]
            $path = [uri]::UnescapeDataString($path)
            $path = $path -replace ':\d+(-\d+)?$', ''   # file.cs:42 line suffixes
            if ([string]::IsNullOrWhiteSpace($path)) { continue }
            $full = if ($path.StartsWith('/')) { Join-Path $root $path.TrimStart('/') } else { Join-Path $dir $path }
            if (-not (Test-Path -LiteralPath $full)) { $problems.Add("${file}:${lineNo}: broken link '$target'") }
        }
    }
}

if ($DiffBase) {
    $whitespace = git diff --check $DiffBase HEAD 2>&1
    if ($LASTEXITCODE -ne 0) { $problems.Add("Whitespace errors in the change:`n$($whitespace -join "`n")") }
}

if ($problems.Count -gt 0) {
    $problems | ForEach-Object { Write-Host $_ }
    Write-Host "Documentation check failed: $($problems.Count) problem(s)."
    exit 1
}
Write-Host "Documentation check passed: $(@($files).Count) Markdown files, all relative links resolve."
