function Get-DotNetSdk {
    $localDotnet = Join-Path $env:LOCALAPPDATA 'dotnet-sdk-10\dotnet.exe'
    if (Test-Path -LiteralPath $localDotnet) {
        $candidate = $localDotnet
    }
    else {
        $dotnetCommand = Get-Command dotnet -ErrorAction SilentlyContinue
        if (-not $dotnetCommand) {
            throw 'The .NET SDK was not found on PATH or in the user-local SDK directory.'
        }

        $candidate = $dotnetCommand.Source
    }

    $sdks = & $candidate --list-sdks
    if ($LASTEXITCODE -ne 0 -or -not $sdks) {
        throw 'A .NET SDK is required; the dotnet executable found on this machine is runtime-only.'
    }

    return $candidate
}
