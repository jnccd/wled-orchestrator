@echo off
rem Start the tray app with its console visible, so the capture server's log is readable here.
rem
rem The app is a console program (OutputType=Exe, like remote-control's desktop app), so its output lands in this
rem window directly - the way to see the log without opening the tray's "Show log".
rem `start /wait` is what keeps this window open: cmd does not wait for a GUI-subsystem program, and this one
rem creates a window of its own.
setlocal

rem Two target frameworks are built: net8.0-windows carries the WinForms tray, net8.0 is the Linux build.
set "EXE=%~dp0bin\Release\net8.0-windows\ambilight-capture-desktop.exe"
if not exist "%EXE%" set "EXE=%~dp0bin\Release\net8.0\ambilight-capture-desktop.exe"
if not exist "%EXE%" (
    echo %~nx0: "%EXE%" not found - build it first:
    echo     dotnet build AmbilightCaptureServerDesktopApp -c Release
    timeout /t 15 >nul
    exit /b 1
)

start /wait "" "%EXE%" %*

rem Keep the window up long enough to read anything the app printed on the way out.
if not "%ERRORLEVEL%"=="0" (
    echo.
    echo exited with code %ERRORLEVEL%.
    timeout /t 15 >nul
)

exit /b %ERRORLEVEL%
