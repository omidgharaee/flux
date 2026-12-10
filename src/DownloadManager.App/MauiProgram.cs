using DownloadManager.Core;
using Microsoft.Extensions.Logging;

namespace DownloadManager.App;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder.UseMauiApp<App>();
        builder.Services.AddMauiBlazorWebView();
        builder.Services.AddLocalization();
        builder.Services.AddSingleton<Localization.UiText>();
        builder.Services.AddSingleton(_ => new DownloadEngine(new EngineOptions(
            FileSystem.AppDataDirectory,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Flux")), new ProxyPasswordStore()));
        builder.Services.AddSingleton<DesktopActions>();
        builder.Services.AddSingleton<AppUpdateCoordinator>();
        builder.Services.AddSingleton(sp => new BrowserInbox(
            allowDownload: async (url, fileName) =>
            {
                try
                {
                    var engine = sp.GetRequiredService<DownloadEngine>();
                    await engine.InitializeAsync();
                    return BrowserFileTypes.Matches(engine.Settings.BrowserFileTypes, fileName, url);
                }
                catch (Exception) { return false; }
            },
            probeMedia: (req, ct) => sp.GetRequiredService<DownloadEngine>().ProbeBrowserMediaAsync(req, ct)));
#if DEBUG
        builder.Logging.AddDebug();
#endif
        return builder.Build();
    }
}
