using System.Diagnostics;
using AmbilightCaptureServer.Frames;
using AmbilightCaptureServer.Output;
using AmbilightCaptureServer.Zones;

namespace AmbilightCaptureServer;

/// <summary>
/// Runs the capture loop without the web host, printing one status line per second.
///
/// This exists for two reasons: it measures the pipeline's own cost without HTTP noise, and it is the only way
/// to exercise a capture backend on a machine where binding a listening socket is not possible.
/// </summary>
public static class SelfTest
{
    public static int Run(IFrameSource source, ZoneAverager averager, IColorSink sink,
        double fps, int seconds, ZoneSet zones)
    {
        var zoneList = zones.Zones.Where(z => z.Width > 0 && z.Height > 0).ToArray();
        var colors = new Rgb[zoneList.Length];
        var stats = new ShadowStats();
        var clock = Stopwatch.StartNew();
        double periodMs = 1000.0 / Math.Max(1, fps);
        double nextTick = 0;

        Console.WriteLine($"self-test: {source.Name} ({source.Format}, {source.Width}x{source.Height}, readback {source.Readback})");
        Console.WriteLine($"  zones {zoneList.Length}, target {fps:0} fps, {seconds}s, sink {sink.Name}");
        Console.WriteLine();
        Console.WriteLine("   t(s)  frame  read  skip  enc      fps   zone[0]            zone[mid]");
        Console.WriteLine("  --------------------------------------------------------------------------------");

        long frames = 0, reads = 0, skips = 0, windowFrames = 0;
        double windowStart = 0;
        int tick = 0;

        while (clock.Elapsed.TotalSeconds < seconds)
        {
            if (source.TryBeginFrame(zoneList))
            {
                stats.Clear();
                for (int i = 0; i < zoneList.Length; i++)
                    colors[i] = averager.AverageTile(source.GetZoneFrame(i), stats);
                source.EndFrame();
                averager.UpdateEncoding(stats);
                sink.Send(colors);
                frames++;
                windowFrames++;
            }
            else
            {
                skips++;
            }

            reads++;
            tick++;

            double now = clock.Elapsed.TotalMilliseconds;
            if (now - windowStart >= 1000)
            {
                double measured = windowFrames * 1000.0 / (now - windowStart);
                windowStart = now;
                windowFrames = 0;
                string z0 = colors.Length > 0 ? $"{colors[0].R},{colors[0].G},{colors[0].B}" : "-";
                string zm = colors.Length > 1 ? $"{colors[colors.Length / 2].R},{colors[colors.Length / 2].G},{colors[colors.Length / 2].B}" : "-";
                Console.WriteLine($"  {clock.Elapsed.TotalSeconds,6:0.0} {frames,6} {reads,5} {skips,5}  {averager.EncodingLabel,-7} {measured,5:0.0}   {z0,-18} {zm}");
            }

            nextTick += periodMs;
            double wait = nextTick - clock.Elapsed.TotalMilliseconds;
            if (wait > 2)
            {
                Thread.Sleep((int)(wait - 1.5));
                while (clock.Elapsed.TotalMilliseconds < nextTick)
                    Thread.SpinWait(200);
            }
            else if (wait < -periodMs * 4)
            {
                nextTick = clock.Elapsed.TotalMilliseconds;
            }
        }

        Console.WriteLine();
        Console.WriteLine($"  frames {frames}, attempts {reads}, empty {skips}, {frames / Math.Max(0.001, clock.Elapsed.TotalSeconds):0.0} fps");
        if (source is DdaFrameSource dda)
            Console.WriteLine($"  dropped pointer-only frames: {dda.SkippedNoContentFrames}");

        return frames > 0 ? 0 : 3;
    }
}
