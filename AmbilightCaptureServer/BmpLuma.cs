namespace AmbilightCaptureServer;

/// <summary>
/// Turns a small BMP (24 bit, bottom-up, as produced by <see cref="BmpWriter"/>) into a pooled luminance grid.
///
/// Used by black-bar detection so the detector analyses the *same* pixels the LEDs are sampled from. Sampling
/// with a separate API (GDI) looked equivalent and was not: a fullscreen video can be composed through an
/// overlay plane that GDI does not see, so the detector was reading an all-black frame and rejecting it as a
/// dark scene.
/// </summary>
public static class BmpLuma
{
    public static byte[]? Grid(byte[] bmp, int gridW = 64)
    {
        if (bmp.Length < 54 || bmp[0] != 'B' || bmp[1] != 'M')
            return null;

        int width = BitConverter.ToInt32(bmp, 18);
        int heightRaw = BitConverter.ToInt32(bmp, 22);
        int bpp = BitConverter.ToInt16(bmp, 28);
        int offset = BitConverter.ToInt32(bmp, 10);
        if (width <= 0 || heightRaw == 0 || bpp != 24)
            return null;

        bool bottomUp = heightRaw > 0;
        int height = Math.Abs(heightRaw);
        int rowSize = (width * 3 + 3) & ~3;
        if (offset + (long)rowSize * height > bmp.Length)
            return null;

        gridW = Math.Clamp(gridW, 4, width);
        int gridH = Math.Max(4, (int)Math.Round((double)gridW * height / width));
        var grid = new byte[gridW * gridH];

        for (int gy = 0; gy < gridH; gy++)
        {
            int y0 = (int)((long)gy * height / gridH);
            int y1 = Math.Max(y0 + 1, (int)((long)(gy + 1) * height / gridH));
            for (int gx = 0; gx < gridW; gx++)
            {
                int x0 = (int)((long)gx * width / gridW);
                int x1 = Math.Max(x0 + 1, (int)((long)(gx + 1) * width / gridW));

                long sum = 0;
                int n = 0;
                for (int y = y0; y < y1; y++)
                {
                    int fileY = bottomUp ? height - 1 - y : y;
                    int rowStart = offset + fileY * rowSize;
                    for (int x = x0; x < x1; x++)
                    {
                        int p = rowStart + x * 3;
                        sum += (bmp[p + 2] * 54 + bmp[p + 1] * 183 + bmp[p] * 19) >> 8;
                        n++;
                    }
                }

                grid[gy * gridW + gx] = n == 0 ? (byte)0 : (byte)(sum / n);
            }
        }

        return grid;
    }
}
