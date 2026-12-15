using AmbilightCaptureServer.Zones;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace AmbilightCaptureServer.Frames;

/// <summary>
/// Windows capture via DXGI Desktop Duplication, reading back **only the zone rectangles**.
///
/// This is the efficient backend: the duplicated surface is borrowed from the compositor (no copy, no VRAM), the
/// per-zone copies are GPU operations, and the only CPU readback is a single Map of one small staging texture.
/// Decoding and averaging then cost three adds per sampled pixel.
///
/// Frames where <c>LastPresentTime == 0</c> carry no new desktop image (a pointer-only update) and are dropped.
/// That is the documented contract and also the trigger for the HDR flicker seen with Hyperion 2.2.x: such a
/// frame can arrive in the other encoding, which the eye reads as a global brightness flip.
///
/// Built on Vortice.Windows; the hand-rolled vtable version of this file was replaced because Map on the
/// immediate context was rejected on some driver stacks.
/// </summary>
public sealed unsafe class DdaFrameSource : IFrameSource, IRecoverableFrameSource
{
    /// <summary>Largest patch copied for one sub-sample of a zone; bigger zones are sampled at several of these.</summary>
    const int MaxPatch = 64;

    /// <summary>
    /// Ceiling for the whole tile staging texture. Zones are copied at full resolution when they fit; when the
    /// largest zone is bigger than this allows, zones are reduced to a 2x2 grid of patches spread across the zone
    /// (see <see cref="CopyZone"/>) instead of sampling one tiny crop of it.
    /// </summary>
    const long StagingBudgetBytes = 32L * 1024 * 1024;

    IDXGIFactory1? _factory;
    IDXGIAdapter1? _adapter;
    IDXGIOutput? _output;
    IDXGIOutput1? _output1;
    ID3D11Device? _device;
    ID3D11DeviceContext? _context;
    IDXGIOutputDuplication? _duplication;
    ID3D11Texture2D? _staging;

    (int X, int Y, int W, int H, int CellX, int CellY)[] _tiles = [];
    int _stagingW, _stagingH;
    string _layoutKey = "";

    /// <summary>Pixel rect of each zone for the current surface, recomputed per frame.</summary>
    (int X, int Y, int W, int H)[] _rects = [];

    /// <summary>Per-zone sampling grid: patches across (gx, gy), each pw x ph pixels.</summary>
    int[] _gx = [], _gy = [], _pw = [], _ph = [];

    /// <summary>Patch size chosen for this layout (halved when needed to fit the staging budget).</summary>
    int _patch = 64;

    /// <summary>Largest grid per zone at the current quality ("max" uses a single patch).</summary>
    int _gridCap = 2;

    /// <summary>
    /// Sampling quality: "low", "medium", "high" or "max". Read every frame, so changing it takes effect at the next
    /// frame - the staging texture is rebuilt when its cell size changes.
    /// </summary>
    public string Quality { get; set; } = "high";

    /// <summary>Staging cell size: the largest zone's pixel size, capped by <see cref="StagingBudgetBytes"/>.</summary>
    int _cellW, _cellH;

    bool _frameHeld;
    bool _mapped;
    IntPtr _mappedData;
    int _mappedPitch;
    uint _sourceFormat;
    int _consecutiveFailures;

    /// <summary>Set when the duplication reported a fatal error and has to be rebuilt before the next acquire.</summary>
    volatile bool _needsRecover;

    /// <summary>DXGI errors that mean "this duplication is finished", as opposed to "no new frame right now".</summary>
    const int AccessLost = unchecked((int)0x887A002A);
    const int DeviceRemoved = unchecked((int)0x887A0005);
    const int DeviceReset = unchecked((int)0x887A0007);
    const int InvalidCall = unchecked((int)0x887A0001);

    /// <summary>
    /// "No new desktop image within the acquire window". This is the *normal* answer on an idle desktop, not an
    /// error: treating it as one makes the pipeline's watchdog rebuild the duplication on a timer, forever.
    /// </summary>
    const int WaitTimeout = unchecked((int)0x887A0027);

