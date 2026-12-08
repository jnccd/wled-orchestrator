using System.Runtime.InteropServices;

namespace AmbilightCaptureServer;

/// <summary>
/// A downscaled screenshot for the settings page, so the user can see what is actually being captured and draw
/// zones on top of it.
///
/// Deliberately independent of the capture backend: it uses one GDI blit on demand (~1 Hz, only while the page is
/// open). That makes it usable as a reference image even when the main capture is DXGI, and it is the quickest way
/// to tell "the capture is flipped" from "my zones are in the wrong place".
/// </summary>
public static unsafe class Preview
{
    const int SRCCOPY = 0x00CC0020;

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

    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest,
        IntPtr hdcSrc, int xSrc, int ySrc, int rop);
    [DllImport("gdi32.dll")]
    static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);

    static readonly object Gate = new();
    static IntPtr _screenDc, _memDc, _dib;
    static byte* _bits;
    static int _width, _height;
    static bool _ready;
    static byte[]? _lastBmp;

    static bool Ensure()
    {
        if (_ready)
            return true;

        NativeDpi.Enable();

        _width = GetSystemMetrics(0);
        _height = GetSystemMetrics(1);
        if (_width <= 0 || _height <= 0)
            return false;

        _screenDc = GetDC(IntPtr.Zero);
        _memDc = CreateCompatibleDC(_screenDc);
        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = (uint)_width,
                biHeight = (uint)-_height,   // top-down
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,
            },
        };

        _dib = CreateDIBSection(_memDc, ref bmi, 0, out IntPtr bits, IntPtr.Zero, 0);
        if (_dib == IntPtr.Zero)
            return false;

        _bits = (byte*)bits;
        SelectObject(_memDc, _dib);
        _ready = true;
        return true;
    }

    /// <summary>Captures the primary screen and returns it as a 24 bit BMP no wider than <paramref name="maxWidth"/>.</summary>
    public static byte[]? CaptureBmp(int maxWidth = 960)
    {
        lock (Gate)
        {
            if (!Ensure())
                return _lastBmp;

            // A resolution or HDR mode change invalidates the cached DIB; rebuild instead of blitting into it.
            if (GetSystemMetrics(0) != _width || GetSystemMetrics(1) != _height)
            {
                Reset();
                if (!Ensure())
                    return _lastBmp;
            }

            if (!BitBlt(_memDc, 0, 0, _width, _height, _screenDc, 0, 0, SRCCOPY))
                return _lastBmp;      // keep showing the previous frame rather than blanking the page

            int scale = Math.Max(1, (int)Math.Ceiling((double)_width / Math.Max(1, maxWidth)));
            int outW = Math.Max(1, _width / scale);
            int outH = Math.Max(1, _height / scale);

            int rowSize = ((outW * 3) + 3) & ~3;
            int pixelBytes = rowSize * outH;
            var bmp = new byte[54 + pixelBytes];

            // BITMAPFILEHEADER
            bmp[0] = (byte)'B'; bmp[1] = (byte)'M';
            BitConverter.TryWriteBytes(bmp.AsSpan(2), 54 + pixelBytes);
            BitConverter.TryWriteBytes(bmp.AsSpan(10), 54);
            // BITMAPINFOHEADER
            BitConverter.TryWriteBytes(bmp.AsSpan(14), 40);
            BitConverter.TryWriteBytes(bmp.AsSpan(18), outW);
            BitConverter.TryWriteBytes(bmp.AsSpan(22), outH);
            BitConverter.TryWriteBytes(bmp.AsSpan(26), (ushort)1);
            BitConverter.TryWriteBytes(bmp.AsSpan(28), (ushort)24);
            BitConverter.TryWriteBytes(bmp.AsSpan(34), pixelBytes);
            BitConverter.TryWriteBytes(bmp.AsSpan(38), 2835);   // 72 dpi
            BitConverter.TryWriteBytes(bmp.AsSpan(42), 2835);

            int srcPitch = _width * 4;
            int offset = 54;
            for (int y = outH - 1; y >= 0; y--)          // BMP rows are bottom-up
            {
                byte* row = _bits + (long)(y * scale) * srcPitch;
                for (int x = 0; x < outW; x++)
                {
                    byte* px = row + (long)(x * scale) * 4;
                    bmp[offset++] = px[0];               // B
                    bmp[offset++] = px[1];               // G
                    bmp[offset++] = px[2];               // R
                }

                offset += rowSize - outW * 3;            // padding
            }

            _lastBmp = bmp;
            return bmp;
        }
    }

    static void Reset()
    {
        if (_dib != IntPtr.Zero) DeleteObject(_dib);
        if (_memDc != IntPtr.Zero) DeleteDC(_memDc);
        if (_screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, _screenDc);
        _dib = _memDc = _screenDc = IntPtr.Zero;
        _ready = false;
    }

    /// <summary>
    /// Pooled luminance grid (0..255 per cell) of the screen, for black-bar detection. One blit plus a few
    /// thousand additions - the caller decides how often.
    /// </summary>
    public static byte[]? TrySampleLuma(int gridW, int gridH)
    {
        lock (Gate)
        {
            if (!Ensure() || !BitBlt(_memDc, 0, 0, _width, _height, _screenDc, 0, 0, SRCCOPY))
                return null;

            gridW = Math.Clamp(gridW, 4, _width);
            gridH = Math.Clamp(gridH, 4, _height);
            var grid = new byte[gridW * gridH];
            int srcPitch = _width * 4;

            for (int gy = 0; gy < gridH; gy++)
            {
                int y0 = (int)((long)gy * _height / gridH);
                int y1 = Math.Max(y0 + 1, (int)((long)(gy + 1) * _height / gridH));
                for (int gx = 0; gx < gridW; gx++)
                {
                    int x0 = (int)((long)gx * _width / gridW);
                    int x1 = Math.Max(x0 + 1, (int)((long)(gx + 1) * _width / gridW));

                    long sum = 0;
                    int n = 0;
                    for (int y = y0; y < y1; y += 2)
                    {
                        byte* row = _bits + (long)y * srcPitch;
                        for (int x = x0; x < x1; x += 2)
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

    public static (int Width, int Height) Size()
    {
        lock (Gate)
            return Ensure() ? (_width, _height) : (0, 0);
    }
}
