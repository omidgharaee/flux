using System.Diagnostics;
using L = DownloadManager.Core.Localization.Messages;

namespace DownloadManager.App;

public partial class App
{
    private Window? _shutdownWindow;

    private void ShowShutdownCountdown(Guid id)
    {
        if (_exiting || _shutdownWindow != null || !_engine.CanShutdown(id)) return;
        var message = new Label { Text = L.Format("ShutdownCountdown", 60), FontSize = 16 };
        var cancel = new Button { Text = L.Get("CancelShutdown") };
        var page = new ContentPage
        {
            FlowDirection = L.Culture.Name == "fa" ? FlowDirection.RightToLeft : FlowDirection.LeftToRight,
            Content = new VerticalStackLayout { Padding = 24, Spacing = 20, Children = { message, cancel } }
        };
        var window = new Window(page) { Width = 460, Height = 240, Title = L.Get("Scheduler") };
        _shutdownWindow = window;
        _desktop.ConfigureTitleBar(window);
        cancel.Clicked += (_, _) => CloseWindow(window);
        window.Destroying += (_, _) => _shutdownWindow = null;
        window.Created += (_, _) =>
        {
            if (window.Handler?.PlatformView is not Microsoft.UI.Xaml.Window native) return;
            if (native.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
            {
                presenter.IsAlwaysOnTop = true;
                presenter.IsMinimizable = false;
            }
            native.Activate();
            var seconds = 60;
            var timer = native.DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromSeconds(1);
            window.Destroying += (_, _) => timer.Stop();
            timer.Tick += async (_, _) =>
            {
                if (_shutdownWindow != window || _exiting) { timer.Stop(); return; }
                if (!_engine.CanShutdown(id)) { timer.Stop(); CloseWindow(window); return; }
                message.Text = L.Format("ShutdownCountdown", --seconds);
                if (seconds > 0) return;
                timer.Stop();
                cancel.IsEnabled = false;
                try
                {
                    // Keep the cancellable delay in Flux and never force-close applications.
                    using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe"), "/s /t 0")
                        { UseShellExecute = false, CreateNoWindow = true });
                    if (process != null)
                    {
                        await process.WaitForExitAsync();
                        if (_shutdownWindow != window) return;
                        if (process.ExitCode == 0) { CloseWindow(window); return; }
                    }
                }
                catch (System.ComponentModel.Win32Exception) { }
                message.Text = L.Get("ShutdownFailed");
                cancel.Text = L.Get("Close");
                cancel.IsEnabled = true;
            };
            timer.Start();
        };
        OpenWindow(window);
    }
}
