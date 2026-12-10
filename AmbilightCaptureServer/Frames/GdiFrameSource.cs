using System.Runtime.InteropServices;

namespace AmbilightCaptureServer.Frames;

/// <summary>
/// Windows capture through GDI: **one** full-screen blit per frame, then the zone rectangles are read straight
/// out of that image on the CPU.
///
/// Measured on a real desktop (see <see cref="BenchmarkBlitCost"/>): a 1x1 pixel screen blit costs the same as a
/// 64x64 one - about one composition frame (~17 ms). Screen readback synchronises with the compositor per
/// *call*, not per pixel, so slicing the screen into 84 small blits costs 84 compositions and runs at ~1 fps.
/// One blit per frame is the only shape that works, and it happens to be cheaper than Hyperion's Qt grabber
/// because it runs at 30 Hz instead of 60.
///
/// It also sidesteps the HDR encoding flip: GDI returns the composited SDR image, one stable encoding by
/// construction - which is exactly why the Qt grabber never flickered.
/// </summary>
public sealed unsafe class GdiFrameSource : IFrameSource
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
    struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    // Without per-monitor DPI awareness, GetSystemMetrics reports the *scaled* desktop (e.g. 2560x1440 on a 4K
    // panel at 150%) while GetDC(NULL) still blits physical pixels - zone rects would address the wrong area.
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

    readonly int _screenW, _screenH;
    readonly IntPtr _screenDc, _memDc, _dib;
    readonly byte* _bits;

    (int X, int Y, int W, int H)[] _rects = [];
    bool _haveFrame;

    public GdiFrameSource()
    {
        NativeDpi.Enable();

        _screenW = GetSystemMetrics(0);
        _screenH = GetSystemMetrics(1);
        if (_screenW <= 0 || _screenH <= 0)
            throw new InvalidOperationException("no screen metrics available (headless session?)");

        _screenDc = GetDC(IntPtr.Zero);
        if (_screenDc == IntPtr.Zero)
            throw new InvalidOperationException("GetDC(NULL) failed");

        _memDc = CreateCompatibleDC(_screenDc);
        if (_memDc == IntPtr.Zero)
            throw new InvalidOperationException("CreateCompatibleDC failed");

        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = (uint)_screenW,
                biHeight = (uint)-_screenH,     // negative: top-down rows, matching D3D and every other backend
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,              // BI_RGB
            },
        };

        _dib = CreateDIBSection(_memDc, ref bmi, 0, out IntPtr bits, IntPtr.Zero, 0);
        if (_dib == IntPtr.Zero)
            throw new InvalidOperationException("CreateDIBSection failed (screen sized buffer)");

        _bits = (byte*)bits;
        SelectObject(_memDc, _dib);
    }

    public string Name => "gdi";

    public string Readback => "gdi-one-blit";

    public FrameFormat Format => FrameFormat.Bgra8;

    public bool IsDisplayReferred => true;

    public string? LastError => null;

    public TransferFunction Transfer => TransferFunction.Srgb;

    public int Width => _screenW;

    public int Height => _screenH;

    public double LastBlitMs { get; private set; }

    public bool TryBeginFrame(ReadOnlySpan<Zone> zones)
    {
        if (_rects.Length != zones.Length)
        {
            _rects = new (int, int, int, int)[zones.Length];
            for (int i = 0; i < zones.Length; i++)
            {
                var rect = zones[i].ToPixelRect(_screenW, _screenH);
                if (rect is null)
                {
                    _rects[i] = (0, 0, 0, 0);
                    continue;
                }

                int x = Math.Clamp((int)rect.Value.X, 0, _screenW - 1);
                int y = Math.Clamp((int)rect.Value.Y, 0, _screenH - 1);
                int w = Math.Clamp((int)rect.Value.W, 1, _screenW - x);
                int h = Math.Clamp((int)rect.Value.H, 1, _screenH - y);
                _rects[i] = (x, y, w, h);
            }
        }

        Blit();
        _haveFrame = true;
        return true;
    }

    public FrameRef GetZoneFrame(int index)
    {
        var (x, y, w, h) = _rects[index];
        if (w == 0)
            return default;

        return new FrameRef(_bits + (long)y * (_screenW * 4) + (long)x * 4, w, h, _screenW * 4, FrameFormat.Bgra8);
    }

    void Blit()
    {
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        BitBlt(_memDc, 0, 0, _screenW, _screenH, _screenDc, 0, 0, SRCCOPY);
        LastBlitMs = (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
    }

    public bool TryCapturePreview(int maxWidth, double hdrWhiteNits, out byte[]? bmp)
    {
        bmp = null;
        if (!_haveFrame)
        {
            Blit();
            _haveFrame = true;
        }

        bmp = BmpWriter.Write(_bits, _screenW, _screenH, _screenW * 4, FrameFormat.Bgra8, TransferFunction.Srgb, maxWidth);
        return bmp is not null;
    }

    public void EndFrame() { }

    /// <summary>
    /// Shows why a full-screen blit is the only viable shape: the cost is per call, not per pixel.
    ///
    /// A 1x1 pixel blit costs about one composition frame (~17 ms at 60 Hz), so 84 zone blits cost 84
    /// compositions and the loop runs at ~1 fps, while a single full-screen blit costs one.
    /// </summary>
    public static void BenchmarkBlitCost()
    {
        int w = GetSystemMetrics(0), h = GetSystemMetrics(1);
        Console.WriteLine($"blit benchmark on {w}x{h}");
        IntPtr screen = GetDC(IntPtr.Zero);
        IntPtr mem = CreateCompatibleDC(screen);

        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = (uint)w, biHeight = (uint)-h,
                biPlanes = 1, biBitCount = 32, biCompression = 0,
            },
        };
        IntPtr dib = CreateDIBSection(mem, ref bmi, 0, out _, IntPtr.Zero, 0);
        SelectObject(mem, dib);

        void Run(string label, int calls, int size)
        {
            BitBlt(mem, 0, 0, size, size, screen, 0, 0, SRCCOPY);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < calls; i++)
                BitBlt(mem, 0, 0, Math.Min(size, w), Math.Min(size, h), screen,
                    (i * 7) % Math.Max(1, w - size), (i * 13) % Math.Max(1, h - size), SRCCOPY);
            sw.Stop();
            double per = sw.Elapsed.TotalMilliseconds / calls;
            Console.WriteLine($"  {label,-22} {calls,3} calls {sw.Elapsed.TotalMilliseconds,9:0.0} ms total {per,8:0.00} ms/call");
        }

        Run("84 x 1 pixel", 84, 1);
        Run("84 x 64x64", 84, 64);
        Run("1 full screen", 1, Math.Max(w, h));

        DeleteObject(dib);
        DeleteDC(mem);
        ReleaseDC(IntPtr.Zero, screen);
    }

    public void Dispose()
    {
        if (_dib != IntPtr.Zero) DeleteObject(_dib);
        if (_memDc != IntPtr.Zero) DeleteDC(_memDc);
        if (_screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, _screenDc);
    }
}
