namespace AmbilightCaptureServer;

/// <summary>
/// HSV correction for averaged zone colours.
///
/// Cost: one RGB→HSV→RGB round trip per zone, not per pixel. For 84 zones at 30 fps that is ~2 500 conversions
/// per second, roughly 5-10 microseconds per frame - about 0.03 % of one core. This is the one place in the
/// pipeline where "do it properly" is free, because the expensive part (per-pixel work) already happened during
/// averaging. The same correction applied per pixel at 4K would be ~250 million conversions per second, which is
/// why it belongs here and not in the sampler.
/// </summary>
public static class ColorCorrector
{
    public static bool IsIdentity(ColorSettings s) =>
        Math.Abs(s.HueShift) < 0.01 &&
        Math.Abs(s.Saturation - 1) < 0.001 &&
        Math.Abs(s.Brightness - 1) < 0.001;

    public static Rgb Apply(Rgb color, ColorSettings settings)
    {
        if (IsIdentity(settings))
            return color;

        double r = color.R / 255.0, g = color.G / 255.0, b = color.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double delta = max - min;

        double hue = 0;
        if (delta > 0)
        {
            if (max == r) hue = ((g - b) / delta) % 6;
            else if (max == g) hue = (b - r) / delta + 2;
            else hue = (r - g) / delta + 4;
            hue *= 60;
            if (hue < 0) hue += 360;
        }

        double saturation = max <= 0 ? 0 : delta / max;

        hue = (hue + settings.HueShift) % 360;
        if (hue < 0) hue += 360;
        saturation = Math.Clamp(saturation * settings.Saturation, 0, 1);
        double value = Math.Clamp(max * settings.Brightness, 0, 1);

        double chroma = value * saturation;
        double second = chroma * (1 - Math.Abs(hue / 60 % 2 - 1));
        double match = value - chroma;

        double rr = 0, gg = 0, bb = 0;
        if (hue < 60) { rr = chroma; gg = second; }
        else if (hue < 120) { rr = second; gg = chroma; }
        else if (hue < 180) { gg = chroma; bb = second; }
        else if (hue < 240) { gg = second; bb = chroma; }
        else if (hue < 300) { rr = second; bb = chroma; }
        else { rr = chroma; bb = second; }

        return new Rgb(ToByte(rr + match), ToByte(gg + match), ToByte(bb + match));

        static byte ToByte(double v) => (byte)Math.Clamp(Math.Round(v * 255.0), 0, 255);
    }
}
