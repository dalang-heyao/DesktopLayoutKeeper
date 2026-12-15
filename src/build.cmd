@echo off
rem ASCII only on purpose: cmd.exe parses batch files with the system ANSI
rem code page, so non-ASCII text here gets mangled on CJK Windows.
setlocal
echo ============================================
echo   Desktop Layout Keeper - Build
echo ============================================
echo.

pushd "%~dp0."
dotnet build -c Release --nologo
set "RC=%ERRORLEVEL%"
popd

if not "%RC%"=="0" (
    echo.
    echo [FAILED] Build failed. See messages above.
    pause
    exit /b 1
)

echo.
echo [OK] Output:
echo    %~dp0bin\Release\net8.0-windows\DesktopLayoutKeeper.exe
echo.
pause