    // Preview: encoded on the capture thread, from the same surface the zones come from.
    volatile bool _previewRequested;
    long _lastPreviewRequestMs;
    double _hdrWhiteNits = 160;
    int _previewMaxWidth = 960;
    byte[]? _previewBmp;
    ID3D11Texture2D? _fullStaging;
    int _fullStagingW, _fullStagingH;
    uint _fullStagingFormat;

    readonly bool _prefer10Bit;

    /// <summary>True when the output itself is PQ/HDR10, which is what makes a 10 bit surface PQ-encoded.</summary>
    bool _displayIsPq;

    public DdaFrameSource(int display = 0, bool prefer10Bit = false)
    {
        Display = display;
        _prefer10Bit = prefer10Bit;
        Open();
    }

    public int Display { get; }

    /// <summary>
    /// The output's real mode and colour space, e.g. "1920x1080 SDR" or "3840x2160 HDR10".
    ///
    /// This is what tells the two failure cases apart: an HDR desktop that reports Bgra8 means Windows is handing
    /// out the 8 bit composition (the washed-out case), while 1080p SDR usually means an exclusive-fullscreen app
    /// changed the display mode and bypassed the compositor, which no desktop capture can see through.
    /// </summary>
    public string OutputInfo { get; private set; } = "unknown";

    public string Name => $"dxgi-dda display={Display}";

    public string Readback => "d3d11-map";

    public FrameFormat Format { get; private set; } = FrameFormat.Bgra8;

    public bool IsDisplayReferred => false;   // HDR float surface: the encoding has to be classified per frame

    public TransferFunction Transfer { get; private set; } = TransferFunction.Linear;

    public int Width { get; private set; }

    public int Height { get; private set; }

    public long SkippedNoContentFrames { get; private set; }

    public string? LastError { get; private set; }

    void Open()
    {
        _factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        _factory.EnumAdapters1(0u, out IDXGIAdapter1 adapter1);
        _adapter = adapter1;
        _adapter.EnumOutputs((uint)Display, out IDXGIOutput outOutput);
        _output = outOutput;
        _output1 = _output.QueryInterface<IDXGIOutput1>();

        var outputDesc = _output.Description;
        Width = outputDesc.DesktopCoordinates.Right - outputDesc.DesktopCoordinates.Left;
        Height = outputDesc.DesktopCoordinates.Bottom - outputDesc.DesktopCoordinates.Top;

        try
        {
            using var output6 = _output.QueryInterfaceOrNull<IDXGIOutput6>();
            if (output6 is not null)
            {
                var desc1 = output6.Description1;
                bool pq = desc1.ColorSpace is ColorSpaceType.RgbFullG2084NoneP2020
                                          or ColorSpaceType.RgbStudioG2084NoneP2020;
                bool scRgb = desc1.ColorSpace is ColorSpaceType.RgbFullG10NoneP709;
                bool hdr = pq || scRgb;

                // The output colour space describes the DISPLAY, not the duplication surface: DWM composes in
                // scRGB, so an FP16 frame is linear light (1.0 = 80 nits) and a 10 bit one is PQ-encoded when the
                // display is PQ. EnsureStaging picks the transfer function from the surface that actually arrives;
                // --transfer still overrides it for the odd driver that reports the output wrong.
                _displayIsPq = pq;
                Transfer = TransferFunction.Linear;
                OutputInfo = $"{Width}x{Height} {(hdr ? "HDR" : "SDR")} {desc1.ColorSpace} {desc1.BitsPerColor}bpc";
            }
            else
            {
                OutputInfo = $"{Width}x{Height} (no IDXGIOutput6)";
            }
        }
        catch (Exception e)
        {
            OutputInfo = $"{Width}x{Height} (colour space unavailable: {e.Message})";
        }

        // Vortice exposes the convenience overload: it returns the device and derives the immediate context.
        _device = D3D11.D3D11CreateDevice(
            DriverType.Hardware,
            DeviceCreationFlags.BgraSupport,
            FeatureLevel.Level_11_0);

        _context = _device.ImmediateContext;

        // DuplicateOutput returns the 8 bit composition even on an HDR desktop, which is what made the colours
        // washed out. IDXGIOutput5::DuplicateOutput1 lets us name the formats we can handle, and the OS then
        // delivers the scRGB float surface.
        _duplication = TryDuplicatePreferred() ?? _output1.DuplicateOutput(_device!);
    }

