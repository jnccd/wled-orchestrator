namespace AmbilightCaptureServer;

/// <summary>
/// Generated zone layouts, so a first test against a real strip needs no config file.
///
/// The ring is the common case: LEDs around the four edges of the screen, in the order a single strip is wired.
/// Top runs left to right, right runs top to bottom, bottom runs right to left, left runs bottom to top - the
/// usual serpentine so LED index follows the wire.
/// </summary>
public static class ZoneLayouts
{
    /// <summary>Builds a perimeter ring of <paramref name="total"/> zones.</summary>
    public static ZoneSet Ring(int total, double band = 0.06)
    {
        total = Math.Max(4, total);
        band = Math.Clamp(band, 0.01, 0.4);

        // Horizontal edges get the majority of a 16:9 ring; the exact split is not important, consistency is.
        int top = (int)Math.Round(total * 0.357);
        int side = Math.Max(1, (total - 2 * top) / 2);
        top = Math.Max(1, (total - 2 * side) / 2);
        int bottom = total - top - 2 * side;

        var zones = new List<Zone>(total);
        int index = 0;

        for (int i = 0; i < top; i++, index++)
            zones.Add(new Zone($"top-{index}", (double)i / top, 0, 1.0 / top, band, Led: index));

        for (int i = 0; i < side; i++, index++)
            zones.Add(new Zone($"right-{index}", 1 - band, (double)i / side, band, 1.0 / side, Led: index));

        for (int i = 0; i < bottom; i++, index++)
            zones.Add(new Zone($"bottom-{index}", 1 - (double)(i + 1) / bottom, 1 - band, 1.0 / bottom, band, Led: index));

        for (int i = 0; i < side; i++, index++)
            zones.Add(new Zone($"left-{index}", 0, 1 - (double)(i + 1) / side, band, 1.0 / side, Led: index));

        return new ZoneSet { Source = $"ring total={total} band={band}", Zones = zones.ToArray() };
    }
}
