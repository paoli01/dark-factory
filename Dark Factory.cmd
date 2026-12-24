@echo off
title Dark Factory
rem Double-clic : ouvre l'interface. Garder cette fenetre ouverte pendant l'utilisation.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0start.ps1" %*
if errorlevel 1 pause
