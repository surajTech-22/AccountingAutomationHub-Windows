@echo off
setlocal
cd /d "%~dp0"
echo ==========================================================
echo Accounting Automation Hub LAN - Uninstall Application
echo ==========================================================
echo.
echo This removes only the canonical LAN application binaries and shortcuts.
echo Protected LAN credentials/data and the Main Server device registration are preserved.
echo.
choice /C YN /N /M "Continue with AAH LAN application uninstall? [Y/N]: "
if errorlevel 2 exit /b 0
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Uninstall-Lan.ps1"
set RC=%ERRORLEVEL%
echo.
if not "%RC%"=="0" (
  echo Uninstall failed. Review:
  echo %%LOCALAPPDATA%%\Accounting Automation Hub LAN\AAH-LAN-RECOVERY.log
  pause
)
exit /b %RC%
