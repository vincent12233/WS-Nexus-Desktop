@echo off
setlocal EnableExtensions DisableDelayedExpansion
chcp 65001 >nul
echo WS Nexus 本机检查
echo 将打开示例并模拟到期提醒，再用临时资料库检查加密、隔离、自动备份与恢复。
echo 不打开已有资料，不需要输入密码。请等待检查窗口自动关闭。
echo.
if not exist "%~dp0Nexus.Windows.exe" goto missing
set "TMP=%TEMP%"
set "WSNEXUS_QA_ONLY=1"
set "RANDOM="
:choose
set "WSNEXUS_CHECK_ID=%RANDOM%%RANDOM%%RANDOM%"
set "name=WS-Nexus-check-%WSNEXUS_CHECK_ID%.txt"
if exist "%TEMP%\%name%" goto choose
set "ERRORLEVEL="
start "" /wait "%~dp0Nexus.Windows.exe" --check-startup
set "result=%errorlevel%"
if not exist "%TEMP%\%name%" goto absent
type "%TEMP%\%name%"
echo.
echo 如需再次查看，按 Win + R 并输入 %%TEMP%%\%name%
if "%result%"=="0" goto done
goto failed
:absent
echo 未生成检查报告。请确认已完整解压，且本机临时目录可写。
if "%result%"=="0" set "result=82"
:failed
echo 检查未完成，返回码 %result%。
if "%result%"=="70" echo 请确认使用 Windows 11 x64 并完整解压，检查 WinUI 和 Windows App SDK 资源。
if "%result%"=="71" echo 请检查 Microsoft Edge WebView2 运行时和本机临时目录的写入权限。
if "%result%"=="72" echo 请检查 SQLCipher 组件 e_sqlcipher.dll 是否完整。
if "%result%"=="73" echo 未收到内嵌页面的首次响应。
if "%result%"=="74" echo 示例工作区未能完成加载或响应。
if "%result%"=="75" echo 请检查临时目录的剩余空间和写入权限。
if "%result%"=="83" echo 无法打开模拟到期提醒并返回示例总览。
if "%result%"=="84" echo 未能生成唯一的定时备份，请检查本机临时目录的空间和写入权限。
if "%result%"=="85" echo 临时备份预览或恢复失败，请暂勿用日常资料库尝试恢复。
if "%result%"=="86" echo 恢复后的临时资料库或回退副本检查未通过。
if "%result%"=="81" echo 临时测试库未能清理，请关闭检查窗口并检查临时目录。
echo 若提前关窗，请重新运行。仍然失败时请保留此提示和系统错误信息，暂不录入资料。
goto done
:missing
echo 未找到 Nexus.Windows.exe。请先解压完整压缩包，再从同一文件夹启动。
set "result=2"
:done
echo.
pause
exit /b %result%
