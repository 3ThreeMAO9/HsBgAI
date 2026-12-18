@echo off
chcp 65001 >nul
cd /d "%~dp0"
set DN=%~dp0_dotnet\dotnet.exe
if not exist "%DN%" (
  echo [ERROR] local dotnet SDK not found at %DN%
  pause
  exit /b 1
)
echo Building HsBgAI comp strategy fork ...
"%DN%" build "HsBgAI\HsBgAI.csproj" -c Release -o "output"
echo.
echo Done. Output: %~dp0output\HsBgAI.dll
pause
