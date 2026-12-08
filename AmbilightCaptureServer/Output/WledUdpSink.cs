using System.Net;
using System.Net.Sockets;
using System.Text;

namespace AmbilightCaptureServer.Output;

public interface IColorSink : IDisposable
{
    string Name { get; }

    /// <summary>How many LEDs of a frame this sink consumes. Used to slice one frame across several devices.</summary>
    int LedCount { get; }

    void Send(ReadOnlySpan<Rgb> colors);

    /// <summary>Called when the source stops producing colours (deactivation, source failure).</summary>
    void Release();
}

/// <summary>Does nothing; the colours are only served over HTTP.</summary>
public sealed class NullSink : IColorSink
{
    public string Name => "none";

    public int LedCount => 0;

    public void Send(ReadOnlySpan<Rgb> colors) { }

    public void Release() { }

    public void Dispose() { }
}

/// <summary>
/// Sends the zone colours to a WLED device over UDP realtime (DNRGB), the same channel the orchestrator uses.
///
/// Deliberate choices, learned from the orchestrator's WledCommunicatorService:
/// - one datagram per frame when the strip fits in the MTU (84 LEDs = 256 bytes), chunked only if not;
/// - the endpoint is resolved **once** into an IPEndPoint (the string overload re-resolves per send);
/// - brightness is pinned once at start and never written again, because a `bri` write drops WLED out of
///   live mode for a frame and that shows up as a flicker;
/// - the realtime timeout byte is 255 so the picture persists while the screen is static.
/// </summary>
public sealed class WledUdpSink : IColorSink
{
    const byte DnRgbProtocol = 4;
    const byte RealtimeTimeoutSecs = 255;
    const int MaxPacketBytes = 1400;

    readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    readonly IPEndPoint _endpoint;
    readonly byte[] _frame = new byte[MaxPacketBytes];
    readonly LedRange[] _ranges;
    readonly object _lock = new();

    public WledUdpSink(string host, int port, IReadOnlyList<LedRange> ranges)
    {
        _endpoint = new IPEndPoint(Resolve(host), port);
        _ranges = [.. ranges.Where(r => r.Leds > 0)];
        LedCount = _ranges.Sum(r => r.Leds);
        PinBrightnessToMax(host, port);
    }

    public string Name => _ranges.Length == 1
        ? $"wled-udp {_endpoint} start={_ranges[0].Start}+{_ranges[0].Leds}"
        : $"wled-udp {_endpoint} {_ranges.Length} segments ({LedCount} LEDs)";

    public int LedCount { get; }

    static IPAddress Resolve(string host)
    {
        if (IPAddress.TryParse(host, out var ip))
            return ip;
        var addresses = Dns.GetHostAddresses(host);
        return Array.Find(addresses, a => a.AddressFamily == AddressFamily.InterNetwork)
               ?? throw new InvalidOperationException($"no IPv4 address for '{host}'");
    }

    /// <summary>
    /// Sets global brightness to max once, so WLED never needs to be told again at runtime.
    ///
    /// Fire and forget on purpose: this is a network call to a device that may be slow or absent, and it must never
    /// stall the caller - a runtime sink swap would otherwise hang an HTTP request for the full timeout.
    /// </summary>
    void PinBrightnessToMax(string host, int port)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
                var body = new StringContent("{\"bri\":255}", Encoding.UTF8, "application/json");
                using var response = await http.PostAsync($"http://{host}/json/state", body);
            }
            catch
            {
                // Not fatal: the device keeps whatever brightness it has. The next send still paints colours.
            }
        });
    }

    public void Send(ReadOnlySpan<Rgb> colors)
    {
        if (colors.Length == 0)
            return;

        // Every range mirrors the same pattern: segments of one group show the same picture, whatever their
        // length. A range that is longer than the pattern is interpolated up, a shorter one down.
        foreach (var range in _ranges)
            SendRange(colors, range.Start, range.Leds);
    }

    /// <summary>
    /// Samples the pattern at <paramref name="count"/> positions. Linear between neighbours, so a 84-zone pattern
    /// stretched over a 300 LED strip stays smooth instead of showing blocks.
    /// </summary>
    static Rgb Sample(ReadOnlySpan<Rgb> source, int index, int count)
    {
        if (source.Length == count)
            return source[index];

        double t = (index + 0.5) * source.Length / count - 0.5;
        if (t <= 0) return source[0];
        if (t >= source.Length - 1) return source[^1];

        int i0 = (int)t;
        double f = t - i0;
        var a = source[i0];
        var b = source[i0 + 1];
        return new Rgb(
            (byte)Math.Round(a.R + (b.R - a.R) * f),
            (byte)Math.Round(a.G + (b.G - a.G) * f),
            (byte)Math.Round(a.B + (b.B - a.B) * f));
    }

    void SendRange(ReadOnlySpan<Rgb> pattern, int startIndex, int ledCount)
    {
        int colorsLength = ledCount;
        const int header = 4;   // protocol, timeout, start index high/low
        int perPacket = (MaxPacketBytes - header) / 3;

        for (int offset = 0; offset < colorsLength; offset += perPacket)
        {
            int count = Math.Min(perPacket, colorsLength - offset);
            _frame[0] = DnRgbProtocol;
            _frame[1] = RealtimeTimeoutSecs;
            int start = startIndex + offset;
            _frame[2] = (byte)(start >> 8);
            _frame[3] = (byte)start;

            int p = header;
            for (int i = 0; i < count; i++)
            {
                var c = Sample(pattern, offset + i, colorsLength);
                _frame[p++] = c.R;
                _frame[p++] = c.G;
                _frame[p++] = c.B;
            }

            lock (_lock)
            {
                try { _socket.SendTo(_frame.AsSpan(0, p), _endpoint); }
                catch (SocketException) { /* unreachable device: the next frame retries */ }
            }
        }
    }

    /// <summary>Takes the device out of live mode so it returns to its own effects.</summary>
    public void Release()
    {
        Span<byte> cancel = stackalloc byte[] { DnRgbProtocol, 0 };
        lock (_lock)
        {
            try { _socket.SendTo(cancel, _endpoint); }
            catch (SocketException) { }
        }
    }

    public void Dispose() => _socket.Dispose();
}
