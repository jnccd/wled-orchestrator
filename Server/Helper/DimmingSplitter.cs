namespace Server.Helper;

/// <summary>
/// Splits a dim picture into slightly brighter colors plus a lower global WLED brightness.
///
/// The themes carry all of their dimming in the color values. At low levels that crushes the hue into
/// the coarse near-black end of the gamma table (a dim orange becomes rgb(1,0,0), i.e. red). Lifting
/// the colors back up and moving the removed level into the global brightness keeps the hue intact
/// without changing the total light output: showing color <c>c</c> at full brightness is the same
/// picture as showing <c>c / level</c> at brightness <c>level^gamma</c>.
///
/// The split has to stay safe while the brightness write is in flight: the brightness travels over
/// HTTP (slow, and WLED applies it a moment after the request) while the colors stream over UDP
/// (fast). During that window the device can be on either the old or the new brightness, so the colors
/// on the strip must be safe for the *brighter* of the two. Lifting for that value makes the picture
/// exact at the brighter brightness and only ever darker at the lower one - never brighter than the
/// state asks for. Once the write has landed, the colors are lifted for the new value, which is what
/// makes them reach full range.
/// </summary>
public static class DimmingSplitter
{
    /// <summary>
    /// How far the picture may drift from the global brightness before that brightness is moved. Every
    /// write makes WLED leave realtime mode for a moment, so the brightness follows a fade in steps and
    /// the (per frame, UDP) colors carry the difference. With this factor the colors still reach at
    /// least ~93% of full range, so the hue resolution the split is for is kept.
    /// </summary>
    public const double BrightnessStepFactor = 1.2;

    public static int MaxChannel(ColorRgb[] colors)
    {
        var max = 0;
        foreach (var color in colors)
            max = Math.Max(max, Math.Max(color.R, Math.Max(color.G, color.B)));
        return max;
    }

    /// <summary>
    /// The global brightness that shows this state exactly once its colors are lifted to full range.
    /// 0 means the picture is so dim that no 8 bit brightness can represent it; the caller should
    /// switch the strip off instead of sending colors.
    ///
    /// Deliberately rounded <b>down</b>: a brightness that is even a fraction too high would make the
    /// lifted colors clip and the strip brighter than the state asks for.
    /// </summary>
    public static int ExactBrightness(ColorRgb[] colors, int stateBrightness, double gammaExponent)
    {
        if (colors.Length == 0 || stateBrightness <= 0)
            return 0;

        var level = MaxChannel(colors) / 255.0;
        return (int)Math.Clamp(Math.Floor(stateBrightness * Math.Pow(level, EffectiveGamma(gammaExponent))), 0, 255);
    }

    /// <summary>
    /// The brightness to use for the next frame: the current one while the picture is close enough to
    /// it, otherwise the exact one. Keeps brightness writes (and the realtime glitch each causes) rare
    /// during fades.
    /// </summary>
    public static int StepBrightness(int currentBrightness, int exactBrightness)
    {
        if (currentBrightness <= 0)
            return exactBrightness;
        if (exactBrightness > currentBrightness * BrightnessStepFactor
            || exactBrightness < currentBrightness / BrightnessStepFactor)
            return exactBrightness;
        return currentBrightness;
    }

    /// <summary>
    /// Lifts the colors so the picture looks right at <paramref name="safeBrightness"/>, which must be
    /// at least the brightest brightness the device can currently be showing. At the exact brightness
    /// the brightest channel ends up at full range; at a brighter safe value the colors stay dimmer,
    /// which is what keeps the strip from ever showing more light than the state asks for.
    /// </summary>
    public static ColorRgb[] LiftFor(ColorRgb[] colors, int stateBrightness, int safeBrightness, double gammaExponent)
    {
        if (colors.Length == 0 || stateBrightness <= 0 || MaxChannel(colors) <= 0)
            return Black(colors.Length);

        var safe = Math.Clamp(safeBrightness, 1, 255);
        // WLED scales the (already gamma corrected) bytes we send linearly, so lifting by
        // (stateBrightness / safeBrightness)^(1/gamma) keeps the total light identical.
        var lift = Math.Pow(stateBrightness / (double)safe, 1.0 / EffectiveGamma(gammaExponent));

        var lifted = new ColorRgb[colors.Length];
        for (var i = 0; i < colors.Length; i++)
            // Truncating (not rounding) keeps every channel at or below the intended level: an 8 bit
            // rounding step up would already be brighter than the state asks for.
            lifted[i] = new ColorRgb(
                (byte)Math.Clamp((int)(colors[i].R * lift), 0, 255),
                (byte)Math.Clamp((int)(colors[i].G * lift), 0, 255),
                (byte)Math.Clamp((int)(colors[i].B * lift), 0, 255));
        return lifted;
    }

    static ColorRgb[] Black(int length)
    {
        var black = new ColorRgb[length];
        for (var i = 0; i < length; i++)
            black[i] = new ColorRgb(0, 0, 0);
        return black;
    }

    // A gamma of 1 or below is a linear ramp (the communicator builds no lookup table there).
    static double EffectiveGamma(double gammaExponent) => gammaExponent <= 0.1 ? 1 : gammaExponent;
}
