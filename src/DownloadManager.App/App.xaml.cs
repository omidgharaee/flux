using DownloadManager.Core;

namespace DownloadManager.App;

public partial class App : Application
{
    private readonly DownloadEngine _engine;
    private readonly BrowserInbox _browserInbox;
    private readonly DesktopActions _desktop;
    private readonly AppUpdateCoordinator _updater;
    private readonly Queue<DownloadSnapshot> _completedDownloads = new();
    private Window? _completionWindow;
    private Window? _browserWindow;
    private bool _exiting;
    public App(DownloadEngine engine, BrowserInbox browserInbox, DesktopActions desktop, AppUpdateCoordinator updater)
    {
        InitializeComponent();
        _engine = engine;
        _browserInbox = browserInbox;
        _desktop = desktop;
        _updater = updater;
        UserAppTheme = desktop.IsSystemLightTheme() ? AppTheme.Light : AppTheme.Dark;
#if WINDOWS
        _engine.ShutdownRequested += id => MainThread.BeginInvokeOnMainThread(() => ShowShutdownCountdown(id));
#endif
        _engine.DownloadCompleted += download => MainThread.BeginInvokeOnMainThread(() =>
        {
            if (_exiting) return;
            _completedDownloads.Enqueue(download);
            ShowNextCompletion();
        });
    }

