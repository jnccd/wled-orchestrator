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

    // Whether dimming is carried by the colors alone, or split into lifted colors plus a lower global
    // WLED brightness (see DimmingSplitter) - that keeps dim hues from collapsing into the near-black
    // end of the gamma table (a dim orange rendering as rgb(1,0,0) red). Toggled at runtime through
    // DataStoreRoot.ConsolidateDimmingIntoBrightness.
    //
    // The catch is that the brightness write goes over HTTP while the colors stream over UDP: the
    // device can be on the old or the new brightness for the whole request, and WLED briefly leaves
    // realtime mode when it applies it. That is handled by never lifting the colors beyond the
    // brightest brightness the device can currently be on (see SafeBrightness), so the strip can only
    // ever be too dark for a moment - never brighter than the state asks for.
    // Brightness value last written to each server, used to avoid spamming identical HTTP requests
    // every tick and as the brightness the strip is known to be on.
    readonly Dictionary<string, int> lastSentBrightness = [];
    // The value before the last write and when that write went out: WLED applies a brightness change a
    // little after accepting it, so for a moment the strip can still be showing the old brightness.
    readonly Dictionary<string, int> previousBrightness = [];
    readonly Dictionary<string, DateTime> brightnessSentAt = [];
    static readonly TimeSpan BrightnessSettleTime = TimeSpan.FromMilliseconds(100);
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

                // Only one segment can be dimmed through the global brightness, and only when nothing
                // else on that device (the capture server) needs its own brightness: the value is
                // shared by everything the WLED renders. The split also assumes the orchestrator
                // pre-applies the gamma curve (the device then only scales by its brightness), so a
                // device that gamma corrects realtime data itself stays on the plain color path.
                var colorCorrection = communicatorService.ColorCorrections.GetValueOrDefault(serverAddress)
                    ?? WledColorCorrection.DefaultFallback;
                bool consolidateDimming = dataStore.Data.ConsolidateDimmingIntoBrightness
                    && themedSegments.Count == 1
                    && captureCount == 0
                    && !colorCorrection.DeviceAppliesGammaItself;
                if (consolidateDimming)
                {
                    var (segment, newLedState) = themedSegments[0];
                    var gamma = communicatorService.GetEffectiveGammaExponent(segment);
                    var rgbColors = newLedState.Colors.Select(x => x.HsvToRgb()).ToArray();
                    var exactBrightness = DimmingSplitter.ExactBrightness(rgbColors, newLedState.Brightness, gamma);

                    if (exactBrightness <= 0)
                    {
                        // The state is too dim for any 8 bit brightness to show: switch the server off.
                        // Put the *reference* colors (dimmed at full brightness) on the strip first, so
                        // a held back brightness write (cooldown, failed request) cannot leave the
                        // lifted full range colors of the previous state showing at the old brightness.
                        communicatorService.SetLedColorsOnWledSegment(
                            DimmingSplitter.LiftFor(rgbColors, newLedState.Brightness, 255, gamma), segment);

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

                    // Keep the global brightness where it is while the picture is close to it and let
                    // the colors carry the difference: every write makes WLED leave realtime for a
                    // moment, so the brightness follows a fade in steps instead of every frame.
                    var currentBrightness = lastSentBrightness.TryGetValue(serverAddress, out var lastBrightness)
                        ? lastBrightness
                        : 255;
                    var targetBrightness = DimmingSplitter.StepBrightness(currentBrightness, exactBrightness);
                    var safeBrightness = SafeBrightness(serverAddress, targetBrightness);
                    var safeColors = DimmingSplitter.LiftFor(rgbColors, newLedState.Brightness, safeBrightness, gamma);

                    if (targetBrightness == currentBrightness)
                    {
                        // No write this tick: the safe brightness is what the device is on (or the one
                        // it may still be leaving), so these colors are exact or only slightly dim.
                        communicatorService.SetLedColorsOnWledSegment(safeColors, segment);
                    }
                    else
                    {
                        // Send a frame that is safe for *either* brightness before moving it: while the
                        // request runs the strip can already be on the new brightness, and a frame
                        // lifted for the brighter of the two is never brighter than the state asks for.
                        communicatorService.SetLedColorsOnWledSegment(safeColors, segment);

                        // Blocking: returns after WLED accepted the change. The repaint that follows
                        // covers the realtime drop the write causes; the fully lifted colors only go
                        // out once the settle time passed (SafeBrightness), so a device that applies
                        // the change a moment later cannot show them at the old, higher brightness.
                        SetBrightnessIfChanged(serverAddress, targetBrightness);
                        communicatorService.SetLedColorsOnWledSegment(safeColors, segment);
                    }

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

                    // Raising the global brightness while the strip still shows the *lifted* colors of a
                    // consolidation run would flash them at full range (switching the split off does
                    // exactly that, since it puts the brightness back to the state value). Put the
                    // plain reference colors on the strip first: they are safe at any brightness, and
                    // the brightness then only ever goes up to where they are the intended picture.
                    var currentBrightness = lastSentBrightness.TryGetValue(serverAddress, out var lastBrightness)
                        ? lastBrightness
                        : -1;
                    var raisingBrightness = currentBrightness < 0 || avgBrightness > currentBrightness;
                    if (raisingBrightness)
                        foreach (var (segment, newLedState) in themedSegments)
                            communicatorService.SetLedColorsOnWledSegment([.. newLedState.Colors.Select(x => x.HsvToRgb())], segment);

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

    // The brightest brightness the device can be on right now, i.e. the value the colors have to be
    // lifted for to stay safe: the last brightness we wrote, plus - for a moment after a write - the
    // one before it (WLED applies a change a little after accepting it) and the value we are asking
    // for next. Never written to means "unknown", which is assumed full brightness.
    int SafeBrightness(string serverAddress, int targetBrightness)
    {
        if (!lastSentBrightness.TryGetValue(serverAddress, out var lastSent))
            return 255;

        var safe = Math.Max(targetBrightness, lastSent);
        if (previousBrightness.TryGetValue(serverAddress, out var previous)
            && brightnessSentAt.TryGetValue(serverAddress, out var sentAt)
            && DateTime.Now - sentAt < BrightnessSettleTime)
            safe = Math.Max(safe, previous);

        return Math.Clamp(safe, 1, 255);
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

        // Remember what the device is leaving: it can still be on that value for a moment.
        previousBrightness[serverAddress] = lastSentBrightness.TryGetValue(serverAddress, out var before) ? before : 255;
        lastSentBrightness[serverAddress] = brightness;
        brightnessSentAt[serverAddress] = DateTime.Now;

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
