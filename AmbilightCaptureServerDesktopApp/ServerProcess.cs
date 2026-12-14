using System.Diagnostics;

namespace AmbilightCaptureServerDesktopApp;

/// <summary>
/// Owns the bundled AmbilightCaptureServer process.
///
/// This is the whole reason the wrapper exists: the capture server is a plain HTTP daemon with no tray or window
/// of its own, so something has to start it at login, keep it alive with the session, and surface its output - and
/// on Windows a console window would otherwise sit in the taskbar forever.
/// </summary>
public sealed class ServerProcess(string[] forwardedArgs) : IDisposable
{
    private Process? _process;

    /// <summary>One line of server output, stdout or stderr, unprefixed.</summary>
    public event Action<string>? LineReceived;

    public event Action<int>? Exited;

    public event Action? Started;

    public bool IsRunning => _process is { HasExited: false };

    public void Start()
    {
        if (IsRunning)
            return;

        var program = LocateServer();
        if (program is null)
        {
            LineReceived?.Invoke(
                "Could not find AmbilightCaptureServer. Looked at $AMBILLIGHT_CAPTURE_SERVER, next to "
                + $"'{Environment.ProcessPath}' and in ../AmbilightCaptureServer/bin. "
                + "Set AMBILLIGHT_CAPTURE_SERVER to point at it.");
            return;
        }

        // A source build may hand us the .dll; start that through the muxer so the SDK's apphost is not relied on.
        var (fileName, fileArgs) = program.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? ("dotnet", new[] { program })
            : (program, Array.Empty<string>());

        var startInfo = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            // Both streams are piped so they can be shown in the window and echoed to our own stdout.
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            // The server resolves settings.json and zones.json relative to itself, so its own directory is the
            // right working directory - the same one a manual launch from that folder would use.
            WorkingDirectory = Path.GetDirectoryName(program) ?? Environment.CurrentDirectory,
        };

        foreach (var arg in fileArgs)
            startInfo.ArgumentList.Add(arg);

        // Everything the wrapper was given goes to the server: --port, --source, --wled-host and friends are the
        // server's own options, and forwarding them keeps this app a thin shell.
        foreach (var arg in forwardedArgs)
            startInfo.ArgumentList.Add(arg);

        _process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        _process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
                LineReceived?.Invoke(e.Data);
        };
        _process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
                LineReceived?.Invoke(e.Data);
        };
        _process.Exited += (_, _) => Exited?.Invoke(_process?.ExitCode ?? -1);

        LineReceived?.Invoke($"Starting server: {program}");

        _process.Start();
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
        Started?.Invoke();
    }

    /// <summary>Stops the current server and starts a fresh one (used after rebuilding it).</summary>
    public void Restart()
    {
        Dispose();
        Start();
    }

    /// <summary>
    /// Where to find the server.
    ///
    /// $AMBILLIGHT_CAPTURE_SERVER wins so development can point at a specific build. Otherwise: next to this
    /// executable (the packaged layout), then a "server" subfolder, then - for a repo checkout, where the wrapper
    /// lives in its own project - the capture server's build output below the repo.
    /// </summary>
    private static string? LocateServer()
    {
        var overridden = Environment.GetEnvironmentVariable("AMBILLIGHT_CAPTURE_SERVER");
        if (!string.IsNullOrWhiteSpace(overridden) && File.Exists(overridden))
            return overridden;

        var exeName = OperatingSystem.IsWindows() ? "AmbilightCaptureServer.exe" : "AmbilightCaptureServer";

        if (Path.GetDirectoryName(Environment.ProcessPath) is { Length: > 0 } selfDir)
        {
            foreach (var candidate in new[]
                     {
                         Path.Combine(selfDir, exeName),
                         Path.Combine(selfDir, "server", exeName),
                     })
            {
                if (File.Exists(candidate))
                    return candidate;
            }

            // Repo checkout: walk up looking for the sibling project's build output, newest configuration first.
            for (var dir = new DirectoryInfo(selfDir); dir is not null; dir = dir.Parent)
            {
                var project = Path.Combine(dir.FullName, "AmbilightCaptureServer");
                if (!Directory.Exists(project))
                    continue;

                foreach (var configuration in new[] { "Release", "Debug" })
                {
                    var build = Path.Combine(project, "bin", configuration, "net8.0", exeName);
                    if (File.Exists(build))
                        return build;
                }

                var dll = Path.Combine(project, "bin", "Release", "net8.0", "AmbilightCaptureServer.dll");
                if (File.Exists(dll))
                    return dll;
            }
        }

        return null;
    }

    public void Dispose()
    {
        var process = _process;
        _process = null;
        if (process is null)
            return;

        try
        {
            if (!process.HasExited)
            {
                // Ask for an orderly shutdown first. The server sends one black frame on its way out, so the strip
                // goes dark instead of staying frozen on the last captured picture; Kill() gives it no chance to do
                // that. Short timeout: a server that cannot answer is still terminated below.
                try
                {
                    using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(800) };
                    http.PostAsync($"http://127.0.0.1:{ServerOptions.Port}/api/shutdown", null)
                        .Wait(TimeSpan.FromMilliseconds(800));
                }
                catch
                {
                    // Not reachable (still starting, or headless): fall through to the kill.
                }

                if (!process.WaitForExit(1500))
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(5000);
                }
            }
        }
        catch (Exception ex)
        {
            // Losing the server on exit is survivable; failing to quit is not.
            Console.Error.WriteLine($"ambilight-capture-desktop: could not stop the server: {ex.Message}");
        }
        finally
        {
            process.Dispose();
        }
    }
}
