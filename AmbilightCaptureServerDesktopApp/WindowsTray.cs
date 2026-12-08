#if WINDOWS_TRAY
using System.Drawing;
using System.Windows.Forms;

namespace AmbilightCaptureServerDesktopApp;

/// <summary>
/// Windows notification-area icon, implemented with WinForms' <see cref="NotifyIcon"/> instead of Avalonia's
/// tray.
///
/// Avalonia's Win32 tray could be created without any error (`Avalonia.Win32.TrayIconImpl` present, icon loaded,
/// no warning logged) while nothing ever appeared in the notification area - the shell simply had no icon for the
/// process. NotifyIcon is the same Shell_NotifyIcon call but battle-tested, it re-adds itself when Explorer
/// restarts (TaskbarCreated), and it takes a real HICON rather than a lazily materialised platform image.
///
/// The menu is a WinForms ContextMenuStrip: it needs a message loop on this thread, which Avalonia's Win32
/// backend provides.
/// </summary>
internal sealed class WindowsTray : IDisposable
{
    private readonly NotifyIcon _icon;
    private readonly ContextMenuStrip _menu;

    public WindowsTray(Action showWindow, Action openEditor, Action restartServer, Action quit)
    {
        _menu = new ContextMenuStrip();
        _menu.Items.Add("Show log", null, (_, _) => showWindow());
        _menu.Items.Add("Open editor", null, (_, _) => openEditor());
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("Restart server", null, (_, _) => restartServer());
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("Quit", null, (_, _) => quit());

        _icon = new NotifyIcon
        {
            Icon = LoadIcon(),
            Text = "Ambilight Capture",
            ContextMenuStrip = _menu,
            Visible = true,
        };

        // Double click is what people try first on a tray icon.
        _icon.DoubleClick += (_, _) => showWindow();

    }

    private static Icon LoadIcon()
    {
        var assembly = typeof(WindowsTray).Assembly.GetName().Name;

        try
        {
            // A real .ico, not a PNG converted at runtime: Bitmap.GetHicon() writes a single 32bpp bitmap whose
            // alpha the shell does not always honour, which shows up as a blank/black square in the notification
            // area. The .ico carries 16/32/48/256 px images and its own masks, so the tray picks a proper one.
            var uri = new Uri($"avares://{assembly}/Assets/icon.ico");
            using var stream = Avalonia.Platform.AssetLoader.Open(uri);
            return new Icon(stream);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[tray] could not load Assets/icon.ico: {ex.Message}");
        }

        try
        {
            // Last resort: the PNG, converted.
            var uri = new Uri($"avares://{assembly}/Assets/icon.png");
            using var stream = Avalonia.Platform.AssetLoader.Open(uri);
            using var bitmap = new Bitmap(stream);
            using var sized = new Bitmap(bitmap, new Size(32, 32));
            return Icon.FromHandle(sized.GetHicon());
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[tray] could not load the icon: {ex.Message}");
            return SystemIcons.Application;
        }
    }

    /// <summary>Shows the state in the tooltip; the tray text is capped at 127 characters by the shell.</summary>
    public void SetText(string text)
    {
        var trimmed = text.Length > 120 ? text[..120] : text;
        _icon.Text = trimmed;
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _menu.Dispose();
    }
}
#endif
