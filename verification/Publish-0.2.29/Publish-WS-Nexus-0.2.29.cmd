@echo off
setlocal EnableExtensions DisableDelayedExpansion
chcp 65001 >nul
set "ERRORLEVEL="
set "script=%~dp0Publish-WS-Nexus-0.2.29.ps1"
echo WS Nexus 0.2.29 Windows x64 - Sign, verify and publish
if not exist "%script%" goto missing
if not exist "%~dp0PublishTools.ps1" goto missing
set "pwsh=%ProgramW6432%\PowerShell\7\pwsh.exe"
if defined ProgramW6432 if exist "%pwsh%" goto run
set "pwsh=%ProgramFiles%\PowerShell\7\pwsh.exe"
if exist "%pwsh%" goto run
for %%I in (pwsh.exe) do set "pwsh=%%~$PATH:I"
if defined pwsh goto run
echo PowerShell 7.4 or later is required.
set "result=9009"
goto done
:missing
echo Extract all files from the ZIP before running this launcher.
set "result=2"
goto done
:run
"%pwsh%" -NoLogo -NoProfile -File "%script%"
set "result=%ERRORLEVEL%"
if not "%result%"=="0" echo Stopped with exit code %result%. Check the error above.
:done
echo.
pause
endlocal & exit /b %result%
