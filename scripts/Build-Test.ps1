param()

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
Set-Location $projectRoot

. (Join-Path $PSScriptRoot 'Get-DotNetSdk.ps1')
$dotnet = Get-DotNetSdk

& $dotnet restore '.\PropertyInsurance.slnx'
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

& $dotnet build '.\PropertyInsurance.slnx' --no-restore
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

& $dotnet test '.\PropertyInsurance.slnx' --no-build --no-restore
exit $LASTEXITCODE
