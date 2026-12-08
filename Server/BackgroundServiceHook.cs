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

            if (services.GetService(typeof(UpdaterService)) is not UpdaterService updaterService) return;
            updaterService.StartUpdateThread();
        });
    }
}
