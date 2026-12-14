@echo off
rem Double-click me. Gets nvngx_latewarp.dll from your own Steam account and puts it in your SPT folder. Optional:
rem   get-framewarp-runtime.cmd -SptPath "C:\SPT"
rem   get-framewarp-runtime.cmd -SptPath "C:\SPT" -WhatIf
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0get-framewarp-runtime.ps1" %*
set "RC=%errorlevel%"
echo.
pause
exit /b %RC%
