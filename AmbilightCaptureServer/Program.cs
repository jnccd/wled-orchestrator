using System.Globalization;
using System.Text.Json;
using AmbilightCaptureServer;
using AmbilightCaptureServer.Frames;
using AmbilightCaptureServer.NightLight;
using AmbilightCaptureServer.Output;
using AmbilightCaptureServer.Zones;

NativeDpi.Enable();   // must precede any capture code; see NativeDpi
var options = CaptureOptions.Parse(args);
var jsonOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(o => o.SingleLine = true);
builder.Logging.SetMinimumLevel(LogLevel.Warning);   // the loop runs at 30 Hz; keep logging off the hot path
builder.WebHost.UseUrls($"http://{options.Host}:{options.Port}");

var app = builder.Build();

IFrameSource source;
string? sourceNote = null;

IFrameSource? TryOpen(Func<IFrameSource> factory, string name)
{
    try { return factory(); }
    catch (Exception e)
    {
        // A capture backend that cannot open must not take the service down: report it and keep serving.
        sourceNote = $"{name} unavailable: {e.Message}";
        Console.Error.WriteLine($"[capture] {sourceNote} - falling back to synthetic");
        return null;
    }
}

source = options.Source.ToLowerInvariant() switch
{
    "gdi" => TryOpen(() => new GdiFrameSource(), "gdi") ?? new SyntheticFrameSource(),
    // DDA is the default; when it is unavailable (no DXGI 1.2+, RDP session, another capturer holding the
// output) step down to GDI before giving up on real pixels entirely.
            "dda" => TryOpen(() => new DdaFrameSource(options.Display, options.Surface == "10bit"), "dda")
                     ?? TryOpen(() => new GdiFrameSource(), "gdi (dda unavailable)")
                     ?? new SyntheticFrameSource(),
    _ => new SyntheticFrameSource(),
};

var averager = new ZoneAverager
{
    Transfer = options.Transfer switch
    {
        "pq" => TransferFunction.Pq,
        "linear" => TransferFunction.Linear,
        "srgb" => TransferFunction.Srgb,
        _ => source.Transfer,
    },
};
if (source.IsDisplayReferred)
    averager.ForceEncoding(FrameEncoding.Encoded);   // nothing to detect on an 8 bit desktop surface
else if (averager.Transfer != TransferFunction.Linear)
    averager.ForceEncoding(FrameEncoding.Linear);    // PQ/sRGB already handled: no encoding guessing on top

var settings = SettingsStore.Load();

// Sampling quality is a property of the DDA source; it is read every frame, so changes apply immediately.
if (source is DdaFrameSource ddaSource)
    ddaSource.Quality = settings.Quality;

// CLI wins over the persisted target, so a one-off test can point elsewhere without editing the file.
if (options.WledHost is not null)
{
    settings.Sink = new SinkSettings
    {
        Type = options.Sink,
        Host = options.WledHost,
        Port = options.WledPort,
        Start = options.WledStart,
        Leds = options.WledLeds,
    };
    SettingsStore.Save(settings);
}

static IColorSink CreateSink(SinkSettings s)
{
    if (!s.Type.Equals("wled", StringComparison.OrdinalIgnoreCase))
        return new NullSink();

    // One sink per WLED device; a multi-device group gets a MultiSink that slices the frame in order.
    var sinks = s.EffectiveOutputs
        .Where(o => !string.IsNullOrWhiteSpace(o.Host) && o.Segments.Count > 0)
        .Select(o => (IColorSink)new WledUdpSink(o.Host, o.Port, o.Segments))
        .ToList();

    return sinks.Count switch
    {
        0 => new NullSink(),
        1 => sinks[0],
        _ => new MultiSink(sinks),
    };
}

IColorSink sink = CreateSink(settings.Sink);

using var pipeline = new CapturePipeline(source, averager, sink, options.Fps, Math.Max(1, settings.Sink.TotalLeds));
pipeline.SetColorSettings(settings.Color);
averager.HdrWhiteNits = options.HdrWhiteNits ?? settings.Color.HdrWhiteNits;

// Night Light: CLI overrides the persisted mode, which itself defaults to "auto" (follow Windows).
if (options.NightLight is { Length: > 0 } nightLightMode)
    settings.NightLight.Mode = nightLightMode;
