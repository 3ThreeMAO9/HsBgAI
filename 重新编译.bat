@echo off
chcp 936 >nul
cd /d "%~dp0"
set DN=%~dp0_dotnet\dotnet.exe
if not exist "%DN%" (
  echo [错误] 未找到本地 dotnet SDK: %DN%
  pause
  exit /b 1
)
echo 正在编译当前版 HsBgAI ...
"%DN%" build "HsBgAI\HsBgAI.csproj" -c Release -o "output"
if errorlevel 1 (
  echo 编译失败。
  pause
  exit /b 1
)
if not exist "prebuilt\current" mkdir "prebuilt\current"
copy /Y "output\HsBgAI.dll" "prebuilt\current\HsBgAI.dll" >nul
echo.
echo 完成。产物: %~dp0output\HsBgAI.dll
echo 已同步到预编译目录: prebuilt\current\HsBgAI.dll
pause
