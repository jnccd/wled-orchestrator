using System.Diagnostics;
using AmbilightCaptureServer.Frames;
using AmbilightCaptureServer.Output;
using AmbilightCaptureServer.Zones;

namespace AmbilightCaptureServer;

/// <summary>
/// The capture loop: source -> per-zone average -> sink, paced to a fixed rate.
///
/// Pacing is a dedicated thread with a coarse sleep plus a short spin at the end, not <c>Task.Delay</c>: the
/// default timer granularity on Windows is ~15.6 ms, which at 30 fps is half a frame of jitter.
/// Zero allocations per frame: the working and published colour buffers are reused.
/// </summary>
public sealed class CapturePipeline : IDisposable
{
    readonly IFrameSource _source;
    readonly ZoneAverager _averager;
    IColorSink _sink;
    readonly List<IColorSink> _retired = [];
    readonly ShadowStats _stats = new();
    readonly object _lock = new();

    Zone[] _zones = [];
    ZoneSet _zoneSet = new();
    Rgb[] _working = [];
    Rgb[] _published = [];
    long _seq;
    double _publishedAtMs;

    Thread? _thread;
    volatile bool _running;

    long _frames, _frameErrors, _skippedNoContent;
    double _lastFrameMs;
    double _measuredFps;
    string? _note;

    public CapturePipeline(IFrameSource source, ZoneAverager averager, IColorSink sink, double targetFps, int ledCount)
    {
        _source = source;
        _averager = averager;
        _sink = sink;
        TargetFps = targetFps;
        _ledCount = ledCount;
    }

    int _ledCount;
    volatile ColorSettings _color = new();

    /// <summary>0 until the exit black frame has been sent; 1 afterwards.</summary>
    int _blankedOnExit;

    // Watchdog state: consecutive frames that reported a real error, and when recovery last ran.
    int _captureErrorStreak;
    double _lastRecoveryMs = double.NegativeInfinity;
    double _lastIdleSweepMs = double.NegativeInfinity;

    // The display's Night Light tint, applied to the zone colours right before they are published.
    readonly NightLight.NightLightFilter _nightLight = new();
    volatile bool _repaintRequested;
    Rgb[] _lastSent = [];

    // Black bars: detected at most once per second from a small luminance grid, only when enabled.
    BlackBarSettings _barSettings = new();
    BarInsets _bars = BarInsets.None;
    // Bar detection cadence. The cheap path is one small blit; the backend fallback copies a whole frame, which
    // during fullscreen video is what pushed the process to ~3.8 % CPU. Bars change when a video starts, so both
    // are deliberately slow.
    const double BarCheckIntervalMs = 1000;
    const double BarFallbackIntervalMs = 5000;

    double _lastBarCheckMs = double.NegativeInfinity;
    double _lastBarFallbackMs = double.NegativeInfinity;
    readonly Queue<BarInsets> _barHistory = new();
    Zone[] _effectiveZones = [];
    Zone[]? _effectiveFor;
    BarInsets _effectiveBars;
    Rgb[] _ledFrame = [];
    bool _indexedByLed;

    public double TargetFps { get; }

    public void SetZones(ZoneSet set)
    {
        // Drop malformed zones early rather than at 30 Hz in the loop.
        var zones = set.Zones
            .Where(z => !string.IsNullOrWhiteSpace(z.Id) && z.Width > 0 && z.Height > 0)
            .ToArray();

        lock (_lock)
        {
            _zones = zones;
            _zoneSet = set;
            _indexedByLed = zones.Any(z => z.Led is not null);

            // The pattern length is the layout's own LED count, not the highest index in use: a layout that leaves
            // the ends dark has to keep them dark, so the strip must not be resampled onto indices that hold no
            // zone. Falling back to the highest index keeps older zones.json files (without ledCount) working.
            if (set.LedCount > 0)
                _ledCount = set.LedCount;
            else if (_indexedByLed)
                _ledCount = Math.Max(1, zones.Max(z => z.Led!.Value) + 1);
            _working = new Rgb[zones.Length];
            _published = new Rgb[zones.Length];
            _seq = 0;
            _note = zones.Length == 0 ? "no zones configured" : null;
        }

        _sink.Release();
    }

    /// <summary>The zone set as configured, including the layout's LED count.</summary>
    public ZoneSet GetZoneSet()
    {
        lock (_lock)
            return _zoneSet;
    }

    public Zone[] GetZones()
    {
        lock (_lock) return _zones;
    }

