[CmdletBinding()]
param(
    [switch]$Publish
)

$ErrorActionPreference = 'Stop'

$projectPath = Join-Path $PSScriptRoot '..\src\WebmentionFs\WebmentionFs.fsproj'
$projectPath = (Resolve-Path -LiteralPath $projectPath).Path

dotnet pack $projectPath --configuration Release
if ($LASTEXITCODE -ne 0) {
    throw "dotnet pack failed with exit code $LASTEXITCODE."
}

$packagePath = Join-Path (Split-Path -Parent $projectPath) 'bin\Release\lqdev.WebmentionFs.0.0.9.nupkg'
if (-not (Test-Path -LiteralPath $packagePath)) {
    throw "Expected package was not created: $packagePath"
}

Write-Host "Package created: $packagePath"
if (-not $Publish) {
    Write-Host 'Packing only. Review the package, then rerun with -Publish to upload it to NuGet.'
    return
}

if ([string]::IsNullOrWhiteSpace($env:NUGET_API_KEY)) {
    throw 'Set the NUGET_API_KEY environment variable before publishing.'
}

dotnet nuget push $packagePath --api-key $env:NUGET_API_KEY --source https://api.nuget.org/v3/index.json --skip-duplicate
if ($LASTEXITCODE -ne 0) {
    throw "NuGet publish failed with exit code $LASTEXITCODE."
}
