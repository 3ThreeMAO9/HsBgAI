@echo off
chcp 936 >nul
setlocal
set "FLAG=F:/Hearthstone/BepInEx/config/use_original_logic.txt"

echo === HsBgAI 逻辑切换（改 flag，无需重启游戏）===
echo.
echo   [1] 原版逻辑（上游原版 5e831f9）
echo   [2] 当前版（LLM + 规则启发式）
echo   [0] 查看当前状态
echo.
set /p CH=请选择 [1/2/0]:

if "%CH%"=="1" goto orig
if "%CH%"=="2" goto cur
if "%CH%"=="0" goto status
echo 无效选择。
pause
exit /b 1

:orig
if not exist "F:/Hearthstone/BepInEx/config" mkdir "F:/Hearthstone/BepInEx/config" >nul
> "%FLAG%" echo 1
echo [完成] 已切到原版逻辑（最多 2 秒后生效，下一轮操作起）
echo        当前值: 1
pause
exit /b 0

:cur
if not exist "F:/Hearthstone/BepInEx/config" mkdir "F:/Hearthstone/BepInEx/config" >nul
> "%FLAG%" echo 0
echo [完成] 已切到当前版（LLM + 规则启发式，最多 2 秒后生效）
echo        当前值: 0
pause
exit /b 0

:status
if exist "%FLAG%" (
  set /p V=<"%FLAG%"
  echo 当前 flag 文件: %FLAG%
  echo.
  echo 提示: 1=原版逻辑  0=当前版
) else (
  echo 未找到 flag 文件，默认按当前版运行。
)
pause
exit /b 0
