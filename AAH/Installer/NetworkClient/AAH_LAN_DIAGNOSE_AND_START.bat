@echo off
setlocal
cd /d "%~dp0"
echo ==========================================================
echo Accounting Automation Hub LAN - Diagnose and Start
echo ==========================================================
echo.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Diagnose-And-Start-Lan.ps1"
set RC=%ERRORLEVEL%
echo.
echo Diagnostics written to:
echo %%LOCALAPPDATA%%\Accounting Automation Hub LAN\AAH-LAN-DIAGNOSTICS.txt
if not "%RC%"=="0" pause
exit /b %RC%
