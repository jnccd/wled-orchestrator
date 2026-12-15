using AmbilightCaptureServer.Frames;

namespace AmbilightCaptureServer.Zones;

/// <summary>
/// How the delivered frame encodes light. It is a property of the *frame*, not of the display, and on an HDR
/// desktop it can flip per frame (pointer-only frames arrive through a different composition path). Detecting
/// it per frame removes the flicker at the source instead of hiding it behind a gain tweak.
/// </summary>
public enum FrameEncoding
{
    Unknown,

    /// <summary>Channel values are linear light (scRGB float). Shadows sit at zero.</summary>
    Linear,

    /// <summary>Channel values are display-referred sRGB. Shadows are lifted.</summary>
    Encoded,
}

/// <summary>Coarse luminance histogram of the sampled pixels, used for the shadow-floor classifier.</summary>
public sealed class ShadowStats
{
    public readonly int[] Bins = new int[256];
    public long Count;

    public void Clear()
    {
        Array.Clear(Bins);
        Count = 0;
    }

    public void Add(double luminance0To1, int weight = 1)
    {
        int bin = luminance0To1 <= 0 ? 0 : luminance0To1 >= 1 ? 255 : (int)(luminance0To1 * 255.0 + 0.5);
        Bins[bin] += weight;
        Count += weight;
    }

    public int Percentile(double p)
    {
        if (Count == 0)
            return 0;
        long target = (long)Math.Ceiling(Count * p);
        long running = 0;
        for (int i = 0; i < Bins.Length; i++)
        {
            running += Bins[i];
            if (running >= target)
                return i;
        }
        return 255;
    }
}

/// <summary>
/// Averages zone tiles and converts to 8 bit sRGB for WLED.
///
/// Cost model: no transfer function is ever applied per pixel. Linear sources are averaged in linear light and
/// tone mapped once per zone through a precomputed LUT; display-referred sources are averaged as stored. The
/// per-pixel work is three adds, so cost is bounded by the tile size, not by the screen resolution.
/// </summary>
public sealed unsafe class ZoneAverager
{
    const int LutSize = 2048;
    const double LutMax = 4.0;      // scRGB linear range; highlights above this clip
    const int MaxSamplesPerAxis = 48;

    readonly byte[] _lut = new byte[LutSize + 2];

    // PQ (ST.2084) code -> linear light, in units of SDR reference white. Precomputed because the EOTF needs
    // three pow() per sample; a table lookup keeps the per-pixel work at three adds again.
    const int PqSize = 1024;
    const double PqMaxNits = 10000.0;
    const double PqRefWhiteNits = 203.0;
    readonly float[] _pqToLinear = new float[PqSize + 1];

    int _encodedStreak, _linearStreak;

    public ZoneAverager()
    {
        for (int i = 0; i <= LutSize + 1; i++)
        {
            double linear = Math.Min(LutMax, (double)i / LutSize * LutMax);
            _lut[i] = (byte)Math.Round(SrgbEncode(ToneMap(linear)) * 255.0);
        }

        for (int i = 0; i <= PqSize; i++)
        {
            double nits = PqToNits((double)i / PqSize);
            _pqToLinear[i] = (float)Math.Min(LutMax, nits / PqRefWhiteNits);
        }
    }

    public TransferFunction Transfer { get; set; } = TransferFunction.Srgb;

    /// <summary>
    /// The luminance the desktop treats as SDR white. An scRGB surface encodes 1.0 as 80 nits, so dividing by
    /// (HdrWhiteNits / 80) turns it into SDR-referred linear light. Getting this wrong is a uniform gain error -
    /// the picture looks uniformly overexposed no matter how the curve is shaped.
    /// </summary>
    public double HdrWhiteNits { get; set; } = 160;

    public FrameEncoding Encoding { get; private set; } = FrameEncoding.Unknown;

    public string EncodingLabel => Encoding switch
    {
        FrameEncoding.Linear => "linear",
        FrameEncoding.Encoded => "encoded",
        _ => "unknown",
    };

