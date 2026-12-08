using System.Net.Http.Json;
using Server.Services.DataStore;
using Server.Services.DataStore.Types;

namespace Server.Services.CaptureServer;

/// <summary>
/// Owns the relationship between the orchestrator and the AmbilightCaptureServer.
///
/// The split is deliberate: the capture server owns the screen, its zone mapping and its WLED output; the
/// orchestrator owns *which groups are screen-driven* and therefore which LED ranges, and pushes only that. The
/// traffic is one small PUT per capture server when something changed - no image data, no per-frame coupling.
///
/// The address is per group (it belongs to the group's configuration, like a theme's parameters), so two groups
/// can point at different capture servers, and two groups sharing one server get their ranges merged into that
/// server's single sink.
/// </summary>
[RegisterImplementation(ServiceRegisterType.Singleton, typeof(CaptureServerService))]
public class CaptureServerService(DataStoreService dataStore, LoggerService logger)
{
    /// <summary>WLED's default UDP realtime port; the capture server's own default.</summary>
    const int WledRealtimePort = 21324;

    static readonly TimeSpan ReconcileInterval = TimeSpan.FromSeconds(5);

    readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(3) };

    /// <summary>Last target pushed per capture server, so the loop stays silent at steady state.</summary>
    readonly Dictionary<string, string> lastPushed = new(StringComparer.OrdinalIgnoreCase);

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

    public async Task Reconcile()
    {
        foreach (var target in BuildTargets())
        {
            string key = $"{target.Host}|{target.Port}|{target.Start}|{target.Leds}";
            if (lastPushed.TryGetValue(target.Url, out var previous) && previous == key)
                continue;

            using var body = JsonContent.Create(new
            {
                type = "wled",
                host = target.Host,
                port = target.Port,
                start = target.Start,
                leds = target.Leds,
            });

            using var response = await http
                .PutAsync($"{target.Url.TrimEnd('/')}/api/sink", body)
                .ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                lastPushed[target.Url] = key;
                logger.WriteLine($"[capture] {target.Url}: {target.Host} LEDs {target.Start}..{target.Start + target.Leds - 1}");
            }
            else
            {
                logger.WriteLine($"[capture] {target.Url}: sink push failed ({(int)response.StatusCode})", LogLevel.Warn);
            }
        }
    }

    /// <summary>
    /// Asks the capture servers to re-send their last colours. Needed after a global brightness write on a device
    /// that themes and capture both use: the write drops WLED out of live mode for a frame, and a static screen
    /// produces no new frames, so without this the capture-owned range would stay at the device's own content.
    /// </summary>
    public void RequestRepaint()
    {
        foreach (string url in ScreenGroupUrls())
        {
            string target = url;
            _ = Task.Run(async () =>
            {
                try { using var response = await http.PostAsync($"{target.TrimEnd('/')}/api/repaint", null).ConfigureAwait(false); }
                catch (Exception e) { logger.WriteLine(e, LogLevel.Debug); }
            });
        }
    }

    string[] ScreenGroupUrls()
    {
        lock (dataStore.lockject)
        {
            return dataStore.Data.Groups
                .Where(g => g.Source == GroupSource.Screen && !string.IsNullOrWhiteSpace(g.CaptureServerUrl))
                .Select(g => g.CaptureServerUrl!.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
    }

    List<(string Url, string Host, int Port, int Start, int Leds)> BuildTargets()
    {
        var targets = new List<(string Url, string Host, int Port, int Start, int Leds)>();

        lock (dataStore.lockject)
        {
            var byUrl = dataStore.Data.Groups
                .Where(g => g.Source == GroupSource.Screen && !string.IsNullOrWhiteSpace(g.CaptureServerUrl))
                .GroupBy(g => g.CaptureServerUrl!.Trim(), StringComparer.OrdinalIgnoreCase);

            foreach (var group in byUrl)
            {
                var segments = group.SelectMany(g => g.LedSegments).ToList();
                if (segments.Count == 0)
                    continue;

                // One capture server drives one device: its sink is a single host and LED range.
                var addresses = segments.Select(s => s.WledServerAddress).Distinct().ToList();
                if (addresses.Count > 1)
                    logger.WriteLine($"[capture] {group.Key}: groups span {addresses.Count} WLED devices; only {addresses[0]} is driven", LogLevel.Warn);

                var selected = segments.Where(s => s.WledServerAddress == addresses[0]).ToList();
                int start = selected.Min(s => s.Start);
                int end = selected.Max(s => s.Start + s.Length);

                string host = Uri.TryCreate(addresses[0], UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host)
                    ? uri.Host
                    : addresses[0];

                targets.Add((group.Key, host, WledRealtimePort, start, Math.Max(1, end - start)));
            }
        }

        return targets;
    }
}