if (options.NightLightKelvin is { } nightLightKelvin)
    settings.NightLight.Kelvin = Math.Clamp(nightLightKelvin, WindowsNightLight.MinKelvin, WindowsNightLight.MaxKelvin);
if (options.NightLightStrength is { } nightLightStrength)
    settings.NightLight.Strength = Math.Clamp(nightLightStrength, 0, 100);

pipeline.SetNightLight(settings.NightLight);
pipeline.SetBlackBars(settings.BlackBars);

var zones = ResolveZones(options, jsonOptions);
if (zones is not null)
    pipeline.SetZones(zones);

if (options.BlitBench)
{
    GdiFrameSource.BenchmarkBlitCost();
    Environment.Exit(0);
}

if (options.SelfTestSeconds > 0)
{
    var zoneSet = ResolveZones(options, jsonOptions) ?? new ZoneSet();
    var code = SelfTest.Run(source, averager, sink, options.Fps, options.SelfTestSeconds, zoneSet);
    sink.Release();
    sink.Dispose();
    source.Dispose();
    Environment.Exit(code);
}

pipeline.Start();

if (options.NoHttp)
{
    // Headless: a once-per-second line is the only feedback there is, and it is the actual test signal.
    var status = new Thread(() =>
    {
        long lastFrames = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        double lastMs = 0;
        while (true)
        {
            Thread.Sleep(1000);
            var h = pipeline.GetHealth();
            var (_, colors, _, _) = pipeline.Snapshot();
            double nowMs = clock.Elapsed.TotalMilliseconds;
            long delta = h.Frames - lastFrames;
            double fps = delta * 1000.0 / Math.Max(1, nowMs - lastMs);
            lastFrames = h.Frames;
            lastMs = nowMs;
            string z0 = colors.Length > 0 ? $"{colors[0].R},{colors[0].G},{colors[0].B}" : "-";

            // A static screen produces no new frames by design (capture is frame-driven, not timer-driven), so
            // "1.0 fps" there is misleading. Say idle instead.
            string head = delta == 0 ? "   idle" : $"{fps,5:0.0} fps";
            Console.WriteLine($"  {head}  frames {h.Frames,6}  {h.LastFrameMs,7:0.0} ms/frame  {h.Format,-14} {averager.Transfer,-6} {h.Encoding,-7}  zones {h.Zones,3}  zone[0] {z0}" +
                              (((settings.BlackBars.Enabled) ? $"  bars {pipeline.GetBars()}" : "") + (h.Note is null ? "" : $"  [{h.Note}]")));
        }
    }) { IsBackground = true };
    status.Start();
}

app.MapGet("/", () => Results.Content(WebUi.Html, "text/html"));

// Reference image for the editor: one GDI blit on demand, so it works whatever the capture backend is.
// Prefer the capture backend's own pixels, so the editor shows what the LEDs are sampled from. GDI is the
// fallback for backends without a preview (synthetic).
app.MapGet("/api/preview.bmp", () =>
{
    var bmp = pipeline.TryGetPreview(960) ?? Preview.CaptureBmp(960);
    return bmp is null ? Results.Problem("screen capture unavailable") : Results.Bytes(bmp, "image/bmp");
});

app.MapGet("/api/screen", () =>
{
    var (w, h) = Preview.Size();
    return Results.Json(new { width = w, height = h });
});

app.MapGet("/api/health", () => Results.Json(pipeline.GetHealth()));

// What each zone is actually sampled from (pixel rect, copied size, patch count). Lets the editor's rectangle be
// compared with the sampling: if a zone is copied whole, a small object cannot flip its LED unless it covers most
// of the zone; if `patches` is 4, the zone is sampled at four spread points instead.
app.MapGet("/api/zone-sampling", () =>
{
    if (source is not DdaFrameSource dda)
        return Results.Json(new { available = false, backend = source.Name });

    var (stagingW, stagingH) = dda.CellSize;
    return Results.Json(new
    {
        available = true,
        screen = new[] { source.Width, source.Height },
        stagingPx = new[] { stagingW, stagingH },
        zones = dda.GetZoneSampling(),
    });
});

