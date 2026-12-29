<#
.SYNOPSIS
  Starts the Forward Factory interface.
#>
param([int]$Port = 5199, [switch]$NoBrowser)
$ErrorActionPreference = 'Stop'
$env:FORWARD_FACTORY_PORT = "$Port"
$env:FORWARD_FACTORY_ROOT = $PSScriptRoot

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
# The `factory` command called by the IDE chat is a copy of this program: it must be the same version as the interface.
$data = if ($env:FORWARD_FACTORY_HOME) { $env:FORWARD_FACTORY_HOME } else { Join-Path $HOME '.forward-factory' }
. (Join-Path $PSScriptRoot 'move-old-data.ps1')
MoveOldData $data
$bin = Join-Path $data 'bin'
if (Test-Path $bin) {
    try { Copy-Item (Join-Path $PSScriptRoot 'src/bin/Release/net10.0/*') $bin -Recurse -Force -ErrorAction Stop }
    catch { Write-Host "The factory command could not be updated, an agent is using it. Stop the chat, then start Forward Factory again. $($_.Exception.Message)" -ForegroundColor Yellow }
}
if (-not $NoBrowser) {
    Start-Job { Start-Sleep 2; Start-Process "http://127.0.0.1:$using:Port" } | Out-Null
}
dotnet (Join-Path $PSScriptRoot 'src/bin/Release/net10.0/ForwardFactory.dll')