    public void Start()
    {
        _running = true;
        _thread = new Thread(Loop) { IsBackground = true, Name = "capture", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    void Loop()
    {
        var clock = Stopwatch.StartNew();
        double nextTickMs = 0;
        double periodMs = 1000.0 / Math.Max(1, TargetFps);
        double fpsWindowStart = 0;
        long fpsWindowFrames = 0;

        while (_running)
        {
            Zone[] zones;
            Rgb[] working;
            lock (_lock)
            {
                zones = _zones;
                working = _working;
            }

            if (_barSettings.Enabled && clock.Elapsed.TotalMilliseconds - _lastBarCheckMs > BarCheckIntervalMs)
            {
                _lastBarCheckMs = clock.Elapsed.TotalMilliseconds;

                // Cheap path first: one small GDI blit. It is blind to content composed through an overlay plane
                // (fullscreen video), which shows up as an entirely black frame - that is the signal to ask the
                // capture backend instead, which is correct but costs a full frame copy, so we only do it then.
                var detected = BarInsets.None;
                var grid = Preview.TrySampleLuma(64, 36);
                if (grid is not null)
                    detected = BlackBars.Detect(grid, 64, 36, _barSettings);

                // The backend fallback copies a whole frame, so it is rate limited separately: a fullscreen
                // video would otherwise stall the capture loop every second.
                bool mayFallBack = clock.Elapsed.TotalMilliseconds - _lastBarFallbackMs > BarFallbackIntervalMs;
                if (detected.IsNone && mayFallBack && (grid is null || IsAllBlack(grid, _barSettings)))
                {
                    _lastBarFallbackMs = clock.Elapsed.TotalMilliseconds;
                    byte[]? bmp = _source.TryCapturePreview(160, _averager.HdrWhiteNits, out var preview) ? preview : null;
                    var backendGrid = bmp is null ? null : BmpLuma.Grid(bmp, 64);
                    if (backendGrid is not null)
                        detected = BlackBars.Detect(backendGrid, 64, Math.Max(4, backendGrid.Length / 64), _barSettings);
                }

                // Require agreement across three samples: a dark scene or a fade would otherwise move every
                // zone for a second and move it back.
                _barHistory.Enqueue(detected);
                while (_barHistory.Count > 3) _barHistory.Dequeue();
                var stable = Median(_barHistory);
                if (stable != _bars)
                {
                    Console.Error.WriteLine($"[bars] {stable} (median of {_barHistory.Count})");
                    _bars = stable;
                }
            }

            if (!_bars.IsNone)
            {
                if (!ReferenceEquals(_effectiveFor, zones) || _effectiveBars != _bars)
                {
                    _effectiveZones = BlackBars.Remap(zones, _bars);
                    _effectiveFor = zones;
                    _effectiveBars = _bars;
                }

                zones = _effectiveZones;
                working = zones.Length == _working.Length ? _working : new Rgb[zones.Length];
            }
            else
            {
                _effectiveFor = null;
            }

            if (zones.Length > 0 && working.Length == zones.Length)
            {
                try
                {
                    long frameStart = Stopwatch.GetTimestamp();
                    if (_source.TryBeginFrame(zones))
                    {
                        _stats.Clear();
                        var color = _color;
                        for (int i = 0; i < zones.Length; i++)
                            working[i] = ColorCorrector.Apply(_averager.AverageTile(_source.GetZoneFrame(i), _stats), color);
                        _source.EndFrame();

                        // Last step before the frame is published: the display's Night Light tint. It goes after the
                        // HSV correction so the manual colour knobs keep working on the untinted picture, and it is
                        // a few table lookups per zone (identity while Night Light is off).
                        _nightLight.RefreshIfDue();
                        _nightLight.Apply(working);

                        // Use this frame's statistics for the *next* frame's encoding decision.
                        _averager.UpdateEncoding(_stats);

                        lock (_lock)
                        {
                            Array.Copy(working, _published, working.Length);
                            _seq++;
                            _publishedAtMs = clock.Elapsed.TotalMilliseconds;
                        }

                        // Zones carry an LED index when the layout has gaps or corners: build a full device frame
                        // so unassigned LEDs stay black instead of the picture shifting along the strip.
                        int ledCount = _ledCount;
                        if (_indexedByLed && ledCount > 0)
                        {
                            if (_ledFrame.Length != ledCount)
                                _ledFrame = new Rgb[ledCount];
                            Array.Fill(_ledFrame, default);
                            for (int i = 0; i < zones.Length; i++)
                            {
                                int led = zones[i].Led ?? i;
                                if ((uint)led < (uint)_ledFrame.Length)
                                    _ledFrame[led] = working[i];
                            }

                            _lastSent = _ledFrame.ToArray();
                        _sink.Send(_ledFrame);
                        }
                        else
                        {
                            _lastSent = working.ToArray();
                            _sink.Send(working);
                        }
                        _frames++;
                        _lastFrameMs = (Stopwatch.GetTimestamp() - frameStart) * 1000.0 / Stopwatch.Frequency;
                        fpsWindowFrames++;
                    }
                    else if (_repaintRequested && _lastSent.Length > 0)
            {
                // No new frame, but the orchestrator asked for a repaint (it just wrote global brightness, which
                // drops WLED out of live mode for a frame). Re-send what is already on the strip.
                _sink.Send(_lastSent);
                _repaintRequested = false;
            }
            else if (_source is DdaFrameSource dda)
                    {
                        _skippedNoContent = dda.SkippedNoContentFrames;
                    }
                }
                catch (Exception e)
                {
                    _frameErrors++;
                    _note = e.Message;
                    Thread.Sleep(250);
                }
            }

            // Watchdog: a backend that keeps *reporting an error* (as opposed to "no new frame", which a static
            // desktop produces legitimately) is rebuilt instead of staying frozen until someone restarts the
            // process. Desktop Duplication ends on a mode change, an HDR toggle, display sleep or a driver reset,
            // and every call then fails the same way - which is indistinguishable from "nothing is happening"
            // unless the error itself is watched.
            if (_source.LastError is { Length: > 0 })
            {
                if (++_captureErrorStreak >= 45
                    && clock.Elapsed.TotalMilliseconds - _lastRecoveryMs > 10_000)
                {
                    _lastRecoveryMs = clock.Elapsed.TotalMilliseconds;
                    _captureErrorStreak = 0;

                    if (_source is IRecoverableFrameSource recoverable)
                    {
                        // Name the error that triggered it: a recurring recovery is only diagnosable with the cause,
                        // not with the fact that it happened.
                        string trigger = _source.LastError!;
                        Console.Error.WriteLine(recoverable.Recover(out string? note)
                            ? $"[recover] {note} (triggered by: {trigger})"
                            : $"[recover] could not recover from '{trigger}': {note}");
                    }
                }
            }
            else
            {
                _captureErrorStreak = 0;
            }

            double now = clock.Elapsed.TotalMilliseconds;

            // Give the preview texture back once the editor has stopped asking: it is a full 4K float frame (~66 MB)
            // and there is no reason to hold it for days after the tab was closed.
            if (now - _lastIdleSweepMs >= 5000)
            {
                _lastIdleSweepMs = now;
                if (_source is DdaFrameSource idle && idle.ReleaseIdlePreview(TimeSpan.FromSeconds(20)))
                    Console.Error.WriteLine("[vram] released the idle preview texture (66 MB)");
            }
            if (now - fpsWindowStart >= 1000)
            {
                _measuredFps = fpsWindowFrames * 1000.0 / (now - fpsWindowStart);
                fpsWindowStart = now;
                fpsWindowFrames = 0;
            }

            nextTickMs += periodMs;
            double wait = nextTickMs - clock.Elapsed.TotalMilliseconds;
            if (wait > 2)
            {
                Thread.Sleep((int)(wait - 1.5));
                while (clock.Elapsed.TotalMilliseconds < nextTickMs)
                    Thread.SpinWait(200);
            }
            else if (wait < -periodMs * 4)
            {
                // Fell far behind (debugger, sleep/resume): resynchronise instead of bursting.
                nextTickMs = clock.Elapsed.TotalMilliseconds;
            }
        }
    }

    public (long Seq, Rgb[] Colors, double AtMs, double AgeMs) Snapshot()
    {
        lock (_lock)
        {
            return (_seq, _published, _publishedAtMs, 0);
        }
    }

    public Health GetHealth()
    {
        long seq;
        double ageMs;
        int zoneCount;
        lock (_lock)
        {
            seq = _seq;
            zoneCount = _zones.Length;
            ageMs = seq == 0 ? -1 : 0;
        }

        return new Health(
            "wledorch-capture",
            "0.1.0",
            _source.Name,
            _source.Readback,
            _averager.EncodingLabel,
            _source.Width,
            _source.Height,
            _source.Format.ToString(),
            zoneCount,
            TargetFps,
            Math.Round(_measuredFps, 1),
            _frames,
            _frameErrors,
            Math.Round(ageMs, 1),
            Math.Round(_lastFrameMs, 2),
            (_source as IRecoverableFrameSource)?.Recoveries ?? 0,
            _source.LastError,
            _note ?? (_skippedNoContent > 0 ? $"dropped {_skippedNoContent} pointer-only frames" : null));
    }

    /// <summary>Replaces the output. The old sink is retired (not disposed mid-frame) and cleaned up on exit.</summary>
    /// <summary>
    /// Blanks the strip before the sink is swapped out. Without this the LEDs keep the last frame until WLED's
    /// realtime timeout expires (255 s in our DNRGB header), so "stopped" still looked like stale colours on the
    /// strip long after the capture server went quiet.
    /// </summary>
    /// <summary>
    /// Stops the capture loop and then sends one black frame, so the strip does not stay frozen on the last captured
    /// colour after the server goes.
    ///
    /// The order matters: blanking while the loop is still running is useless, because the loop keeps sending frames
    /// and the strip returns to the last picture a few milliseconds later. Stop producing first, join, then blank -
    /// that way the black frame is the last thing on the wire.
    ///
    /// Called on every orderly shutdown path (host stopping, pipeline disposal, and via POST /api/shutdown from the
    /// tray wrapper, which otherwise kills the child without letting it clean up). Guarded so a double shutdown path
    /// cannot blank twice.
    /// </summary>
    public void BlankOnExit()
    {
        if (Interlocked.Exchange(ref _blankedOnExit, 1) != 0)
            return;

        _running = false;
        try { _thread?.Join(TimeSpan.FromSeconds(2)); } catch { /* already gone */ }

        SendBlackFrame();
    }

    public void SendBlackFrame()
    {
        try
        {
            int count = Math.Max(1, _ledCount);
            _sink.Send(new Rgb[count]);
        }
        catch
        {
            // Best effort: a failing blank must not prevent the stop.
        }
    }

    public void SetSink(IColorSink sink)
    {
        lock (_lock)
        {
            _retired.Add(_sink);
            _sink = sink;
        }
    }

    public void SetColorSettings(ColorSettings settings) => _color = settings;

    public void SetHdrWhiteNits(double nits) => _averager.HdrWhiteNits = nits;

    public void SetLedCount(int count)
    {
        lock (_lock)
        {
            _ledCount = count;
            _ledFrame = [];
        }
    }

    public ColorSettings GetColorSettings() => _color;

    /// <summary>The last frame handed to the sink, for diagnostics: one entry per LED of the layout.</summary>
    public Rgb[] GetLastLedFrame()
    {
        lock (_lock)
            return _lastSent;
    }

    /// <summary>Re-sends the last colours on the next tick, even if the screen produced no new frame.</summary>
    public void RequestRepaint() => _repaintRequested = true;

    /// <summary>Night Light awareness: "auto" follows Windows, "off" ignores it, "on" forces a temperature.</summary>
    public void SetNightLight(NightLightSettings settings) => _nightLight.Configure(settings);

    public NightLight.NightLightState GetNightLight() => _nightLight.State;

    public (double Red, double Green, double Blue) GetNightLightGains() => _nightLight.Gains;

    public void SetBlackBars(BlackBarSettings settings)
    {
        _barSettings = settings;
        _bars = BarInsets.None;
        _effectiveFor = null;
        _lastBarCheckMs = double.NegativeInfinity;
    }

    public BarInsets GetBars() => _bars;

    /// <summary>The zone table as the sampler sees it, i.e. after black-bar remapping.</summary>
    public Zone[] GetEffectiveZones()
    {
        lock (_lock)
        {
            if (_bars.IsNone)
                return _zones;

            if (!ReferenceEquals(_effectiveFor, _zones) || _effectiveBars != _bars)
            {
                _effectiveZones = BlackBars.Remap(_zones, _bars);
                _effectiveFor = _zones;
                _effectiveBars = _bars;
            }

            return _effectiveZones;
        }
    }

    static BarInsets Median(Queue<BarInsets> history)
    {
        if (history.Count == 0)
            return BarInsets.None;

        double Edge(Func<BarInsets, double> pick)
        {
            var values = history.Select(pick).OrderBy(v => v).ToArray();
            return values[values.Length / 2];
        }

        return new BarInsets(
            Edge(b => b.Top), Edge(b => b.Bottom), Edge(b => b.Left), Edge(b => b.Right));
    }

    static bool IsAllBlack(byte[] grid, BlackBarSettings settings)
    {
        int threshold = (int)(Math.Clamp(settings.ThresholdPercent, 0.1, 30) / 100.0 * 255.0);
        foreach (byte b in grid)
            if (b > threshold)
                return false;
        return true;
    }

    /// <summary>Latest preview from the capture backend, or null while the first one is being produced.</summary>
    public byte[]? TryGetPreview(int maxWidth) =>
        _source.TryCapturePreview(maxWidth, _averager.HdrWhiteNits, out var bmp) ? bmp : null;

    public void Dispose()
    {
        _running = false;
        _thread?.Join(TimeSpan.FromSeconds(2));

        // Leave the strip dark rather than frozen on whatever the last frame happened to be.
        BlankOnExit();

        foreach (var sink in _retired)
        {
            try { sink.Release(); sink.Dispose(); } catch { }
        }

        // Deliberately no Release() on the live sink here: leaving live mode would make WLED immediately show its own
        // content again, undoing the black frame. Staying in live mode holds the strip dark until the realtime
        // timeout (255 s in the DNRGB header) expires and WLED falls back on its own.
        _sink.Dispose();
        _source.Dispose();
    }
}
