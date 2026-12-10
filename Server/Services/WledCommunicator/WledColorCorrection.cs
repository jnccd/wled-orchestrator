using Newtonsoft.Json.Linq;

namespace Server.Services.WledCommunicator;

/// <summary>
/// Color-correction info for one WLED server, derived from its /json/cfg response.
///
/// WLED gamma-corrects the colors it renders itself (effects, JSON API writes) using a per-channel
/// gamma lookup table, but by default skips that correction for UDP realtime data (setting
/// "if.live.no-gc" / "gamma correction handled by source"). Because the orchestrator now sends
/// colors over UDP realtime, it re-applies the same gamma curve client-side so the output looks
/// identical to the old JSON per-LED transport.
/// </summary>
public class WledColorCorrection
{
    /// <summary>
    /// Fallback for servers that do not answer /json/cfg (or return an unparsable payload):
    /// gamma curve 2.8 with realtime correction skipped, the classic defaults of WLED 0.13/0.14/0.15.
    /// </summary>
    public static readonly WledColorCorrection DefaultFallback = new(2.8, deviceAppliesGammaItself: false);

    /// <summary>Gamma value the device applies to non-realtime colors ("light.gc.col"); 1.0 when color gamma is disabled on the device.</summary>
    public double GammaValue { get; }

    /// <summary>True when the device corrects realtime data itself ("if.live.no-gc" == false) so raw colors should be sent.</summary>
    public bool DeviceAppliesGammaItself { get; }

    WledColorCorrection(double gammaValue, bool deviceAppliesGammaItself)
    {
        GammaValue = gammaValue;
        DeviceAppliesGammaItself = deviceAppliesGammaItself;
    }

    /// <summary>
    /// Exponent actually used for the client-side lookup table of one segment. A per-segment override
    /// (&gt; 0) wins; otherwise the devices own reported gamma (<see cref="GammaValue"/>) is used.
    /// </summary>
    public double EffectiveGammaExponent(double? gammaExponentOverride) =>
        gammaExponentOverride is > 0 ? gammaExponentOverride.Value : GammaValue;

    /// <summary>
    /// Lookup table replicating the gamma curve WLED applies to its own output (wled00/colors.cpp,
    /// <c>GammaCurve::decode</c>): a power curve with a short linear toe near black instead of a plain
    /// <c>pow(x, gamma)</c>. Null when no client-side correction is needed (effective exponent &lt;= 1.0,
    /// or the device corrects realtime itself).
    /// </summary>
    public byte[]? BuildGammaLut(double? gammaExponentOverride)
    {
        double effective = EffectiveGammaExponent(gammaExponentOverride);
        if (effective <= 1.0 || DeviceAppliesGammaItself)
            return null;

        var lut = new byte[256];
        for (int i = 0; i < 256; i++)
            lut[i] = (byte)(DecodeWledGamma(i / 255.0, effective) * 255.0 + 0.5);
        return lut;
    }

    /// <summary>
    /// WLEDs <c>GammaCurve::decode</c> (wled00/colors.cpp): linear toe up to the transition point, then
    /// <c>pow((x + c) / c1, gamma)</c>. The black offset lifts the low and mid tones compared to a plain
    /// power law, which is what makes WLED render its own effects the way it does.
    /// </summary>
    static double DecodeWledGamma(double x, double gamma)
    {
        const double srgbBlack = 0.0009; // lower black level means shorter toe (WLEDs constant)
        double t = Math.Pow(srgbBlack, 1.0 / gamma);
        double transition = t / (gamma - t * (gamma - 1.0));
        double offset = transition * (gamma - 1.0);
        double scale = 1.0 + offset;

        return x <= transition
            ? x * srgbBlack / transition
            : Math.Pow((x + offset) / scale, gamma);
    }

    /// <summary>
    /// Parses a WLED /json/cfg payload into correction settings. Returns null when the payload is
    /// unusable so the caller can fall back to <see cref="DefaultFallback"/>.
    /// </summary>
    public static WledColorCorrection? FromCfgJson(string? cfgJson)
    {
        if (string.IsNullOrWhiteSpace(cfgJson))
            return null;

        try
        {
            var root = JObject.Parse(cfgJson);

            var gcCol = root["light"]?["gc"]?["col"];
            if (gcCol == null)
                return null; // unexpected payload shape; let the caller use the fallback

            double gamma = gcCol.Value<double>();
            // arlsDisableGammaCorrection; defaults to true on WLED (correction handled by the source)
            bool realtimeSkipsGamma = root["if"]?["live"]?["no-gc"]?.Value<bool>() ?? true;

            if (gamma < 1.0 || gamma > 3.0)
                gamma = 1.0; // WLED sanitizes out-of-range values the same way

            return new WledColorCorrection(gamma, deviceAppliesGammaItself: !realtimeSkipsGamma);
        }
        catch
        {
            return null;
        }
    }
}
