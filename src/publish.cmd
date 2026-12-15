@echo off
rem ASCII only on purpose: cmd.exe parses batch files with the system ANSI
rem code page, so non-ASCII text here gets mangled on CJK Windows.
rem
rem Also: always call system tools with an absolute path. When this script is
rem launched from Git Bash, PATH contains Unix utilities that shadow Windows
rem tools (e.g. Unix "find" instead of System32\find.exe) and silently break
rem the checks below.
setlocal
set "SYS=%SystemRoot%\System32"

rem ---- step 1: refuse to publish while the exe is running (file lock) ----
%SYS%\tasklist.exe /FI "IMAGENAME eq DesktopLayoutKeeper.exe" /NH 2>nul | %SYS%\findstr.exe /I /C:"DesktopLayoutKeeper.exe" >nul
if not errorlevel 1 (
    echo [BLOCKED] DesktopLayoutKeeper.exe is still running.
    echo           Publishing would fail on a file lock.
    echo           Exit it from the tray icon, then run this again.
    echo.
    exit /b 1
)

rem ---- step 2: publish, with retries for transient locks (OneDrive, AV) ----
set "ATTEMPT=1"

:try
echo Publishing framework-dependent single-file exe ^(attempt %ATTEMPT%/3^)...
pushd "%~dp0."
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o "%~dp0..\publish" --nologo
set "RC=%ERRORLEVEL%"
popd

if "%RC%"=="0" goto ok
if %ATTEMPT% GEQ 3 goto failed
set /a ATTEMPT+=1
echo.
echo [RETRY] Publish failed, likely a transient file lock. Waiting 2s...
%SYS%\ping.exe -n 3 127.0.0.1 >nul
echo.
goto try

:ok
echo.
echo [OK] %~dp0..\publish\DesktopLayoutKeeper.exe
echo.
pause
exit /b 0

:failed
echo.
echo [FAILED] Publish failed after 3 attempts.
echo          If the exe is open in Explorer preview or held by OneDrive,
echo          close it and try again.
echo.
pause
exit /b 1
