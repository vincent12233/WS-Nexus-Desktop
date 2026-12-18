@echo off
setlocal EnableExtensions DisableDelayedExpansion
chcp 65001 >nul
set "ERRORLEVEL="
set "script=%~dp0Publish-WS-Nexus-0.2.29.ps1"
echo WS Nexus v0.2.29 Windows x64 正式发布
echo 本工具将在原签名电脑上签名、打包并验收，验收通过后将提交 GitHub 正式发布。
echo 请先将整个 ZIP 解压到新文件夹，在解压目录中运行本工具。
echo.
if not exist "%script%" goto missing
set "pwsh=%ProgramW6432%\PowerShell\7\pwsh.exe"
if defined ProgramW6432 if exist "%pwsh%" goto run
set "pwsh=%ProgramFiles%\PowerShell\7\pwsh.exe"
if exist "%pwsh%" goto run
for %%I in (pwsh.exe) do set "pwsh=%%~$PATH:I"
if defined pwsh goto run
echo 未找到 PowerShell 7。请安装 PowerShell 7.4 或更高版本后重新打开本工具。
set "result=9009"
goto done

:missing
echo 缺少 Publish-WS-Nexus-0.2.29.ps1。请完整解压 ZIP，确保 .cmd 和 .ps1 在同一目录。
set "result=2"
goto done

:run
"%pwsh%" -NoLogo -NoProfile -File "%script%"
set "result=%ERRORLEVEL%"
echo.
if "%result%"=="0" (
    echo 发布脚本已完成，请查看上方的发布结果。
) else (
    echo 发布脚本未正常完成，退出码 %result%。请查看上方错误并核对 GitHub 发布状态，避免重复提交。
)

:done
echo.
pause
endlocal & exit /b %result%
