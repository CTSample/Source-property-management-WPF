param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('expiration-renewal', 'billing-reconciliation', 'fraud-review', 'reserve-diary')]
    [string]$Name,
    [switch]$Scheduled,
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

if ($Scheduled) {
    & $dotnet run --project '.\src\PropertyInsurance.Cli\PropertyInsurance.Cli.csproj' -- --scheduled-job $Name
}
else {
    & $dotnet run --project '.\src\PropertyInsurance.Cli\PropertyInsurance.Cli.csproj' -- --job $Name
}
exit $LASTEXITCODE
