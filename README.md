# WledOrchestrator

Runs a set of WLED devices as one logical light installation: LED segments are grouped, each group gets a theme
(wave, daylight, single colour, …) with optional modifiers, and the result is pushed to the devices over WLED's
realtime UDP protocol.

On top of that sits an **ambilight capture server**: a separate process that grabs the screen, averages it into
zones and drives the strip itself, at a fraction of the CPU other capture pipelines use. The orchestrator decides
*which* segments belong to the screen; the capture server decides what they show.

## The projects

| Project | What it is | Tech | Entry point |
|---|---|---|---|
| [`Server/`](Server) | The orchestrator: groups, segments, themes, modifiers, activation, and the bridge to the capture server. Also serves the built web UI. | ASP.NET Core (`net8.0`), NSwag, log4net, ImageSharp | `dotnet run --project Server` → <http://localhost:7778> |
| [`Frontend/`](Frontend) | The web UI: group/segment editor, theme editor with live preview, activation switch. | React, Chakra UI, React Query, Vite | built into `Frontend/dist`, served by `Server` |
| [`AmbilightCaptureServer/`](AmbilightCaptureServer) | Standalone capture server: DXGI Desktop Duplication → zone averaging → WLED UDP, with its own zone editor and live preview. | ASP.NET Core minimal API, Vortice (DXGI/D3D11) | `--source dda` (default), editor on <http://127.0.0.1:7800> |
| [`AmbilightCaptureServerDesktopApp/`](AmbilightCaptureServerDesktopApp) | Tray wrapper so the capture server runs on a desktop (Windows or KDE) without a console window. Owns the server as a child process. | Avalonia 11 (`net8.0-windows` + `net8.0`) | `AmbilightCaptureServerDesktopApp/start_hidden.bat` |
| [`docs/ambilight-capture.md`](docs/ambilight-capture.md) | Design and decision record for the capture server: why DDA, HDR handling, tone mapping, the orchestrator contract, resource budget. | Markdown | — |
| `tools/AmbilightProbe/` | Throwaway DXGI probe from the bring-up phase. **Gitignored**, kept locally only. | .NET console | — |

## How the pieces connect

```
┌──────────────┐   HTTP (7778)   ┌──────────────┐
│  Frontend    │ ──────────────► │    Server    │ ──► WLED devices (UDP 21324)
│  (browser)   │                 │ orchestrator │
└──────────────┘                 └──────┬───────┘
                                        │  PUT /api/sink      (which LEDs, on which device)
                                        │  POST /api/repaint  (after a brightness write)
                                        │  POST /api/stop     (group is no longer screen-driven)
                                        ▼
                                 ┌──────────────────┐
                                 │ Capture server   │ ──► same WLED devices (UDP 21324)
                                 │ screen → zones   │
                                 └──────────────────┘
```

- A group is driven either by a **theme** or by the **capture server** (`source: Theme | Screen`, plus a per-group
  `captureServerUrl`). Switching a group to `Screen` clears its theme, so two writers never own the same LEDs.
- The orchestrator pushes only *data* to the capture server — a host and a list of LED ranges — never images, and
  only when that derivation changes.
- Segments the capture server owns are left completely alone by the orchestrator: not painted, not cleared, and
  their device is never released from realtime mode.

## Getting started

Prerequisites: .NET 8 SDK; Node with `pnpm` for the frontend (a Release build of `Server` runs `pnpm i` and
`pnpm run build` through an MSBuild target).

```powershell
# orchestrator + UI
dotnet build Server -c Release
dotnet run   --project Server          # → http://localhost:7778, API docs at /swagger

# capture server
dotnet build AmbilightCaptureServer -c Release
.\AmbilightCaptureServer\bin\Release\net8.0\AmbilightCaptureServer.exe   # → http://127.0.0.1:7800

# optional: the same server behind a tray icon
dotnet build AmbilightCaptureServerDesktopApp -c Release
.\AmbilightCaptureServerDesktopApp\start_hidden.bat
```

Then, in the UI, set a group's source to **Capture Server**, give it the capture server's URL, and pick the LED
segments that belong to it. The capture server logs the pushed target within a few seconds.

Helper scripts: `start_service.sh` runs the orchestrator; `commands.sh` regenerates the typed API client
(`Frontend/src/generated/api.ts`) from the running server's Swagger document.

## Ports and configuration

| | Port | Config | Notes |
|---|---|---|---|
| Orchestrator | `7778` (HTTP, all interfaces) | `config.json` next to `Server.dll`; log in `log.txt` | Groups, segments, themes, per-group source and capture-server URL, `activated` |
| Capture server | `7800` (editor + API) | `settings.json` (output, colour, black bars) and `zones.json` (zone layout) next to its exe | `PUT /api/sink` from the orchestrator overrides the configured output |
| WLED devices | `21324/udp` | — | WLED realtime (DNRGB) protocol, used by both writers |

`zones.json` records `ledCount` — how many LEDs the layout was authored for — so a layout that leaves the ends
dark keeps them dark; a longer strip stretches the whole layout instead.

## Measured behaviour of the capture server

4K HDR desktop (3840×2160, scRGB float surface), 80 zones, 30 fps: **~3.5 ms per frame**, about **1.6 % of one
core** in total, and it idles to nearly nothing when the screen does not change (frames are only processed when
the compositor produces a new one). For comparison, Hyperion.ng's capture cost ~7 % on the same machine.

Also in place: tone mapping from the HDR surface with a configurable SDR-white reference (the exposure knob),
HSV colour correction, opt-in black-bar detection that clips zones to the picture, and **Night Light awareness** -
Windows tints the display after the compositor, so the capture never contains it and the same white-point
adaptation is applied to the zone colours instead (read from the CloudStore registry, re-read every 5 s).

## Known gaps

- **Wayland capture is not implemented.** `--source` supports `dda`, `gdi` and `synthetic`; on KDE the tray app
  runs but capture falls back to `synthetic` until an xdg-desktop-portal + PipeWire backend exists.
- The capture server self-heals the common Windows freeze (Desktop Duplication ending on a mode change, HDR
  toggle, display sleep or driver reset): it re-acquires the duplication, or rebuilds the device, and logs a
  `[recover]` line. `POST /api/source/recover` forces the same path by hand.
- One capture server can drive several WLED devices - one output each, every output mirroring the same picture
  resampled to its own length - but there is no per-zone routing across devices.
- Zones are rectangles: dragged in the editor, or generated as a ring. No polygons, masks or per-zone curves.

## Repository notes

- `bin/`, `obj/` and `tools/` are gitignored; `zones.json` and `settings.json` therefore live
  under `bin/` and are not tracked.
- `WledOrchestrator.sln` contains `Server`; the capture server and its tray wrapper build as their own projects.
- The Nix files (`flake.nix`, `shell.nix`) describe the dev environment used on the Linux hosts.
- The capture projects' folders may carry an explicit integrity label, and the two symptoms pull in opposite
  directions: a build from Low-integrity tooling fails with *access denied* on Medium files, while the desktop app's
  tray icon only appears when the app runs at **Medium** (Explorer ignores lower-integrity notifications).
  `.\reset-permissions.ps1` repairs inherited permissions and unblocks files while keeping the labels; add `-Low`
  when sandboxed tooling has to write there.
