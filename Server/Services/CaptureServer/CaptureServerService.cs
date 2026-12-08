using System.Net.Http.Json;
using Server.Services.DataStore;
using Server.Services.DataStore.Types;

namespace Server.Services.CaptureServer;

/// <summary>
/// Owns the relationship between the orchestrator and the AmbilightCaptureServer.
///
/// The split is deliberate: the capture server owns the screen, its zone mapping and its WLED output; the
/// orchestrator owns *which groups are screen-driven* and therefore which LED ranges, and pushes only that. The
/// traffic is one small PUT every few seconds when something changed - no image data, and no per-frame coupling.
/// </summary>
[RegisterImplementation(ServiceRegisterType.Singleton, typeof(CaptureServerService))]
public class CaptureServerService(DataStoreService dataStore, LoggerService logger)
{
    /// <summary>WLED's default UDP realtime port; the capture server's own default.</summary>
    const int WledRealtimePort = 21324;

    static readonly TimeSpan ReconcileInterval = TimeSpan.FromSeconds(5);

    readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(3) };
    string? _lastPushed;

    public void Start()
    {
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try { await Reconcile(); }
                catch (Exception e) { logger.WriteLine(e, LogLevel.Debug); }

                await Task.Delay(ReconcileInterval);
            }
        });
    }

    /// <summary>
    /// Pushes the output target the capture server should drive, derived from the screen groups. Idempotent: the
    /// request is only made when the derived target changed, so the loop is quiet at steady state.
    /// </summary>
    public async Task Reconcile()
    {
        string? url = dataStore.Data.CaptureServerUrl;
        if (string.IsNullOrWhiteSpace(url))
            return;

        var sink = BuildSink();
        if (sink is null)
        {
            _lastPushed = null;
            return;
        }

        var (host, port, start, leds) = sink.Value;
        string key = $"{url}|{host}|{port}|{start}|{leds}";
        if (key == _lastPushed)
            return;

        using var body = JsonContent.Create(new { type = "wled", host, port, start, leds });
        using var response = await http.PutAsync($"{url.TrimEnd('/')}/api/sink", body).ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
        {
            _lastPushed = key;
            logger.WriteLine($"[capture] {host} LEDs {start}..{start + leds - 1} -> capture server");
        }
        else
        {
            logger.WriteLine($"[capture] sink push failed: {(int)response.StatusCode}", LogLevel.Warn);
        }
    }

    /// <summary>
    /// Asks the capture server to re-send its last colours. Needed after a global brightness write on a device that
    /// themes and capture both use: the write drops WLED out of live mode for a frame, and a static screen produces
    /// no new frames, so without this the capture-owned range would stay at the device's own content until the
    /// screen changed.
    /// </summary>
    public void RequestRepaint()
    {
        string? url = dataStore.Data.CaptureServerUrl;
        if (string.IsNullOrWhiteSpace(url))
            return;

        _ = Task.Run(async () =>
        {
            try { using var response = await http.PostAsync($"{url.TrimEnd('/')}/api/repaint", null).ConfigureAwait(false); }
            catch (Exception e) { logger.WriteLine(e, LogLevel.Debug); }
        });
    }

    (string Host, int Port, int Start, int Leds)? BuildSink()
    {
        lock (dataStore.lockject)
        {
            var screenSegments = dataStore.Data.Groups
                .Where(g => g.Source == GroupSource.Screen)
                .SelectMany(g => g.LedSegments)
                .ToList();

            if (screenSegments.Count == 0)
                return null;

            // One capture server drives one device for now: its sink is a single host/LED range.
            var addresses = screenSegments.Select(s => s.WledServerAddress).Distinct().ToList();
            if (addresses.Count > 1)
                logger.WriteLine($"[capture] screen groups span {addresses.Count} WLED devices; only {addresses[0]} is driven", LogLevel.Warn);

            var segments = screenSegments.Where(s => s.WledServerAddress == addresses[0]).ToList();
            int start = segments.Min(s => s.Start);
            int end = segments.Max(s => s.Start + s.Length);

            string host = Uri.TryCreate(addresses[0], UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host)
                ? uri.Host
                : addresses[0];

            return (host, WledRealtimePort, start, Math.Max(1, end - start));
        }
    }
}
