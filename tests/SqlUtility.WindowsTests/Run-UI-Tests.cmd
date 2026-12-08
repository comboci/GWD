@echo off
setlocal EnableExtensions DisableDelayedExpansion
set "testRoot=%~dp0app"
if not exist "%testRoot%\SqlUtility.WindowsTests.exe" set "testRoot=%~dp0."
set "testExe=%testRoot%\SqlUtility.WindowsTests.exe"
if not exist "%testExe%" (
    echo Extract the complete Windows review package before running this file.
    pause
    exit /b 2
)

set "reports=%~dp0Runtime-Reviews"
if not exist "%reports%\." mkdir "%reports%" 2>nul
if not exist "%reports%\." set "reports=%TEMP%"
:newReport
set "report=%reports%\GWD-UI-%RANDOM%-%RANDOM%.txt"
if exist "%report%" goto newReport
> "%report%" echo GWD SQL and IIS utility runtime review
if errorlevel 1 (
    echo Unable to write the review report to "%reports%".
    pause
    exit /b 2
)
>> "%report%" echo Started %DATE% %TIME%
ver >> "%report%"
if exist "%testRoot%\deployment-manager.version.json" type "%testRoot%\deployment-manager.version.json" >> "%report%"

set "failures=0"
call :suite "Portable checks" --portable
call :suite "SQL workspace"
call :suite "IIS workspace" --iis
call :suite "Workspace readiness" --utility-status
call :suite "Current session log" --session-log
call :suite "Source identity" --source-identity
>> "%report%" echo.
>> "%report%" echo Finished %DATE% %TIME% - %failures% failed suite(s).
echo Report: "%report%"
start "" notepad.exe "%report%"
if not "%failures%"=="0" exit /b 1
exit /b 0

:suite
echo Checking %~1...
>> "%report%" echo.
>> "%report%" echo === %~1 ===
"%testExe%" %2 >> "%report%" 2>&1
set "result=%ERRORLEVEL%"
if not "%result%"=="0" set /a failures+=1 >nul
>> "%report%" echo %~1 exit code %result%
exit /b 0
