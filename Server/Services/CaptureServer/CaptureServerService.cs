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

    // Generous: a LAN round trip is milliseconds, so a timeout here means the packet went nowhere (firewall,
    // AAAA record with nothing listening, wrong host) rather than "the box is slow".
    readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(10) };

    /// <summary>Last target pushed per capture server, so the loop stays silent at steady state.</summary>
    readonly Dictionary<string, string> lastPushed = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Capture servers currently being driven. Used to notice servers that should stop.</summary>
    readonly HashSet<string> activeUrls = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>When a URL stopped being driven, so a stop is only sent once it stays gone for a while.</summary>
    readonly Dictionary<string, DateTime> missingSince = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Grace period before a server that lost its last screen group is told to stop. Moving a segment out
    /// and back in again is a normal editing action and must not blank the strip in between.</summary>
    static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(10);

    /// <summary>URLs that already failed, so a retry every 5 s logs once instead of flooding.</summary>
    readonly HashSet<string> failing = new(StringComparer.OrdinalIgnoreCase);

    string? lastTargetSignature;

    public void Start()
    {
        Console.WriteLine("[capture] reconciler started");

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
        var targets = BuildTargets();
        var currentUrls = targets.Select(t => t.Url).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Groups that stopped being screen-driven (switched to a theme, moved away, deleted) release their
        // server. Without this the capture server keeps painting a range that something else now owns - the
        // strip then shows a fight between two writers.
        foreach (string stale in activeUrls.Where(u => !currentUrls.Contains(u)).ToList())
        {
            if (!missingSince.TryGetValue(stale, out var since))
            {
                missingSince[stale] = DateTime.UtcNow;
                continue;
            }

            if (DateTime.UtcNow - since < StopGrace)
                continue;

            missingSince.Remove(stale);
            activeUrls.Remove(stale);
            lastPushed.Remove(stale);
            if (await SendAsync(stale, null, "/api/stop").ConfigureAwait(false))
                logger.WriteLine($"[capture] {stale}: no screen groups left, told it to stop");
        }

        foreach (string url in currentUrls)
        {
            activeUrls.Add(url);
            missingSince.Remove(url);
        }

        // Announce the derived targets whenever they change: without this the loop is silent and a wrong
        // (or unreachable) address looks exactly like "the integration does nothing".
        string signature = string.Join(";", targets.Select(t => $"{t.Url}|{t.Host}|{Describe(t.Ranges)}"));
        if (signature != lastTargetSignature)
        {
            lastTargetSignature = signature;
            if (targets.Count == 0)
                logger.WriteLine("[capture] no screen group with a capture server address - nothing pushed");
            else
                foreach (var t in targets)
                    Console.WriteLine($"[capture] target {t.Url} -> {t.Host} LEDs {Describe(t.Ranges)}");
        }

        foreach (var target in targets)
        {
            string key = $"{target.Host}|{target.Port}|{Describe(target.Ranges)}";
            if (lastPushed.TryGetValue(target.Url, out var previous) && previous == key)
                continue;

            // start/leds stay for older capture servers (they then paint one contiguous block); segments is the
            // precise description and leaves the gaps between the group's WLED segments untouched.
            var body = new
            {
                type = "wled",
                host = target.Host,
                port = target.Port,
                start = target.Ranges[0].Start,
                leds = target.Ranges.Sum(r => r.Leds),
                segments = target.Ranges.Select(r => new { start = r.Start, leds = r.Leds }),
            };

            if (await SendAsync(target.Url, body, "/api/sink").ConfigureAwait(false))
            {
                lastPushed[target.Url] = key;
                logger.WriteLine($"[capture] {target.Url}: sink pushed ({target.Host} LEDs {Describe(target.Ranges)})");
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
        foreach (string url in activeUrls.ToArray())
        {
            string target = url;
            _ = Task.Run(async () =>
            {
                try
                {
                    using var response = await http
                        .PostAsync($"{target.TrimEnd('/')}/api/repaint", null)
                        .ConfigureAwait(false);
                }
                catch (Exception e) { logger.WriteLine(e, LogLevel.Debug); }
            });
        }
    }

    async Task<bool> SendAsync(string url, object? body, string path)
    {
        try
        {
            using var content = body is null ? null : JsonContent.Create(body);
            using var response = body is null
                ? await http.PostAsync($"{url.TrimEnd('/')}{path}", null).ConfigureAwait(false)
                : await http.PutAsync($"{url.TrimEnd('/')}{path}", content).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                // 404 is not a network problem: it means the capture server build predates this endpoint.
                LogFailure(url, (int)response.StatusCode == 404
                    ? $"{path} not found - the capture server is running an older build"
                    : $"HTTP {(int)response.StatusCode}");
                return false;
            }

            if (failing.Remove(url))
                logger.WriteLine($"[capture] {url}: reachable again");

            return true;
        }
        catch (Exception e)
        {
            // Warn, not Debug: an unreachable address is the most likely reason this feature "does nothing".
            LogFailure(url, e.Message);
            return false;
        }
    }

    void LogFailure(string url, string reason)
    {
        lastPushed.Remove(url);
        if (!failing.Add(url))
            return;

        // Say what to check: this failure mode is almost always the network, not the capture server.
        logger.WriteLine(
            $"[capture] {url}: cannot reach capture server - {reason}. " +
            "Check from this machine: curl -sS -m 5 " + url.TrimEnd('/') + "/api/health " +
            "(firewall, hostname resolution, or an IPv6 address with nothing listening)",
            LogLevel.Warn);
    }

    List<(string Url, string Host, int Port, List<(int Start, int Leds)> Ranges)> BuildTargets()
    {
        var targets = new List<(string Url, string Host, int Port, List<(int Start, int Leds)> Ranges)>();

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

                // A group may hold several WLED segments, so push the ranges rather than one block from the
                // lowest start to the highest end: that block would paint the LEDs in between, which belong to
                // whatever else uses the device.
                var selected = segments.Where(s => s.WledServerAddress == addresses[0]).ToList();
                var ranges = selected
                    .Where(s => s.Length > 0)
                    .OrderBy(s => s.Start)
                    .Select(s => (Start: s.Start, Leds: s.Length))
                    .ToList();

                if (ranges.Count == 0)
                    continue;

                ranges = Merge(ranges);

                string host = Uri.TryCreate(addresses[0], UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host)
                    ? uri.Host
                    : addresses[0];

                targets.Add((group.Key, host, WledRealtimePort, ranges));
            }
        }

        return targets;
    }

    /// <summary>Coalesces adjacent or overlapping ranges so a multi-segment group needs as few packets as possible.</summary>
    static List<(int Start, int Leds)> Merge(List<(int Start, int Leds)> ranges)
    {
        var merged = new List<(int Start, int Leds)>();
        foreach (var range in ranges)
        {
            if (merged.Count > 0)
            {
                var last = merged[^1];
                int lastEnd = last.Start + last.Leds;
                if (range.Start <= lastEnd)
                {
                    int end = Math.Max(lastEnd, range.Start + range.Leds);
                    merged[^1] = (last.Start, end - last.Start);
                    continue;
                }
            }

            merged.Add(range);
        }

        return merged;
    }

    static string Describe(List<(int Start, int Leds)> ranges) =>
        string.Join(", ", ranges.Select(r => $"{r.Start}..{r.Start + r.Leds - 1}"));
}
