@echo off
setlocal
title DocumentControl Worker
cd /d "%~dp0src\DocumentControl.Worker"

set DOTNET_CLI_TELEMETRY_OPTOUT=1
set DOTNET_NOLOGO=1
if not defined DOTNET_ENVIRONMENT set DOTNET_ENVIRONMENT=Production

echo ========================================================
echo   Starting DocumentControl Worker Engine...
echo ========================================================

dotnet run -c Release --no-launch-profile

if %ERRORLEVEL% neq 0 (
    echo.
    echo Worker exited with error code %ERRORLEVEL%.
    pause
)
