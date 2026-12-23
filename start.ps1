<#
.SYNOPSIS
  Démarre l'interface Dark Factory. -DryRun joue le ticket de démo sans appeler Copilot.
#>
param([switch]$DryRun, [int]$Port = 5199, [switch]$NoBrowser)
$ErrorActionPreference = 'Stop'
$env:DARK_FACTORY_PORT = "$Port"
$env:DARK_FACTORY_AGENT = if ($DryRun) { Join-Path $PSScriptRoot 'tools/fake-copilot.mjs' } else { '' }
if ($DryRun) { $env:FAKE_TAMPER = '1' }

dotnet build (Join-Path $PSScriptRoot 'src') -c Release -v quiet --nologo
if ($LASTEXITCODE -ne 0) { throw 'La compilation a échoué.' }
if (-not $NoBrowser) {
    Start-Job { Start-Sleep 2; Start-Process "http://127.0.0.1:$using:Port" } | Out-Null
}
dotnet (Join-Path $PSScriptRoot 'src/bin/Release/net10.0/DarkFactory.dll')
