namespace AmbilightCaptureServer.Frames;

/// <summary>How the sampled channel values map to light.</summary>
public enum TransferFunction
{
    /// <summary>Display-referred sRGB bytes (8 bit desktop surfaces).</summary>
    Srgb,

    /// <summary>Linear light, scRGB float. 1.0 is reference white.</summary>
    Linear,

    /// <summary>PQ / ST.2084 code values in BT.2020 (HDR10 composition surfaces).</summary>
    Pq,
}

public enum FrameFormat
{
    /// <summary>8 bit BGRA, display-referred (what an SDR desktop delivers).</summary>
    Bgra8,

    /// <summary>16 bit float RGBA in scRGB linear light (what an HDR desktop delivers).</summary>
    Rgba16Float,

    /// <summary>10 bit RGB with 2 bit alpha, display-referred.</summary>
    Rgb10a2,

    /// <summary>8 bit RGBA with R first, display-referred (non-Windows capture paths).</summary>
    Rgba8,
}

/// <summary>A borrowed view of pixel data. Valid only until <see cref="IFrameSource.EndFrame"/>.</summary>
public readonly unsafe struct FrameRef(byte* data, int width, int height, int pitch, FrameFormat format)
{
    public byte* Data { get; } = data;
    public int Width { get; } = width;
    public int Height { get; } = height;
    public int Pitch { get; } = pitch;
    public FrameFormat Format { get; } = format;
}

/// <summary>
/// A capture backend that yields **per-zone tiles** rather than whole frames.
///
/// That shape is deliberate: the only cheap way to read a 4K screen without a GPU downscale pass is to copy
/// out just the regions the zones cover. A backend that returned a whole frame would force a 33 MB (SDR) or
/// 66 MB (HDR) readback per frame, which is precisely the cost this project exists to remove.
/// </summary>
public interface IFrameSource : IDisposable
{
    string Name { get; }

    /// <summary>How pixels reach the CPU, for the health endpoint.</summary>
    string Readback { get; }

    FrameFormat Format { get; }

    /// <summary>Transfer function of the delivered pixels.</summary>
    TransferFunction Transfer { get; }

    /// <summary>
    /// True when the backend delivers display-referred pixels (8 bit desktop formats), so there is no encoding
    /// to detect. False for HDR float surfaces, where the encoding has to be classified per frame.
    /// </summary>
    bool IsDisplayReferred { get; }

    int Width { get; }

    int Height { get; }

    /// <summary>
    /// Acquires the newest frame and prepares one tile per zone. Returns false when no new frame is
    /// available (a static desktop, or a frame that was rejected).
    /// </summary>
    bool TryBeginFrame(ReadOnlySpan<Zone> zones);

    /// <summary>Tile for zone <paramref name="index"/>, in the same order as passed to TryBeginFrame.</summary>
    FrameRef GetZoneFrame(int index);

    void EndFrame();

    /// <summary>
    /// Optional: hands back a downscaled BMP of the newest frame for the editor.
    ///
    /// It must come from the same pixels the LEDs are sampled from - a preview rendered by a different API can
    /// disagree with the strip (GDI, for instance, returns Windows' 8 bit SDR approximation of an HDR composition
    /// and looks washed out against a float surface).
    /// </summary>
    bool TryCapturePreview(int maxWidth, double hdrWhiteNits, out byte[]? bmp);

    /// <summary>Set when the last <see cref="TryBeginFrame"/> failed for a reason other than "no new frame".</summary>
    string? LastError { get; }
}

/// <summary>
/// A backend that can rebuild its capture objects in place.
///
/// Desktop Duplication dies on things that are entirely normal on a desktop: a display mode change, an HDR toggle,
/// a driver reset, a fullscreen transition, the display sleeping. Every call then returns
/// DXGI_ERROR_ACCESS_LOST and the strip freezes until the process is restarted. Re-acquiring the duplication costs
/// a few milliseconds, so a backend that can do it should be asked to, rather than dying.
/// </summary>
public interface IRecoverableFrameSource
{
    /// <summary>Rebuilds the capture objects. Returns true when frames are expected again.</summary>
    bool Recover(out string? note);

    /// <summary>How many times recovery has run, for the health endpoint.</summary>
    int Recoveries { get; }
}
