@echo off
setlocal EnableExtensions DisableDelayedExpansion
chcp 65001 >nul
echo WS Nexus · 回退到上一个版本
echo 请先备份资料，退出所有窗口和托盘中的 WS Nexus。
echo 确认后程序会检查文件并启动临时测试窗口。请等待结果。
if not exist "%~dp0Nexus.Windows.exe" goto missing
if not exist "%~dp0Nexus.files.sha256" goto missing
set "ERRORLEVEL="
start "" /wait "%~dp0Nexus.Windows.exe" --rollback-local
if "%errorlevel%"=="0" exit /b 0
echo 未完成操作。请核对弹窗提示和解压文件，并继续保留原版。
pause
exit /b 1
:missing
echo 请将整个下载包解压到同一文件夹，再打开此文件。
pause
exit /b 2