// Where the GPU memory goes: DXGI's own accounting for this process, plus the two textures we allocate.
app.MapGet("/api/vram", () =>
{
    if (source is not DdaFrameSource dda)
        return Results.Json(new { available = false, backend = source.Name });

    var (usage, budget) = dda.LocalMemory();
    var (tiles, preview) = dda.OwnTextureBytes();
    return Results.Json(new
    {
        available = true,
        usageMb = Math.Round(usage / 1048576.0, 1),
        budgetMb = Math.Round(budget / 1048576.0, 1),
        ownTexturesMb = Math.Round((tiles + preview) / 1048576.0, 1),
        zoneTilesMb = Math.Round(tiles / 1048576.0, 1),
        previewMb = Math.Round(preview / 1048576.0, 1),
        note = "the duplicated desktop surface is allocated by the compositor on our behalf " +
               "(several 4K float frames) and is not ours to free",
    });
});

// Manual capture reset: the same path the watchdog takes, for a frozen strip that recovers on a restart today.
app.MapPost("/api/source/recover", () =>
{
    if (source is not IRecoverableFrameSource recoverable)
        return Results.BadRequest($"{source.Name} has nothing to recover");

    bool ok = recoverable.Recover(out string? note);
    Console.Error.WriteLine(ok ? $"[recover] manual: {note}" : $"[recover] manual failed: {note}");
    return Results.Json(new { recovered = ok, note, recoveries = recoverable.Recoveries });
});

app.MapGet("/api/zones", () => Results.Json(pipeline.GetZoneSet()));

// What the sampler actually uses (after black-bar remapping); the editor draws these as outlines.
// Transient stop: silences the output without rewriting settings.json. PUT /api/sink is configuration and
// persists, so using it to say "stop for now" left the capture server booting with no sink at all.
// Diagnostic: the frame actually handed to the sink, one entry per layout LED. Makes "which LEDs are dark"
// answerable without watching the strip.
app.MapGet("/api/ledframe", () =>
{
    var frame = pipeline.GetLastLedFrame();
    return Results.Json(new
    {
        ledCount = frame.Length,
        // ints, not byte[]: a byte array serializes as base64, which makes the payload unreadable by eye.
        colors = frame.Select(c => new[] { (int)c.R, (int)c.G, (int)c.B }).ToArray(),
    });
});

// Orderly shutdown: blanks the strip and stops the host. The tray wrapper calls this before it terminates the child,
// because a force-kill leaves WLED holding the last captured frame forever.
app.MapPost("/api/shutdown", () =>
{
    pipeline.BlankOnExit();
    app.Lifetime.StopApplication();
    return Results.Accepted();
});

app.MapPost("/api/stop", () =>
{
    pipeline.SendBlackFrame();
    pipeline.SetSink(CreateSink(new SinkSettings()));
    Console.WriteLine("  sink     : stopped by orchestrator (blanked, settings kept)");
    return Results.Accepted();
});

app.MapPost("/api/repaint", () =>
{
    pipeline.RequestRepaint();
    return Results.Accepted();
});

app.MapGet("/api/effective-zones", () => Results.Json(new ZoneSet { LedCount = pipeline.GetZoneSet().LedCount, Zones = pipeline.GetEffectiveZones() }));

// Output target and colour correction, both mutable at runtime so the orchestrator can steer this server.
app.MapGet("/api/sink", () => Results.Json(settings.Sink));

// What is actually being driven, plus each device's own LED count as WLED reports it. The editor shows this so
// the relationship between the pattern and the physical strips is visible instead of guessed.
app.MapGet("/api/outputs", async () =>
{
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(1.5) };
    var tasks = settings.Sink.EffectiveOutputs.Select(async o =>
    {
        int? leds = null;
        string? name = null;
        string? error = null;
        try
        {
            var info = await http.GetFromJsonAsync<System.Text.Json.JsonElement>($"http://{o.Host}/json/info");
            if (info.TryGetProperty("leds", out var l) && l.TryGetProperty("count", out var c) && c.TryGetInt32(out var n))
                leds = n;
            if (info.TryGetProperty("name", out var nm))
                name = nm.GetString();
        }
        catch (Exception e)
        {
            error = e.Message;
        }

        return new
        {
            host = o.Host,
            port = o.Port,
            segments = o.Segments,
            wledLeds = leds,
            wledName = name,
            error,
        };
    });

    return Results.Json(await Task.WhenAll(tasks));
});

app.MapPut("/api/sink", (SinkSettings next) =>
{
    next.Leds = Math.Max(1, next.Leds);
    next.Port = next.Port is > 0 and < 65536 ? next.Port : 21324;
    settings.Sink = next;
    SettingsStore.Save(settings);
    pipeline.SetSink(CreateSink(next));
    // Deliberately not SetLedCount: the output length no longer defines the pattern length (see SetZones).
    return Results.Accepted(value: next);
});

