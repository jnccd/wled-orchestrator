using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

namespace AmbilightCaptureServerDesktopApp;

public partial class App : Avalonia.Application
{
    private readonly List<PosixSignalRegistration> _signalHandlers = [];

    private MainWindow? _window;
    private ServerProcess? _server;

    // One tray per platform: WinForms' NotifyIcon on Windows, Avalonia's TrayIcon elsewhere.
#if WINDOWS_TRAY
    private WindowsTray? _tray;
#else
    private LinuxTray? _tray;
#endif

    /// <summary>Set once the app is on its way out, so a server exit then is expected rather than a fault.</summary>
    private bool _shuttingDown;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Everything we were given goes to the capture server: --port, --source, --wled-host and friends are
            // its own options, and forwarding them keeps this app a thin shell.
            var forwarded = Environment.GetCommandLineArgs().Skip(1).ToArray();
            ServerOptions.Configure(forwarded);

            _window = new MainWindow();
            _server = new ServerProcess(forwarded);

            _server.LineReceived += OnServerLine;
            _server.Started += () => Dispatcher.UIThread.Post(UpdateTrayText);
            _server.Exited += code =>
            {
                OnServerLine($"--- server exited with code {code} ---");

                // Report it in the tray tooltip, never by opening a window: this app is launched at login and must
                // stay out of the way, so even a dead server has to be noticeable without anything appearing on
                // screen. "Show log" still has the output for whoever goes looking.
                if (!_shuttingDown)
                    Dispatcher.UIThread.Post(() => ReportServerStopped(code));
            };

            // A second launch asks the running instance to show its window, so the click visibly does something
            // instead of silently starting a wrapper whose server could only die on the port clash.
            if (Program.Instance is { } instance)
                instance.ShowWindowRequested += () => Dispatcher.UIThread.Post(ShowWindow);

            // Deliberately NOT desktop.MainWindow: the classic desktop lifetime shows that window as soon as it
            // starts, which would put a log window on screen at login. ShutdownMode is OnExplicitShutdown, so
            // nothing needs a MainWindow - the app starts in the tray and the window is an on-demand log view.
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            desktop.Exit += (_, _) =>
            {
                _shuttingDown = true;
                _server?.Dispose();
                _tray?.Dispose();
                foreach (var handler in _signalHandlers)
                    handler.Dispose();
            };

            RegisterSignalHandlers();

#if WINDOWS_TRAY
            _tray = new WindowsTray(ShowWindow, OpenEditor, RestartServerInternal, Quit);
#else
            _tray = new LinuxTray(this, ShowWindow, OpenEditor, RestartServerInternal, Quit);
#endif
            UpdateTrayText();

            // No window at startup: this is launched at login, and a log window appearing over whatever the user is
            // doing is noise.
            _server.Start();
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// Stop the server when this process is asked to go away.
    ///
    /// Without this the server is orphaned: it is a child process and .NET does not reap children on SIGTERM.
    /// Logging out kills the session (and this app) while the server keeps holding the port, so the next login's
    /// server dies on the port clash.
    /// </summary>
    private void RegisterSignalHandlers()
    {
        foreach (var signal in new[]
                 {
                     PosixSignal.SIGTERM,
                     PosixSignal.SIGINT,
                     PosixSignal.SIGHUP,
                     PosixSignal.SIGQUIT,
                 })
        {
            _signalHandlers.Add(PosixSignalRegistration.Create(signal, context =>
            {
                // Cancel the default kill so the child can be stopped first.
                context.Cancel = true;
                StopServerAndExit();
            }));
        }
    }

    private void StopServerAndExit()
    {
        _shuttingDown = true;
        _server?.Dispose();

        // Shutdown() wants the UI thread, and during a logout the dispatcher may already be gone. The server is
        // stopped by now, so leaving outright is the reliable option.
        Environment.Exit(0);
    }

    /// <summary>
    /// Every server line goes to two places. The window is the obvious one; the echo to our own stdout is the
    /// point - launched from a terminal or a session manager, the server's log is visible without opening a window.
    /// </summary>
    private void OnServerLine(string line)
    {
        Console.WriteLine(line);
        Dispatcher.UIThread.Post(() => _window?.Append(line));
    }

    private void ShowWindow()
    {
        if (_shuttingDown)
            return;

        _window?.ShowFromTray();
    }

    /// <summary>Turns a stopped server into something visible in the tray - the tooltip.</summary>
    private void ReportServerStopped(int exitCode) =>
        _tray?.SetText($"Ambilight Capture - server stopped (code {exitCode}); use \"Show log\" for output");

    private void UpdateTrayText() =>
        _tray?.SetText(_server is { IsRunning: true }
            ? $"Ambilight Capture - {ServerOptions.Url}"
            : "Ambilight Capture - starting");

    internal static void OpenEditor()
    {
        try
        {
            Process.Start(new ProcessStartInfo(ServerOptions.Url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"ambilight-capture-desktop: could not open {ServerOptions.Url}: {ex.Message}");
        }
    }

    /// <summary>Stops and restarts the wrapped server; used after rebuilding it.</summary>
    internal static void RestartServer() => (Current as App)?.RestartServerInternal();

    /// <summary>Quits the app; used by the tray menu and the window's Quit button.</summary>
    internal static void QuitApp() => (Current as App)?.Quit();

    private void RestartServerInternal()
    {
        _server?.Restart();
        UpdateTrayText();
    }

    private void Quit()
    {
        // Let the window actually close this time; OnClosing otherwise hides it.
        if (_window is not null)
            _window.CanClose = true;

        (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }
}
