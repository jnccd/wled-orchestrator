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
/// can point at different capture servers. A group may hold segments on several WLED devices; those are pushed as
/// separate outputs, and the capture server slices one frame across them in the order given here.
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

    // Counted during BuildTargets so the "nothing pushed" line can say which of the two states it is.
    int screenGroupCount;
    int screenSegmentCount;

    public void Start()
    {
        Console.WriteLine("[capture] reconciler started");

        _ = Task.Run(async () =>
        {
            while (true)
            {
                try { await Reconcile(); }
                catch (Exception e) { Console.WriteLine($"[capture] reconcile failed: {e}"); }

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
        string signature = string.Join(";", targets.Select(t => $"{t.Url}|{Describe(t.Outputs)}"));
        if (signature != lastTargetSignature)
        {
            lastTargetSignature = signature;
            if (targets.Count == 0)
            {
                // Two different situations, and they need different fixes: no group is screen-driven at all,
                // versus a screen group that currently holds no LED segments (which is what moving its last
                // segment out looks like).
                Console.WriteLine(screenGroupCount == 0
                    ? "[capture] no group is set to 'Capture Server' - nothing pushed"
                    : $"[capture] {screenGroupCount} 'Capture Server' group(s) hold no LED segments right now - nothing pushed");
            }
            else
                foreach (var t in targets)
                    Console.WriteLine($"[capture] target {t.Url} -> {Describe(t.Outputs)}");
        }

        foreach (var target in targets)
        {
            string key = Describe(target.Outputs);
            if (lastPushed.TryGetValue(target.Url, out var previous) && previous == key)
                continue;

            var first = target.Outputs[0];

            // host/start/leds stay for older capture servers (they then paint one contiguous block on one
            // device); outputs is the precise description: one entry per WLED device, each with its own ranges.
            var body = new
            {
                type = "wled",
                host = first.Host,
                port = WledRealtimePort,
                start = first.Ranges[0].Start,
                leds = first.Ranges.Sum(r => r.Leds),
                outputs = target.Outputs.Select(o => new
                {
                    host = o.Host,
                    port = WledRealtimePort,
                    segments = o.Ranges.Select(r => new { start = r.Start, leds = r.Leds }),
                }),
            };

            if (await SendAsync(target.Url, body, "/api/sink").ConfigureAwait(false))
            {
                lastPushed[target.Url] = key;
                logger.WriteLine($"[capture] {target.Url}: sink pushed ({Describe(target.Outputs)})");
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

    List<(string Url, List<(string Host, List<(int Start, int Leds)> Ranges)> Outputs)> BuildTargets()
    {
        var targets = new List<(string Url, List<(string Host, List<(int Start, int Leds)> Ranges)> Outputs)>();

        screenGroupCount = 0;
        screenSegmentCount = 0;

        lock (dataStore.lockject)
        {
            var byUrl = dataStore.Data.Groups
                .Where(g => g.Source == GroupSource.Screen && !string.IsNullOrWhiteSpace(g.CaptureServerUrl))
                .GroupBy(g => g.CaptureServerUrl!.Trim(), StringComparer.OrdinalIgnoreCase);

            foreach (var group in byUrl)
            {
                screenGroupCount += group.Count();

                var segments = group.SelectMany(g => g.LedSegments).Where(s => s.Length > 0).ToList();
                screenSegmentCount += segments.Count;
                if (segments.Count == 0)
                    continue;

                // One output per WLED device, ordered by where the device first appears in the group. That makes
                // the zone -> LED numbering follow the segment order shown in the UI instead of the alphabet:
                // ordering by address put a 300-LED window strip before the 84-LED screen strip, so zones 0..83
                // - authored for the screen - painted the beginning of the window.
                var outputs = segments
                    .Select((segment, index) => (segment, index))
                    .GroupBy(x => x.segment.WledServerAddress)
                    .OrderBy(g => g.Min(x => x.index))
                    .Select(g => (
                        Host: HostOf(g.Key),
                        Ranges: Merge(g.Select(x => x.segment)
                            .OrderBy(s => s.Start)
                            .Select(s => (Start: s.Start, Leds: s.Length))
                            .ToList())))
                    .ToList();

                targets.Add((group.Key, outputs));
            }
        }

        return targets;
    }

    static string HostOf(string address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host)
            ? uri.Host
            : address;

    /// <summary>Coalesces adjacent or overlapping ranges so a multi-segment device needs as few packets as possible.</summary>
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

    static string DescribeRanges(List<(int Start, int Leds)> ranges) =>
        string.Join(", ", ranges.Select(r => $"{r.Start}..{r.Start + r.Leds - 1}"));

    static string Describe(List<(string Host, List<(int Start, int Leds)> Ranges)> outputs) =>
        string.Join(" | ", outputs.Select(o => $"{o.Host} LEDs {DescribeRanges(o.Ranges)}"));
}
