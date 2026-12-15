# AmbilightCaptureServer

A small, dependency-free capture service that turns screen regions into WLED colours.

It is the counterpart to the orchestrator: the orchestrator decides *which LEDs show what* and owns all WLED
writes; this service owns the screen and answers "what is the current colour of these zones". It can also send
the colours to WLED itself (`--sink wled`), for running it standalone.

Design rationale, measurements and the full plan are in [docs/ambilight-capture.md](../docs/ambilight-capture.md).

## What it does today

| Piece | State |
|---|---|
| Zone model (normalised rects + inset) | working |
| Zone averaging + HDR tone mapping | working |
| Per-frame encoding detection (the flicker mitigation) | working |
| HTTP API (`health`, `zones`, `colors`, `colors.bin`) | working |
| WLED UDP sink (DNRGB, `bri` pinned once) | working |
| Synthetic source | working, 30 fps, 84 zones |
| GDI source (zone blits) | **working** - real pixels, 3840x2160, SDR |
| **DXGI DDA source (Vortice)** | **working** - 30 fps, 0.75 % CPU, the efficient path |
| Wayland source | not started |

## First test against a real strip

No config file needed - `--layout ring` generates a perimeter layout for N LEDs:

```powershell
.\AmbilightCaptureServer\bin\Release\net8.0\AmbilightCaptureServer.exe --layout ring --wled-leds 84 --sink wled --wled-host 192.168.1.20 --wled-start 0
```

`--wled-start`/`--wled-leds` address the LED range on that controller; `--ring-band 0.06` sets the band depth
(fraction of the screen edge that each zone samples). Brightness is pinned to max once at start and never
written again, so WLED stays in live mode and the picture does not flicker.

Use `--selftest 5` instead of the HTTP host to see frame rate and zone colours in the terminal.

## Run


```powershell
dotnet build AmbilightCaptureServer -c Release
.\AmbilightCaptureServer\bin\Release\net8.0\AmbilightCaptureServer.exe --zones AmbilightCaptureServer\zones.example.json
```

Then:

```powershell
curl http://127.0.0.1:7800/api/health
curl http://127.0.0.1:7800/api/colors        # JSON, for humans
curl http://127.0.0.1:7800/api/colors.bin    # 4 byte seq + N*3 bytes, for the orchestrator
curl http://127.0.0.1:7800/api/ledframe      # the frame sent to the strip: one [r,g,b] per layout LED
```

Push a new zone table:

```powershell
curl -X PUT http://127.0.0.1:7800/api/zones -H "Content-Type: application/json" -d "@zones.json"
```

Drive a strip directly:

```powershell
... --sink wled --wled-host 192.168.1.20 --wled-start 0 --wled-leds 84
```

## Test without the web host

`--selftest <seconds>` runs the capture loop in-process and prints one line per second. This is the fastest way
to measure the pipeline and the only way to try a capture backend where binding a socket is not possible.

```powershell
.\AmbilightCaptureServer\bin\Release\net8.0\AmbilightCaptureServer.exe --zones AmbilightCaptureServer\zones.example.json --selftest 5
```

Output:

```
   t(s)  frame  read  skip  enc      fps   zone[0]            zone[mid]
  --------------------------------------------------------------------------------
     1.0     31    31     0  encoded  30.1   20,15,20           20,20,49
```

`skip` counts frames the source rejected - for DDA that is pointer-only frames, which is the flicker fix.

## The HDR flicker

On an HDR desktop the same picture can arrive through two different composition paths and therefore in two
different encodings: linear light (scRGB float) or display-referred sRGB. Interpreting one as the other is a
global brightness/saturation shift - the "two brightness states" flicker.

Two independent mitigations, both active:

