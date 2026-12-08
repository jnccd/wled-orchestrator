@echo off
rem Local launcher - start the Ambilight Capture tray app with no window at all.
rem
rem Same behaviour as remote-control's MediaRemote.bat: put a shortcut to this file in shell:startup (or a
rem .desktop file on KDE) and the only thing you ever see is the tray icon.
rem
rem Why a hidden PowerShell host instead of just `start "" ambilight-capture-desktop.exe`: the app is a console
rem program, and *this .bat* is run by cmd.exe, so an ordinary launch gives it a console window that stays for the
rem process lifetime. The hidden host below is the console it inherits, so nothing is drawn at all.
rem
rem Logs: the tray icon's "Show log", or start_console.bat for a window with the server output.
rem
rem Options for the capture server are forwarded: put them after the file name, e.g.
rem     start_hidden.bat --port 7801 --source dda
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

set "HOST=powershell -NoLogo -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -Command"

if "%~1"=="" (
    start "" /min %HOST% "Start-Process -FilePath '%EXE%' -WindowStyle Hidden"
) else (
    start "" /min %HOST% "Start-Process -FilePath '%EXE%' -ArgumentList '%*' -WindowStyle Hidden"
)

exit /b 0
