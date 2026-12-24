@echo off
setlocal
set "FACTORY=%USERPROFILE%\.dark-factory"
if defined DARK_FACTORY_HOME set "FACTORY=%DARK_FACTORY_HOME%"
if exist "%FACTORY%\bin\DarkFactory.dll" goto run
rem Un hook en erreur bloquerait tous les outils de Copilot chez un collegue qui n'a pas installe l'usine.
if "%~1"=="hook-tool" goto nothing
if "%~1"=="hook-stop" goto nothing
echo Dark Factory is not installed on this machine. Ask the user to run its installer once.
exit /b 1
:nothing
echo {}
exit /b 0
:run
dotnet "%FACTORY%\bin\DarkFactory.dll" %*
exit /b %errorlevel%