1. **Drop frames that carry no new desktop image** (`LastPresentTime == 0`, i.e. pointer-only updates) before
   they reach the averager. This is the documented contract and the exact population upstream fixed in
   [hyperion #2002](https://github.com/hyperion-project/hyperion.ng/issues/2002).
2. **Classify each remaining frame** by its shadow floor: an sRGB-encoded composition has lifted blacks, a
   linear one does not. Two thresholds plus a three-frame streak give hysteresis, so a fade to black cannot
   flip it. The classification selects whether zone averages are linearised before tone mapping.

## Cost model

Per frame, and deliberately independent of screen resolution:

- one `AcquireNextFrame`, one copy per zone (capped at 64x64 px), one `Map`, one `Unmap`, one `ReleaseFrame`;
- per pixel: three adds. No transfer function is applied per pixel - linear sources are averaged in linear
  light and tone mapped once per zone through a 2048 entry LUT; display-referred sources are averaged as stored;
- one UDP datagram per frame (84 LEDs = 256 bytes);
- zero allocations in the loop.

Measured, 1920x1080, 84 zones (12 logical cores):

| source | CPU of one core | task manager | fps | ms/frame |
|---|---|---|---|---|
| **dda** | **9.0 %** | **0.75 %** | 30.5 | 2.5 |
| gdi | 31.9 % | 2.66 % | 16.7 | 67.0 |

DDA is the default-worthy path: the per-zone copies are GPU operations, so its cost does not scale with screen
size. GDI is kept as a fallback for sessions where the duplicator is unavailable or blocked; it pays one full
composition per frame, which is its floor.

### Why one blit, not one per zone

`--blit-bench` shows it directly: a **1x1 pixel** screen blit costs the same as a 64x64 one, about one composition
frame (~17 ms). Screen readback synchronises with the compositor per *call*, not per pixel, so slicing the screen
into 84 small blits costs 84 compositions and the loop runs at ~1 fps. One full-screen blit per frame is the only
viable GDI shape - and it is already about half of Hyperion's Qt grabber, because it runs at 30 Hz instead of 60.

The cost of GDI is therefore one full-frame read per frame, which floors it at a few percent of one core. Getting
to "negligible" needs GPU capture (DDA/WGC), where the per-zone copies happen on the GPU and the only CPU readback
is one small `Map` - that backend is written but currently blocked on a `Map` interop failure.

## Options

| Flag | Default | Meaning |
|---|---|---|
| `--source` | `synthetic` | `synthetic`, `gdi` (real screen, SDR) or `dda` |
| `--layout` | `none` | `ring` generates a perimeter layout from `--wled-leds` |
| `--ring-band` | 0.06 | depth of each ring zone, as a fraction of the screen edge |
| `--tile` | 64 | max pixels per side copied per zone |
| `--display` | 0 | output index for `dda` |
| `--fps` | 30 | capture rate |
| `--host` / `--port` | `127.0.0.1` / 7779 | listen address (loopback by default) |
| `--zones` | - | zone table to load at start |
| `--sink` | `none` | `none` or `wled` |
| `--wled-host` / `--wled-port` | - / 21324 | WLED device; `bri` is pinned to max once at start |
| `--wled-start` / `--wled-leds` | 0 / 84 | LED range the zones map onto |
| `--selftest` | 0 | run N seconds in-process, no web host |
| `--scan-map` | off | diagnostic: probe context slots for D3D11 `Map` (can fault) |

## The layout LED count

`zones.json` records `ledCount`: how many LEDs the layout was authored for. That is what makes dark ends possible -
zones for LEDs 2..81 of an 84 LED strip leave 0, 1, 82 and 83 black, because the pattern is exactly that long and is
handed 1:1 to a strip of the same length. Without it the length could only be inferred from the highest zone index,
which stretched the picture over the LEDs the layout leaves dark.

A strip longer than `ledCount` still works: the pattern is resampled up to the segment's length (and down for a
shorter one), so the whole layout stretches into whatever the output drives.

