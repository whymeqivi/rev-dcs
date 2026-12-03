@echo off
setlocal
title DocumentControl Worker
cd /d "%~dp0src\DocumentControl.Worker"

set DOTNET_CLI_TELEMETRY_OPTOUT=1
set DOTNET_NOLOGO=1

echo ========================================================
echo   Starting DocumentControl Worker Engine...
echo ========================================================

dotnet run --launch-profile "DocumentControl.Worker"

if %ERRORLEVEL% neq 0 (
    echo.
    echo Worker exited with error code %ERRORLEVEL%.
    pause
)
