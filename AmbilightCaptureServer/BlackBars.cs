namespace AmbilightCaptureServer;

/// <summary>Black-bar handling, off by default. Costs nothing when disabled.</summary>
public sealed class BlackBarSettings
{
    public bool Enabled { get; set; }

    /// <summary>A row/column counts as a bar when its mean luminance is below this percentage of full scale.</summary>
    public double ThresholdPercent { get; set; } = 2;

    /// <summary>Bars are only searched for within this fraction of each edge, so a dark scene is not mistaken for one.</summary>
    public double MaxInset { get; set; } = 0.35;
}

/// <summary>Normalised insets of the black bars that were found.</summary>
public readonly record struct BarInsets(double Top, double Bottom, double Left, double Right)
{
    public static readonly BarInsets None = new(0, 0, 0, 0);

    public bool IsNone => Top <= 1e-4 && Bottom <= 1e-4 && Left <= 1e-4 && Right <= 1e-4;

    public override string ToString() =>
        $"t{Top:P1} b{Bottom:P1} l{Left:P1} r{Right:P1}";
}

/// <summary>
/// Detects letterbox and pillarbox bars and remaps zones into the remaining content rectangle.
///
/// Cost: it runs on a small pooled luminance grid (not the frame), at most once per second, and only when the
/// feature is enabled - a 320 wide capture plus a few thousand additions. Doing this per frame, or on the 4K
/// surface, would cost orders of magnitude more for information that changes when a video starts.
/// </summary>
public static class BlackBars
{
    /// <summary>Finds bars in a <paramref name="w"/>x<paramref name="h"/> luminance grid (0..255 per cell).</summary>
    public static BarInsets Detect(ReadOnlySpan<byte> luma, int w, int h, BlackBarSettings settings)
    {
        if (w < 4 || h < 4 || luma.Length < w * h)
            return BarInsets.None;

        double threshold = Math.Clamp(settings.ThresholdPercent, 0.1, 30) / 100.0 * 255.0;
        int maxY = Math.Max(1, (int)(h * Math.Clamp(settings.MaxInset, 0.05, 0.45)));
        int maxX = Math.Max(1, (int)(w * Math.Clamp(settings.MaxInset, 0.05, 0.45)));

        int top = 0;
        while (top < maxY && RowMean(luma, w, top) < threshold) top++;

        int bottom = 0;
        while (bottom < maxY && RowMean(luma, w, h - 1 - bottom) < threshold) bottom++;

        int left = 0;
        while (left < maxX && ColumnMean(luma, w, h, left) < threshold) left++;

        int right = 0;
        while (right < maxX && ColumnMean(luma, w, h, w - 1 - right) < threshold) right++;

        // All four edges black is almost certainly a dark scene, not a windowed video.
        if (top + bottom >= h - 2 || left + right >= w - 2)
            return BarInsets.None;

        return new BarInsets((double)top / h, (double)bottom / h, (double)left / w, (double)right / w);
    }

    static double RowMean(ReadOnlySpan<byte> luma, int w, int y)
    {
        int sum = 0;
        var row = luma.Slice(y * w, w);
        foreach (byte b in row) sum += b;
        return (double)sum / w;
    }

    static double ColumnMean(ReadOnlySpan<byte> luma, int w, int h, int x)
    {
        int sum = 0;
        for (int y = 0; y < h; y++) sum += luma[y * w + x];
        return (double)sum / h;
    }

    /// <summary>
    /// Slides each zone inside the content rectangle, keeping its size.
    ///
    /// Translating rather than clipping is deliberate: a zone overlapping a bar is moved to the nearest edge of the
    /// picture, so the LEDs around the screen still sample the picture's edges at their original width and height.
    /// Clipping instead shrank them to the sliver that overlapped the content, which made the top and bottom runs
    /// visibly thinner than the rest. Only a zone larger than the content itself is scaled down.
    /// </summary>
    public static Zone[] Remap(IReadOnlyList<Zone> zones, BarInsets bars)
    {
        if (bars.IsNone)
            return zones.ToArray();

        double contentLeft = bars.Left;
        double contentRight = 1 - bars.Right;
        double contentTop = bars.Top;
        double contentBottom = 1 - bars.Bottom;
        if (contentRight - contentLeft <= 0.05 || contentBottom - contentTop <= 0.05)
            return zones.ToArray();

        double contentWidth = contentRight - contentLeft;
        double contentHeight = contentBottom - contentTop;

        var result = new List<Zone>(zones.Count);
        foreach (var z in zones)
        {
            double w = Math.Min(z.Width, contentWidth);
            double h = Math.Min(z.Height, contentHeight);

            // Clamp the position so the full rect sits inside the picture: a zone in the bar keeps its size and
            // moves to the edge, and a zone already inside the picture does not move at all.
            double x = Math.Clamp(z.X, contentLeft, contentRight - w);
            double y = Math.Clamp(z.Y, contentTop, contentBottom - h);

            result.Add(z with { X = x, Y = y, Width = w, Height = h });
        }

        return result.ToArray();
    }
}
