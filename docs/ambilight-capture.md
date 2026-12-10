# Ambilight capture for WledOrchestrator — feasibility & design

Status: planning. Nothing implemented.

## 1. Verdict

**Yes, it is worth building — but not the thing you described, and not before a 10-minute config check on Hyperion.**

Three separate claims, in order of confidence:

1. **The CPU cost is not inherent to "capturing 4K".** It is inherent to *moving full-resolution pixels to the CPU
   and converting them there*. Confirmed in the actual install: the grabber is `QT`, which GDI-copies the whole
   4K screen at 60 Hz before any downscale, so the decimation of 12 saves nothing (see §2). Hyperion's own
   changelog says the same about the macOS path (2.2.x):
   *"The capture session scales the display down to the analysis resolution (GPU) instead of converting the full
   resolution frame on the CPU […] Reduces Hyperion's CPU usage during screen capture by ~5x."*
   Switching to the DDA grabber is the Windows equivalent, and it is a dropdown.
2. **The orchestrator should stay the only writer to WLED.** A capture daemon that writes WLED itself races the
   existing theme loop for the same LED buffer. That is the single biggest flicker risk in this design, and the
   current code already contains a lot of hard-won knowledge about that exact failure mode (see §5).
3. **The genuinely valuable part is the mapping model, not the capture.** Hyperion's LED layout is
   axis-aligned rectangles in normalised space (+ borders, + corner LEDs). Arbitrary polygons, per-segment
   sub-ranges, "sample the outer band only", per-zone sampling modes — that is the feature you cannot configure
   your way into, and it is the part that belongs in *this* project, next to the group/segment editor.

## 2. Why Hyperion burns CPU — what to check before writing any code

Frame path on Windows (2.2.x, `dda` grabber):

```
IDXGIOutputDuplication::AcquireNextFrame      (blocking, up to 20 ms)
  → ID2D1DeviceContext::DrawBitmap            (GPU downscale to W/decimation × H/decimation)
  → CopyResource → Flush                      (GPU sync)
  → Map(staging)                              (another sync, GPU→CPU)
  → per-pixel BGRA → RGB scalar loop          ← the CPU hot spot
  → emit systemImage → ImageProcessor → ImageToLedsMap::calcMeanColor per LED
```

The scalar BGRA→RGB loop at the end is proportional to **captured pixels**, not to LED count:

| capture size | px/frame | bytes/frame (BGRA) | @30 fps | @60 fps |
|---|---|---|---|---|
| 3840×2160 (decimation 1) | 8.29 M | 33.2 MB | 1.0 GB/s | **2.0 GB/s** |
| 1920×1080 (decimation 2) | 2.07 M | 8.3 MB | 249 MB/s | 498 MB/s |
| 960×540 (decimation 4) | 518 k | 2.1 MB | 62 MB/s | 124 MB/s |
| 480×270 (decimation 8) | 130 k | 518 kB | 15.5 MB/s | 31 MB/s |

So the whole question is *which row of that table you are on* — and crucially *where in the pipeline* the
downscale happens. **Confirmed diagnosis of the 6.8 %: the grabber is `QT`, and the `QT` grabber ignores the
decimation for the capture step.**

```cpp
// libsrc/grabber/qt/QtGrabber.cpp:265
QPixmap originalPixmap = _screen->grabWindow(0, _src_x, _src_y, _src_x_max, _src_y_max); // full 3840×2160
QImage imageFrame = originalPixmap.toImage().scaled(_width, _height).convertToFormat(QImage::Format_RGB888);
memcpy(destPtr, imageFrame.constBits(), imageFrame.sizeInBytes());
```

`QScreen::grabWindow` on Windows is a GDI `BitBlt` off the display DC, and it always grabs the **whole screen at
native resolution** into a freshly allocated 33 MB pixmap. *Then* `.scaled()` shrinks it to `320×180` (decimation
12). So the "Bildverkleinerung Faktor" of 12 only shrinks the *analysis* image — it does not reduce the capture
cost by a single byte. At 60 fps that is 33 MB × 60 ≈ **2 GB/s of synchronous display-driver readback plus a
33 MB allocation/free per frame, forever** — roughly one full core on a 5600X (6.8 % ≈ 0.8 core), which is
exactly what you measured. GDI blits do not show up in Task Manager's GPU Engine counters, which is why the
process reports 0 % GPU while burning CPU.

Two consequences:

- **Lowering the decimation further (12 → 24) will change nothing.** The 4K grab is the cost; the shrink is a
  rounding error. This is also why your intuition ("just grab 480p, that has to be cheap") is correct in
  principle and simply cannot be expressed with this grabber: it has no way to grab less than the full screen.
  Only cropping helps, proportionally.
- The alternative grabber does the downscale **on the GPU** before anything crosses the bus: DDA creates a
  `3840/12 × 2160/12 = 320×180` D3D texture and lets D2D `DrawBitmap` scale into it, so only 57 600 pixels are
  ever converted on the CPU (3.5 M px/s instead of 500 M px/s).

```cpp
// libsrc/grabber/dda/DDAGrabber.cpp — the same two settings, but the shrink happens in the blit
d->d2dContext->DrawBitmap(sourceBitmap, d->destRect, 1.0f, D2D1_INTERPOLATION_MODE_LINEAR, d->sourceRect);
```

