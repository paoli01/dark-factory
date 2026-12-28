@echo off
title Dark Factory
setlocal
set "DF_ROOT=%~dp0"
rem Double-click: opens the interface. Keep this window open while using it.
rem Windows marks the files of a downloaded ZIP, and some machines then refuse the scripts.
powershell -NoProfile -Command "if (Get-Item -LiteralPath ($env:DF_ROOT + 'start.ps1') -Stream Zone.Identifier -ErrorAction SilentlyContinue) { exit 9 }"
if not errorlevel 9 goto start
echo This folder was downloaded, Windows may refuse to run its scripts.
echo If you trust its source, Dark Factory can remove that mark, in this folder only.
choice /c YN /m "Continue"
if errorlevel 2 exit /b 1
powershell -NoProfile -Command "Get-ChildItem -LiteralPath $env:DF_ROOT -Recurse -File -Force | Unblock-File"
:start
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0start.ps1" %*
if errorlevel 1 pause
