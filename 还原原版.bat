@echo off
setlocal
set "PLG=F:/Hearthstone/BepInEx/plugins"
set "DST=%PLG%\HsBgAI.dll"
set "ORIG=%PLG%\HsBgAI.dll.orig"

echo === HsBgAI comp strategy - restore original ===
echo.

if not exist "%ORIG%" (
  echo [ERROR] Backup not found: %ORIG%
  echo Nothing to restore.
  pause
  exit /b 1
)

tasklist /FI "IMAGENAME eq Hearthstone.exe" 2>nul | find /I "Hearthstone.exe" >nul
if not errorlevel 1 (
  echo [STOP] Hearthstone is running. Close it first.
  pause
  exit /b 1
)

copy /Y "%ORIG%" "%DST%" >nul
if errorlevel 1 (
  echo [ERROR] Restore failed. Check permissions.
  pause
  exit /b 1
)
echo [OK] Original DLL restored.
pause
