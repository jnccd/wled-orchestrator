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
            _indexedByLed = zones.Any(z => z.Led is not null);
            _working = new Rgb[zones.Length];
            _published = new Rgb[zones.Length];
            _seq = 0;
            _note = zones.Length == 0 ? "no zones configured" : null;
        }

        _sink.Release();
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

                            _sink.Send(_ledFrame);
                        }
                        else
                        {
                            _sink.Send(working);
                        }
                        _frames++;
                        _lastFrameMs = (Stopwatch.GetTimestamp() - frameStart) * 1000.0 / Stopwatch.Frequency;
                        fpsWindowFrames++;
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

            double now = clock.Elapsed.TotalMilliseconds;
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
            _note ?? (_skippedNoContent > 0 ? $"dropped {_skippedNoContent} pointer-only frames" : null));
    }

    /// <summary>Replaces the output. The old sink is retired (not disposed mid-frame) and cleaned up on exit.</summary>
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

    /// <summary>Latest preview from the capture backend, or null while the first one is being produced.</summary>
    public byte[]? TryGetPreview(int maxWidth) =>
        _source.TryCapturePreview(maxWidth, out var bmp) ? bmp : null;

    public void Dispose()
    {
        _running = false;
        _thread?.Join(TimeSpan.FromSeconds(2));

        foreach (var sink in _retired)
        {
            try { sink.Release(); sink.Dispose(); } catch { }
        }

        _sink.Release();
        _sink.Dispose();
        _source.Dispose();
    }
}
