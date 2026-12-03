@echo off
setlocal
title DocumentControl Configurator
cd /d "%~dp0tools\DocumentControl.Configurator"

set DOTNET_CLI_TELEMETRY_OPTOUT=1
set DOTNET_NOLOGO=1

echo ========================================================
echo   Starting DocumentControl Configurator...
echo ========================================================

dotnet run

if %ERRORLEVEL% neq 0 (
    echo.
    echo Configurator exited with error code %ERRORLEVEL%.
    pause
)
