using System.Runtime.InteropServices;
using AmbilightCaptureServer.Frames;

namespace AmbilightCaptureServer;

/// <summary>
/// Encodes a captured frame as a BMP for the editor, downscaled by nearest neighbour.
///
/// 16 bit float frames are tone mapped exactly like the LED path does it (soft shoulder + sRGB encode), so the
/// preview shows what the strip gets rather than a clipped linear buffer. An 8 bit surface is passed through as
/// stored. BMP because it needs no encoder: 54 byte header plus rows.
/// </summary>
public static unsafe class BmpWriter
{
        /// <summary>
    /// Encodes a BMP of the frame.
    ///
    /// <paramref name="rowStep"/> &gt; 1 means the buffer at <paramref name="source"/> holds only every nth *row* of a
    /// frame that is <paramref name="height"/> rows tall - which is how the preview is made cheap: the copy out of
    /// the duplicated surface only takes the rows the preview needs (a quarter of them), instead of a whole 4K
    /// float frame. Horizontal sampling still happens here, so the output keeps the right aspect ratio.
    /// </summary>
    public static byte[]? Write(byte* source, int width, int height, int pitch, FrameFormat format, TransferFunction transfer, int maxWidth, double hdrWhiteNits = 160, int rowStep = 1)
    {
        if (source == null || width <= 0 || height <= 0)
            return null;

        rowStep = Math.Max(1, rowStep);
        int scale = Math.Max(1, (int)Math.Ceiling((double)width / Math.Max(1, maxWidth)));
        int outW = Math.Max(1, width / scale);
        int outH = Math.Max(1, height / scale);

        int rowSize = ((outW * 3) + 3) & ~3;
        int pixelBytes = rowSize * outH;
        var bmp = new byte[54 + pixelBytes];

        bmp[0] = (byte)'B'; bmp[1] = (byte)'M';
        BitConverter.TryWriteBytes(bmp.AsSpan(2), 54 + pixelBytes);
        BitConverter.TryWriteBytes(bmp.AsSpan(10), 54);
        BitConverter.TryWriteBytes(bmp.AsSpan(14), 40);
        BitConverter.TryWriteBytes(bmp.AsSpan(18), outW);
        BitConverter.TryWriteBytes(bmp.AsSpan(22), outH);
        BitConverter.TryWriteBytes(bmp.AsSpan(26), (ushort)1);
        BitConverter.TryWriteBytes(bmp.AsSpan(28), (ushort)24);
        BitConverter.TryWriteBytes(bmp.AsSpan(34), pixelBytes);
        BitConverter.TryWriteBytes(bmp.AsSpan(38), 2835);
        BitConverter.TryWriteBytes(bmp.AsSpan(42), 2835);

        int offset = 54;
        for (int y = outH - 1; y >= 0; y--)          // BMP rows are bottom-up
        {
            byte* row = source + (long)(y * scale / rowStep) * pitch;
            for (int x = 0; x < outW; x++)
            {
                byte r, g, b;
                byte* px = row + (long)(x * scale) * (format == FrameFormat.Rgba16Float ? 8 : 4);

                switch (format)
                {
                    case FrameFormat.Rgba16Float:
                    {
                        r = Encode(Half(*(ushort*)(px + 0)), transfer, hdrWhiteNits);
                        g = Encode(Half(*(ushort*)(px + 2)), transfer, hdrWhiteNits);
                        b = Encode(Half(*(ushort*)(px + 4)), transfer, hdrWhiteNits);
                        break;
                    }
                    case FrameFormat.Rgb10a2:
                    {
                        uint v = *(uint*)px;
                        r = (byte)((v & 0x3FF) * 255 / 1023);
                        g = (byte)(((v >> 10) & 0x3FF) * 255 / 1023);
                        b = (byte)(((v >> 20) & 0x3FF) * 255 / 1023);
                        break;
                    }
                    case FrameFormat.Rgba8:
                        r = px[0]; g = px[1]; b = px[2];
                        break;
                    default:            // BGRA8
                        b = px[0]; g = px[1]; r = px[2];
                        break;
                }

                bmp[offset++] = b;
                bmp[offset++] = g;
                bmp[offset++] = r;
            }

            offset += rowSize - outW * 3;
        }

        return bmp;
    }

    static readonly float[] PqTable = BuildPqTable();

    static float[] BuildPqTable()
    {
        const double m1 = 0.1593017578125, m2 = 78.84375;
        const double c1 = 0.8359375, c2 = 18.8515625, c3 = 18.6875;
        var table = new float[1025];
        for (int i = 0; i <= 1024; i++)
        {
            double code = (double)i / 1024;
            double p = Math.Pow(code, 1.0 / m2);
            double num = Math.Max(p - c1, 0.0);
            double den = c2 - c3 * p;
            double nits = den <= 0 ? 10000 : 10000 * Math.Pow(num / den, 1.0 / m1);
            table[i] = (float)Math.Min(4.0, nits / 203.0);   // reference white 203 nits, clipped at the LUT range
        }

        return table;
    }

    /// <summary>
    /// Sample → output byte, mirroring ZoneAverager exactly. A display-referred surface is emitted as-is; only a
    /// linear or PQ surface is tone mapped and sRGB encoded. Getting this wrong made the preview look washed out
    /// even when the strip was correct - the preview was encoding display-referred data a second time.
    /// </summary>
    static byte Encode(double sample, TransferFunction transfer, double hdrWhiteNits) =>
        transfer switch
        {
            TransferFunction.Srgb => (byte)Math.Clamp(Math.Round(sample * 255.0), 0, 255),
            // scRGB encodes 1.0 as 80 nits: scale to the desktop's SDR white exactly like the LED path does,
            // otherwise the preview stays ~2x too bright while the strip is already correct.
            TransferFunction.Linear => (byte)ToByte(Light(sample, transfer) / Math.Max(1e-3, hdrWhiteNits / 80.0)),
            _ => (byte)ToByte(Light(sample, transfer)),
        };

    /// <summary>Sample value → linear light in reference-white units, honouring PQ surfaces.</summary>
    static double Light(double sample, TransferFunction transfer)
    {
        if (transfer != TransferFunction.Pq)
            return sample;

        if (sample <= 0) return 0;
        double f = sample * 1024;
        int i = (int)f;
        if (i >= 1024) return PqTable[1024];
        double frac = f - i;
        return PqTable[i] * (1 - frac) + PqTable[i + 1] * frac;
    }

    /// <summary>Linear scRGB → display byte, with the same shoulder the LED pipeline uses.</summary>
    static double ToByte(double linear)
    {
        if (linear <= 0) return 0;
        const double knee = 0.8;
        double t = linear <= knee
            ? linear
            : knee + (1 - knee) * (1 - Math.Exp(-(linear - knee) / (1 - knee) * 1.6));
        double encoded = t <= 0.0031308 ? t * 12.92 : 1.055 * Math.Pow(t, 1 / 2.4) - 0.055;
        return Math.Clamp(Math.Round(encoded * 255.0), 0, 255);
    }

    static double Half(ushort bits) => (float)BitConverter.UInt16BitsToHalf(bits);
}
