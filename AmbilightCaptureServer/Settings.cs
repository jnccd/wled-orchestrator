using System.Text.Json;

namespace AmbilightCaptureServer;

/// <summary>Where the colours go. Persisted so a restart does not lose the device target.</summary>
/// <summary>A contiguous run of physical LEDs that receives the next chunk of zone colours.</summary>
public sealed record LedRange(int Start, int Leds);

/// <summary>One WLED device and the LED ranges on it that this server drives.</summary>
public sealed record WledOutput(string Host, int Port, List<LedRange> Segments);

public sealed class SinkSettings
{
    public string Type { get; set; } = "none";
    public string? Host { get; set; }
    public int Port { get; set; } = 21324;
    public int Start { get; set; }
    public int Leds { get; set; } = 84;

    /// <summary>
    /// Optional non-contiguous output: a group may consist of several WLED segments, and only those must be
    /// painted. Zone LED indices run across the ranges in order (range 1 first), so zones do not have to know
    /// about the physical layout. Empty means "one range of Start/Leds".
    /// </summary>
    public List<LedRange>? Segments { get; set; }

    public IReadOnlyList<LedRange> EffectiveRanges =>
        Segments is { Count: > 0 } ranges ? ranges : [new LedRange(Start, Leds)];

    /// <summary>
    /// Optional multi-device output, one entry per WLED device. Zone LED indices run across the outputs in order,
    /// so with two devices the first one's LEDs come first in the frame. Empty means "one output from Host/Segments".
    /// </summary>
    public List<WledOutput>? Outputs { get; set; }

    public IReadOnlyList<WledOutput> EffectiveOutputs =>
        Outputs is { Count: > 0 } outputs
            ? outputs
            : [new WledOutput(Host ?? "", Port, [.. EffectiveRanges])];

    public int TotalLeds => EffectiveOutputs.Sum(o => o.Segments.Sum(r => r.Leds));
}

/// <summary>
/// Colour correction in HSV, applied to the averaged zone colours.
///
/// Deliberately HSV and not a per-channel curve: hue/saturation/value is what "this looks too green" maps onto,
/// and it is one conversion per *zone* (84 per frame), not per pixel. At that granularity the whole correction
/// costs a few microseconds per frame - see ColorCorrector for the numbers.
/// </summary>
public sealed class ColorSettings
{
    /// <summary>Added to the hue, degrees (-180..180).</summary>
    public double HueShift { get; set; }

    /// <summary>Multiplier on saturation (0 = greyscale, 1 = unchanged, 2 = doubled).</summary>
    public double Saturation { get; set; } = 1;

    /// <summary>Multiplier on value/brightness (0 = black, 1 = unchanged).</summary>
    public double Brightness { get; set; } = 1;

    /// <summary>
    /// Luminance the desktop treats as SDR white, in nits. Controls the overall exposure of an HDR surface
    /// (scRGB encodes 1.0 as 80 nits). Raise it if the picture looks overexposed, lower it if it looks dark.
    /// </summary>
    public double HdrWhiteNits { get; set; } = 160;
}

/// <summary>
/// Windows Night Light awareness: the display tint is applied after the compositor, so captures never contain it
/// and the strip only matches what a person sees once the same tint is applied to the zone colours.
/// </summary>
public sealed class NightLightSettings
{
    /// <summary>"auto" follows Windows, "off" ignores it, "on" forces <see cref="Kelvin"/>.</summary>
    public string Mode { get; set; } = "auto";
    /// <summary>Colour temperature used by mode "on". 6500 K means no tint at all.</summary>
    public int Kelvin { get; set; } = 3400;

    /// <summary>
    /// How much of the tint to apply, 0..100. 100 is the full adaptation to the display white point (what the
    /// screen physically does); lower it if the strip looks warmer than the screen to your eye.
    /// </summary>
    public int Strength { get; set; } = 100;
}

public sealed class AppSettings
{
    public SinkSettings Sink { get; set; } = new();
    public ColorSettings Color { get; set; } = new();
    public BlackBarSettings BlackBars { get; set; } = new();
    public NightLightSettings NightLight { get; set; } = new();

    /// <summary>
    /// How finely each zone is sampled: "low", "medium", "high" or "max".
    ///
    /// Every level samples a grid spread evenly over the zone; they differ in how much of the zone (and how many
    /// patches) is read. "max" is one patch per zone - the whole zone at full resolution, i.e. the exact average.
    /// </summary>
    public string Quality { get; set; } = "high";
}

/// <summary>Persists <c>settings.json</c> next to the executable, written atomically.</summary>
public static class SettingsStore
{
    static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    public static string Path { get; } = System.IO.Path.Combine(AppContext.BaseDirectory, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            return File.Exists(Path)
                ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(Path), Options) ?? new AppSettings()
                : new AppSettings();
        }
        catch
        {
            return new AppSettings();
        }
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            string temp = Path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(settings, Options));
            File.Move(temp, Path, overwrite: true);
        }
        catch
        {
            // best effort: the capture loop must keep running even if the disk is not writable
        }
    }
}
