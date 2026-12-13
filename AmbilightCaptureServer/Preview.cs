using System.Runtime.InteropServices;

namespace AmbilightCaptureServer;

/// <summary>
/// A downscaled screenshot of the primary screen, for the editor and for black-bar detection.
///
/// One GDI blit into a DIB, on demand - independent of the capture backend, which makes it usable as a reference
/// image even when the main capture is DXGI, and the quickest way to tell "the capture is wrong" from "my zones are
/// in the wrong place".
///
/// The buffer is allocated at the **size it is asked for**, not at screen size: a full-resolution DIB is 33 MB of
/// system memory for a 4K screen, held for the life of the process, to produce images that are at most 960 px wide
/// (and a 320 px luma grid for the bar detector). Blitting straight into a smaller DIB with StretchBlt keeps the
/// cost proportional to the output: ~2 MB for the editor preview, ~230 KB for the bar grid.
/// </summary>
public static unsafe class Preview
{
    const int SRCCOPY = 0x00CC0020;
    // Simple pixel dropping on the downscale. HALFTONE makes GDI allocate internal scaling buffers for the whole
    // source image, which cost tens of MB of working set for a preview that is a quarter of the screen anyway.
    const int COLORONCOLOR = 3;

    [StructLayout(LayoutKind.Sequential)]
    struct BITMAPINFOHEADER
    {
        public uint biSize, biWidth, biHeight;
        public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter;
        public uint biClrUsed, biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BITMAPINFO { public BITMAPINFOHEADER bmiHeader; public uint bmiColors; }

    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest,
        IntPtr hdcSrc, int xSrc, int ySrc, int rop);
    [DllImport("gdi32.dll")] static extern bool StretchBlt(IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest,
        IntPtr hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc, int rop);
    [DllImport("gdi32.dll")] static extern int SetStretchBltMode(IntPtr hdc, int mode);
    [DllImport("gdi32.dll")]
    static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);

    static readonly object Gate = new();
    static IntPtr _screenDc, _memDc, _dib;
    static byte* _bits;
    static int _screenW, _screenH;
    static int _width, _height;
    static byte[]? _lastBmp;

    /// <summary>Sizes the drawing buffer, recreating it when the requested size or the screen changes.</summary>
    static bool Ensure(int width, int height)
    {
        NativeDpi.Enable();

        int screenW = GetSystemMetrics(0);
        int screenH = GetSystemMetrics(1);
        if (screenW <= 0 || screenH <= 0)
            return false;

        if (_dib != IntPtr.Zero && _width == width && _height == height && _screenW == screenW && _screenH == screenH)
            return true;

        Reset();

        _screenW = screenW;
        _screenH = screenH;
        _width = width;
        _height = height;

        _screenDc = GetDC(IntPtr.Zero);
        _memDc = CreateCompatibleDC(_screenDc);
        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = (uint)width,
                biHeight = (uint)-height,   // top-down
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,
            },
        };

        _dib = CreateDIBSection(_memDc, ref bmi, 0, out IntPtr bits, IntPtr.Zero, 0);
        if (_dib == IntPtr.Zero)
        {
            Reset();
            return false;
        }

        _bits = (byte*)bits;
        SelectObject(_memDc, _dib);
        SetStretchBltMode(_memDc, COLORONCOLOR);
        return true;
    }

    /// <summary>One blit from the screen into the (smaller) drawing buffer.</summary>
    static bool Blit(int width, int height)
    {
        if (!Ensure(width, height))
            return false;

        return StretchBlt(_memDc, 0, 0, width, height, _screenDc, 0, 0, _screenW, _screenH, SRCCOPY);
    }

    /// <summary>Turns the current buffer into a 24 bit BMP.</summary>
    static byte[] BuildBmp(int width, int height)
    {
        int rowSize = ((width * 3) + 3) & ~3;
        int pixelBytes = rowSize * height;
        var bmp = new byte[54 + pixelBytes];

        bmp[0] = (byte)'B'; bmp[1] = (byte)'M';
        BitConverter.TryWriteBytes(bmp.AsSpan(2), 54 + pixelBytes);
        BitConverter.TryWriteBytes(bmp.AsSpan(10), 54);
        BitConverter.TryWriteBytes(bmp.AsSpan(14), 40);
        BitConverter.TryWriteBytes(bmp.AsSpan(18), width);
        BitConverter.TryWriteBytes(bmp.AsSpan(22), height);
        BitConverter.TryWriteBytes(bmp.AsSpan(26), (ushort)1);
        BitConverter.TryWriteBytes(bmp.AsSpan(28), (ushort)24);
        BitConverter.TryWriteBytes(bmp.AsSpan(34), pixelBytes);
        BitConverter.TryWriteBytes(bmp.AsSpan(38), 2835);   // 72 dpi
        BitConverter.TryWriteBytes(bmp.AsSpan(42), 2835);

        int offset = 54;
        int srcPitch = width * 4;
        for (int y = height - 1; y >= 0; y--)          // BMP rows are bottom-up
        {
            byte* row = _bits + (long)y * srcPitch;
            for (int x = 0; x < width; x++)
            {
                byte* px = row + (long)x * 4;
                bmp[offset++] = px[0];   // DIB is BGRA
                bmp[offset++] = px[1];
                bmp[offset++] = px[2];
            }

            offset += rowSize - width * 3;             // padding to 4 bytes
        }

        return bmp;
    }

    /// <summary>Captures the primary screen and returns it as a 24 bit BMP no wider than <paramref name="maxWidth"/>.</summary>
    public static byte[]? CaptureBmp(int maxWidth = 960)
    {
        lock (Gate)
        {
            int screenW = GetSystemMetrics(0);
            int screenH = GetSystemMetrics(1);
            if (screenW <= 0 || screenH <= 0)
                return _lastBmp;

            int width = Math.Clamp(Math.Min(maxWidth, screenW), 16, screenW);
            int height = Math.Max(1, (int)Math.Round((double)screenH * width / screenW));

            if (!Blit(width, height))
                return _lastBmp;      // keep showing the previous frame rather than blanking the page

            _lastBmp = BuildBmp(width, height);
            return _lastBmp;
        }
    }

    /// <summary>
    /// Pooled luminance grid (0..255 per cell) of the screen, for black-bar detection.
    ///
    /// Captured at a fraction of the screen: bar detection only needs row and column averages, and a 320 px capture
    /// is 230 KB where the old full-screen buffer was 33 MB.
    /// </summary>
    public static byte[]? TrySampleLuma(int gridW, int gridH)
    {
        lock (Gate)
        {
            int screenW = GetSystemMetrics(0);
            int screenH = GetSystemMetrics(1);
            if (screenW <= 0 || screenH <= 0)
                return null;

            int width = Math.Clamp(Math.Min(320, screenW), 16, screenW);
            int height = Math.Max(1, (int)Math.Round((double)screenH * width / screenW));
            if (!Blit(width, height))
                return null;

            gridW = Math.Clamp(gridW, 4, width);
            gridH = Math.Clamp(gridH, 4, height);
            var grid = new byte[gridW * gridH];
            int srcPitch = width * 4;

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
                        byte* row = _bits + (long)y * srcPitch;
                        for (int x = x0; x < x1; x++)
                        {
                            byte* px = row + (long)x * 4;
                            sum += (byte)((px[2] * 54 + px[1] * 183 + px[0] * 19) >> 8);   // ~Rec.601 luma
                            n++;
                        }
                    }

                    grid[gy * gridW + gx] = n == 0 ? (byte)0 : (byte)(sum / n);
                }
            }

            return grid;
        }
    }

    public static (int Width, int Height) Size() => (GetSystemMetrics(0), GetSystemMetrics(1));

    /// <summary>Releases the GDI buffer; used when the editor stops asking and the bar detector is off.</summary>
    public static void Release()
    {
        lock (Gate)
            Reset();
    }

    static void Reset()
    {
        if (_dib != IntPtr.Zero)
        {
            DeleteObject(_dib);
            _dib = IntPtr.Zero;
        }

        if (_memDc != IntPtr.Zero)
        {
            DeleteDC(_memDc);
            _memDc = IntPtr.Zero;
        }

        if (_screenDc != IntPtr.Zero)
        {
            ReleaseDC(IntPtr.Zero, _screenDc);
            _screenDc = IntPtr.Zero;
        }

        _bits = null;
        _width = _height = 0;
        _screenW = _screenH = 0;
    }
}
