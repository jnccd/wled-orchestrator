namespace AmbilightCaptureServer;

/// <summary>
/// A screen region whose average colour feeds one or more LEDs. Coordinates are normalised to the captured
/// source (0..1 on both axes), not to screen pixels, so the same config survives resolution changes.
/// </summary>
/// <param name="Id">Stable id; the orchestrator maps zones to LED ranges by this.</param>
/// <param name="X">Left edge, 0..1.</param>
/// <param name="Y">Top edge, 0..1.</param>
/// <param name="Width">Width, 0..1.</param>
/// <param name="Height">Height, 0..1.</param>
/// <param name="Inset">
/// Shrinks the zone by this fraction of its smaller side before sampling. Used to keep the bezel, the
/// mouse pointer and letterbox edges out of the average.
/// </param>
public sealed record Zone(string Id, double X, double Y, double Width, double Height, double Inset = 0, int? Led = null)
{
    public (double X, double Y, double W, double H)? ToPixelRect(int width, int height)
    {
        double x = Math.Clamp(X, 0, 1), y = Math.Clamp(Y, 0, 1);
        double w = Math.Clamp(Width, 0, 1 - x), h = Math.Clamp(Height, 0, 1 - y);
        if (w <= 0 || h <= 0)
            return null;

        double insetX = Inset * Math.Min(w, h) * 0.5;
        double insetY = insetX;
        x += insetX; y += insetY; w -= 2 * insetX; h -= 2 * insetY;
        if (w <= 0 || h <= 0)
            return null;

        return (x * width, y * height, Math.Max(1, w * width), Math.Max(1, h * height));
    }
}

/// <summary>The zone table pushed by the orchestrator.</summary>
public sealed class ZoneSet
{
    /// <summary>Free-text origin, e.g. "group:Nothingburger". Informational only.</summary>
    public string? Source { get; set; }

    public Zone[] Zones { get; set; } = [];
}

public readonly record struct Rgb(byte R, byte G, byte B);

/// <summary>Health/status payload; also used by the orchestrator's discovery.</summary>
public sealed record Health(
    string Service,
    string Version,
    string Backend,
    string Readback,
    string Encoding,
    int Width,
    int Height,
    string Format,
    int Zones,
    double TargetFps,
    double MeasuredFps,
    long Frames,
    long FrameErrors,
    double LastFrameAgeMs,
    double LastFrameMs,
    string? Note);

public sealed record ColorsJson(long Seq, double AtMs, string Encoding, Rgb[] Colors);
