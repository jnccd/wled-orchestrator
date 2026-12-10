using Microsoft.Extensions.FileProviders;

namespace Server.Endpoints;

public static class RegisterStaticFiles
{
    public static void RegisterFrontendStaticFiles(this WebApplication app)
    {
        // The vite output is resolved as ../Frontend/dist relative to the working directory, which is
        // the content root. That relative path is the same in both ways this app is started, so it is
        // also an assumption about the layout around the published server:
        //   - locally, start_service.sh does `cd Server && dotnet run`, so the content root is
        //     <repo>/Server and the frontend comes from <repo>/Frontend/dist (the BuildFrontend target
        //     in Server.csproj and a manual `pnpm build` both write it there).
        //   - deployed, start_service_artifacts.sh runs from <serviceDir>/Server/bin/Release/net8.0, so
        //     the content root is that directory and the frontend is read from
        //     <serviceDir>/Server/bin/Release/Frontend/dist, where build_service.sh copies it.
        var frontendDirectory = Path.Combine(app.Environment.ContentRootPath, "..", "Frontend", "dist");

        app.UseDefaultFiles(new DefaultFilesOptions
        {
            DefaultFileNames = ["index.html"],
            FileProvider = new PhysicalFileProvider(frontendDirectory),
        });
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = new PhysicalFileProvider(frontendDirectory),
        });
    }
}