    /// <summary>
    /// Asks for the composition format we would rather have.
    ///
    /// A 4K HDR desktop can be handed over as 16 bit float scRGB (66 MB per frame) or as 10 bit PQ (33 MB), and the
    /// duplication surface is by far the largest GPU allocation attributed to this process. Formats are tried in the
    /// requested order and the OS picks the first it supports. Both decode correctly - FP16 as linear light, 10 bit
    /// PQ through the ST.2084 EOTF - so the only difference is memory, not fidelity: 1024 levels per channel is far
    /// beyond what 8 bit LED output resolves.
    /// </summary>
    IDXGIOutputDuplication? TryDuplicatePreferred()
    {
        try
        {
            using var output5 = _output1!.QueryInterfaceOrNull<IDXGIOutput5>();
            if (output5 is null)
                return null;

            var formats = _prefer10Bit
                ? new[]
                {
                    Vortice.DXGI.Format.R10G10B10A2_UNorm,
                    Vortice.DXGI.Format.R16G16B16A16_Float,
                    Vortice.DXGI.Format.B8G8R8A8_UNorm,
                }
                : new[]
                {
                    Vortice.DXGI.Format.R16G16B16A16_Float,
                    Vortice.DXGI.Format.R10G10B10A2_UNorm,
                    Vortice.DXGI.Format.B8G8R8A8_UNorm,
                };

            return output5.DuplicateOutput1(_device!, formats);
        }
        catch
        {
            // Older outputs or drivers: the plain duplication still works, just without the format choice.
            return null;
        }
    }

    IDXGIOutputDuplication? TryDuplicateFloat()
    {
        try
        {
            using var output5 = _output1!.QueryInterfaceOrNull<IDXGIOutput5>();
            if (output5 is null)
                return null;

            return output5.DuplicateOutput1(_device!, new[] { Vortice.DXGI.Format.R16G16B16A16_Float, Vortice.DXGI.Format.B8G8R8A8_UNorm });
        }
        catch
        {
            // Older outputs or drivers without DXGI 1.5: the 8 bit path still works, just without HDR.
            return null;
        }
    }

