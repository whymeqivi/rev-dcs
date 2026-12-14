@echo off
setlocal
title DocumentControl Verifier Configurator
cd /d "%~dp0tools\DocumentControl.Verifier.Configurator"

set DOTNET_CLI_TELEMETRY_OPTOUT=1
set DOTNET_NOLOGO=1

echo ========================================================
echo   Starting DocumentControl Verifier Configurator...
echo ========================================================

dotnet run

if %ERRORLEVEL% neq 0 (
    echo.
    echo Configurator exited with error code %ERRORLEVEL%.
    pause
)
