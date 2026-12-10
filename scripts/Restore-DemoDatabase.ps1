param(
    [Parameter(Mandatory = $true)]
    [string]$BackupPath,
    [string]$DatabasePath
)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
Set-Location $projectRoot

. (Join-Path $PSScriptRoot 'Get-DotNetSdk.ps1')
$dotnet = Get-DotNetSdk

if (-not [string]::IsNullOrWhiteSpace($DatabasePath)) {
    $targetPath = [System.IO.Path]::GetFullPath($DatabasePath)
}
elseif (-not [string]::IsNullOrWhiteSpace($env:PROPERTY_INSURANCE_DB)) {
    $targetPath = [System.IO.Path]::GetFullPath($env:PROPERTY_INSURANCE_DB)
}
else {
    $targetPath = Join-Path $env:LOCALAPPDATA 'PropertyInsuranceDemo\property-insurance.db'
}

$targetPath = [System.IO.Path]::GetFullPath($targetPath)
$env:PROPERTY_INSURANCE_DB = $targetPath
$confirmation = Read-Host "This replaces $targetPath. Close the app/jobs, then type the exact path to confirm"
if (-not [string]::Equals($confirmation.Trim(), $targetPath, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw 'Restore cancelled; the confirmation did not match.'
}

& $dotnet run --project '.\src\PropertyInsurance.Cli\PropertyInsurance.Cli.csproj' -- --restore $BackupPath --confirm-target $targetPath
exit $LASTEXITCODE