app.MapGet("/api/color", () => Results.Json(settings.Color));

// Night Light: what the display is doing, what the strip is therefore doing, and the mode that decides it.
app.MapGet("/api/nightlight", () =>
{
    var state = pipeline.GetNightLight();
    var gains = pipeline.GetNightLightGains();
    return Results.Json(new
    {
        available = state.Available,
        on = state.On,
        kelvin = state.Kelvin,
        effectiveKelvin = state.EffectiveKelvin,
        previewing = state.Previewing,
        source = state.Source,
        detail = state.Detail,
        mode = settings.NightLight.Mode,
        configuredKelvin = settings.NightLight.Kelvin,
        strength = settings.NightLight.Strength,
        gains = new
        {
            red = Math.Round(gains.Red, 4),
            green = Math.Round(gains.Green, 4),
            blue = Math.Round(gains.Blue, 4),
        },
    });
});

app.MapPut("/api/nightlight", (NightLightSettings next) =>
{
    next.Mode = (next.Mode ?? "auto").Trim().ToLowerInvariant();
    if (next.Mode is not ("auto" or "off" or "on"))
        return Results.BadRequest("mode must be auto, off or on");

    next.Kelvin = Math.Clamp(next.Kelvin, WindowsNightLight.MinKelvin, WindowsNightLight.MaxKelvin);
    next.Strength = Math.Clamp(next.Strength, 0, 100);
    settings.NightLight = next;
    SettingsStore.Save(settings);
    pipeline.SetNightLight(next);
    return Results.Accepted(value: new { settings.NightLight.Mode, settings.NightLight.Kelvin, settings.NightLight.Strength });
});

// Flat shape on purpose: it must match what the editor sends and reads, otherwise the page shows stale state
// while the server has the setting (which is what made the checkbox appear not to save).
app.MapGet("/api/blackbars", () => Results.Json(new
{
    enabled = settings.BlackBars.Enabled,
    thresholdPercent = settings.BlackBars.ThresholdPercent,
    maxInset = settings.BlackBars.MaxInset,
    detected = pipeline.GetBars().ToString(),
}));

app.MapPut("/api/blackbars", (BlackBarSettings next) =>
{
    settings.BlackBars = next;
    SettingsStore.Save(settings);
    pipeline.SetBlackBars(next);
    return Results.Accepted(value: next);
});

app.MapPut("/api/color", (ColorSettings next) =>
{
    next.Saturation = Math.Clamp(next.Saturation, 0, 4);
    next.Brightness = Math.Clamp(next.Brightness, 0, 4);
    next.HueShift = Math.Clamp(next.HueShift, -180, 180);
    next.HdrWhiteNits = Math.Clamp(next.HdrWhiteNits, 80, 2000);
    settings.Color = next;
    SettingsStore.Save(settings);
    pipeline.SetColorSettings(next);
    pipeline.SetHdrWhiteNits(next.HdrWhiteNits);
    return Results.Accepted(value: next);
});

app.MapGet("/api/quality", () => Results.Json(new
{
    quality = settings.Quality,
    available = source is DdaFrameSource,
    levels = new[] { "low", "medium", "high", "max" },
    restartRequired = false,
}));

app.MapPut("/api/quality", async (HttpRequest request) =>
{
    using var doc = await System.Text.Json.JsonDocument.ParseAsync(request.Body);
    string? q = doc.RootElement.TryGetProperty("quality", out var el) ? el.GetString() : null;
    q = q?.ToLowerInvariant();
    if (q is not ("low" or "medium" or "high" or "max"))
        return Results.BadRequest(new { error = "quality must be low, medium, high or max" });

    settings.Quality = q;
    SettingsStore.Save(settings);
    if (source is DdaFrameSource dda)
        dda.Quality = q;
    return Results.Accepted(value: new { quality = q });
});

app.MapPut("/api/zones", (ZoneSet set) =>
{
    pipeline.SetZones(set);
    ZoneStore.Save(set);
    return Results.Accepted(value: new { zones = set.Zones.Length });
});

