@echo off
setlocal
title DocumentControl Verifier
cd /d "%~dp0src\DocumentControl.Verifier"

set DOTNET_CLI_TELEMETRY_OPTOUT=1
set DOTNET_NOLOGO=1
if not defined ASPNETCORE_ENVIRONMENT set ASPNETCORE_ENVIRONMENT=Production

echo ========================================================
echo   Starting DocumentControl Verifier...
echo ========================================================

dotnet run -c Release --no-launch-profile

if %ERRORLEVEL% neq 0 (
    echo.
    echo Application exited with error code %ERRORLEVEL%.
    pause
)