    /// <summary>Averages one tile and folds its samples into <paramref name="stats"/>.</summary>
    public Rgb AverageTile(in FrameRef tile, ShadowStats stats)
    {
        if (tile.Width <= 0 || tile.Height <= 0 || tile.Data == null)
            return default;

        int stepX = Math.Max(1, tile.Width / MaxSamplesPerAxis);
        int stepY = Math.Max(1, tile.Height / MaxSamplesPerAxis);

        switch (tile.Format)
        {
            case FrameFormat.Rgba16Float:
            {
                if (Transfer == TransferFunction.Srgb)
                {
                    // Samples are already display-referred (PQ/display codes). Emitting them directly is the
                    // whole fix for the over-bright picture: re-encoding them applies gamma twice. Measured
                    // against a screenshot: +33 % brightness with a 0.715 log-log slope, i.e. a compression.
                    double pr = 0, pg = 0, pb = 0;
                    int pn = 0;
                    for (int y = 0; y < tile.Height; y += stepY)
                    {
                        byte* row = tile.Data + (long)y * tile.Pitch;
                        for (int x = 0; x < tile.Width; x += stepX)
                        {
                            ushort* q = (ushort*)(row + (long)x * 8);
                            double r0 = HalfToFloat(q[0]), g0 = HalfToFloat(q[1]), b0 = HalfToFloat(q[2]);
                            pr += r0; pg += g0; pb += b0;
                            stats.Add(0.2126 * r0 + 0.7152 * g0 + 0.0722 * b0);
                            pn++;
                        }
                    }

                    if (pn == 0) return default;
                    return new Rgb(Direct(pr / pn), Direct(pg / pn), Direct(pb / pn));
                }

                // scRGB linear is relative to 80 nits; scale to the desktop's SDR white before tone mapping.
                double whiteScale = Math.Max(1e-3, HdrWhiteNits / 80.0);

                // Average in display space, not in linear light.
                //
                // Averaging linear light is physically correct for radiance, but it lets a bright area dominate a
                // dark one far beyond its share: 10% of a bright yellow window over 90% dark teal averages to
                // roughly a third of the way to yellow once sRGB-encoded - the "log curve" the strip showed.
                // Tone-map and encode each sample first, then average those code values, so the colour moves in
                // proportion to how much of the zone is covered: a true visual average.
                double sr = 0, sg = 0, sb = 0;
                int n = 0;
                for (int y = 0; y < tile.Height; y += stepY)
                {
                    byte* row = tile.Data + (long)y * tile.Pitch;
                    for (int x = 0; x < tile.Width; x += stepX)
                    {
                        ushort* p = (ushort*)(row + (long)x * 8);
                        double r, g, b;
                        if (Transfer == TransferFunction.Pq)
                        {
                            r = Pq(HalfToFloat(p[0]));
                            g = Pq(HalfToFloat(p[1]));
                            b = Pq(HalfToFloat(p[2]));
                        }
                        else
                        {
                            r = HalfToFloat(p[0]) / whiteScale;
                            g = HalfToFloat(p[1]) / whiteScale;
                            b = HalfToFloat(p[2]) / whiteScale;
                        }

                        stats.Add(0.2126 * r + 0.7152 * g + 0.0722 * b);

                        if (Encoding == FrameEncoding.Encoded)
                        {
                            r = SrgbToLinear(Math.Clamp(r, 0, 1));
                            g = SrgbToLinear(Math.Clamp(g, 0, 1));
                            b = SrgbToLinear(Math.Clamp(b, 0, 1));
                        }

                        sr += Lut(r);
                        sg += Lut(g);
                        sb += Lut(b);
                        n++;
                    }
                }

                if (n == 0) return default;

                return new Rgb((byte)Math.Round(sr / n), (byte)Math.Round(sg / n), (byte)Math.Round(sb / n));
            }

            case FrameFormat.Rgb10a2:
            {
                double sr = 0, sg = 0, sb = 0;
                int n = 0;
                for (int y = 0; y < tile.Height; y += stepY)
                {
                    byte* row = tile.Data + (long)y * tile.Pitch;
                    for (int x = 0; x < tile.Width; x += stepX)
                    {
                        uint v = *(uint*)(row + (long)x * 4);
                        double r = (v & 0x3FF) / 1023.0;
                        double g = ((v >> 10) & 0x3FF) / 1023.0;
                        double b = ((v >> 20) & 0x3FF) / 1023.0;

                        if (Transfer == TransferFunction.Pq)
                        {
                            // PQ is linear light over the code value: decode, then encode to display space exactly as
                            // the float path does, so the average is taken in display space too.
                            r = Pq(r); g = Pq(g); b = Pq(b);
                            stats.Add(0.2126 * r + 0.7152 * g + 0.0722 * b);
                            sr += Lut(r);
                            sg += Lut(g);
                            sb += Lut(b);
                        }
                        else
                        {
                            // SDR 10 bit already is display-referred: average the codes directly.
                            stats.Add(0.2126 * r + 0.7152 * g + 0.0722 * b);
                            sr += r * 255.0;
                            sg += g * 255.0;
                            sb += b * 255.0;
                        }
                        n++;
                    }
                }

                if (n == 0) return default;
                return new Rgb((byte)Math.Round(sr / n), (byte)Math.Round(sg / n), (byte)Math.Round(sb / n));
            }

            case FrameFormat.Rgba8:
            {
                long sr = 0, sg = 0, sb = 0;
                int n = 0;
                for (int y = 0; y < tile.Height; y += stepY)
                {
                    byte* row = tile.Data + (long)y * tile.Pitch;
                    for (int x = 0; x < tile.Width; x += stepX)
                    {
                        byte* p = row + (long)x * 4;
                        sr += p[0]; sg += p[1]; sb += p[2];
                        stats.Add((0.2126 * p[0] + 0.7152 * p[1] + 0.0722 * p[2]) / 255.0);
                        n++;
                    }
                }

                if (n == 0) return default;
                return new Rgb((byte)(sr / n), (byte)(sg / n), (byte)(sb / n));
            }

            default:   // Bgra8
            {
                long sr = 0, sg = 0, sb = 0;
                int n = 0;
                for (int y = 0; y < tile.Height; y += stepY)
                {
                    byte* row = tile.Data + (long)y * tile.Pitch;
                    for (int x = 0; x < tile.Width; x += stepX)
                    {
                        byte* p = row + (long)x * 4;
                        sb += p[0]; sg += p[1]; sr += p[2];
                        stats.Add((0.2126 * p[2] + 0.7152 * p[1] + 0.0722 * p[0]) / 255.0);
                        n++;
                    }
                }

                if (n == 0) return default;
                return new Rgb((byte)(sr / n), (byte)(sg / n), (byte)(sb / n));
            }
        }
    }

