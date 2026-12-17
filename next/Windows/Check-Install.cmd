@echo off
setlocal EnableExtensions DisableDelayedExpansion
chcp 65001 >nul
echo WS Nexus · 隔离安装验收
echo 请先退出所有 WS Nexus 窗口和托盘。请勿关闭自动打开的检查窗口。
echo 验收在临时目录内进行，检查安装、损坏拦截、同版切换、回退和备份恢复。
echo 正常安装目录、开始菜单和日常资料库不参与检查。
if not exist "%~dp0Nexus.Windows.exe" goto missing
if not exist "%~dp0Nexus.files.sha256" goto missing
set "TMP=%TEMP%"
set "WSNEXUS_QA_ONLY=1"
set "RANDOM="
:choose
set "WSNEXUS_CHECK_ID=%RANDOM%%RANDOM%%RANDOM%"
set "name=WS-Nexus-install-%WSNEXUS_CHECK_ID%.json"
if exist "%TEMP%\%name%" goto choose
set "ERRORLEVEL="
start "" /wait "%~dp0Nexus.Windows.exe" --check-install
set "result=%errorlevel%"
if not exist "%TEMP%\%name%" goto absent
type "%TEMP%\%name%"
echo.
echo 验收报告在 %%TEMP%%\%name%
if not "%result%"=="0" goto failed
echo 隔离安装验收通过。本次没有安装到日常目录。
goto done
:missing
echo 请把整个压缩包完整解压到新文件夹后再试。
set "result=2"
goto done
:absent
echo 未生成验收报告。请确认临时目录可写，安装包已完整解压。
if "%result%"=="0" set "result=82"
:failed
echo 未通过验收，返回码 %result%。请保留报告，先不要录入日常资料。
echo 请检查 Windows 11 x64 版本、WebView2 运行时、剩余空间，退出其他 WS Nexus 后重试。
:done
pause
exit /b %result%
