namespace AmbilightCaptureServer.Output;

/// <summary>
/// Fans one frame out to several WLED devices.
///
/// A group can hold segments on more than one device (a screen strip plus a window strip, say). The zone colours
/// are a flat run, and each device consumes the next slice of it - the same rule the per-device LED ranges already
/// follow, one level up: the zone's LED index runs across devices in the order they were configured.
/// </summary>
public sealed class MultiSink : IColorSink
{
    readonly IColorSink[] _sinks;

    public MultiSink(IEnumerable<IColorSink> sinks) => _sinks = [.. sinks];

    public string Name => string.Join(" + ", _sinks.Select(s => s.Name));

    public int LedCount => _sinks.Sum(s => s.LedCount);

    public void Send(ReadOnlySpan<Rgb> colors)
    {
        int offset = 0;
        foreach (var sink in _sinks)
        {
            int count = Math.Min(sink.LedCount, colors.Length - offset);
            if (count <= 0)
                break;

            sink.Send(colors.Slice(offset, count));
            offset += count;
        }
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
