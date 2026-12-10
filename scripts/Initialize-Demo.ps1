param(
    [string]$DatabasePath
)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
Set-Location $projectRoot

. (Join-Path $PSScriptRoot 'Get-DotNetSdk.ps1')
$dotnet = Get-DotNetSdk

if ([string]::IsNullOrWhiteSpace($DatabasePath)) {
    $DatabasePath = Join-Path $env:LOCALAPPDATA 'PropertyInsuranceDemo\property-insurance.db'
}

$DatabasePath = [System.IO.Path]::GetFullPath($DatabasePath)
$env:PROPERTY_INSURANCE_DB = $DatabasePath
& $dotnet run --project '.\src\PropertyInsurance.Cli\PropertyInsurance.Cli.csproj' -- --setup-admin
exit $LASTEXITCODE
