namespace AmbilightCaptureServer.Output;

/// <summary>
/// Fans one frame out to several WLED devices.
///
/// A group can hold segments on more than one device (a screen strip plus a window strip, say). Each device shows
/// the same pattern, resampled to its own length, so the zone LED numbering never depends on how many devices are
/// involved or how long they are.
/// </summary>
public sealed class MultiSink : IColorSink
{
    readonly IColorSink[] _sinks;

    public MultiSink(IEnumerable<IColorSink> sinks) => _sinks = [.. sinks];

    public string Name => string.Join(" + ", _sinks.Select(s => s.Name));

    public int LedCount => _sinks.Sum(s => s.LedCount);

    public void Send(ReadOnlySpan<Rgb> colors)
    {
        // Mirror, not slice: every device shows the same picture. Mirroring is what a multi-segment group means
        // physically (the screen pattern on both strips), and it keeps zone LED indices independent of how many
        // devices or which lengths are involved. Each sink resamples to its own LED count.
        foreach (var sink in _sinks)
            sink.Send(colors);
    }

    public void Release()
    {
        foreach (var sink in _sinks)
            sink.Release();
    }

    public void Dispose()
    {
        foreach (var sink in _sinks)
            sink.Dispose();
    }
}
