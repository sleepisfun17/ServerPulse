#Requires -Version 5.1
[CmdletBinding()]
param(
    [string] $OutputDirectory = [System.IO.Path]::Combine($PSScriptRoot, 'artifacts', 'publish')
)

$ErrorActionPreference = 'Stop'
$publishRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)

Push-Location -LiteralPath $PSScriptRoot
try {
    foreach ($application in @('Agent', 'Hub')) {
        $project = "src/ServerPulse.$application/ServerPulse.$application.csproj"
        $output = [System.IO.Path]::Combine($publishRoot, $application)
        # The Hub needs SQLite and unpacks it into the private temp folder of its own account (NetworkService). The Agent runs as LocalSystem,
        # whose temp folder is open to every user on older Windows, so it must not unpack anything.
        $unpack = if ($application -eq 'Hub') { 'true' } else { 'false' }
        if (Test-Path -LiteralPath $output) { Get-ChildItem -LiteralPath $output -Filter '*.dll' | Remove-Item }
        dotnet publish $project --configuration Release --runtime win-x64 --self-contained true `
            -p:PublishSingleFile=true "-p:IncludeNativeLibrariesForSelfExtract=$unpack" -p:PublishTrimmed=false `
            --output $output
        if ($LASTEXITCODE -ne 0) {
            throw "Publishing ServerPulse.$application failed. dotnet exited with $LASTEXITCODE."
        }
        # Setup and updates only install the program itself, so a native library beside it would be missing on every computer.
        $libraries = @(Get-ChildItem -LiteralPath $output -Filter '*.dll')
        if ($libraries) { throw "ServerPulse.$application needs native libraries that are not part of the program: $($libraries.Name -join ', '). See RemoveLinuxHelpers in ServerPulse.Agent.csproj." }
    }
}
finally {
    Pop-Location
}
