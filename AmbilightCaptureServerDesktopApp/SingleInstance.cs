using System.Threading;

namespace AmbilightCaptureServerDesktopApp;

/// <summary>
/// One wrapper per logged-in desktop, plus a way for a redundant launch to do something visible.
///
/// The wrapper exists to own the server, and the server owns a port, so a second copy could only be a wrapper
/// whose server dies with "address already in use". Since the wrapper runs windowless at login, that failure is
/// entirely silent. So a second launch starts nothing - it asks the running copy to show its log window, which is
/// the visible answer to the click, and exits.
/// </summary>
internal sealed class SingleInstance : IDisposable
{
    // "Local\" scope: one instance per logged-in desktop, which is what a per-session autostart means.
    private const string MutexName = @"Local\ambilight-capture-desktop.single-instance";
    private const string ShowWindowEventName = @"Local\ambilight-capture-desktop.show-window";

    private readonly Mutex? _mutex;
    private readonly EventWaitHandle? _showWindow;
    private readonly CancellationTokenSource _stopping = new();
    private readonly Thread? _listener;
    private bool _disposed;

    public SingleInstance()
    {
        // Both objects are conveniences, not prerequisites: a restricted token can be denied the right to create
        // named kernel objects at all, and refusing to start because the "only one copy" nicety is unavailable
        // would be a worse bug than the duplicate instance it prevents.
        IsFirstInstance = true;

        try
        {
            _mutex = new Mutex(initiallyOwned: false, MutexName);

            // WaitOne(0) instead of the constructor flag: a previous owner that was killed leaves the mutex
            // abandoned, and taking it over is exactly right then.
            try
            {
                IsFirstInstance = _mutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                IsFirstInstance = true;
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException or WaitHandleCannotBeOpenedException)
        {
            Console.Error.WriteLine(
                $"ambilight-capture-desktop: no single-instance lock ({ex.Message}); starting without it.");
            return;
        }

        // A named EventWaitHandle is only supported on Windows. On Unix a redundant launch just exits.
        // On Windows the handle is opened before the IsFirstInstance check, because the copy that *lost* the
        // mutex is the one that signals; only the owner starts the listener below.
        if (OperatingSystem.IsWindows())
        {
            try
            {
                _showWindow = new EventWaitHandle(false, EventResetMode.AutoReset, ShowWindowEventName);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException or WaitHandleCannotBeOpenedException)
            {
                Console.Error.WriteLine(
                    $"ambilight-capture-desktop: cannot signal a running copy ({ex.Message}); a second launch will not raise this window.");
                return;
            }
        }

        if (!IsFirstInstance)
            return;

        if (_showWindow is not null)
        {
            _listener = new Thread(Listen) { IsBackground = true, Name = "show-window-listener" };
            _listener.Start();
        }
    }

    /// <summary>False means another copy already owns the app (and its server).</summary>
    public bool IsFirstInstance { get; private set; }

    /// <summary>Raised on the listener thread when another launch asked for the window.</summary>
    public event Action? ShowWindowRequested;

    /// <summary>Asks the running copy to show its window; used by the copy that is exiting.</summary>
    public void RequestShowWindow()
    {
        if (_showWindow is null)
            return;

        try
        {
            _showWindow.Set();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"ambilight-capture-desktop: could not signal the running instance: {ex.Message}");
        }
    }

    private void Listen()
    {
        var showWindow = _showWindow;
        if (showWindow is null)
            return;

        var handles = new WaitHandle[] { showWindow, _stopping.Token.WaitHandle };
        while (!_stopping.IsCancellationRequested)
        {
            if (WaitHandle.WaitAny(handles) != 0)
                return;

            ShowWindowRequested?.Invoke();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        _stopping.Cancel();
        _listener?.Join(TimeSpan.FromSeconds(1));
        _showWindow?.Dispose();

        if (IsFirstInstance)
        {
            try
            {
                _mutex?.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // Not ours to release (already abandoned by us); the handle still closes below.
            }
        }

        _mutex?.Dispose();
        _stopping.Dispose();
    }
}