    /// <summary>Creates the tile staging texture once the layout, zone count and surface format are known.</summary>
    void EnsureStaging(int zoneCount, uint sourceFormat, int stagingW, int stagingH, string layoutKey)
    {
        if (_staging is not null && _tiles.Length == zoneCount && _sourceFormat == sourceFormat
            && _stagingW == stagingW && _stagingH == stagingH && _layoutKey == layoutKey)
            return;

        _sourceFormat = sourceFormat;
        Format = sourceFormat switch
        {
            10 => FrameFormat.Rgba16Float,      // R16G16B16A16_FLOAT
            24 => FrameFormat.Rgb10a2,          // R10G10B10A2_UNORM
            28 => FrameFormat.Rgba8,            // R8G8B8A8_UNORM
            _ => FrameFormat.Bgra8,
        };

        // The transfer function follows the surface that actually arrived, not the display: FP16 is scRGB linear,
        // 10 bit on an HDR output is PQ, and anything 8 bit is display-referred sRGB.
        Transfer = Format switch
        {
            FrameFormat.Rgba16Float => TransferFunction.Linear,
            FrameFormat.Rgb10a2 => _displayIsPq ? TransferFunction.Pq : TransferFunction.Srgb,
            _ => TransferFunction.Srgb,
        };

        _stagingW = Math.Max(1, stagingW);
        _stagingH = Math.Max(1, stagingH);
        _layoutKey = layoutKey;

        // Say what is being sampled: quality, patch size, grid and staging cost.
        string how = _patch == int.MaxValue
            ? "one patch per zone (whole zone)"
            : $"{_patch} px patches, up to {_gridCap}x{_gridCap} per zone";
        Console.Error.WriteLine(
            $"[zones] quality {Quality}: {how}, staging {_stagingW}x{_stagingH} " +
            $"({_stagingW * _stagingH * (sourceFormat == (uint)Vortice.DXGI.Format.R16G16B16A16_Float ? 8 : 4) / 1048576.0:0.0} MB)");

        _staging?.Dispose();
        _staging = _device!.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)_stagingW,
            Height = (uint)_stagingH,
            MipLevels = 1,
            ArraySize = 1,
            Format = (Vortice.DXGI.Format)sourceFormat,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
            MiscFlags = ResourceOptionFlags.None,
        });

        _tiles = new (int, int, int, int, int, int)[zoneCount];
    }

    public bool TryBeginFrame(ReadOnlySpan<Zone> zones)
    {
        LastError = null;

        // A previous frame reported that the duplication is gone (mode change, HDR toggle, display sleep, driver
        // reset). Re-acquire here rather than making the caller restart the process.
        if (_needsRecover)
        {
            if (!Recover(out string? note))
            {
                LastError = note;
                return false;
            }

            Console.Error.WriteLine($"[recover] {note}");
        }

        Result acquired = default;
        OutduplFrameInfo info = default;
        IDXGIResource? resource = null;
        try
        {
            acquired = _duplication!.AcquireNextFrame(10u, out info, out resource);
        }
        catch (SharpGenException e)
        {
            LastError = e.Message;
            if (IsFatal(e.HResult))
                _needsRecover = true;

            if (++_consecutiveFailures > 300)
                throw new InvalidOperationException($"AcquireNextFrame keeps failing: {e.Message}");
            return false;
        }

        if (acquired.Failure)
        {
            // Idle desktop: nothing was presented inside the acquire window. Not an error, not a failure streak,
            // and above all not something recovery can fix.
            if (acquired.Code == WaitTimeout)
                return false;

            _consecutiveFailures++;
            LastError = acquired.ToString();

            // ACCESS_LOST is the normal end of a duplication, not an error worth waiting out.
            if (IsFatal(acquired.Code))
                _needsRecover = true;

            return false;
        }

        _consecutiveFailures = 0;
        _frameHeld = true;

        try
        {
            using ID3D11Texture2D texture = resource!.QueryInterface<ID3D11Texture2D>();
            var desc = texture.Description;

            int count = zones.Length;
            if (_rects.Length != count)
            {
                _rects = new (int X, int Y, int W, int H)[count];
                _gx = new int[count];
                _gy = new int[count];
                _pw = new int[count];
                _ph = new int[count];
            }

            for (int i = 0; i < count; i++)
            {
                var r = zones[i].ToPixelRect((int)desc.Width, (int)desc.Height);
                _rects[i] = r is null
                    ? default
                    : ((int)r.Value.X, (int)r.Value.Y, Math.Max(1, (int)r.Value.W), Math.Max(1, (int)r.Value.H));
            }

            // Sampling quality. Every level samples a grid spread evenly over each zone; they differ in how much of
            // it is read:
            //   low    16 px patches, up to 2x2 per zone
            //   medium 32 px patches, up to 2x2
            //   high   64 px patches, up to 2x2  (the previous behaviour)
            //   max    one patch per zone = the whole zone at full resolution (the exact average)
            // Patches sit at the centres of the zone's quarters, so the samples are spread out rather than
            // concentrated in the middle. The staging texture is bounded at 32 MB; if a layout would exceed it the
            // patch size halves until it fits.
            int patch = Quality switch
            {
                "low" => 16,
                "medium" => 32,
                "max" => int.MaxValue,
                _ => 64,
            };
            int gridCap = 2;

            int bytesPerPixel = desc.Format == Vortice.DXGI.Format.R16G16B16A16_Float ? 8 : 4;

            // Decide the sampling grid per zone, then pack the zones' own cell sizes into shelves (row by row), so a
            // layout mixing 507x97 side zones with 172x192 top zones does not pay for a 507x192 cell for every zone.
            // Patch size halves until the staging texture fits its budget.
            int stagingW = 1, stagingH = 1;
            int maxStagedW = 1;
            while (true)
            {
                long area = 0;
                maxStagedW = 1;
                for (int i = 0; i < count; i++)
                {
                    var r = _rects[i];
                    if (r.W == 0)
                    {
                        _gx[i] = _gy[i] = _pw[i] = _ph[i] = 0;
                        continue;
                    }

                    int gx = Math.Clamp((r.W + patch - 1) / patch, 1, gridCap);
                    int gy = Math.Clamp((r.H + patch - 1) / patch, 1, gridCap);
                    int pw = Math.Min(patch, (r.W + gx - 1) / gx);
                    int ph = Math.Min(patch, (r.H + gy - 1) / gy);
                    _gx[i] = gx;
                    _gy[i] = gy;
                    _pw[i] = pw;
                    _ph[i] = ph;
                    area += (long)gx * pw * gy * ph;
                    maxStagedW = Math.Max(maxStagedW, gx * pw);
                }

                // ~10% slack for unused shelf ends.
                long bytes = (long)(area * 1.1) * bytesPerPixel;
                if (bytes <= StagingBudgetBytes || patch <= 8)
                    break;

                if (patch == int.MaxValue)
                {
                    // "max" does not fit the budget for this layout: fall back to a spread grid.
                    patch = 64;
                    gridCap = 4;
                }
                else
                {
                    patch /= 2;
                }
            }

            _patch = patch;
            _gridCap = gridCap;

            // Shelf packing pass 1: how big is the staging texture?
            int rowWidth = Math.Clamp(Math.Max(1024, maxStagedW), 1, 8192);
            stagingW = PackShelves(count, rowWidth, out stagingH, assignCells: false);

            EnsureStaging(count, (uint)desc.Format, stagingW, stagingH, $"{Quality}|{_patch}|{_gridCap}");

            // Shelf packing pass 2: the cell coordinates the copies write into.
            PackShelves(count, rowWidth, out _, assignCells: true);

            // Only the pointer moved: no new desktop image. Dropping these is the flicker fix.
            if (info.LastPresentTime == 0)
            {
                SkippedNoContentFrames++;
                return false;
            }

            for (int i = 0; i < count; i++)
            {
                var rect = _rects[i];
                if (rect.W == 0)
                    continue;

                var tile = _tiles[i];
                CopyZone(texture, desc, i, rect, tile.CellX, tile.CellY);
            }

            if (_previewRequested)
            {
                _previewRequested = false;
                try { _previewBmp = CaptureFullFrame(texture, desc, _previewMaxWidth); }
                catch { /* preview is optional: never fail a frame because of it */ }
            }

            _context!.Map(_staging!, 0u, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out MappedSubresource mapped);
            _mappedData = mapped.DataPointer;
            _mappedPitch = (int)mapped.RowPitch;
            _mapped = true;
            return true;
        }
        finally
        {
            if (!_mapped)
                EndFrameCore();
        }
    }

    /// <summary>
    /// Copies one zone into its cell of the staging texture as a grid of patches spread across the zone.
    ///
    /// The patches are centred in the zone's sub-cells, so the whole rectangle contributes to the average. A zone
    /// that fits in one patch is copied whole.
    /// </summary>
    void CopyZone(ID3D11Texture2D texture, Texture2DDescription desc, int index, (int X, int Y, int W, int H) rect,
        int cellX, int cellY)
    {
        int gx = _gx[index], gy = _gy[index], pw = _pw[index], ph = _ph[index];
        if (gx == 0 || gy == 0)
        {
            _tiles[index] = (0, 0, 0, 0, cellX, cellY);
            return;
        }

        for (int iy = 0; iy < gy; iy++)
        {
            int sy = gy == 1 ? rect.Y : rect.Y + (int)((iy + 0.5) * rect.H / gy) - ph / 2;
            sy = Math.Clamp(sy, 0, (int)desc.Height - ph);

            for (int ix = 0; ix < gx; ix++)
            {
                int sx = gx == 1 ? rect.X : rect.X + (int)((ix + 0.5) * rect.W / gx) - pw / 2;
                sx = Math.Clamp(sx, 0, (int)desc.Width - pw);

                _context!.CopySubresourceRegion(
                    _staging!, 0u, (uint)(cellX + ix * pw), (uint)(cellY + iy * ph), 0u,
                    texture, 0u,
                    new Box { Left = sx, Top = sy, Front = 0, Right = sx + pw, Bottom = sy + ph, Back = 1 });
            }
        }

        _tiles[index] = (rect.X, rect.Y, gx * pw, gy * ph, cellX, cellY);
    }

    /// <summary>
    /// Packs each zone's sampled cell (gx*pw by gy*ph) into shelves, row by row. Returns the used width; the total
    /// height goes out through <paramref name="height"/>. With <paramref name="assignCells"/> the cell origin of
    /// each zone is written into <see cref="_tiles"/>.
    /// </summary>
    int PackShelves(int count, int rowWidth, out int height, bool assignCells)
    {
        int x = 0, y = 0, rowHeight = 0, usedWidth = 1;
        for (int i = 0; i < count; i++)
        {
            int w = _gx[i] * _pw[i];
            int h = _gy[i] * _ph[i];
            if (w == 0 || h == 0)
            {
                if (assignCells)
                    _tiles[i] = (0, 0, 0, 0, 0, 0);
                continue;
            }

            if (x > 0 && x + w > rowWidth)
            {
                x = 0;
                y += rowHeight;
                rowHeight = 0;
            }

            if (assignCells)
                _tiles[i] = (0, 0, 0, 0, x, y);

            x += w;
            usedWidth = Math.Max(usedWidth, x);
            rowHeight = Math.Max(rowHeight, h);
        }

        height = Math.Max(1, y + rowHeight);
        return Math.Max(1, usedWidth);
    }

    /// <summary>Staging cell size in pixels (the largest zone, or the budget-scaled version of it).</summary>
    public (int W, int H) CellSize => (_stagingW, _stagingH);

    /// <summary>
    /// What each zone is actually sampled from, for GET /api/zone-sampling: the zone's pixel rect, the size of what
    /// was copied and how many patches it took. Checking this against the editor rectangle is the way to tell a
    /// sampling problem from a zone being simply bigger than the thing moving across it.
    /// </summary>
    public IEnumerable<object> GetZoneSampling()
    {
        for (int i = 0; i < _rects.Length; i++)
        {
            var r = _rects[i];
            var t = i < _tiles.Length ? _tiles[i] : default;
            int gx = i < _gx.Length ? _gx[i] : 0;
            int gy = i < _gy.Length ? _gy[i] : 0;
            int pw = i < _pw.Length ? _pw[i] : 0;
            int ph = i < _ph.Length ? _ph[i] : 0;

            yield return new
            {
                zone = i,
                zonePx = new[] { r.X, r.Y, r.W, r.H },
                grid = new[] { gx, gy },
                patchPx = new[] { pw, ph },
                sampledPx = new[] { t.W, t.H },
                coverage = r.W > 0 ? Math.Round((double)(gx * pw) * (gy * ph) / ((long)r.W * r.H), 3) : 0,
                whole = r.W > 0 && gx * pw >= r.W && gy * ph >= r.H,
            };
        }
    }

    public FrameRef GetZoneFrame(int index)
    {
        var tile = _tiles[index];
        if (tile.W == 0 || _mappedData == IntPtr.Zero)
            return default;

        int bytesPerPixel = Format == FrameFormat.Rgba16Float ? 8 : 4;
        byte* origin = (byte*)_mappedData
                       + (long)tile.CellY * _mappedPitch
                       + (long)tile.CellX * bytesPerPixel;

        return new FrameRef(origin, tile.W, tile.H, _mappedPitch, Format);
    }

    public bool TryCapturePreview(int maxWidth, double hdrWhiteNits, out byte[]? bmp)
    {
        _hdrWhiteNits = hdrWhiteNits;
        _lastPreviewRequestMs = Environment.TickCount64;
        _previewMaxWidth = maxWidth;
        _previewRequested = true;
        bmp = _previewBmp;
        return bmp is not null;
    }

    /// <summary>
    /// Copies the rows the preview needs out of the duplicated surface and encodes them.
    ///
    /// Only every <see cref="PreviewRowStep"/>th row is taken: a 960 px wide preview cannot show more than ~540 rows
    /// anyway, so copying all 2160 of them would allocate a 66 MB staging texture for information that is thrown
    /// away one step later. At step 4 that is ~17 MB instead - and the copy is a quarter of the pixels.
    /// </summary>
    byte[]? CaptureFullFrame(ID3D11Texture2D source, Texture2DDescription desc, int maxWidth)
    {
        int step = PreviewRowStep;
        int rows = (int)((desc.Height + step - 1) / step);

        if (_fullStaging is null
            || _fullStagingW != (int)desc.Width
            || _fullStagingH != rows
            || _fullStagingFormat != (uint)desc.Format)
        {
            _fullStaging?.Dispose();
            _fullStaging = _device!.CreateTexture2D(new Texture2DDescription
            {
                Width = desc.Width,
                Height = (uint)rows,
                MipLevels = 1,
                ArraySize = 1,
                Format = desc.Format,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                BindFlags = BindFlags.None,
                CPUAccessFlags = CpuAccessFlags.Read,
                MiscFlags = ResourceOptionFlags.None,
            });
            _fullStagingW = (int)desc.Width;
            _fullStagingH = rows;
            _fullStagingFormat = (uint)desc.Format;
        }

        for (int row = 0; row < rows; row++)
        {
            uint srcY = (uint)Math.Min((long)row * step, desc.Height - 1);
            _context!.CopySubresourceRegion(
                _fullStaging!, 0u, 0u, (uint)row, 0u,
                source, 0u,
                new Box(0, (int)srcY, 0, (int)desc.Width, (int)srcY + 1, 1));
        }

        _context!.Map(_fullStaging!, 0u, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out MappedSubresource mapped);
        try
        {
            return BmpWriter.Write((byte*)mapped.DataPointer, (int)desc.Width, (int)desc.Height,
                (int)mapped.RowPitch, Format, Transfer, maxWidth, _hdrWhiteNits, step);
        }
        finally
        {
            _context.Unmap(_fullStaging!, 0u);
        }
    }

    /// <summary>Rows kept for the editor preview: one in four of a 4K frame, which still leaves 540 rows.</summary>
    const int PreviewRowStep = 4;

    public void EndFrame() => EndFrameCore();

    void EndFrameCore()
    {
        if (_mapped)
        {
            _context?.Unmap(_staging!, 0u);
            _mapped = false;
            _mappedData = IntPtr.Zero;
        }

        if (_frameHeld)
        {
            _duplication?.ReleaseFrame();
            _frameHeld = false;
        }
    }

    public void Dispose()
    {
        try { EndFrameCore(); } catch { /* shutting down */ }
        ReleaseCaptureObjects();
        _context?.Dispose();
        _device?.Dispose();
    }

    /// <summary>How many times <see cref="Recover"/> has rebuilt the capture objects.</summary>
    public int Recoveries { get; private set; }

    /// <summary>
    /// GPU memory this process is charged for, as DXGI reports it (bytes), or (0, 0) when unknown.
    ///
    /// Worth knowing because the numbers are surprising: the zone-tile staging texture is ~3 MB, the optional
    /// full-frame staging for the editor preview is one 4K float frame (~66 MB), and the duplicated desktop surface
    /// itself is allocated by the compositor on our behalf - several 4K float frames, which is where most of the
    /// "300 MB" in Task Manager comes from and what no amount of our own allocation can free.
    /// </summary>
    public (long Usage, long Budget) LocalMemory()
    {
        try
        {
            using var adapter3 = _adapter?.QueryInterfaceOrNull<IDXGIAdapter3>();
            if (adapter3 is null)
                return (0, 0);

            var info = adapter3.QueryVideoMemoryInfo(0, MemorySegmentGroup.Local);
            return ((long)info.CurrentUsage, (long)info.Budget);
        }
        catch
        {
            return (0, 0);
        }
    }

    /// <summary>Bytes held by our own textures: the zone-tile grid, plus the preview copy when allocated.</summary>
    public (long Tiles, long Preview) OwnTextureBytes() =>
        ((long)_stagingW * _stagingH * BytesPerPixel(_sourceFormat),
         _fullStaging is null ? 0 : (long)_fullStagingW * _fullStagingH * BytesPerPixel(_fullStagingFormat));

    static int BytesPerPixel(uint format) =>
        format == (uint)Vortice.DXGI.Format.R16G16B16A16_Float ? 8 : 4;

    /// <summary>
    /// Frees the full-frame preview texture once nobody has looked at the editor for a while.
    ///
    /// It is a whole 4K float frame (~66 MB) and the editor polls the preview about once a second, so it is worth
    /// keeping between polls - but not worth keeping for days after the tab was closed.
    /// </summary>
    public bool ReleaseIdlePreview(TimeSpan idle)
    {
        if (_fullStaging is null)
            return false;

        if (Environment.TickCount64 - _lastPreviewRequestMs < (long)idle.TotalMilliseconds)
            return false;

        _fullStaging.Dispose();
        _fullStaging = null;
        _fullStagingW = _fullStagingH = 0;
        _fullStagingFormat = 0;
        return true;
    }

    private static bool IsFatal(int code) =>
        code is AccessLost or DeviceRemoved or DeviceReset or InvalidCall;

    /// <summary>
    /// Rebuilds what the fatal DXGI errors destroyed.
    ///
    /// Two levels, cheapest first: re-acquiring the duplication covers the common cases (display mode change, HDR
    /// toggle, fullscreen transition, display sleep) because the device and output are still valid; rebuilding the
    /// device covers a driver reset or adapter change. Both are milliseconds, against a frozen strip and a manual
    /// restart otherwise.
    /// </summary>
    public bool Recover(out string? note)
    {
        _needsRecover = false;
        _consecutiveFailures = 0;

        try { EndFrameCore(); } catch { /* the frame is gone anyway */ }
        ReleaseCaptureObjects();

        try
        {
            _duplication = TryDuplicateFloat() ?? _output1!.DuplicateOutput(_device!);
            Recoveries++;
            note = "duplication re-acquired";
            return true;
        }
        catch (Exception first)
        {
            try
            {
                _context?.Dispose();
                _context = null;
                _device?.Dispose();
                _device = null;
                _output1?.Dispose();
                _output1 = null;
                _output?.Dispose();
                _output = null;
                _adapter?.Dispose();
                _adapter = null;
                _factory?.Dispose();
                _factory = null;

                Open();
                Recoveries++;
                note = $"capture rebuilt after: {first.Message}";
                return true;
            }
            catch (Exception second)
            {
                _needsRecover = true;
                note = $"recovery failed: {second.Message} (first: {first.Message})";
                return false;
            }
        }
    }

    /// <summary>Duplication and the staging textures; everything that depends on the current desktop mode.</summary>
    void ReleaseCaptureObjects()
    {
        _fullStaging?.Dispose();
        _fullStaging = null;
        _fullStagingW = _fullStagingH = 0;
        _fullStagingFormat = 0;

        _staging?.Dispose();
        _staging = null;
        _stagingW = _stagingH = 0;
        _sourceFormat = 0;

        _duplication?.Dispose();
        _duplication = null;
    }
}
