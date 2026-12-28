<#
.SYNOPSIS
  Starts the Dark Factory interface.
#>
param([int]$Port = 5199, [switch]$NoBrowser)
$ErrorActionPreference = 'Stop'
$env:DARK_FACTORY_PORT = "$Port"
$env:DARK_FACTORY_ROOT = $PSScriptRoot

function HasSdk { (Get-Command dotnet -ErrorAction SilentlyContinue) -and (@(dotnet --list-sdks) -match '^1\d\.') }
if (-not (HasSdk)) {
    Write-Host 'The .NET 10 SDK is missing, the only tool needed to open the interface. The interface installs the rest.'
    if (-not (Get-Command winget -ErrorAction SilentlyContinue)) { throw 'Install it from https://dotnet.microsoft.com/download then run again.' }
    if ((Read-Host 'Install it now? (Y/n)') -match '^n') { exit 1 }
    winget install --id Microsoft.DotNet.SDK.10 -e --accept-source-agreements --accept-package-agreements
    $env:Path = "$env:ProgramFiles\dotnet;$env:Path"
    if (-not (HasSdk)) { throw 'The .NET 10 SDK could not be installed. Install it from https://dotnet.microsoft.com/download then run again.' }
}

dotnet build (Join-Path $PSScriptRoot 'src') -c Release -v quiet --nologo
if ($LASTEXITCODE -ne 0) { throw 'The build failed.' }
if (-not $NoBrowser) {
    Start-Job { Start-Sleep 2; Start-Process "http://127.0.0.1:$using:Port" } | Out-Null
}
dotnet (Join-Path $PSScriptRoot 'src/bin/Release/net10.0/DarkFactory.dll')
