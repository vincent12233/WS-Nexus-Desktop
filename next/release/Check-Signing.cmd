@echo off
setlocal EnableExtensions DisableDelayedExpansion
chcp 65001 >nul
echo WS Nexus · 签名条件检查
echo 仅读取本机证书公开信息和工具状态。不会使用私钥、联网或签名。
echo.
set "ERRORLEVEL="
"%~dp0Nexus.Release.exe" readiness
set "result=%errorlevel%"
echo.
if "%result%"=="0" echo 已找到三项条件。正式签名时还要验证信任链和时间戳。
if "%result%"=="1" echo 仍有条件未具备。请只提供缺少的项目名称。
if not "%result%"=="0" if not "%result%"=="1" echo 没有完成条件检查。请在 Windows 签名机上解压整个工具包后重试。
echo 不要上传证书文件、密码或私钥。
pause
exit /b %result%