DXGI DDA exists since **Hyperion 2.1.0** ([#1745](https://git.koehlerweb.org/frodovdr/hyperion.ng/commit/8c303c8b9cf396546a1ea6da8d00a93cdf948fdd?files=CHANGELOG.md):
*"new grabber using DXGI DDA for improved GPU-based performance"*), and its internals were rewritten in 2.2.0
(#1872). 2.2.x also skips frames entirely when only the mouse moved (#2002), so an idle desktop costs ~0.

Your other settings are already the cheap ones and are not part of the problem: "Durchschnittsfarbe einfach -
pro LED", "Reduzierte Pixelverarbeitung: Niedrig", 84 LEDs. With DDA the same config should land around
**0.3–1 %**, and ~0 % while the screen is static.

The remaining lever, on any grabber, is **framerate**: 60 Hz doubles everything for no visible gain — WLED over
UDP realistically lands 30–40 fps, and 30 fps is the accepted ambilight sweet spot.

**Do this first:** check whether "DXGI DDA" appears in the grabber dropdown at all (if only "QT" is listed, the
build predates 2.1.0 or was compiled without `ENABLE_DDA` — that alone would justify either upgrading or the
custom project). Then set *both* the global "Bildschirm Aufnahme" device and the per-instance
"Bildschirmaufnahmegerät" to DDA, keep decimation 12, drop to 30 fps. If CPU collapses to ~0.5 %, the performance
argument for a custom daemon is gone and only the mapping argument remains — which is still a real argument, just
a smaller project.

### 2.1 The HDR flicker is *not* the colour pipeline — it is pointer-only frames

Observed on the actual machine: with DDA selected, the strip flickers between two brightness states; with `QT` it
does not; setting the display to SDR makes it stop.

This is an **upstream bug with a published fix that is not in any release yet**:

- [#2002 "DXGI DDA Grabber: LED flickering triggered by mouse movement (QT grabber unaffected)"](https://github.com/hyperion-project/hyperion.ng/issues/2002)
  — closed as fixed. Reported on 2.2.2-beta.1+nightly, same symptoms: flicker on DDA, stable on `QT`, unaffected by
  capture rate or decimation. Root cause per the reporter: the 2.2.0 grabber rewrite processes frames where only
  the pointer moved, and every such frame changes the image slightly, which the image→LED stage turns into new
  colours.
- [#2042 "[HDR] [Windows11] Flickering"](https://github.com/hyperion-project/hyperion.ng/issues/2042) — filed against
  **the identical 2.2.1 build** with the same symptom, plus the key observations: *"it stops flickering when nothing
  moves. If I start moving the mouse — starts flickering again"*, and `2.1.1` does not flicker while `2.2.0`/`2.2.1`
  do. The maintainer's reply points at #2002's fix and says to test the **nightly build**.

The fix itself is a two-line guard at the top of the grab:

```cpp
if (frameInfo.AccumulatedFrames == 0) {   // only the pointer moved; no new desktop content
    SafeReleaseFrame(duplication);
    return -1;
}
```

**Why HDR makes it violent and SDR hides it:** a pointer-only frame carries no new desktop image, so the surface's
content is implementation-defined. On the 8-bit SDR path the surface still holds the previous good composition, so
the LEDs see essentially the same picture and nothing visible happens. On the FP16 HDR path the frame that comes
back can be a different allocation / cleared, so the whole picture collapses to black for one frame and then
recovers — a global, all-pixels-at-once brightness flip, exactly as described. Two symptoms, one bug.

**Therefore: test the nightly build before writing anything.** It costs ten minutes and decides whether DDA is
usable on this machine at all. If the nightly is stable under HDR, the whole capture question collapses to
configuration, and the custom project is back to being justified only by the mapping model.

If the nightly still flickers, the same guard is the first thing to implement yourself — plus the metadata check
that makes it deterministic:

- `frameInfo.LastPresentTime.QuadPart == 0` → no new desktop image; **do not treat the surface as content**.
- `frameInfo.AccumulatedFrames == 0` → same, pointer-only.
- Re-check `DXGI_OUTDUPL_DESC.ModeDesc.Format` after every `DXGI_ERROR_ACCESS_LOST` and on mode change.

**Detect invalidity at the source, not at the symptom.** A per-frame gain correction (the "average is a single
multiplier, so just normalise it" idea) does work in principle and costs 84 multiplies, but it is a heuristic: it
looks identical to a scene fading to black or a cut to a dark shot, and it will fight real content. `LastPresentTime`
is deterministic and free. Keep the gain heuristic as a diagnostic, not as the mechanism.

#### Measured: the two states are one picture through two curves

Comparing two screenshots of the live preview taken in the two flicker states (6299 paired samples in the central
band, LED overlay excluded):

```
median brightness ratio B/A : 0.537
log-log fit                 : B = A^1.35   (R² = 0.86)
mean saturation A / B       : 0.786 / 0.836
```

State A is lifted and milky, state B darker and more saturated — which is exactly what an exponent > 1 does to HSV
saturation. So this is **not a black frame and not two different pictures**: it is the same composition delivered
once gamma-encoded and once with the encode missing. The 1.35 is attenuated (the captures are 852×474 vs 850×478,
so sampling is misaligned and regression dilution pulls the slope toward 1); the underlying mismatch is the full
sRGB-vs-linear difference, γ≈2.2.

That makes it the cheapest class of defect to fix, because it is detectable from one statistic:

- **Encoded frame** — shadows lifted: the 1st percentile of a ~256-point sample sits well above zero.
- **Linear-dumped frame** — shadows crushed: p1 ≈ 0, with a long dark tail.

256 samples per frame (~5 µs) plus one of two 256-entry LUTs applied to the N zone values. Note why this works
where a mean-based test does not: p1 is a *structural* property of the encoding, whereas a mean jump is
indistinguishable from a fade or a cut to a dark shot.

Better still, prefer a deterministic trigger over a statistic. The flicker stops when the screen is static, which
suggests it is the pointer-update frames that tip DWM into the other encoding path — the same population #2002
addresses. Log `frameInfo.LastMouseUpdateTime` / `PointerPosition` next to the shadow-floor statistic for a few
minutes; if the dark frames are exactly the pointer frames, the classifier is a bit test. Keep the shadow-floor
test as the fallback, with hysteresis so it cannot flip mid-fade.

Separately, and still true regardless of the above: Hyperion has **no colour management at all**. Grepping the whole
2.2.2-beta tree for `HDR|scRGB|G2084|ColorSpace|tone` in the grabber/leddevice code returns nothing relevant. The
DDA grabber hardcodes `DXGI_FORMAT_B8G8R8A8_UNORM` as its output target, so an HDR frame goes through whatever
implicit float→UNORM conversion D2D happens to do:

```cpp
finalDesc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;   // DDAGrabber.cpp — fixed
d->d2dContext->DrawBitmap(sourceBitmap, d->destRect, 1.0f, D2D1_INTERPOLATION_MODE_LINEAR, d->sourceRect);
```

So even with the flicker fixed, HDR colours through Hyperion are accidental rather than correct. That part does need
owning the pipeline (§2.2), and it is why `QT` "looks fine": GDI `BitBlt` returns the 8-bit SDR tone-mapped
composition, HDR-blind by construction — stable, and incapable of seeing HDR highlights.

**OBS proves the cheap version exists.** OBS's display capture does the same duplication and then runs a
*GPU colour-managed pass*: decode (PQ or scRGB) → tone map against a reference white → encode sRGB for an SDR
output. CPU cost ≈ 0, because it is a pixel shader, not a copy. That is the whole difference.

### 2.2 Why the daemon is *better* at HDR than either Hyperion mode

Zone averaging inverts the cost of tone mapping. Per-pixel pipelines pay an EOTF/OOTF per pixel (33 M/frame at 4K);
a zone-average pipeline decodes to linear float, averages, and applies the tone curve **once per zone**:

```
average in linear light  →  tone map the average  →  8-bit sRGB   ==   N pow() calls, not 33 M
```

With 84 LEDs that is 84 curve evaluations per frame — free. So the correct HDR handling is not a perf compromise at
all, it is a normalisation step, and doing it in linear space is also *more* correct than averaging gamma-encoded
bytes (which is what both Hyperion modes do today).

Things the implementation must read rather than assume:

- `DXGI_OUTPUT_DESC1.ColorSpace` — `RGB_FULL_G2084_NONE_P2020` (HDR10/PQ) vs `RGB_FULL_G10_NONE_P709` (scRGB);
  the per-frame surface format is `DXGI_FORMAT_R16G16B16A16_FLOAT` for both on an HDR desktop.
- `DISPLAYCONFIG_SDR_WHITE_LEVEL` (the Windows "SDR content brightness" slider, ~80–480 nits) as the anchor for
  reference white, so the strip matches what the eye sees rather than the raw linear buffer.
- A soft-knee/clamp above reference white, so a 1000-nit highlight desaturates gracefully instead of clipping to
  white.

**Consequence for the build decision:** HDR is now the strongest *technical* argument on this machine, and it is a
structural gap in the inherited pipeline rather than a tuning problem. Switching to DDA costs 0.8 core; staying on
it costs a visibly flickering strip; `QT` costs 0.8 core and cannot see HDR. A ~40-line tone map that is actually
correct gets all three.

Why OBS looks cheaper: OBS never reads a frame back to the CPU. Display Capture is one GPU copy per frame into a
texture that goes straight to the GPU compositor/encoder. Its cost shows up as *GPU* time, not CPU time. Hyperion
must read back because it computes LED averages on the CPU with scalar code. That is the architectural difference,
and it is exactly what the DDA grabber (and, further, a GPU-side sampler) fixes.

## 3. What it *should* cost

The end product of the capture stage is a few hundred bytes of colour. The correct pipeline keeps the pixels on
the GPU until they are already averaged:

```
capture (GPU texture)
  → compute shader: one dispatch, each thread group averages one zone's rect/polygon
                    → RWStructuredBuffer<uint> colours[N]        (~200 lines of HLSL)
  → read back N × 4 bytes (ring of 2–3 staging textures → no stall)
  → pack N × 3 bytes → hand to the orchestrator
```

Per frame, CPU touches ~1–3 kB instead of 33 MB. Expected cost: **well under 0.5 % CPU at 30 fps**, i.e. noise
next to the orchestrator process itself. If a compute shader feels heavy for a first cut, `GenerateMips` down to
1/64 (60×34 for 4K) and averaging those rects on the CPU is within a percent of the same result.

The remaining non-trivial cost is the GPU→CPU *sync*, not the bandwidth. At 30 fps with a 2–3 frame readback ring
the stall disappears entirely; with a naive blocking `Map` you pay ~0.2–1 ms per frame, which is still 20× cheaper
than what is happening now.

## 4. Is a custom project worthwhile?

What is genuinely **easy** (days, not weeks):

- Windows display capture → GPU texture: `Windows.Graphics.Capture` (WGC) or DXGI Desktop Duplication.
- GPU zone averaging: one compute shader or a mip chain.
- WLED output: the orchestrator already has a correct, battle-tested DNRGB sender.
- The mapping data model: a list of polygons + a list of (server, segment, LED range).
- Config storage/UI: the orchestrator already persists `config.json`, serves NSwag-typed endpoints, and has
  draggable group/segment editing in React.

What is genuinely **hard**, and is where the effort actually goes:

- **Wayland.** No portable API. `xdg-desktop-portal` ScreenCast + PipeWire, a permission dialog, and a
  `restore_token` so the user is not re-approving on every start (portal ≥ 1.16). DMA-BUF import for zero-copy;
  `wl_shm` fallback is a CPU copy — which is fine *if* you negotiate a small stream (`videoscale` in the
  PipeWire/GStreamer caps) instead of importing 4K and shrinking it yourself. NVIDIA proprietary + some
  compositors still fail DMA-BUF import, so the fallback is not theoretical.
- **Windows session model.** WGC/DDA need an interactive desktop session. If the orchestrator runs as a Windows
  *service*, it cannot capture — the capture daemon has to run in the user session (logon task / tray app), and
  the orchestrator must *connect* to it rather than spawn it. This one constraint shapes the whole deployment
  story and is easy to discover three weeks in.
- **HDR.** WGC hands you FP16 scRGB (or 10-bit BT.2020 PQ for HDR video). Feed that to a byte-per-channel LED
  pipeline and the strip goes white. You need a tone-map/clamp with a configurable peak, or HDR must be detected
  and refused. Hyperion historically handles this poorly; it is worth doing properly.
- **The boring 80 %**: device-lost / driver-reset recovery, monitor hotplug and resolution changes, display
  sleep, lock screen, DPI changes, multi-GPU laptops, fullscreen-exclusive games, black-bar detection,
  auto-start, crash recovery, and "why is it black" support.

That list is why Hyperion is big. A custom project wins only if it stays aggressively small: **capture → zones →
colours → WLED**, no effects engine, no smoothing curves, no web UI of its own, no hardware backends beyond WLED.

## 5. Architecture: who writes WLED

This is the decision that matters most, and it is not obvious.

Today exactly one component writes LED data: `UpdaterService.UpdateLedSegments()` (`Server/Services/UpdaterService.cs:76`)
→ `WledCommunicatorService.SetLedColorsOnWledSegment()` (`:247`) → `WledUdpColorSender.SendSegmentColors()` (`WledUdpColorSender.cs:63`),
all inside a 20 fps loop (`UpdaterService.cs:21`). That single-writer property is load-bearing:

- WLED's realtime mode is **per device**, not per segment. Writing global brightness via the JSON API knocks the
  device out of live mode for a frame (`SetBrightnessOnWledServer`, `:201`), so the code invalidates the dedup
  cache and repaints in the same tick.
- `CancelRealtime` (`:343`) is sent when a device stops being driven, which also ends live mode for *everything*
  on that device.
- Unchanged frames are skipped for 500 ms (`ResendUnchangedColorsInterval`, `:43`) with an explicit keep-alive.

A second process streaming DNRGB to the same device interleaves with all of the above. Two writers = periodic
1-frame flashes and a class of bugs that are miserable to diagnose.

### Option A — daemon owns the LEDs, orchestrator configures it (chosen design)

The design as actually specified: the capture server registers as a **theme** the orchestrator can assign to a
group; the orchestrator hands over that group's segments and the capture server streams those LED ranges to WLED
directly. The orchestrator manages the relationship (which segments, when active, what happened) but never sees
pixel data.

This is viable, and it is the right call if the capture server is meant to be usable standalone. The cost is not in
the protocol but in the **contract**, because two writers now share one WLED device:

1. **Ownership is per (device, LED range), never per device.** The orchestrator must skip *sending* to
   capture-owned segments while still treating the device as driven (no `ReleaseServer`).
2. **Brightness is pinned once, not managed.** WLED `bri` is per device, not per segment, so it is the one knob two
   writers cannot share. Simplest contract that works: the capture server sets `bri` to max at session start and
   never touches it again. This is what Hyperion does — `LedDeviceWled.cpp` has `overwriteBrightness` defaulting to
   **true** with `brightness = BRI_MAX`. Pinning it removes the whole brightness-race problem: no live-mode drop,
   no repaint nudge, no flicker on brightness steps.
   The catch: on a device shared with themes, the orchestrator's `SetBrightnessIfChanged(server, avgBrightness)`
   (`UpdaterService.cs:154`) will overwrite the pinned value whenever a theme's brightness changes — a day/night
   theme does that continuously. Pick one: (a) capture segments get their own controller (simplest, and no rule 3/4
   below needed at all), (b) the orchestrator pins 255 for any device carrying capture segments and themes carry
   dimming in the colour values — which is what this codebase already prefers
   (`ConsolidateDimmingIntoBrightness = false`, `UpdaterService.cs:33`), or (c) themes on shared devices lose
   brightness control.
3. **If `bri` is ever written at runtime, a `bri` write costs one frame on capture-owned ranges.** WLED briefly
   leaves live mode on a brightness change. The orchestrator repaints its own ranges in the same tick
   (`InvalidateSentColors`); the capture server repaints on its next frame (≤ 33 ms at 30 fps). To make that zero,
   the orchestrator POSTs `/repaint` after a successful `SetBrightnessOnWledServer` — one packet, no extra state.
   Prefer rule 2 and delete this one.
4. **Never `CancelRealtime` on a device that still has live capture segments.** Only when the last one goes away,
   and on deactivation the capture server must be told to stop *before* the release frame is sent.
5. **Addresses come from the orchestrator, shapes from the capture server.** Zone polygons/priorities are the
   capture server's business; `{host, start, length}` should be pushed by the orchestrator on every discovery
   (it already re-syncs these into the datastore), so a WLED segment re-config cannot leave the capture server
   painting the wrong LEDs.

Three code paths will fight this design as the code stands today — see §5.4.

- Pro: clean separation, capture server usable standalone, no pixel-adjacent work in the orchestrator.
- Pro: the group/segment UI stays the single place where "what shows on these LEDs" is decided.
- Con: gamma/dedup/keep-alive logic gets duplicated in a second codebase (or deliberately simplified there).
- Con: a device shared between a theme segment and an ambilight segment is only safe with all five rules above.

### Option B — daemon is a *zone colour server*; the orchestrator keeps every WLED write (fallback shape)

The daemon never speaks WLED. It answers "here are the current colours of zones 0..N" in ~1 kB. The orchestrator
still does not see image data — only the N averaged colours.

- Pro: no ownership concept, no second writer, no duplicated realtime semantics, gamma/dedup/dimming/`Activated`
  all keep working unchanged.
- Pro: ambilight composes with everything else the orchestrator can do later — fade a theme into ambilight, overlay
  a notification, blank the strip when the screen locks.
- Con: one extra hop per frame (sub-millisecond on loopback).
- Con: the update loop's rate becomes the ambilight rate; 20 fps is not enough, so the loop needs a 30 fps path
  for ambilight-driven groups.

### Option C — hybrid sinks

The capture server has pluggable sinks: `wled-udp` (Option A, the chosen mode) and `zone-colours` (Option B, the
debug/fallback mode). Same capture core, so Option B stays available for diagnosing "is it the mapping or the
transport" without a second codebase.

**Recommendation: A as specified, with the §5.4 contract made explicit in code.** Option B remains the escape hatch
if the two-writer contract turns out to be fragile in practice.

### 5.4 The three code paths that will paint over the capture server

These are the difference between "works" and "flickers", and all three are in `UpdaterService.UpdateLedSegments`:

1. **Capture segments get a periodic black packet.** `UpdaterService.cs:96` — a group whose theme is the capture
   source yields `GetNewLedState() == null`, so its segments land in `unthemedSegments`, and `:164` calls
   `ClearSegmentColors` on them. The "unchanged picture" dedup turns that into **one black DNRGB frame per 500 ms
   keep-alive window** rather than one per tick. With Hyperion streaming that range at 60 fps the black window is
   ≤ 17 ms once per 500 ms — which is why it is invisible in the current setup. It stops being invisible as soon as
   the capture server is the *only* writer of a range and does its own dedup (then the black frame can sit on the
   strip until the next capture frame), or if it ever runs at 30 fps with unlucky phase alignment. It is also pure
   wasted airtime. Capture-owned segments should appear in neither the themed nor the unthemed list.
2. **A fully-capture device gets switched off.** `UpdaterService.cs:99` — if every segment on a device is
   capture-owned, `themedSegments.Count == 0` fires `SetBrightnessIfChanged(server, 0)` and `ReleaseServer(server)`,
   i.e. brightness 0 plus a realtime cancel. A WLED controller used purely for ambilight would be turned off by the
   orchestrator. Needs an explicit third branch: "no themes, but live capture segments → stay driven, don't touch
   brightness".
3. **Brightness writes drop the capture streams out of live mode** — only if `bri` is written at runtime, i.e. only
   if rule 2 in §5 is not followed. `SetBrightnessOnWledServer` (`WledCommunicatorService.cs:201`) already forces
   the theme ranges to repaint via `InvalidateSentColors`; capture ranges get no such signal. Pinning `bri` deletes
   this problem instead of mitigating it.

## 6. Recommended design

### 6.1 Repo / process layout

A **second project in this solution**, not a second repo:

```
WledOrchestrator.sln
  Server/           ← existing, reference implementation of the WLED write path
  Capture/          ← new: AmbilightCapture.csproj (net8.0, console/hosted service)
  Frontend/         ← existing, gains the zone editor
```

Same solution = shared DTO types, one CI, one version, no API drift. Separate process = the orchestrator can
restart/ignore it, and the D3D/WGC surface stays out of the ASP.NET process. `Capture/` gets no reference to
`Server/` (only a small shared `Contracts` project or duplicated records) so it can be extracted later.

### 6.2 Data model (lives in the orchestrator's `config.json`)

Zones belong to the group, exactly like a theme does today (`LedSegmentGroup.Theme`, `Server/Services/DataStore/Types/LedSegmentGroup.cs:18`).
A group gets `LedSegmentGroup.Source`: `Theme` (today) or `Screen` (new), mutually exclusive.

```csharp
// per group, when Source == Screen
record ScreenSource(
    ScreenTarget Target,        // monitor index or window title match; per-display origin+size
    int Fps,                    // 30 default, 60 optional
    List<ScreenZone> Zones);

record ScreenZone(
    string Id,
    List<Point> Polygon,        // normalised 0..1 in *source* space, not screen space
    ZoneSampling Sampling,      // Mean | MeanSqrt | DominantK | Max
    double InsetFraction,       // ignore the outer N% (bezel/cursor)
    double BlackCutoff);        // ignore near-black pixels (letterbox bars)

// per segment, how many consecutive zones it shows and in which order
record SegmentZoneBinding(
    Guid GroupId,
    string SegmentId,           // existing LedSegment.Id, e.g. "192.168.1.20-0"
    List<string> ZoneIds,       // ordered; len may be < LedSegment.Length → zones are stretched
    bool Reversed);
```

Why polygons and not rects: diagonal TV corners, ultrawide, "the game window only", an L-shaped desk, a strip
along the *bottom* of the monitor only. This is the "Hyperion is restrictive" complaint, and it is a few dozen
lines of point-in-polygon plus a per-zone bounding box for the shader.

Colour handling stays exactly where it is today: zones yield `ColorRgb`, `UpdaterService` turns them into
`ColorHsv`/`LedGroupState` (or a small adapter), and `SampleColorsToSegment` (`WledCommunicatorService.cs:419`)
does the zone→LED stretching. No new colour path, no new gamma path.

### 6.3 Protocol (loopback HTTP, binary payload)

```
PUT  /api/zones            { target, fps, zones[] }        → 202, applied on next frame
GET  /api/colors.bin       → seq:u32, then N × RGB         (N = zone count, config order)
GET  /api/health           → { backend, fps, frameAgeMs, dropped, sourceWidth/Height, hdr }
GET  /api/preview.png?w=640→ current downscaled frame + zone overlay (editor only, throttled to 5 fps)
```

Binary rather than JSON for the hot path: 600 zones × 12 bytes is 7 kB of JSON vs 1.8 kB binary at 30–60 Hz.
Polling from the existing timer keeps the orchestrator stateless; if jitter becomes a problem, add a UDP push
(`--notify 127.0.0.1:7779`, one datagram per frame, zone order = config order) — the daemon can emit both.

`/api/preview.png` is a cheap but high-value addition: it lets the React zone editor render a *live* screenshot
with the polygons overlaid, instead of asking the user to reason about coordinates blind.

### 6.4 Colour correction: who owns which curve

Three correction stages can exist, and stacking them carelessly makes the system unmaintainable. The split:

| Who | Owns | Why |
|---|---|---|
| Capture server | HDR → display-referred sRGB: PQ/scRGB decode, reference white (`DISPLAYCONFIG_SDR_WHITE_LEVEL`), highlight knee | needs the source colourspace and peak; nobody else can know them |
| Orchestrator | per-segment gamma (`BuildGammaLut`), white balance, saturation, per-device trim | already implemented, and it is per *segment*, not per *screen* |
| User | per-zone trim, live-editable | it is N values, so it is free — see below |

**Contract: the capture server emits exactly what a correct SDR grabber would have emitted, nothing more.** Then the
existing per-segment LUT path keeps working unmodified, and there is still only one calibration model in the system.

The cost argument is the same one as for tone mapping: correcting *after* zone averaging means N values per frame
(84) instead of 8.3 M. Per-pixel correction is what makes these pipelines expensive; zone-first makes it free, and
it makes the correction live-editable, which is what a "the wall looks too magenta" complaint needs.

Do not port the numbers from Hyperion's Farbkalibrierung panel (saturation 0.6, gain 2, temperature 6600 K). Those
compensate for a wrong input curve; they will be wrong once the input is right.

### 6.5 Orchestrator-side changes (all small)

| Change | Where |
|---|---|
| `Source` enum + `ScreenSource`/`ScreenZone` types, persisted | `DataStore/Types/*`, `GroupController` |
| `AmbilightService` singleton: keep zone config pushed, poll `colors.bin`, expose latest colours | new `Server/Services/Ambilight/` |
| Branch in the update loop: ambilight groups take colours from the service instead of the theme | `UpdaterService.UpdateLedSegments():90-160` |
| Rate: run at 30 fps when any group is screen-driven (keep 20 fps otherwise) | `UpdaterService.cs:21` |
| Health indicator in the UI (daemon down → fall back to a theme or black, never crash the loop) | Frontend |
| Endpoints: `PUT /state/groups/{id}/source`, zone CRUD | `GroupController` |
| Zone editor tab in the group editor, reusing `Draggable` + the preview-image query pattern | `Frontend/src/components/WledSegmentGroupsViewer/` |

The daemon must be *optional and degradable*: if it is not running, screen groups fall back to a configured
fallback colour and the rest of the system behaves exactly as today.

### 6.6 How the orchestrator and the capture server find each other

The orchestrator must reach the daemon (it pushes zone config), so *some* address has to be known. Both processes may
be on the same machine or on two, and DHCP will eventually move one.

**Layer 1 — explicit URL, loopback default.** `config.json` gets
`"captureServer": { "url": "http://127.0.0.1:7779", "token": "..." }`, plus a "test connection" button next to it.
This covers the co-located case, which is the common one, with zero new machinery and zero firewall surface.

**Layer 2 — reuse the discovery you already have.** `WledCommunicatorService.FindLEDs` already fires 256 parallel
`GET /json/state` probes and filters on a magic prefix. Do the same on port 7779 against `/api/health`, which
returns `{"service":"wledorch-capture","id":"...","version":"..."}`. Same UX ("Finding capture servers..."), ~30
lines, no new dependencies, no multicast. A "Find" button is enough; no need to run it on every start.

**Layer 3 — beacon or register-out, if you want it to just work.** Either the daemon sends a small UDP
announcement to `255.255.255.255:7781` every few seconds (`{id, name, port, zones, version}`), or it inverts the
direction: `POST /api/capture/register` to the orchestrator, which then calls back to the *observed* source address
plus the advertised port. The inverted form is the one that survives DHCP changes and needs no inbound port on the
capture host, at the price of the daemon needing the orchestrator URL once.

**Skip mDNS/DNS-SD as the default.** Windows has no built-in responder API, so you would ship a responder library,
tolerate a firewall prompt, and fight multi-NIC interface selection — while avahi on the NixOS side is trivial. The
asymmetry is worse than the beacon, and for two hosts the beacon is ~20 lines per side.

**Key on identity, not on IP.** `LedSegment.Id` is currently `address + "-" + segmentIndex`, so a DHCP lease change
orphans the persisted config. Give the daemon a GUID it stores next to its own config, persist
`{ id, name, lastSeenHost }` in the orchestrator, and rewrite the host whenever that GUID reappears. Discovery then
repairs itself instead of requiring a manual re-point.

**Treat it as an authenticated service.** The daemon can repaint a wall of LEDs and will listen on a LAN socket, so:
bind `127.0.0.1` by default and only `0.0.0.0` when explicitly configured, require a shared token header, and keep
the port configurable (7779 HTTP, 7781 beacon, alongside the existing 7778).

One deployment asymmetry worth remembering: on NixOS the orchestrator *can* supervise the daemon as a
`systemd --user` unit, while on Windows it must not spawn it (the interactive-session rule, §7) and can only
connect to it.

## 6.7 Night light: the tint the capture never sees

Windows Night Light is applied **after** the compositor, in the composition/scanout path. Both DXGI Desktop
Duplication and GDI therefore return the *untinted* desktop: a screenshot is "correct" without it, but an
ambilight is not, because a person looking at the screen sees the warm version. The strip is a physical light
source that gets no such filter, so the tint has to be re-applied to the zone colours — the opposite of what a
screenshot tool wants.

Where the state lives (all `HKCU`, `REG_BINARY` value `Data`, Bond CompactBinary v1 payloads):

| key | inner fields |
|---|---|
| `...\CloudStore\Store\DefaultAccount\Current\default$windows.data.bluelightreduction.settings\windows.data.bluelightreduction.settings` | 0 enabled, 10 onSunSchedule, 20/30 set-hours start/end, **40 colour temperature** (int16 zigzag varint, 1200–6500 K), 50/60 sunset/sunrise, 70 previewing |
| `...\default$windows.data.bluelightreduction.bluelightreductionstate\...` | 0 present ⇒ on now, 10 transition cause, 20 FILETIME of the last change |

There is **no separate strength**: the Settings app's strength slider is the colour temperature, linear from
6500 K (0 %) to 1200 K (100 %). Measured on the development machine: 2525 K with the slider at ~75 %, set-hours
22:00–07:00 — (6500−2525)/5300 = 75 %, which confirms the mapping.

The payload is carried as a Bond `list<int8>`, so it can be located without modelling the whole CloudStore
envelope (list header, element type 0x0E, varint count). Field headers: bit 0x40 set means "field id in the next
byte, type in the low six bits", otherwise type in the low five and field id in the top three.

The tint itself is a white-point adaptation: blackbody chromaticity for the temperature (Planckian locus
approximation) → XYZ with Y = 1 → linear sRGB gains, normalised so the strongest channel is 1 (hue preserved, no
clipping, a warm tint costs a little brightness — which is what the display does too). Applied per zone as
sRGB-decode → multiply → sRGB-encode, precomputed into a 3×256 lookup table that is rebuilt only when the state
changes, so the cost is three lookups per zone: ~5 µs/frame at 80 zones, i.e. the same order as the HSV
correction and irrelevant next to a frame copy.

At 2525 K the gains are (1, 0.38, 0.07): blue is almost gone, which is exactly the point of the feature. That is
the *physical* white point, and it looks stronger than people expect, so `strength` (0–100) blends the gains
toward identity in linear light for eyeballing the strip against the screen.

References: the field layout is from [win-nightlight-cli's format
notes](https://github.com/kvnxiao/win-nightlight-cli/blob/main/docs/nightlight-registry-format.md) (itself derived
from [zomfg/NightLightLibrary](https://github.com/zomfg/NightLightLibrary) and
[Enyium/sem-reg-rs](https://github.com/Enyium/sem-reg-rs)), cross-checked byte for byte against the live registry
on the development machine.

## 7. Capture backends

| | Windows 10/11 | Wayland |
|---|---|---|
| Primary | **DXGI Desktop Duplication** (`IDXGIOutput1::DuplicateOutput`) — zero-copy, zero VRAM | `xdg-desktop-portal` ScreenCast → PipeWire → DMA-BUF → EGL import |
| Fallback | `Windows.Graphics.Capture` (WGC) — costs ~66 MB VRAM for the frame pool | `pipewiresrc ! videoscale ! video/x-raw,width=320` → CPU (still cheap at 320×180) |
| Per-window | DDA: no. WGC: yes (`CreateForWindow`) | no (portal captures a monitor, or a window on some compositors) |
| HDR | FP16 scRGB / 10-bit PQ → must tone-map | compositor-dependent (KDE HDR has PQ buffers) |
| Lock screen | capture fails/suspends → hold last colours, resume on unlock | same |
| Notes | DDA allows **one duplicator per output** — an OBS *DDA* display-capture can hold it first; OBS defaults to WGC on Win10 1903+ so this is rarely an issue. DDA also fails under RDP and on protected content. | needs `restore_token` persistence; NVIDIA + DMA-BUF import is the usual failure; wlroots needs `xdg-desktop-portal-wlr` |

DDA is the primary path because it is the only zero-VRAM option, and VRAM is the one resource this design cannot
afford to spend. WGC is the fallback for per-window capture, for machines where DDA is unavailable, or as an escape
hatch if DDA proves unstable — at the cost of a 66 MB frame pool.

## 8. Resource budget

### 8.1 The hard floor for any CPU-side design (measured)

Measured on the 5600X with a 33.2 MB buffer pair (one 4K BGRA frame), 60 iterations of `memmove`:

```
1.90 GB in 106 ms  →  17.5 GB/s effective memmove
⇒ moving the 1.99 GB/s that a 4K60 readback implies costs 114 ms of CPU per second
⇒ 11.4 % of one core, as a *floor*, before any conversion, allocation or driver overhead
```

So "read the whole frame on the CPU" is not optimisable, it is a tax: ~0.11 core minimum for 4K60, and `QT`
actually spends ~0.8 core — 7× that floor, the difference being GDI driver copy, a fresh 33 MB allocation per
frame, and Qt format conversions. This is why the fix is architectural and not a micro-optimisation.

The daemon moves **336 bytes per frame**, ~10⁻⁵ of that.

### 8.2 Per-frame cost model (4K HDR FP16, 84 zones, 30 fps)

| Step | CPU time | Notes |
|---|---|---|
| frame-arrival event + `TryGetNextFrame` (WGC) | 5–15 µs | or `AcquireNextFrame` (DDA), 20 ms timeout is a *wait*, not CPU |
| compute dispatch (84 zones → 2 thread groups) | 5–15 µs | driver submit, cached pipeline state |
| copy 84 texels → staging (or Map a small RT directly) | 1–3 µs | 336 B |
| `Map` + read + `Unmap` | 10–40 µs | may include GPU wait; a wait is not CPU busy |
| tone map 84 averages (linear → sRGB) | 2–5 µs | one curve per zone |
| `Socket.SendTo`, 256 B DNRGB | 2–5 µs | measured 95 µs here, but this sandbox inflates network syscalls ~20× |
| timer / loop / bookkeeping | 2–5 µs | event-driven, not polling |
| **per frame** | **30–90 µs** | |
| **steady state** | **0.9–2.7 ms CPU per second** | 0.1–0.3 % of one core → **0.01–0.02 % of a 5600X** |

Even at 60 fps, and even if every syscall cost 95 µs, this stays under 1 % of one core. The pipeline is not
CPU-bound in any configuration; measured in Task Manager it will read **0 %**, occasionally 0.1 %.

### 8.3 Steady state, all resources

| Resource | WGC path | DDA path | Hyperion `QT` (measured) |
|---|---|---|---|
| CPU (Task Manager % of 5600X) | ~0.01 % | ~0.01 % | **6.8 %** |
| GPU engine | 1–2 % (one 66 MB copy/frame) | < 0.1 % (zero-copy surface) | ~0 % |
| GPU zone-average dispatch | ~10–30 µs/frame | same | n/a |
| VRAM | **66–133 MB** (frame pool, 1–2 × 66.4 MB) | **0** (OS owns the surface) | 0 |
| Process RSS | 35–60 MB (.NET 8 + D3D11; ~15–25 MB NativeAOT/Rust) | same | 66.3 MB |
| Managed allocations | 0/frame if buffers pooled | same | n/a |
| Network | 30 pps, 7.7 kB/s (84 LEDs = 256 B/frame) | same | 30–60 pps |
| Disk | none | none | config/log only |
| Latency | 70–100 ms @30 fps | same | 16–33 ms |

The one surprising number is **VRAM**: WGC hands you the composited frame as a texture from a frame pool, so a
4K FP16 buffer (66.4 MB) is real VRAM, per pool slot. It cannot be shrunk — WGC always delivers the full item
size. DDA gives you a borrowed pointer to the compositor's own surface instead, so it costs 0 VRAM at the price of
the one-duplicator-per-output restriction (§7).

**Decision: DDA, not WGC.** WGC's fixed cost is ~66 MB of VRAM, which is the only resource where this design would
be materially more expensive than what it replaces, and it buys nothing that DDA doesn't also provide. With DDA the
whole daemon's own VRAM is one small render target plus its staging copy: a 320×180 RGBA16F intermediate is
**460 KB** (or 230 KB at 8 bits), so its total footprint is ~1 MB and the capture surface is borrowed, not owned.

That intermediate is also the better architecture: render the borrowed 4K surface once into a 320×180 FP16 target
(single bilinear draw, linear light preserved), read those 460 KB back, and do the zone averaging on the CPU. It
keeps the zone model *dynamic* — changing a polygon needs no shader recompile, which matters a lot for the mapping
editor — at a cost of ~0.05 % CPU (460 KB/frame at 30 fps = 14 MB/s, still 100× below the `QT` path).

### 8.4 Latency breakdown (30 fps)

| Stage | ms |
|---|---|
| sampling interval | 0–33 |
| capture pipeline (compositor → frame available) | 0–33 |
| readback ring, 2 deep (0 if blocking `Map`) | 0–33 |
| tone map + UDP + WLED internal render | ~1 + ~20 |
| **total** | **70–100** (≈40–60 at 60 fps with blocking readback) |

### 8.5 What would blow the budget

1. **Allocating per frame.** A `byte[]` per frame plus string interpolation for logging is a gen0 GC every few
   seconds. Pool the staging texture and buffers, log at most once per second.
2. **`CopyResource` of the full frame into your own texture.** Hyperion does this; it adds 66 MB of GPU traffic per
   frame for nothing.
3. **`Flush()` after every dispatch.** Hyperion does this too; it forces a submission and a sync per frame.
4. **Resolving the WLED host string per send.** `WledUdpColorSender.Send` (`WledUdpColorSender.cs:106`) passes the
   `host` string on every datagram, which makes .NET resolve it per send. Cache an `IPEndPoint` per device; the
   difference measured here was 113 µs vs 87 µs, both inflated, but the direction is real and it is free to fix in
   the orchestrator today.
5. **Polling on a `Task.Delay` loop.** Windows timer granularity is 15.6 ms unless raised; the existing orchestrator
   loop (`UpdaterService.cs:69`) has exactly this jitter. Drive the daemon from the frame-arrival event instead.

### 8.6 Non-CPU costs worth knowing

Holding a capture session open keeps the compositor/GPU in an active state, which can nudge idle wall power and,
on some drivers, disable fullscreen/MPO optimisations for the captured surface. WGC shows a capture indicator and,
on older Win10 builds, a yellow border for *window* capture (not monitor capture). Neither backend can capture
true exclusive-fullscreen games; borderless windowed works for both.


## 9. Risks

1. **Two writers to one WLED device** — mitigated by the §5.4 contract; still the top risk, because the failure mode
   is intermittent flicker rather than an error.
2. **Wayland permission UX** — without a persisted `restore_token` the daemon is unusable in practice.
3. **Windows session/service mismatch** — capture must run in the interactive session.
4. **HDR bleach-out** — needs explicit handling, not a clamp.
5. **Scope creep** — the moment smoothing/effects/JSON-API parity get added, this becomes Hyperion and the
   effort estimate grows by 5×. Write down the non-goals.
6. **Two capture stacks to maintain** — WGC and portal are genuinely different code paths; budget for it.

## 10. Scope & effort

| Milestone | Content | Estimate |
|---|---|---|
| Config check | Hyperion grabber/decimation/rate/crop; measure again with `wpr` or Process Explorer CPU per thread | 30 min |
| v0 spike | Windows WGC → compute-shader zone colours → console prints fps/CPU%, hardcoded perimeter ring | 1–2 days |
| v0.5 | Daemon HTTP API + orchestrator `ScreenSource` model + update-loop branch + config persistence | 3–5 days |
| v1 | Polygon zone editor in the group editor, preview.png, per-segment bindings, health UI | 4–6 days |
| v1.5 | Wayland adapter (portal + restore token + PipeWire/GStreamer), HDR handling | 5–8 days |
| hardening | hotplug, lock, resume, driver reset, multi-monitor, service lifecycle | 5–10 days, ongoing |

Realistic: **a working Windows-only ambilight inside the orchestrator in ~2 weeks of focused evenings**; "robust on
Win10 + Wayland" is a 1–2 month project. The expensive half is platform plumbing, not the colour math.

## 11. Decision checklist

Build it if **at least two** hold:

- [ ] DDA is unavailable or unusable in your build (only `QT` in the dropdown, it fights OBS's DDA capture, or it
      flickers under HDR — §2.1), so there is no cheap capture path to inherit.
- [ ] You actually need non-rectangular / per-segment-sub-range / multi-display mapping that Hyperion can't express.
- [ ] You want ambilight and themes to coexist in one model (one config, one UI, one activation switch).
- [ ] You want it on Wayland and Windows with the same config.
- [ ] Carrying a full Qt app + its effects/JSON stack just for screen capture is itself objectionable.

Don't build it *for the CPU number alone*: switching to DDA at 30 fps should get you to ~0.5 % for the cost of a
dropdown, and a from-scratch WGC daemon would land in the same order of magnitude. The HDR instability in §2.1 is a
different matter — that one is a real defect in the inherited pipeline, not a tuning problem.

## Appendix — alternatives considered

- **Ambilight as a new `LedTheme` subclass.** Tempting (it plugs into `GetNewModifiedState`), but a theme is a pure
  function of `(time, segmentLength)` and must stay reproducible for the preview endpoint. Screen colour is
  external, time-varying state. Better as a sibling `Source`, not a theme.
- **Keep Hyperion as the capture engine and just grab its output.** Hyperion's JSON API exposes LED colours, but
  you inherit its (rectangular) mapping, and you run two WLED writers. No.
- **An OBS plugin that exports zone colours.** OBS already has the best capture stack (GPU, HDR, per-window, no
  CPU readback). A small OBS C plugin sampling a shrunk texture and pushing zone colours would be the *cheapest*
  possible implementation — but it requires OBS running, and OBS plugin builds are their own platform problem. Worth
  revisiting if the standalone daemon's capture layer turns out to be the painful part.
- **Existing lightweight projects.** Several WLED-native ambilight captures exist and may cover a plain perimeter
  strip; none that I found expose a configurable zone→segment model driven by an external orchestrator, which is
  the actual requirement here.
