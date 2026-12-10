param(
    [Parameter(Mandatory = $true)]
    [string]$DestinationPath,
    [string]$DatabasePath
)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
Set-Location $projectRoot

. (Join-Path $PSScriptRoot 'Get-DotNetSdk.ps1')
$dotnet = Get-DotNetSdk

if (-not [string]::IsNullOrWhiteSpace($DatabasePath)) {
    $env:PROPERTY_INSURANCE_DB = [System.IO.Path]::GetFullPath($DatabasePath)
}

& $dotnet run --project '.\src\PropertyInsurance.Cli\PropertyInsurance.Cli.csproj' -- --backup $DestinationPath
exit $LASTEXITCODE
