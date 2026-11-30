@echo off
setlocal
pushd "%~dp0"
echo ==========================================================
echo Accounting Automation Hub LAN - Install / Repair
echo ==========================================================
echo.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install-Or-Repair-Lan.ps1"
set RC=%ERRORLEVEL%
echo.
if not "%RC%"=="0" (
  echo Repair failed. Review:
  echo %%LOCALAPPDATA%%\Accounting Automation Hub LAN\AAH-LAN-RECOVERY.log
  pause
)
popd
exit /b %RC%
