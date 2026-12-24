<#
.SYNOPSIS
  Démarre l'interface Dark Factory. -DryRun joue le ticket de démo sans appeler de modèle.
#>
param([switch]$DryRun, [int]$Port = 5199, [switch]$NoBrowser)
$ErrorActionPreference = 'Stop'
$env:DARK_FACTORY_PORT = "$Port"
$env:DARK_FACTORY_ROOT = $PSScriptRoot
$env:DARK_FACTORY_AGENT = if ($DryRun) { Join-Path $PSScriptRoot 'tools/fake-copilot.mjs' } else { '' }
if ($DryRun) { $env:FAKE_TAMPER = '1' }

function HasSdk { (Get-Command dotnet -ErrorAction SilentlyContinue) -and (@(dotnet --list-sdks) -match '^1\d\.') }
if (-not (HasSdk)) {
    Write-Host 'Il manque le SDK .NET 10, le seul outil nécessaire pour ouvrir l''interface. Elle installe le reste.'
    if (-not (Get-Command winget -ErrorAction SilentlyContinue)) { throw 'Installe-le depuis https://dotnet.microsoft.com/download puis relance.' }
    if ((Read-Host 'L''installer maintenant ? (O/n)') -match '^n') { exit 1 }
    winget install --id Microsoft.DotNet.SDK.10 -e --accept-source-agreements --accept-package-agreements
    $env:Path = "$env:ProgramFiles\dotnet;$env:Path"
    if (-not (HasSdk)) { throw 'Le SDK .NET 10 n''a pas pu être installé. Installe-le depuis https://dotnet.microsoft.com/download puis relance.' }
}

dotnet build (Join-Path $PSScriptRoot 'src') -c Release -v quiet --nologo
if ($LASTEXITCODE -ne 0) { throw 'La compilation a échoué.' }
if (-not $NoBrowser) {
    Start-Job { Start-Sleep 2; Start-Process "http://127.0.0.1:$using:Port" } | Out-Null
}
dotnet (Join-Path $PSScriptRoot 'src/bin/Release/net10.0/DarkFactory.dll')
