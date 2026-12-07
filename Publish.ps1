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
        dotnet publish $project --configuration Release --runtime win-x64 --self-contained true `
            -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:PublishTrimmed=false `
            --output $output
        if ($LASTEXITCODE -ne 0) {
            throw "Publishing ServerPulse.$application failed. dotnet exited with $LASTEXITCODE."
        }
    }
}
finally {
    Pop-Location
}
