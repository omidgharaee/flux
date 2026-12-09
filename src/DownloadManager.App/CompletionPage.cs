using DownloadManager.Core;
using Microsoft.AspNetCore.Components.WebView.Maui;

namespace DownloadManager.App;

public sealed class CompletionPage : ContentPage
{
    public CompletionPage(DownloadSnapshot download)
    {
        var view = new BlazorWebView { HostPage = "wwwroot/index.html" };
        DesktopActions.ConfigureWebView(view);
        view.RootComponents.Add(new RootComponent
        {
            Selector = "#app", ComponentType = typeof(Components.Shared.DownloadCompletedView),
            Parameters = new Dictionary<string, object?> { ["Download"] = download }
        });
        Content = view;
    }
}
