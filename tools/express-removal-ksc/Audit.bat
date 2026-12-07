@echo off
setlocal
cd /d "%~dp0" || exit /b 4
if exist Audit.result del /q Audit.result
if exist Audit.result exit /b 4
set "PSBIN=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"
if exist "%SystemRoot%\Sysnative\WindowsPowerShell\v1.0\powershell.exe" set "PSBIN=%SystemRoot%\Sysnative\WindowsPowerShell\v1.0\powershell.exe"
"%PSBIN%" -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "%~dp0Remove-Express.ps1" -Context Machine
set "RC=%ERRORLEVEL%"
if not "%RC%"=="0" if not "%RC%"=="2" if not "%RC%"=="3" echo PowerShell startup or package failure ^(exit %RC%^). Check script dependencies, signature and effective Group Policy, AppLocker or WDAC.
if not "%RC%"=="0" if not "%RC%"=="2" if not "%RC%"=="3" set "RC=4"
(echo [ResponseResult]
echo ResultCode=%RC%) > Audit.result
"%SystemRoot%\System32\findstr.exe" /x /c:"ResultCode=%RC%" Audit.result >nul || exit /b 4
exit /b %RC%