    private void ShowNextBrowserDownload()
    {
        if (_exiting || _browserWindow != null || _browserInbox.TakeNext() is not { } request) return;
        var batch = request.Links != null;
        var window = new Window
        {
            Title = DownloadManager.Core.Localization.Messages.Get(batch ? "SelectedLinks" : "BrowserDownload"),
            Width = batch ? 920 : 530,
            // Include the window chrome, controls and table header above the 42px rows.
            Height = batch ? Math.Clamp(338 + request.Links!.Length * 42, 396, 800) : 740
        };
        if (batch)
        {
            window.MinimumWidth = 480;
            window.MinimumHeight = 380;
        }
        var view = new Microsoft.AspNetCore.Components.WebView.Maui.BlazorWebView { HostPage = "wwwroot/index.html" };
        DesktopActions.ConfigureWebView(view);
        view.RootComponents.Add(new Microsoft.AspNetCore.Components.WebView.Maui.RootComponent
        {
            Selector = "#app", ComponentType = typeof(Components.Pages.Home),
            Parameters = new Dictionary<string, object?> { ["BrowserWindow"] = window, ["IncomingRequest"] = request,
                ["CloseBrowserWindow"] = (Action)(() => MainThread.BeginInvokeOnMainThread(() => { if (_browserWindow == window) CloseWindow(window); })) }
        });
        window.Page = new ContentPage { Content = view };
        _browserWindow = window;
        window.Destroying += (_, _) => { request.Complete(false); _browserWindow = null; MainThread.BeginInvokeOnMainThread(ShowNextBrowserDownload); };
#if WINDOWS
        _desktop.ConfigureTitleBar(window);
        window.Created += (_, _) =>
        {
            if (window.Handler?.PlatformView is not Microsoft.UI.Xaml.Window native) return;
            var icon = Path.Combine(AppContext.BaseDirectory, "appicon.ico");
            if (File.Exists(icon)) native.AppWindow.SetIcon(icon);
            var appWindow = native.AppWindow;
            var area = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(appWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Primary).WorkArea;
            if (appWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
            {
                presenter.IsAlwaysOnTop = true;
                presenter.IsResizable = batch;
                presenter.IsMaximizable = batch;
                presenter.IsMinimizable = false;
            }
            if (appWindow.Size.Height > area.Height - 24 || appWindow.Size.Width > area.Width - 24)
                appWindow.Resize(new global::Windows.Graphics.SizeInt32(Math.Min(area.Width - 24, appWindow.Size.Width), Math.Min(area.Height - 24, appWindow.Size.Height)));
            var size = appWindow.Size;
            var x = area.X + area.Width - size.Width - 12;
            var targetY = Math.Max(area.Y, area.Y + area.Height - size.Height - 12);
            var startY = area.Y + area.Height;
            appWindow.Move(new global::Windows.Graphics.PointInt32(x, startY));
            native.Activate();
            var timer = native.DispatcherQueue.CreateTimer();
            var started = DateTime.UtcNow;
            timer.Interval = TimeSpan.FromMilliseconds(16);
            timer.Tick += (_, _) =>
            {
                var t = Math.Min(1, (DateTime.UtcNow - started).TotalMilliseconds / 260);
                var eased = 1 - Math.Pow(1 - t, 3);
                appWindow.Move(new global::Windows.Graphics.PointInt32(x, (int)(startY + (targetY - startY) * eased)));
                if (t >= 1) timer.Stop();
            };
            window.Destroying += (_, _) => timer.Stop();
            timer.Start();
        };
#endif
        OpenWindow(window);
    }

    private void ShowNextCompletion()
    {
        if (_exiting || _completionWindow != null || !_completedDownloads.TryDequeue(out var download)) return;
        var titleKey = download.IsAppUpdate ? "AppUpdateReadyTitle" : "DownloadCompleteTitle";
        var window = new Window { Title = DownloadManager.Core.Localization.Messages.Get(titleKey), Width = 660, Height = 440, MinimumWidth = 520, MinimumHeight = 380 };
        window.Page = new CompletionPage(download);
        _completionWindow = window;
        window.Destroying += (_, _) =>
        {
            _completionWindow = null;
            MainThread.BeginInvokeOnMainThread(ShowNextCompletion);
        };
#if WINDOWS
        _desktop.ConfigureTitleBar(window);
        window.Created += (_, _) =>
        {
            if (window.Handler?.PlatformView is not Microsoft.UI.Xaml.Window native) return;
            var icon = Path.Combine(AppContext.BaseDirectory, "appicon.ico");
            if (File.Exists(icon)) native.AppWindow.SetIcon(icon);
            if (native.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
                presenter.IsAlwaysOnTop = true;
            native.AppWindow.Show();
            native.Activate();
        };
#endif
        OpenWindow(window);
    }

    protected override Window CreateWindow(IActivationState? activationState)
    {
        var window = new Window(new MainPage())
        {
            Title = DownloadManager.Core.Localization.Messages.Get("AppTitle"), Width = 1320, Height = 880,
            MinimumWidth = 880, MinimumHeight = 640
        };
#if WINDOWS
        _desktop.ConfigureTitleBar(window);
        window.Created += (_, _) =>
        {
            if (window.Handler?.PlatformView is Microsoft.UI.Xaml.Window native)
            {
                var commandLineArgs = Environment.GetCommandLineArgs();
                var startInTray = commandLineArgs.Any(a =>
                    a.Equals("--startup", StringComparison.OrdinalIgnoreCase) ||
                    a.Equals("--tray", StringComparison.OrdinalIgnoreCase) ||
                    a.Equals("--browser-start", StringComparison.OrdinalIgnoreCase));
                var iconPath = Path.Combine(AppContext.BaseDirectory, "appicon.ico");
                if (File.Exists(iconPath)) native.AppWindow.SetIcon(iconPath);
                native.AppWindow.TitleBar.IconShowOptions = Microsoft.UI.Windowing.IconShowOptions.ShowIconAndSystemMenu;
                var exiting = false;
                TrayService? tray = null;
                DownloadFlyout? downloads = null;
                var suppressInitialShow = false;
                void ShowWindow() => MainThread.BeginInvokeOnMainThread(() =>
                {
                    suppressInitialShow = false;
                    if (native.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter &&
                        presenter.State == Microsoft.UI.Windowing.OverlappedPresenterState.Minimized)
                        presenter.Restore();
                    native.AppWindow.Show();
                    native.Activate();
                    SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(native));
                });
                async void ExitApp()
                {
                    if (exiting) return;
                    exiting = true;
                    _exiting = true;
                    downloads?.Dispose();
                    _completedDownloads.Clear();
                    if (_shutdownWindow is { } countdown) CloseWindow(countdown);
                    if (_completionWindow is { } completion) CloseWindow(completion);
                    if (_browserWindow is { } browser) CloseWindow(browser);
                    await _browserInbox.DisposeAsync();
                    await _updater.DisposeAsync();
                    await _engine.DisposeAsync();
                    tray?.Dispose();
                    Application.Current!.CloseWindow(window);
                }
                tray = new TrayService(ShowWindow, () => MainThread.BeginInvokeOnMainThread(ExitApp),
                    (x, y) => native.DispatcherQueue.TryEnqueue(() => downloads?.Show(x, y)));
                try { tray.Start(); }
                catch (Exception) { tray.Dispose(); tray = null; }
                if (tray != null)
                    downloads = new DownloadFlyout(tray, _engine, _desktop, native.DispatcherQueue, ShowWindow);
                suppressInitialShow = startInTray && tray != null;
                native.AppWindow.Changed += (_, args) =>
                {
                    if (suppressInitialShow && args.DidVisibilityChange && native.AppWindow.IsVisible)
                        native.AppWindow.Hide();
                };
                native.Activated += (_, _) =>
                {
                    if (suppressInitialShow)
                    {
                        native.AppWindow.Hide();
                        return;
                    }
                    if (File.Exists(iconPath)) native.AppWindow.SetIcon(iconPath);
                    native.AppWindow.TitleBar.IconShowOptions = Microsoft.UI.Windowing.IconShowOptions.ShowIconAndSystemMenu;
                };
                _browserInbox.ActivationRequested += ShowWindow;
                _browserInbox.RequestReceived += () => MainThread.BeginInvokeOnMainThread(ShowNextBrowserDownload);
                _browserInbox.Start();
                _ = InitializeEngineAndThemeAsync();
                if (suppressInitialShow)
                {
                    if (native.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter startupPresenter)
                        startupPresenter.Minimize();
                    native.AppWindow.Hide();
                    native.DispatcherQueue.TryEnqueue(() =>
                    {
                        if (suppressInitialShow) native.AppWindow.Hide();
                    });
                }
                BrowserHostRegistration.TryRegister();
                native.AppWindow.Closing += async (_, args) =>
                {
                    if (exiting) return;
                    args.Cancel = true;
                    if (tray != null)
                    {
                        tray.EnsureAdded();
                        native.AppWindow.Hide();
                    }
                    else { ExitApp(); }
                    await Task.CompletedTask;
                };
            }
        };
#endif
        return window;
    }

    private async Task InitializeEngineAndThemeAsync()
    {
        try
        {
            await _engine.InitializeAsync();
            _desktop.ApplyTheme(_engine.Settings.Theme);
            _updater.Start();
        }
        catch { /* Engine initialization errors surface through Home UI. */ }
    }

#if WINDOWS
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
#endif
}