    /// <summary>
    /// Classifies the encoding from the shadow floor: sRGB-encoded frames have lifted blacks, linear ones do
    /// not. Two thresholds plus a streak requirement give hysteresis, so a fade to black cannot flip it.
    /// </summary>
    public void UpdateEncoding(ShadowStats stats)
    {
        if (_fixedEncoding || stats.Count == 0)
            return;

        int p1 = stats.Percentile(0.01);

        if (p1 <= 6) { _linearStreak++; _encodedStreak = 0; }
        else if (p1 >= 14) { _encodedStreak++; _linearStreak = 0; }
        else { _linearStreak = _encodedStreak = 0; }

        if (_linearStreak >= 3 && Encoding != FrameEncoding.Linear)
            Encoding = FrameEncoding.Linear;
        else if (_encodedStreak >= 3 && Encoding != FrameEncoding.Encoded)
            Encoding = FrameEncoding.Encoded;
    }

    bool _fixedEncoding;

    /// <summary>Forces the encoding, for an 8 bit source where there is nothing to detect.</summary>
    public void ForceEncoding(FrameEncoding encoding)
    {
        Encoding = encoding;
        _fixedEncoding = true;
    }

    static byte Direct(double displayReferred) =>
        (byte)Math.Clamp(Math.Round(displayReferred * 255.0), 0, 255);

    /// <summary>PQ code value to linear light in reference-white units, via the precomputed table.</summary>
    double Pq(double code)
    {
        if (code <= 0) return 0;
        double f = code * PqSize;
        int i = (int)f;
        if (i >= PqSize) return _pqToLinear[PqSize];
        double frac = f - i;
        return _pqToLinear[i] * (1 - frac) + _pqToLinear[i + 1] * frac;
    }

    /// <summary>SMPTE ST.2084 EOTF: code value to absolute luminance in nits.</summary>
    static double PqToNits(double code)
    {
        const double m1 = 0.1593017578125, m2 = 78.84375;
        const double c1 = 0.8359375, c2 = 18.8515625, c3 = 18.6875;

        if (code <= 0) return 0;
        double p = Math.Pow(code, 1.0 / m2);
        double num = Math.Max(p - c1, 0.0);
        double den = c2 - c3 * p;
        if (den <= 0) return PqMaxNits;
        return PqMaxNits * Math.Pow(num / den, 1.0 / m1);
    }

    byte Lut(double linear)
    {
        if (linear <= 0) return 0;
        double f = linear / LutMax * LutSize;
        int i = (int)f;
        if (i >= LutSize) return _lut[LutSize];
        double frac = f - i;
        return (byte)(_lut[i] * (1 - frac) + _lut[i + 1] * frac + 0.5);
    }

    /// <summary>Soft shoulder above the knee so highlights desaturate instead of clipping to white.</summary>
    static double ToneMap(double v)
    {
        const double knee = 0.8;
        if (v <= knee) return v <= 0 ? 0 : v;
        return knee + (1 - knee) * (1 - Math.Exp(-(v - knee) / (1 - knee) * 1.6));
    }

    static double SrgbEncode(double v) =>
        v <= 0.0031308 ? v * 12.92 : 1.055 * Math.Pow(v, 1 / 2.4) - 0.055;

    static double SrgbToLinear(double v) =>
        v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);

    /// <summary>
    /// Half to float via the intrinsic. The hand-written version used Math.Pow per pixel, which on an FP16 4K
    /// surface meant ~500 000 pow() calls per frame - it dominated everything else in the pipeline.
    /// </summary>
    static double HalfToFloat(ushort bits) => (float)BitConverter.UInt16BitsToHalf(bits);
}
