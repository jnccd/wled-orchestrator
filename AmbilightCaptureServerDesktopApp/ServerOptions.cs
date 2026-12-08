namespace AmbilightCaptureServerDesktopApp;

/// <summary>
/// Where the wrapped server serves, so the tray menu and the window can open the editor without knowing how the
/// server was configured.
///
/// Precedence: <c>--port</c> forwarded on our command line, then <c>AMBILLIGHT_CAPTURE_PORT</c>, then the capture
/// server's own default (7800).
/// </summary>
internal static class ServerOptions
{
    private const int DefaultPort = 7800;

    public static int Port { get; private set; } = DefaultPort;

    public static string Url => $"http://127.0.0.1:{Port}";

    public static void Configure(IReadOnlyList<string> args)
    {
        Port = Environment.GetEnvironmentVariable("AMBILLIGHT_CAPTURE_PORT") is { Length: > 0 } fromEnv
               && int.TryParse(fromEnv, out var envPort)
            ? envPort
            : DefaultPort;

        for (var i = 0; i < args.Count - 1; i++)
        {
            if (args[i] is "--port" or "-p" && int.TryParse(args[i + 1], out var argPort))
                Port = argPort;
        }
    }
}