// Binary transport for the hot path: 4 byte sequence + N*3 bytes. The JSON endpoint exists for humans.
app.MapGet("/api/colors.bin", () =>
{
    var (seq, colors, _, _) = pipeline.Snapshot();
    var buffer = new byte[4 + colors.Length * 3];
    BitConverter.TryWriteBytes(buffer.AsSpan(0, 4), (uint)seq);
    for (int i = 0; i < colors.Length; i++)
    {
        buffer[4 + i * 3] = colors[i].R;
        buffer[5 + i * 3] = colors[i].G;
        buffer[6 + i * 3] = colors[i].B;
    }

    return Results.Bytes(buffer, "application/octet-stream");
});

// Averages a synthetic tile that is a fraction f bright yellow and the rest dark teal, in linear scRGB just like
// the DDA surface, and reports the RGB the pipeline will send. Checks that the average is taken in display space:
// the result should move in proportion to f (f=0.1 -> about 10% of the way from teal to yellow in sRGB).
app.MapGet("/api/avgtest", (double f) =>
{
    const int w = 64, h = 64;
    f = Math.Clamp(f, 0, 1);
    int frac = (int)Math.Round(f * w);

    static double ToLinear(double s) => s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);

    // sRGB colours, converted to linear scRGB. 1.0 in scRGB is 80 nits and SDR white is 160 nits, so x2, and stored
    // as half floats because the tile is declared Rgba16Float.
    double white = 160.0 / 80.0;
    double yr = ToLinear(1.0), yg = ToLinear(0.93), yb = ToLinear(0.1);
    double tr = 0, tg = ToLinear(0.35), tb = ToLinear(0.35);

    static ushort Half(double v) => BitConverter.HalfToUInt16Bits((Half)v);

    var buf = new ushort[w * h * 4];
    for (int y = 0; y < h; y++)
    for (int x = 0; x < w; x++)
    {
        bool yellow = x < frac;
        int i = (y * w + x) * 4;
        buf[i] = Half((yellow ? yr : tr) * white);
        buf[i + 1] = Half((yellow ? yg : tg) * white);
        buf[i + 2] = Half((yellow ? yb : tb) * white);
        buf[i + 3] = Half(1.0);
    }

    var testAverager = new ZoneAverager { Transfer = TransferFunction.Linear, HdrWhiteNits = 160 };
    testAverager.ForceEncoding(FrameEncoding.Linear);

    unsafe
    {
        fixed (ushort* p = buf)
        {
            var rgb = testAverager.AverageTile(
                new FrameRef((byte*)p, w, h, w * 8, FrameFormat.Rgba16Float), new ShadowStats());
            return Results.Json(new
            {
                fraction = f,
                result = new[] { (int)rgb.R, (int)rgb.G, (int)rgb.B },
                expected = new[]
                {
                    (int)Math.Round((1 - f) * 0 + f * 255),          // R: teal 0 -> yellow 255
                    (int)Math.Round((1 - f) * 89 + f * 237),         // G: teal 0.35 -> yellow 0.93
                    (int)Math.Round((1 - f) * 89 + f * 26),          // B: teal 0.35 -> yellow 0.10
                },
            });
        }
    }
});

app.MapGet("/api/colors", () =>
{
    var (seq, colors, atMs, _) = pipeline.Snapshot();
    return Results.Json(new ColorsJson(seq, Math.Round(atMs, 1), averager.EncodingLabel, colors));
});

Console.WriteLine($"wledorch-capture listening on http://{options.Host}:{options.Port}");
Console.WriteLine($"  source   : {source.Name} ({source.Width}x{source.Height}, readback {source.Readback})");
Console.WriteLine($"  sink     : {sink.Name}");
Console.WriteLine($"  target   : {options.Fps:0} fps");
Console.WriteLine($"  night    : {pipeline.GetNightLight()}");
if (source is DdaFrameSource ddaInfo)
    Console.WriteLine($"  output   : {ddaInfo.OutputInfo}");

if (sourceNote is not null)
    Console.WriteLine($"  note     : {sourceNote}");

if (options.NoHttp)
{
    Console.WriteLine("http disabled (--no-http), Ctrl+C to stop");
    await WaitForShutdown();
}
else
{
    try
    {
        await app.RunAsync();
    }
    catch (Exception e) when (e is System.IO.IOException or System.Net.Sockets.SocketException)
    {
        // A port that cannot be bound (Hyper-V/WinNAT excluded ranges, another listener, policy) must not stop
        // the capture loop: sending colours to WLED needs no socket of our own.
        Console.Error.WriteLine($"[http] cannot bind {options.Host}:{options.Port}: {e.Message}");
        Console.Error.WriteLine("[http] capture continues headless. Check reserved ranges with:");
        Console.Error.WriteLine("[http]   netsh int ipv4 show excludedportrange protocol=tcp");
        Console.Error.WriteLine("[http] or pick another port with --port <n>.");
        await WaitForShutdown();
    }
}

