@echo off
chcp 936 >nul
setlocal
set "PLG=F:/Hearthstone/BepInEx/plugins"
set "DST=%PLG%\HsBgAI.dll"
set "CUR=%~dp0prebuilt\current\HsBgAI.dll"
set "ORIG=%~dp0prebuilt\original\HsBgAI.dll"

echo === HsBgAI 版本快速切换 ===
echo.
echo   [1] 当前版（LLM + 规则启发式，卖出=原版）
echo   [2] 原版逻辑（纯上游 5e831f9，无任何改造）
echo   [0] 退出
echo.
set /p CH=请选择 [1/2/0]:

if "%CH%"=="1" goto pick_cur
if "%CH%"=="2" goto pick_orig
if "%CH%"=="0" goto end
echo 无效选择。
pause
exit /b 1

:pick_cur
set "SRC=%CUR%"
set "NAME=当前版（LLM+规则启发式）"
goto check

:pick_orig
set "SRC=%ORIG%"
set "NAME=原版逻辑（纯上游 5e831f9）"
goto check

:check
if not exist "%SRC%" (
  echo [错误] 找不到预编译文件: %SRC%
  pause
  exit /b 1
)
if not exist "%PLG%" (
  echo [错误] 插件目录不存在: %PLG%
  pause
  exit /b 1
)

%SystemRoot%\System32\tasklist.exe /FI "IMAGENAME eq Hearthstone.exe" 2>nul | %SystemRoot%\System32\findstr.exe /I /C:"Hearthstone.exe" >nul
if not errorlevel 1 (
  echo.
  echo [停止] 炉石正在运行，请先关闭炉石再切换！
  echo        插件 DLL 在游戏运行时被占用，且切换后需重启游戏才生效。
  pause
  exit /b 1
)
%SystemRoot%\System32\tasklist.exe /FI "IMAGENAME eq HsBot.exe" 2>nul | %SystemRoot%\System32\findstr.exe /I /C:"HsBot.exe" >nul
if not errorlevel 1 (
  echo.
  echo [停止] 中控 HsBot 正在运行，请先关闭再切换！
  pause
  exit /b 1
)

if exist "%DST%" (
  copy /Y "%DST%" "%PLG%\HsBgAI.dll.prev_switch" >nul
)
copy /Y "%SRC%" "%DST%" >nul
if errorlevel 1 (
  echo [错误] 复制失败，请检查文件权限或确认炉石已关闭。
  pause
  exit /b 1
)

echo.
echo [完成] 已切换到：%NAME%
echo        目标: %DST%
echo        提示: 下次启动炉石生效；上一份 DLL 已备份为 HsBgAI.dll.prev_switch
echo.
pause
exit /b 0

:end
exit /b 0
