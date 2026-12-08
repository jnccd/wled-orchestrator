#if !WINDOWS_TRAY
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;

namespace AmbilightCaptureServerDesktopApp;

/// <summary>
/// The tray icon on Linux, built in code rather than declared in App.axaml.
///
/// The declaration moved into code so the Windows build can use a different implementation (WinForms'
/// NotifyIcon, see WindowsTray.cs) without shipping two icons: exactly one tray exists per platform.
/// </summary>
internal sealed class LinuxTray : IDisposable
{
    private readonly TrayIcon _icon;

    public LinuxTray(Application app, Action showWindow, Action openEditor, Action restartServer, Action quit)
    {
        var menu = new NativeMenu();

        var show = new NativeMenuItem("Show log");
        show.Click += (_, _) => showWindow();
        menu.Add(show);

        var editor = new NativeMenuItem("Open editor");
        editor.Click += (_, _) => openEditor();
        menu.Add(editor);

        menu.Add(new NativeMenuItemSeparator());

        var restart = new NativeMenuItem("Restart server");
        restart.Click += (_, _) => restartServer();
        menu.Add(restart);

        menu.Add(new NativeMenuItemSeparator());

        var quitItem = new NativeMenuItem("Quit");
        quitItem.Click += (_, _) => quit();
        menu.Add(quitItem);

        _icon = new TrayIcon
        {
            Icon = LoadIcon(),
            ToolTipText = "Ambilight Capture",
            Menu = menu,
            IsVisible = true,
        };

        TrayIcon.SetIcons(app, new TrayIcons { _icon });
    }

    private static WindowIcon LoadIcon()
    {
        try
        {
            var uri = new Uri($"avares://{typeof(LinuxTray).Assembly.GetName().Name}/Assets/icon.png");
            return new WindowIcon(AssetLoader.Open(uri));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[tray] could not load the icon: {ex.Message}");
            return null!;
        }
    }

    public void SetText(string text) => _icon.ToolTipText = text;

    public void Dispose()
    {
        _icon.IsVisible = false;
        _icon.Dispose();
    }
}
#endif