The editor records `ledCount` when you generate a ring (the ring panel's **LEDs** field). Older `zones.json` files
without it keep the old inference until the layout is regenerated or the field is added by hand.

## Night light

Windows tints the display *after* the compositor, so a capture never contains it: screenshots are "correct",
an ambilight is not, because the strip is a physical light source and the screen in front of you is warm.

The server reads the current state from Windows (CloudStore, Bond CompactBinary blobs: the settings hold the
colour temperature 1200–6500 K, the state holds whether it is on) and applies the same white-point adaptation to
the zone colours. There is no separate strength in Windows — the Settings app's strength slider *is* the
temperature, linear from 6500 K (0 %) to 1200 K (100 %).

```powershell
# follow Windows (default)
AmbilightCaptureServer.exe

# force a temperature regardless of Windows, e.g. to see the effect at any time of day
AmbilightCaptureServer.exe --night-light on --night-light-kelvin 2525

# ignore it entirely
AmbilightCaptureServer.exe --night-light off
```

`--night-light-strength 0..100` blends the tint toward identity: 100 is the full adaptation to the display's
white point (what the screen physically does), lower it if the strip looks warmer than the screen to your eye.

The editor has a  matching panel, and `GET /api/nightlight` reports what Windows says plus the gains in use:

```json
{ "available": true, "on": false, "kelvin": 2525, "detail": "schedule on, 22:00-07:00, 2525 K",
  "mode": "auto", "strength": 100, "gains": { "red": 1, "green": 1, "blue": 1 } }
```

The state is re-read every 5 s, which is how a schedule turning on at 22:00 takes effect without a restart.
Cost is a 3x256 lookup table rebuilt only when the state changes, so three lookups per zone while it is on.

Limits: only Windows has a reader for this. macOS Night Shift and Linux (redshift/gammastep) are not implemented;
on those platforms `--night-light auto` reports "unavailable" and does nothing. The tint is applied to the LED
colours only, not to the editor preview, which keeps showing the untinted screen.
## Zone table

```json
{
  "source": "group:Nothingburger",
  "zones": [
    { "id": "top-0", "x": 0.0, "y": 0.0, "width": 0.033, "height": 0.06 },
    { "id": "top-1", "x": 0.033, "y": 0.0, "width": 0.033, "height": 0.06 }
  ]
}
```

Coordinates are normalised to the captured surface. `inset` (0..1) shrinks a zone before sampling, to keep the
bezel, the cursor and letterbox edges out of the average. `zones.example.json` is an 84 LED perimeter ring.

## Self-healing capture

Desktop Duplication ends on events that are normal on a desktop: a display mode change, an HDR toggle, a
fullscreen transition, the display sleeping, a driver reset. Every call then returns `DXGI_ERROR_ACCESS_LOST` and
a capture loop that ignores it simply freezes - which looks exactly like "the LEDs stopped updating and only a
restart helps".

The DDA backend treats those HRESULTs (`ACCESS_LOST`, `DEVICE_REMOVED`, `DEVICE_RESET`, `INVALID_CALL`) as
"rebuild me", and the pipeline watches for it: 45 consecutive frames that reported an *error* trigger a recovery,
at most every 10 s. `DXGI_ERROR_WAIT_TIMEOUT` — "nothing was presented within the acquire window" — is classified
as **not** an error: it is the normal answer on an idle desktop, and counting it made the watchdog rebuild the
duplication on a timer forever. Recovery is
two-level and cheap - re-acquire the duplication first (device and output are usually fine), only then rebuild the
device and output. Each one logs a `[recover] ...` line to stderr, which the tray app's log window shows.

`GET /api/health` reports `recoveries` and `captureError` so a freeze leaves a trace. For a frozen strip the same
path is available by hand, without restarting the process:

```powershell
curl -X POST http://127.0.0.1:7800/api/source/recover
```
## GPU memory

Task Manager attributes far more "dedicated GPU memory" to this process than it allocates, which is worth knowing
before chasing it. Measured on a 4K HDR desktop with 80 zones (Windows `GPU Process Memory` counters, per PID):

| | MB |
|---|---|
| dedicated usage | 284 |
| local usage | 93 |
| shared / non-local | 3.5 |

The breakdown:

| what | size | ours to free? |
|---|---|---|
| zone-tile staging texture | ~2.5 MB at 64 px cells; **now ~12 MB** for a 4K ring (zones are ~128x130 px and now copied whole) | yes, scales with the zone size, capped at 24 MB |
| editor preview staging | ~16 MB (was 66) | **freed 20 s after the editor stops polling** |
| the duplicated desktop surface(s) held by the compositor on our behalf | 2-3 x 66 MB | **no** - Desktop Duplication is a borrowed 4K FP16 frame, several buffered |
| driver/D3D device overhead | ~20 MB | no |

So of the ~284 MB, only a few MB are our own; the duplicated surface is inherent to capturing a 4K HDR desktop at
all (8-bit would halve it, and is exactly the fidelity this project exists to keep). Two things were done about the
part we control:

- the preview copies only **every 4th row** of the frame (a 960 px preview cannot show more), so its staging
  texture is 16 MB instead of 66, and the copy touches a quarter of the pixels;
- that staging texture is **released after 20 s** without a preview request, so closing the editor tab gives the
  memory back.

`GET /api/vram` reports it, so the numbers can be checked rather than guessed:

```json
{ "usageMb": 71.0, "budgetMb": 7256.0, "ownTexturesMb": 18.4,
  "zoneTilesMb": 2.5, "previewMb": 15.8 }
```

`usageMb` is DXGI's accounting for this process; the gap to the duplicate surface is exactly the compositor's frame.

### Asking for a 10-bit surface instead of FP16

`--surface 10bit` requests `R10G10B10A2_UNorm` first (falling back to FP16, then BGRA8). On a 4K HDR desktop the
compositor can hand over the composition as 10-bit PQ instead of 16-bit float scRGB - **half the bytes per pixel**
(33 MB per frame instead of 66), which halves the largest allocation attributed to this process. It is opt-in
because it depends on the driver: if the format is not offered, the request falls through to FP16 and nothing
changes.

Both decode correctly, which is the point: FP16 is linear light, and 10-bit on a PQ output is decoded through the
ST.2084 EOTF (`--transfer pq` does the same thing by hand). Fidelity is not the trade - 1024 levels per channel is
far beyond what 8-bit LED output resolves - whereas the 8-bit surface Windows offers is *not* equivalent: DWM hands
that one over after its own tone mapping, which is what looked washed out earlier.

`GET /api/health` reports the surface that actually arrived (`format`), so the effect is checkable:

```powershell
AmbilightCaptureServer.exe --surface 10bit
curl http://127.0.0.1:7800/api/health   # "format": "Rgb10a2"
curl http://127.0.0.1:7800/api/vram     # dedicated usage should be ~half of the FP16 run
```

## Process memory (RAM)

Task Manager's Memory column is private working set, and 166 MB was most of it accounted for by two things that had
no business being that big:

| what | before | now |
|---|---|---|
| GDI buffer for the editor preview / black-bar grid | a full-screen DIB: **33 MB** at 4K, held for the process lifetime | allocated at the size it is asked for: ~2 MB for a 960 px preview, ~0.2 MB for the 320 px luma grid |
| GC | server GC (a heap per core) | workstation GC, which measured **~22 MB less** private memory |
| everything else | ASP.NET Core + Kestrel + the D3D11 device and duplication bookkeeping | unchanged |

Measured with `--source dda` (private memory, which is what Task Manager shows):

| state | before | now |
|---|---|---|
| idle | 121.6 MB | **57.7 MB** |
| editor preview polled once a second | ~122 MB | **66.6 MB** |

For comparison the same build with `--source synthetic` sits at **19.5 MB**, so ~38 MB of the DDA figure is the
D3D11 device plus Desktop Duplication's own bookkeeping - inherent to the capture path, not allocation we control.

`GET /api/vram` covers the GPU side (the preview staging texture is released 20 s after the editor stops asking).

## Shutdown blanks the strip

The last thing the capture server does on an orderly exit is send **one black frame** over the same realtime
channel, so the strip goes dark instead of freezing on whatever the last captured picture was. It is not
followed by a live-mode release: that would make WLED immediately show its own content again, undoing the blank.
Staying in live mode holds the strip black until the DNRGB realtime timeout (255 s) expires.

It happens on every graceful path:

- `POST /api/shutdown` - stops the capture loop, **then** blanks the strip and stops the host (what the tray app's
  Quit uses),
- host stop / Ctrl+C / `SIGTERM` (the host lifetime trigger),
- `CapturePipeline.Dispose()` as a backstop.

The order is the whole point: blanking while the capture loop is still running looks like black for a few
milliseconds and then the last picture again, because the loop keeps sending frames. `BlankOnExit()` therefore
clears the running flag, joins the loop, and only then sends the black frame - so it is the last thing on the wire.

A force kill (Task Manager, `SIGKILL`) cannot run any of this - WLED then keeps the last frame until its realtime
timeout. `POST /api/stop` still blanks **and** swaps the sink out, which is what the orchestrator uses when a group
stops being screen-driven.

## Zone sampling and graphics quality

Every quality level samples a grid **spread evenly over each zone**; they differ in how much of the zone is read.
Select it in the editor under **Graphics → Sampling quality** (persisted as `quality` in `settings.json`, changeable
at runtime with `PUT /api/quality`). It is applied on the next frame - **no restart needed**.

| quality | per zone | coverage of a 507x97 zone | staging (80-zone 4K ring) | typical frame time* |
|---|---|---|---|---|
| `low` | up to 2x2 patches of 16 px | 2.5% | 0.8 MB | ~5 ms |
| `medium` | up to 2x2 patches of 32 px | 10% | 2.5 MB | ~5 ms |
| `high` (default) | up to 2x2 patches of 64 px | 30% | 8.1 MB | ~12 ms |
| `max` | **one patch = the whole zone**, every pixel | 100% | 27.3 MB | ~29 ms |

*measured on the sandbox machine, 80 zones; your hardware will differ.

- **max** is the exact average of the zone (the "one area, one big patch" behaviour).
- **high/medium/low** copy 64/32/16 px patches centred in the zone's quarters, so every part of the zone still
  contributes while far fewer pixels are read and mapped each frame.
- **Staging** is shelf-packed (each zone gets exactly its own cell size) with a 32 MB budget; if a layout exceeds it
  the patch size halves (and `max` falls back to a spread grid).

This replaced a fixed 64 px tile per zone, which centre-cropped every zone to 64x64 px - a 507x97 zone only ever
sampled its middle 64x64, which is why a window edge crossing that crop flipped an LED between full blue and full
yellow.

What is sampled is visible two ways:

```
[zones] quality high: 64 px patches, up to 2x2 per zone, staging 1024x1032 (8.1 MB)
GET /api/quality          # current level + available levels
GET /api/zone-sampling    # per zone: pixel rect, grid, patch size, coverage, whole
```

A caveat that is geometry, not sampling: when the thing moving across the screen is **larger than the zone**, the
zone goes from uncovered to fully covered in one step, so a 500 px tall window crossing a 97 px tall zone looks
binary. The LED is the average over its zone - to get a soft transition, the zone has to be large relative to the
object.

## Averaging is in display space

The average for a zone is taken on **tone-mapped, sRGB-encoded values**, not on linear light. Linear-light
averaging is the physically correct thing to do with radiance, but it lets a bright area dominate a dark one well
beyond its share: 10% of a bright yellow window over 90% dark teal averages to roughly a third of the way to
yellow after sRGB encoding - the colour appears to chase a log curve as the window enters the zone. Averaging the
encoded values makes the colour move in proportion to the covered fraction: a true visual average.

`GET /api/avgtest?f=0.1` exercises it on a synthetic tile (fraction `f` bright yellow, the rest dark teal, in
scRGB FP16) and reports the RGB the pipeline will send next to the expected linear blend:

```
f=0     result=(0,89,89)      expected=(0,89,89)
f=0.1   result=(23,103,83)    expected=(26,104,83)
f=0.25  result=(62,126,73)    expected=(64,126,73)
f=0.5   result=(125,164,57)   expected=(128,163,58)
f=0.75  result=(188,202,41)   expected=(191,200,42)
```

The small shortfall at high coverage is the highlight tone-map knee, not averaging.

## Known limitations

- **DDA needs the duplicator.** Hyperion or OBS display capture can hold it first; run them with a non-duplication
  backend (Qt/WGC) or close them. One duplicator per output is a Windows restriction.
- Zone tiles are capped at 64x64 px and centred inside the zone. Large zones therefore sample their centre rather
  than the whole area. The fix is a GPU downscale pass (a single draw into a small texture), which also removes
  the per-zone copies - the intended v2.
- DDA allows one duplicator per output: Hyperion or OBS display capture can hold it first.
- No Wayland source yet; the `IFrameSource` seam is where it goes (portal ScreenCast + PipeWire).
- No smoothing or effect engine, by design. Smoothing belongs in the orchestrator, where the theme output lives.
