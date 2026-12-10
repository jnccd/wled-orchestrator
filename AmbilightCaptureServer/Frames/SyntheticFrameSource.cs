using System.Runtime.InteropServices;

namespace AmbilightCaptureServer.Frames;

/// <summary>
/// A moving colour gradient that needs no display, GPU or permissions. It exists so the whole pipeline -
/// zone averaging, tone mapping, the colour endpoint, the WLED sink - can be exercised and measured before
/// any capture backend works.
///
/// It ignores the tile cap on purpose: it can afford to be exact, so it is the reference the real backends
/// are compared against.
/// </summary>
public sealed unsafe class SyntheticFrameSource : IFrameSource
{
    readonly IntPtr _buffer;
    readonly int _width, _height, _pitch;
    (int X, int Y, int W, int H)[] _rects = [];
    long _tick;

    public SyntheticFrameSource(int width = 1920, int height = 1080)
    {
        _width = width;
        _height = height;
        _pitch = width * 4;
        _buffer = Marshal.AllocHGlobal((IntPtr)((long)_pitch * height));
        Render(0);
    }

    public string Name => "synthetic";

    public string Readback => "cpu";

    public FrameFormat Format => FrameFormat.Bgra8;

    public bool IsDisplayReferred => true;

    public string? LastError => null;

    public TransferFunction Transfer => TransferFunction.Srgb;

    public int Width => _width;

    public int Height => _height;

    public bool TryBeginFrame(ReadOnlySpan<Zone> zones)
    {
        _rects = new (int, int, int, int)[zones.Length];
        for (int i = 0; i < zones.Length; i++)
        {
            var rect = zones[i].ToPixelRect(_width, _height);
            _rects[i] = rect is null
                ? (0, 0, 0, 0)
                : ((int)rect.Value.X, (int)rect.Value.Y,
                   Math.Clamp((int)rect.Value.W, 1, _width), Math.Clamp((int)rect.Value.H, 1, _height));
        }

        Render(_tick++);
        return true;
    }

    public FrameRef GetZoneFrame(int index)
    {
        var (x, y, w, h) = _rects[index];
        byte* origin = (byte*)_buffer + (long)y * _pitch + (long)x * 4;
        return new FrameRef(origin, w, h, _pitch, FrameFormat.Bgra8);
    }

    public void EndFrame() { }

    public bool TryCapturePreview(int maxWidth, double hdrWhiteNits, out byte[]? bmp)
    {
        bmp = null;
        return false;
    }

    /// <summary>Two drifting gaussians so consecutive frames differ: warm left, cool right.</summary>
    void Render(long tick)
    {
        double phase = tick * 0.05;
        double wx = 0.25 + 0.1 * Math.Sin(phase);
        double wy = 0.5 + 0.1 * Math.Sin(phase * 0.7);
        double cx = 0.75 + 0.1 * Math.Cos(phase);
        double cy = 0.5 + 0.15 * Math.Sin(phase * 1.3);

        for (int y = 0; y < _height; y++)
        {
            byte* row = (byte*)_buffer + (long)y * _pitch;
            double ny = (double)y / _height;
            for (int x = 0; x < _width; x++)
            {
                double nx = (double)x / _width;
                double warm = Math.Exp(-((nx - wx) * (nx - wx) + (ny - wy) * (ny - wy)) * 12);
                double cool = Math.Exp(-((nx - cx) * (nx - cx) + (ny - cy) * (ny - cy)) * 12);

                byte* px = row + (long)x * 4;
                px[0] = (byte)Math.Clamp(20 + 200 * cool, 0, 255);
                px[1] = (byte)Math.Clamp(15 + 120 * warm + 40 * cool, 0, 255);
                px[2] = (byte)Math.Clamp(20 + 220 * warm, 0, 255);
                px[3] = 255;
            }
        }
    }

    public void Dispose() => Marshal.FreeHGlobal(_buffer);
}
