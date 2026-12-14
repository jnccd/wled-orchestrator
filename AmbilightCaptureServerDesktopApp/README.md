# AmbilightCaptureServerDesktopApp

A tray wrapper for [`AmbilightCaptureServer`](../AmbilightCaptureServer), so the capture server can run on a GUI
machine (Windows or KDE/Wayland) without a console window sitting in the taskbar.

Same architecture as `D:\Git\remote-control\DesktopApp`: the wrapper is an Avalonia app that owns the server as a
child process. It is a thin shell - it starts the server, forwards its output, and exposes it through a tray icon.
Nothing about capture, zones or colours lives here.

## What it does

- **Starts the server at launch** and stops it on exit (also on `SIGTERM`/`SIGINT`/`SIGHUP`/`SIGQUIT`, so a logout
  does not orphan the server holding the port). On an orderly exit it asks the server to shut down
  (`POST /api/shutdown`) before anything else, which makes the server send one black frame to the strip - a forced
  kill would leave WLED frozen on the last captured colour.
- **No window at startup.** The window is an on-demand log view; closing or minimizing it hides to the tray.
- **Tray menu:** Show log, Open editor, Restart server, Quit. The tooltip shows the URL and whether the server is
  running.
- **Forwards its own arguments to the server**, so the wrapper is configured the same way the server is:

  ```
  ambilight-capture-desktop --port 7801 --source dda --wled-host 192.168.188.48
  ```

- **Single instance.** A second launch does not start a second server (it could only die on the port clash); it
  asks the running copy to show its log window.

## Running it

```powershell
dotnet build AmbilightCaptureServerDesktopApp -c Release
```

Then:

| file | behaviour |
|---|---|
| `start_hidden.bat` | **the autostart one**: launches detached from a hidden PowerShell host and exits, so nothing appears but the tray icon. Equivalent to remote-control's `MediaRemote.bat`. |
| `start_console.bat` | keeps a console attached, so the capture server's log is visible. Use this when something is wrong. |

Arguments are forwarded to the capture server, e.g. `start_hidden.bat --port 7801 --source dda`.

Quit the app from the tray before rebuilding: Windows locks the files of a running process, so `dotnet build`
cannot replace them while an instance is up.

## Autostart

Put a shortcut to `start_hidden.bat` in `shell:startup` (`Win+R` → `shell:startup`). On KDE, an
`~/.config/autostart/*.desktop` entry with `Exec=/path/to/ambilight-capture-desktop`.

## Two target frameworks (why)

`dotnet build` produces both:

- **net8.0-windows** is what Windows runs, and what the launchers pick. The tray is WinForms' `NotifyIcon`, fed
  from a real `.ico` (`Assets/icon.ico`, 16/32/48/256 px).
- **net8.0** is the Linux build and keeps Avalonia's `TrayIcon` (AppIndicator on KDE).

Exactly one tray exists per platform, created in code rather than declared in `App.axaml`.

## Troubleshooting: no tray icon

If the tray icon does not appear, check these in order - the first one cost a long debugging session:

1. **File permissions / integrity label on the app folder.** A folder or executable carrying an explicit integrity
   label (for example after `icacls <dir> /setintegritylevel "(OI)(CI)M" /T`) can stop the notification icon from
   appearing, with no error anywhere. Reset it to the inherited label and unblock the files:

   ```powershell
   icacls . /reset /T /C /Q
   Get-ChildItem -Path . -Recurse | Unblock-File
   ```

2. **Windows 11 hides new icons.** Click the `^` chevron next to the clock, or enable the app under Settings →
   Personalisation → Taskbar → *Other system tray icons*.

3. **No tray needed:** run `start_hidden.bat` again. The second copy sees the running instance, asks it to show its
   log window and exits - so the window (Open editor / Restart server / Clear log) is always reachable.

## Environment

| variable | purpose |
|---|---|
| `AMBILLIGHT_CAPTURE_SERVER` | path to the server binary |
| `AMBILLIGHT_CAPTURE_PORT` | port for "Open editor" when `--port` is not passed (default 7800) |

## Notes

- `OutputType` is `Exe`, matching remote-control's `DesktopApp`: the wrapper echoes every server line to its own
  stdout. No window is visible in practice, because the launchers start it from a hidden PowerShell host that it
  inherits.
- Avalonia telemetry is off in the csproj (`AvaloniaTelemetryOptOut`): its build task otherwise writes to
  `%LOCALAPPDATA%` and fails the build in restricted shells.
- The wrapper runs the server with the **server's** directory as working directory, so `settings.json` and
  `zones.json` are the same files a manual launch from that folder would use.
- Wayland note: the capture server has no Wayland backend yet (`--source` supports `dda`/`gdi`/`synthetic`), so on
  KDE the wrapper runs but capture falls back to `synthetic` until that backend exists.
