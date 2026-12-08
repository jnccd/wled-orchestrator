using Server.Services;
using Server.Services.CaptureServer;
namespace Server;

public static class BackgroundServiceHook
{
    public static void StartBackgroundServices(this IServiceProvider services)
    {
        _ = Task.Run(() =>
        {
            Task.Delay(1).Wait();

            // Console, not the logger: while this was missing the capture integration was dead silent, because
            // a service that is never started logs nothing that could reveal it.
            var capture = services.GetService(typeof(CaptureServerService)) as CaptureServerService;
            Console.WriteLine($"[capture] service resolved: {capture != null}");
            capture?.Start();

            if (services.GetService(typeof(UpdaterService)) is not UpdaterService updaterService) return;
            updaterService.StartUpdateThread();
        });
    }
}
