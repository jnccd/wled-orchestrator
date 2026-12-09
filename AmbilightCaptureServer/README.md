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

## Known limitations

- **DDA needs the duplicator.** Hyperion or OBS display capture can hold it first; run them with a non-duplication
  backend (Qt/WGC) or close them. One duplicator per output is a Windows restriction.
- Zone tiles are capped at 64x64 px and centred inside the zone. Large zones therefore sample their centre rather
  than the whole area. The fix is a GPU downscale pass (a single draw into a small texture), which also removes
  the per-zone copies - the intended v2.
- DDA allows one duplicator per output: Hyperion or OBS display capture can hold it first.
- No Wayland source yet; the `IFrameSource` seam is where it goes (portal ScreenCast + PipeWire).
- No smoothing or effect engine, by design. Smoothing belongs in the orchestrator, where the theme output lives.
