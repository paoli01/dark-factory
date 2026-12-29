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

# The window of an older version still answers on the same address: the browser would show its page, and nothing would say so.
$version = ([xml](Get-Content (Join-Path $PSScriptRoot 'src/ForwardFactory.csproj'))).Project.PropertyGroup.Version
while ($true) {
    try { $open = Invoke-RestMethod "http://127.0.0.1:$Port/api/state" -TimeoutSec 3 } catch { break }
    if ("$($open.version)" -eq "$version".Trim()) {
        Write-Host "Forward Factory $($open.version) is already open."
        if (-not $NoBrowser) { Start-Process "http://127.0.0.1:$Port" }
        exit 0
    }
    Write-Host "An older Forward Factory is still open ($(if ($open.version) { $open.version } else { 'before 0.9.0' })), this folder holds $version." -ForegroundColor Yellow
    Read-Host 'Close its black window, then press Enter here' | Out-Null
}

dotnet build (Join-Path $PSScriptRoot 'src') --no-incremental -c Release -v quiet --nologo
if ($LASTEXITCODE -ne 0) { throw 'The build failed.' }
# The `factory` command called by the IDE chat is a copy of this program: it must be the same version as the interface.
$bin = Join-Path $(if ($env:FORWARD_FACTORY_HOME) { $env:FORWARD_FACTORY_HOME } else { Join-Path $HOME '.forward-factory' }) 'bin'
if (Test-Path (Join-Path $bin 'ForwardFactory.dll')) {
    try { Copy-Item (Join-Path $PSScriptRoot 'src/bin/Release/net10.0/*') $bin -Recurse -Force -ErrorAction Stop }
    catch { Write-Host "The factory command could not be updated, an agent is using it. Stop the chat, then start Forward Factory again. $($_.Exception.Message)" -ForegroundColor Yellow }
}
if (-not $NoBrowser) {
    Start-Job { Start-Sleep 2; Start-Process "http://127.0.0.1:$using:Port" } | Out-Null
}
dotnet (Join-Path $PSScriptRoot 'src/bin/Release/net10.0/ForwardFactory.dll')
