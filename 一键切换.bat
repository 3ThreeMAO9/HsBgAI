@echo off
setlocal
set "PLG=F:/Hearthstone/BepInEx/plugins"
set "SRC=%~dp0output\HsBgAI.dll"
set "DST=%PLG%\HsBgAI.dll"
set "ORIG=%PLG%\HsBgAI.dll.orig"

echo === HsBgAI comp strategy - install ===
echo.

if not exist "%SRC%" (
  echo [ERROR] Built DLL not found:
  echo         %SRC%
  echo Run "rebuild.bat" first.
  pause
  exit /b 1
)
if not exist "%PLG%" (
  echo [ERROR] Plugin folder not found: %PLG%
  pause
  exit /b 1
)

tasklist /FI "IMAGENAME eq Hearthstone.exe" 2>nul | find /I "Hearthstone.exe" >nul
if not errorlevel 1 (
  echo [STOP] Hearthstone is running. Close game and control panel first.
  pause
  exit /b 1
)
tasklist /FI "IMAGENAME eq HsBot.exe" 2>nul | find /I "HsBot.exe" >nul
if not errorlevel 1 (
  echo [STOP] HsBot is running. Close it first.
  pause
  exit /b 1
)

if not exist "%DST%" (
  echo [ERROR] Current plugin DLL not found: %DST%
  pause
  exit /b 1
)

if not exist "%ORIG%" (
  copy /Y "%DST%" "%ORIG%" >nul
  if errorlevel 1 (
    echo [ERROR] Backup failed. Check permissions on %PLG%
    pause
    exit /b 1
  )
  echo [OK] Original DLL backed up -^> HsBgAI.dll.orig
) else (
  echo [SKIP] Backup .orig already exists, keeping the first copy.
)

copy /Y "%SRC%" "%DST%" >nul
if errorlevel 1 (
  echo [ERROR] Copy failed. Check permissions on %PLG%
  pause
  exit /b 1
)

echo [OK] New DLL installed.
echo.
echo Strategy is ON by default: mach -^> dragon -^> original.
echo Start Hearthstone and check log for: [comp strategy] target comp ...
echo.
pause
