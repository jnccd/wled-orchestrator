using AmbilightCaptureServer;

namespace AmbilightCaptureServer.NightLight;

/// <summary>
/// Applies the display's Night Light tint to the zone colours.
///
/// The capture backends hand us the *untinted* desktop: Windows applies Night Light in the composition/scanout path,
/// after anything a capture API can see. A person looking at the screen sees the warm version, so the strip only
/// matches once the same tint is applied here.
///
/// The tint is a set of per-channel gains in **linear light**, so the LUT below decodes sRGB, multiplies and
/// re-encodes. It is rebuilt only when the state changes, which makes applying it three table lookups per zone -
/// the same order as the existing HSV correction, and far below anything worth measuring.
/// </summary>
public sealed class NightLightFilter
{
    /// <summary>How often the registry is re-read. Windows updates it when the schedule fires.</summary>
    public const int RefreshIntervalMs = 5000;

    private sealed record Tint(bool Identity, byte[] Lut, NightLightState State, double Red, double Green, double Blue);

    private static readonly Tint Neutral =
        new(true, IdentityLut(), NightLightState.Unavailable("not read yet"), 1, 1, 1);

    private volatile Tint _tint = Neutral;
    private volatile NightLightSettings _settings = new();
    private long _nextRefresh;

    public NightLightState State => _tint.State;

    public (double Red, double Green, double Blue) Gains => (_tint.Red, _tint.Green, _tint.Blue);

    public void Configure(NightLightSettings settings)
    {
        _settings = settings;
        _nextRefresh = 0;
        Refresh();
    }

    /// <summary>Re-reads the state when the interval has elapsed; cheap enough to call every frame.</summary>
    public void RefreshIfDue()
    {
        if (Environment.TickCount64 < _nextRefresh)
            return;

        Refresh();
    }

    public void Refresh()
    {
        _nextRefresh = Environment.TickCount64 + RefreshIntervalMs;

        var settings = _settings;
        var state = Resolve(settings);
        int kelvin = state.On ? state.EffectiveKelvin : WindowsNightLight.MaxKelvin;

        if (!state.On || kelvin >= WindowsNightLight.MaxKelvin)
        {
            // Identity tint, but the *state* still has to be published: the API and the startup banner report what
            // Windows says, including "off right now, scheduled 22:00-07:00, 2525 K".
            if (!_tint.Identity || !_tint.State.Equals(state))
                _tint = new Tint(true, IdentityLut(), state, 1, 1, 1);

            return;
        }

        var (r, g, b) = GainsFor(kelvin);
        double strength = Math.Clamp(settings.Strength, 0, 100) / 100.0;
        r = 1 + (r - 1) * strength;
        g = 1 + (g - 1) * strength;
        b = 1 + (b - 1) * strength;

        _tint = strength <= 0
            ? new Tint(true, IdentityLut(), state, 1, 1, 1)
            : new Tint(false, BuildLut(r, g, b), state, r, g, b);
    }

    /// <summary>
    /// Turns the configured mode plus the Windows state into the tint that should be applied: "auto" follows
    /// Windows, "off" ignores it, "on" forces the configured temperature (useful when testing without waiting for
    /// the schedule).
    /// </summary>
    private static NightLightState Resolve(NightLightSettings settings)
    {
        switch (settings.Mode?.Trim().ToLowerInvariant())
        {
            case "off":
                return new NightLightState(true, false, WindowsNightLight.MaxKelvin, false, "override", "off by configuration");

            case "on":
                return new NightLightState(
                    true, true,
                    Math.Clamp(settings.Kelvin, WindowsNightLight.MinKelvin, WindowsNightLight.MaxKelvin),
                    false, "override", "forced by configuration");
        }

        var windows = WindowsNightLight.Read();
        if (windows.Available)
            return windows;

        // Registry unreadable (older Windows, locked-down machine): fall back to nothing rather than guessing a tint.
        return new NightLightState(false, false, WindowsNightLight.MaxKelvin, false, "auto", windows.Detail);
    }

    /// <summary>
    /// Per-channel gains for a colour temperature, in linear light, normalised so the strongest channel is 1.
    ///
    /// The blackbody chromaticity comes from the Planckian locus approximation (Kim et al., as used by every
    /// colour-temperature tool), converted to linear sRGB. Normalising on the maximum keeps hue and never clips -
    /// a warm tint loses a little overall brightness, which is what the display does too.
    /// </summary>
    public static (double Red, double Green, double Blue) GainsFor(int kelvin)
    {
        kelvin = Math.Clamp(kelvin, WindowsNightLight.MinKelvin, WindowsNightLight.MaxKelvin);
        if (kelvin >= WindowsNightLight.MaxKelvin)
            return (1, 1, 1);

        double t = kelvin;
        double t2 = t * t;
        double t3 = t2 * t;

        // CIE 1931 chromaticity of the Planckian radiator at t (valid 1667..25000 K).
        double x = t <= 4000
            ? -0.2661239e9 / t3 - 0.2343589e6 / t2 + 0.8776956e3 / t + 0.179910
            : -3.0258469e9 / t3 + 2.1070379e6 / t2 + 0.2226347e3 / t + 0.240390;

        double y = t <= 2222
            ? -1.1063814 * x * x * x - 1.34811020 * x * x + 2.18555832 * x - 0.20219683
            : t <= 4000
                ? -0.9549476 * x * x * x - 1.37418593 * x * x + 2.09137015 * x - 0.16748867
                : 3.0817580 * x * x * x - 5.87338670 * x * x + 3.75112997 * x - 0.37001483;

        if (y <= 0)
            return (1, 1, 1);

        double X = x / y;
        double Z = (1 - x - y) / y;

        // Linear sRGB (D65) from XYZ with Y = 1.
        double r = 3.2406 * X - 1.5372 - 0.4986 * Z;
        double g = -0.9689 * X + 1.8758 + 0.0415 * Z;
        double b = 0.0557 * X - 0.2040 + 1.0570 * Z;

        double max = Math.Max(r, Math.Max(g, b));
        if (max <= 0)
            return (1, 1, 1);

        return (r / max, g / max, b / max);
    }

    /// <summary>Applies the tint in place. A no-op while Night Light is off.</summary>
    public void Apply(Span<Rgb> colors)
    {
        var tint = _tint;
        if (tint.Identity)
            return;

        var lut = tint.Lut;
        for (int i = 0; i < colors.Length; i++)
        {
            var c = colors[i];
            colors[i] = new Rgb(lut[c.R], lut[256 + c.G], lut[512 + c.B]);
        }
    }

    private static byte[] BuildLut(double red, double green, double blue)
    {
        var lut = new byte[768];
        for (int v = 0; v < 256; v++)
        {
            double linear = SrgbDecode(v / 255.0);
            lut[v] = SrgbEncode(linear * red);
            lut[256 + v] = SrgbEncode(linear * green);
            lut[512 + v] = SrgbEncode(linear * blue);
        }

        return lut;
    }

    private static byte[] IdentityLut()
    {
        var lut = new byte[768];
        for (int v = 0; v < 256; v++)
        {
            lut[v] = lut[256 + v] = lut[512 + v] = (byte)v;
        }

        return lut;
    }

    private static double SrgbDecode(double s) =>
        s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);

    private static byte SrgbEncode(double linear)
    {
        linear = Math.Clamp(linear, 0, 1);
        double s = linear <= 0.0031308 ? linear * 12.92 : 1.055 * Math.Pow(linear, 1 / 2.4) - 0.055;
        return (byte)Math.Clamp(Math.Round(s * 255.0), 0, 255);
    }
}
