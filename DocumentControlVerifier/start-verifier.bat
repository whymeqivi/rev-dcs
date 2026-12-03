@echo off
setlocal
title DocumentControl Verifier
cd /d "%~dp0src\DocumentControl.Verifier"

set DOTNET_CLI_TELEMETRY_OPTOUT=1
set DOTNET_NOLOGO=1

echo ========================================================
echo   Starting DocumentControl Verifier...
echo ========================================================

dotnet run --launch-profile "http"

if %ERRORLEVEL% neq 0 (
    echo.
    echo Application exited with error code %ERRORLEVEL%.
    pause
)
