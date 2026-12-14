@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0rev-dcs.ps1" %*
exit /b %ERRORLEVEL%
