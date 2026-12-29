@echo off
setlocal
set "FACTORY=%USERPROFILE%\.forward-factory"
if defined FORWARD_FACTORY_HOME set "FACTORY=%FORWARD_FACTORY_HOME%"
if exist "%FACTORY%\bin\ForwardFactory.dll" goto run
rem A failing hook would block every Copilot tool for a colleague who has not installed the factory.
if "%~1"=="hook-tool" goto nothing
if "%~1"=="hook-stop" goto nothing
echo Forward Factory is not installed on this machine. Ask the user to run its installer once.
exit /b 1
:nothing
echo {}
exit /b 0
:run
dotnet "%FACTORY%\bin\ForwardFactory.dll" %*
exit /b %errorlevel%