static Task WaitForShutdown()
{
    var tcs = new TaskCompletionSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; tcs.TrySetResult(); };
    AppDomain.CurrentDomain.ProcessExit += (_, _) => tcs.TrySetResult();
    return tcs.Task;
}

static ZoneSet? ResolveZones(CaptureOptions options, JsonSerializerOptions jsonOptions)
{
    // Precedence: the layout edited in the web UI wins over CLI defaults, because it is the one the user tuned.
    var persisted = ZoneStore.Load();
    if (persisted is { Zones.Length: > 0 })
        return persisted;

    if (options.ZonesFile is not null && File.Exists(options.ZonesFile))
        return JsonSerializer.Deserialize<ZoneSet>(File.ReadAllText(options.ZonesFile), jsonOptions);

    if (options.Layout.Equals("ring", StringComparison.OrdinalIgnoreCase))
        return ZoneLayouts.Ring(options.WledLeds, options.RingBand);

    return null;
}

namespace AmbilightCaptureServer
{
    internal sealed class CaptureOptions
    {
        // All interfaces, both address families: the orchestrator normally runs on a different machine and pushes
        // the sink, zones and repaints over HTTP. Binding only 0.0.0.0 (IPv4) makes a hostname that resolves to
        // AAAA first hang until the client's timeout, which looks exactly like a firewall drop.
        // Use --host 127.0.0.1 to keep it local.
        public string Host { get; set; } = "*";
        public int Port { get; set; } = 7800;
        public string Source { get; set; } = "dda";
        public int Display { get; set; }
        public double Fps { get; set; } = 30;
        public string Sink { get; set; } = "none";
        public string? WledHost { get; set; }
        public int WledPort { get; set; } = 21324;
        public int WledStart { get; set; }
        public int WledLeds { get; set; } = 84;
        public string? ZonesFile { get; set; }
        public string Layout { get; set; } = "none";
        public double RingBand { get; set; } = 0.06;
        public int Tile { get; set; } = 64;
        public int SelfTestSeconds { get; set; }
        public string Transfer { get; set; } = "auto";
        public double? HdrWhiteNits { get; set; }

        /// <summary>
        /// Which composition format to ask DDA for: "float" (default, scRGB FP16) or "10bit" (PQ, half the VRAM).
        /// </summary>
        public string Surface { get; set; } = "float";

        /// <summary>Night Light mode: auto (follow Windows), off, or on (force --night-light-kelvin).</summary>
        public string? NightLight { get; set; }

        public int? NightLightKelvin { get; set; }

        public int? NightLightStrength { get; set; }
        public bool NoHttp { get; set; }
        public bool BlitBench { get; set; }

        public static CaptureOptions Parse(string[] args)
        {
            var o = new CaptureOptions();
            int i = 0;
            for (; i < args.Length; i++)
            {
                switch (args[i].ToLowerInvariant())
                {
                    case "--host": o.Host = Next(); break;
                    case "--port": o.Port = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--source": o.Source = Next(); break;
                    case "--display": o.Display = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--fps": o.Fps = double.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--sink": o.Sink = Next(); break;
                    case "--wled-host": o.WledHost = Next(); break;
                    case "--wled-port": o.WledPort = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--wled-start": o.WledStart = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--wled-leds": o.WledLeds = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--zones": o.ZonesFile = Next(); break;
                    case "--layout": o.Layout = Next(); break;
                    case "--ring-band": o.RingBand = double.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--tile": o.Tile = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--selftest": o.SelfTestSeconds = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--transfer": o.Transfer = Next(); break;
                    case "--surface": o.Surface = Next(); break;
                    case "--hdr-white": o.HdrWhiteNits = double.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--night-light": o.NightLight = Next(); break;
                    case "--night-light-kelvin": o.NightLightKelvin = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--night-light-strength": o.NightLightStrength = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--no-http": o.NoHttp = true; break;
                    case "--blit-bench": o.BlitBench = true; break;
                    default: throw new ArgumentException($"unknown option: {args[i]}");
                }
            }

            return o;

            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
        }
    }
}
