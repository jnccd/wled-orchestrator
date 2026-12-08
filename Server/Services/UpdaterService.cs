using System.Diagnostics;
using Server.Helper;
using Server.Services.DataStore;
using Server.Services.DataStore.Types;
using Server.Services.LedTheme;
using Server.Services.CaptureServer;
using Server.Services.WledCommunicator;
namespace Server.Services;

[RegisterImplementation(ServiceRegisterType.Singleton, typeof(UpdaterService))]
public class UpdaterService(
    WledCommunicatorService communicatorService,
    CaptureServerService captureServerService,
    LedThemeProviderService ledThemeProvider,
    DataStoreService dataStore,
    LoggerService logger)
{
    Task? updateTask;
    CancellationTokenSource? cts;
    // Per-LED colors travel over UDP now, so the loop can run at 20fps. Frames are pruned in the
    // communicator when a segments colors are unchanged, and the HTTP brightness request below is
    // only sent when the value actually changes (see lastSentBrightness).
    const int ledUpdateIntervalMillis = 50;

    // Dimming is carried entirely by the color values. The alternative - lifting dim colors to full
    // range and moving the level into the servers global WLED brightness - is mathematically the
    // same picture (bri/255 * lut(liftedColor) == lut(color)), but it requires writing "bri" over
    // WLEDs JSON API while streaming realtime. WLED cannot apply a global brightness change without
    // briefly dropping out of realtime mode and rendering its own default segment colors (~one device
    // refresh, ~20ms) before the next realtime frame lands. Worse, between the two updates the strip
    // is showing *full range* colors that only the global brightness keeps dark, so any hiccup in the
    // brightness write (rate limited / failed / late) flashes the full theme colors. Keeping the
    // global brightness constant and letting the colors carry the dimming removes both flickers, at
    // no visible cost since the two forms produce the same output.
    static readonly bool ConsolidateDimmingIntoBrightness = false;
    // Brightness value last sent to each server, used to avoid spamming identical HTTP requests every tick.
    readonly Dictionary<string, int> lastSentBrightness = [];
    // Servers the update loop currently keeps in WLED realtime mode; they must be explicitly
    // released (UDP "leave live mode" frame) once they are not driven anymore, because WLEDs
    // realtime timeout byte is now 255 (= live mode until told otherwise).
    readonly HashSet<string> drivenServers = [];
    // Servers already settled this process run (driven or explicitly released), to release a WLED
    // only once when it is idle from the start (e.g. left in live mode by a previous process run).
    readonly HashSet<string> settledServers = [];

    public void StartUpdateThread()
    {
        logger.WriteLine("Starting Led Update Loop...");

        cts?.Cancel();
        updateTask?.Dispose();
        cts?.Dispose();
        cts = new CancellationTokenSource();
        updateTask = Task.Run(() =>
        {
            Task.Run(communicatorService.FindLEDs);
            var stopwatch = new Stopwatch();

            while (!cts.Token.IsCancellationRequested)
            {
                stopwatch.Restart();
                try
                {
                    UpdateLedSegments();
                }
                catch (Exception ex)
                {
                    logger.WriteLine(ex, LogLevel.Error);
                }

                int waitMillis = ledUpdateIntervalMillis - (int)stopwatch.ElapsedMilliseconds;
                if (waitMillis > 0)
                    Task.Delay(waitMillis).Wait();
            }
        }, cts.Token);
    }

    private void UpdateLedSegments()
    {
        lock (dataStore.lockject)
        {
            // Segments owned by the capture server. Collected per tick so the partition below stays a set lookup;
            // it is also the reason a device can be "driven" without the updater sending anything to it.
            var captureSegments = new HashSet<LedSegment>(
                dataStore.Data.Groups.Where(g => g.Source == GroupSource.Screen).SelectMany(g => g.LedSegments));

            foreach (var ledServer in dataStore.Data.Groups.SelectMany(x => x.LedSegments).GroupBy(x => x.WledServerAddress))
            {
                string serverAddress = ledServer.Key;
                if (!dataStore.Data.Activated)
                {
                    SetBrightnessIfChanged(serverAddress, 0);
                    ReleaseServer(serverAddress);
                    continue;
                }

                var themedSegments = new List<(LedSegment Segment, LedGroupState State)>();
                var unthemedSegments = new List<LedSegment>();
                int captureCount = 0;
                foreach (var segment in ledServer)
                {
                    // Capture-owned segments are in neither list: not painted, and - crucially - not cleared
                    // either, because ClearSegmentColors would fight the capture server on the same range.
                    if (captureSegments.Contains(segment))
                    {
                        captureCount++;
                        continue;
                    }

                    var newLedState = ledThemeProvider.GetNewLedState(segment);
                    if (newLedState != null) themedSegments.Add((segment, newLedState));
                    else unthemedSegments.Add(segment); // group has no theme
                }

                if (themedSegments.Count == 0)
                {
                    if (captureCount > 0)
                    {
                        // Every segment here belongs to the capture server, which drives the device itself.
                        // Brightness 0 or a realtime release would both fight it: a bri write drops WLED out of
                        // live mode for a frame, and CancelRealtime ends it for the whole device. Marking the
                        // server driven + settled keeps ReleaseServer from ever firing for it.
                        drivenServers.Add(serverAddress);
                        settledServers.Add(serverAddress);
                        continue;
                    }

                    // No theme drives this server anymore (e.g. the last theme was set to null):
                    // switch the whole server off instead of leaving it on its last colors.
                    SetBrightnessIfChanged(serverAddress, 0);
                    ReleaseServer(serverAddress);
                    continue;
                }

                bool consolidateDimming = ConsolidateDimmingIntoBrightness && themedSegments.Count == 1;
                if (consolidateDimming)
                {
                    var (segment, newLedState) = themedSegments[0];
                    var (colors, brightness) = ConsolidateIntoBrightness(
                        [.. newLedState.Colors.Select(x => x.HsvToRgb())],
                        newLedState.Brightness,
                        communicatorService.GetEffectiveGammaExponent(segment));

                    if (brightness <= 0)
                    {
                        // Keep the server in live mode at brightness 0 instead of releasing realtime.
                        // Leaving live mode (CancelRealtime) makes WLED flash its own non-live content
                        // (black, or the devices configured effect/color) for a tick before the next
                        // tick re-enters — the flicker to black / a different color seen during dim
                        // fades. Brightness 0 keeps the strip stably black and it reappears smoothly
                        // when brightness rises again.
                        SetBrightnessIfChanged(serverAddress, 0);
                        drivenServers.Add(serverAddress);
                        continue;
                    }

                    // The lifted colors are level-free (always up to full range), so the brightness
                    // must reach the device first: otherwise a dimming transition would show the new
                    // colors at the stale high brightness for one frame (bright flash, then black).
                    SetBrightnessIfChanged(serverAddress, brightness);
                    communicatorService.SetLedColorsOnWledSegment(colors, segment);
                    drivenServers.Add(serverAddress);
                }
                else
                {
                    int avgBrightness = (int)themedSegments.Average(s => s.State.Brightness);
                    if (avgBrightness <= 0)
                    {
                        // Brightness 0: every possible color renders identically (black), so sending
                        // color frames is pointless regardless of what the themes compute. Keep the
                        // server in live mode (black) rather than releasing it, to avoid the
                        // leave/re-enter-live-mode flicker when brightness returns.
                        SetBrightnessIfChanged(serverAddress, 0);
                        drivenServers.Add(serverAddress);
                        continue;
                    }

                    // Brightness first, then the colors: a global brightness write can knock WLED out
                    // of live mode for a moment, and the invalidation it triggers must be followed by
                    // the color frames in this same tick to immediately repaint the strips.
                    SetBrightnessIfChanged(serverAddress, avgBrightness);

                    foreach (var (segment, newLedState) in themedSegments)
                        communicatorService.SetLedColorsOnWledSegment([.. newLedState.Colors.Select(x => x.HsvToRgb())], segment);

                    drivenServers.Add(serverAddress);
                }

                // Segments whose group has no theme would otherwise keep showing their last frame;
                // clear them (one black frame each, deduped afterwards) so a null theme reads as "off".
                foreach (var segment in unthemedSegments)
                    communicatorService.ClearSegmentColors(segment);
            }
        }
    }

    // Lifts dim colors up to the full 8-bit range and moves the removed level into the (global)
    // WLED brightness. The themes HSV values stay the ground truth - only their *level* is split
    // off, so dim scenes keep hue/channel resolution instead of being crushed into the coarse
    // near-black region of the gamma table.
    //
    // The brightness is gamma-matched to keep the total light output identical: lifting the colors
    // by 1/level multiplies each channel by level^-gamma in the gamma domain, so the brightness is
    // reduced by level^gamma (with level = maxChannel/255) to compensate.
    static (ColorRgb[] Colors, int Brightness) ConsolidateIntoBrightness(
        ColorRgb[] colors, int brightness, double gammaExponent)
    {
        if (colors.Length == 0 || brightness <= 0)
            return (colors, brightness);

        int maxChannel = 0;
        foreach (var color in colors)
            maxChannel = Math.Max(maxChannel, Math.Max(color.R, Math.Max(color.G, color.B)));

        if (maxChannel <= 1 || maxChannel >= 255)
            return (colors, brightness); // all black or already full range: nothing to consolidate

        double scale = 255.0 / maxChannel;
        var lifted = new ColorRgb[colors.Length];
        for (int i = 0; i < colors.Length; i++)
            lifted[i] = new ColorRgb(
                (byte)Math.Min(255, (int)Math.Round(colors[i].R * scale)),
                (byte)Math.Min(255, (int)Math.Round(colors[i].G * scale)),
                (byte)Math.Min(255, (int)Math.Round(colors[i].B * scale)));

        if (gammaExponent <= 0.1)
            return (lifted, brightness); // no color curve in play: keep the plain level

        double level = maxChannel / 255.0;
        double dimmed = brightness * Math.Pow(level, gammaExponent);
        int dimmedBrightness = dimmed <= 0.5 ? 0 : Math.Clamp((int)Math.Round(dimmed), 1, 255);
        return (lifted, dimmedBrightness);
    }

    bool SetBrightnessIfChanged(string serverAddress, int brightness)
    {
        // Post on the first decision for a server too (e.g. right after a restart, when the device
        // may still be at an arbitrary brightness), not only when the value differs from before.
        if (lastSentBrightness.TryGetValue(serverAddress, out var lastSent) && lastSent == brightness) return false;
        // Only treat the value as sent when the request actually went out. SetBrightnessOnWledServer
        // is rate-limited (100ms cooldown); recording the intended value anyway desyncs the device
        // brightness from what we believe is on the strip, which shows up as a flicker during fades.
        if (!communicatorService.SetBrightnessOnWledServer(brightness, serverAddress)) return false;
        lastSentBrightness[serverAddress] = brightness;

        // Writing the global brightness through WLEDs JSON API makes the device briefly render its own
        // (default) content, so force this servers color frames to be re-sent by the call that follows
        // in this same tick instead of letting the unchanged-picture skip delay the repaint until the
        // keep-alive interval elapsed.
        communicatorService.InvalidateSentColors(serverAddress);

        // Same reasoning for any range the capture server owns. InvalidateSentColors only covers what this
        // process writes; the capture server has to re-send its own frames, and on a static screen it produces
        // none, so it needs to be told.
        captureServerService.RequestRepaint();
        return true;
    }

    void ReleaseServer(string serverAddress)
    {
        // Tell the WLED to leave live mode once: when we were actively driving it, or the first time
        // we settle this server this run (covers WLEDs left in live mode by a previous process run).
        if (drivenServers.Remove(serverAddress) || !settledServers.Contains(serverAddress))
        {
            communicatorService.CancelRealtimeOnWledServer(serverAddress);
            settledServers.Add(serverAddress);
        }
    }
}
