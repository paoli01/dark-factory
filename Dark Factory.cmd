@echo off
title Dark Factory
setlocal
set "DF_ROOT=%~dp0"
rem Double-clic : ouvre l'interface. Garder cette fenetre ouverte pendant l'utilisation.
rem Windows marque les fichiers d'un ZIP telecharge, et certains postes refusent alors les scripts.
powershell -NoProfile -Command "if (Get-Item -LiteralPath ($env:DF_ROOT + 'start.ps1') -Stream Zone.Identifier -ErrorAction SilentlyContinue) { exit 9 }"
if not errorlevel 9 goto start
echo Ce dossier a ete telecharge, Windows peut refuser d'executer ses scripts.
echo Si tu fais confiance a sa source, Dark Factory peut retirer cette marque, dans ce dossier seulement.
choice /c ON /m "Continuer"
if errorlevel 2 exit /b 1
powershell -NoProfile -Command "Get-ChildItem -LiteralPath $env:DF_ROOT -Recurse -File -Force | Unblock-File"
:start
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0start.ps1" %*
if errorlevel 1 pause
