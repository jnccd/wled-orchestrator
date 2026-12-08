using System.Runtime.InteropServices;

namespace AmbilightCaptureServer;

/// <summary>
/// Per-monitor DPI awareness, enabled once at startup.
///
/// This has to happen before *any* capture code runs, and for every capture path - not just the GDI one. A
/// DPI-unaware process gets a virtualised desktop from Windows: on a 4K panel at 200 % scaling it reports
/// 1920x1080, so zone rectangles computed from the output description address half the screen while the surface
/// (and the preview) are full size. That mismatch looked like a mapping bug and, because the virtualised view is
/// also composited as 8 bit, like an HDR washout.
/// </summary>
internal static class NativeDpi
{
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

    static int _enabled;

    public static void Enable()
    {
        if (Interlocked.Exchange(ref _enabled, 1) == 1)
            return;

        // PER_MONITOR_AWARE_V2 = -4; fall back to the pre-1703 API on older builds.
        if (!SetProcessDpiAwarenessContext((IntPtr)(-4)))
            SetProcessDPIAware();
    }
}
