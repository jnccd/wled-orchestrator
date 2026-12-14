using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace AmbilightCaptureServerDesktopApp;

public partial class MainWindow : Window
{
    /// <summary>Keeps the TextBox from growing without bound on a chatty server.</summary>
    private const int MaxLines = 2000;

    private readonly List<string> _lines = [];

    /// <summary>Bumped by every Hide/Show; a scheduled hide only fires while its token is still current.</summary>
    private int _hideToken;

    /// <summary>Set by the tray's Quit so the window really closes. Otherwise closing hides it.</summary>
    public bool CanClose { get; set; }


    public MainWindow()
    {
        InitializeComponent();
        StatusText.Text = $"Serving {ServerOptions.Url}";
    }

    /// <summary>Appends one server line and scrolls to it. Always on the UI thread.</summary>
    public void Append(string line)
    {
        _lines.Add(line);
        if (_lines.Count > MaxLines)
            _lines.RemoveRange(0, _lines.Count - MaxLines);

        LogBox.Text = string.Join('\n', _lines);
        // Moving the caret is what makes the TextBox scroll to the newest line.
        LogBox.CaretIndex = LogBox.Text.Length;
    }

    public void ShowFromTray()
    {
        // Cancel any hide still pending, so a restore inside its delay window is not undone a moment later.
        _hideToken++;

        Show();

        // Belt and braces for AvaloniaUI/Avalonia#11850: if the window ever did end up minimized, nudge the
        // renderer back to life. Near-free when it is already running.
        RestartRendering();
        InvalidateVisual();

        Activate();
    }

    /// <summary>
    /// AvaloniaUI/Avalonia#11850: on Linux, setting WindowState back to Normal after a minimize restores the
    /// window but kills it - it paints once, then stops rendering and ignores input, and only recovers when
    /// something forces a resize. Restarting the renderer is the workaround the maintainer gave on that issue.
    ///
    /// Those members are internal in Avalonia 11.3, so this needs reflection; a future rename then quietly does
    /// nothing rather than throwing - a frozen window is bad, a crash on restore is worse.
    /// </summary>
    private void RestartRendering()
    {
        try
        {
            typeof(TopLevel)
                .GetMethod("StartRendering", BindingFlags.NonPublic | BindingFlags.Instance)
                ?.Invoke(this, null);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"ambilight-capture-desktop: could not restart rendering after restore: {ex.Message}");
        }
    }

    /// <summary>
    /// Minimizing means "hide to the tray", the same as closing: the tray icon is this app's real surface and the
    /// window is only an on-demand log view.
    ///
    /// Order and timing matter here (all three wrong combinations were reproducible on KWin Wayland through
    /// XWayland): clear the state first, so the un-minimize lands while the window is still up, then hide from a
    /// timer rather than a background post - background work is starved while the UI thread keeps appending log
    /// lines, and the window then ghosts from the second minimize onwards.
    /// </summary>
    private void HideToTray()
    {
        WindowState = WindowState.Normal;

        var token = ++_hideToken;
        foreach (var delay in new[] { 500, 1500 })
        {
            DispatcherTimer.RunOnce(
                () =>
                {
                    if (_hideToken == token)
                        Hide();
                },
                TimeSpan.FromMilliseconds(delay));
        }
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!CanClose)
        {
            e.Cancel = true;
            Hide();
        }

        base.OnClosing(e);
    }

    /// <summary>Minimizing hides to the tray rather than leaving an entry in the taskbar.</summary>
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == WindowStateProperty && change.GetNewValue<WindowState>() == WindowState.Minimized)
            HideToTray();
    }

    private void OnClearClicked(object? sender, RoutedEventArgs e)
    {
        _lines.Clear();
        LogBox.Text = string.Empty;
    }

    private void OnOpenEditorClicked(object? sender, RoutedEventArgs e) => App.OpenEditor();

    private void OnRestartClicked(object? sender, RoutedEventArgs e) => App.RestartServer();

    private void OnQuitClicked(object? sender, RoutedEventArgs e) => App.QuitApp();

}
