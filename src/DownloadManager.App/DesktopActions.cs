using L = DownloadManager.Core.Localization.Messages;
using System.Diagnostics;
using DownloadManager.Core;

namespace DownloadManager.App;

public sealed class DesktopActions
{
    public AppThemeMode CurrentThemeMode { get; private set; } = AppThemeMode.System;
    public string EffectiveTheme => ResolveEffectiveTheme(CurrentThemeMode);
    public event Action<string>? EffectiveThemeChanged;

    /// <summary>Disables browser developer tools (F12 / Ctrl+Shift+I / Inspect) on a BlazorWebView.</summary>
    public static void ConfigureWebView(Microsoft.AspNetCore.Components.WebView.Maui.BlazorWebView view)
    {
#if WINDOWS
        view.BlazorWebViewInitialized += (_, args) =>
        {
            if (args.WebView?.CoreWebView2?.Settings is { } settings)
                settings.AreDevToolsEnabled = false;
        };
#endif
    }

#if WINDOWS
    private global::Windows.Graphics.RectInt32? _normalBounds;
    private bool _wasMaximized;
    private double _normalMinimumWidth, _normalMinimumHeight;
    private readonly global::Windows.UI.ViewManagement.UISettings _uiSettings = new();

    public DesktopActions()
    {
        _uiSettings.ColorValuesChanged += (_, _) =>
        {
            if (CurrentThemeMode == AppThemeMode.System)
                ApplyTheme(AppThemeMode.System);
        };
    }

    public bool IsSystemLightTheme()
    {
        try
        {
            var bg = _uiSettings.GetColorValue(global::Windows.UI.ViewManagement.UIColorType.Background);
            return (bg.R + bg.G + bg.B) > 384;
        }
        catch
        {
            try
            {
                var value = Microsoft.Win32.Registry.GetValue(
                    @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                    "AppsUseLightTheme", 0);
                return value is int intValue && intValue != 0;
            }
            catch { return false; }
        }
    }

    public void ConfigureTitleBar(Window window)
    {
        // MAUI draws the caption itself when content extends into the Windows title bar.
        if (Microsoft.UI.Windowing.AppWindowTitleBar.IsCustomizationSupported())
        {
            var caption = new TitleBar { HeightRequest = 32 };
            caption.SetBinding(TitleBar.TitleProperty, new Binding(nameof(Window.Title), source: window));
            window.TitleBar = caption;
        }
        ApplyWindowTitleBar(window, EffectiveTheme == "light");
        window.Created += (_, _) => ApplyWindowTitleBar(window, EffectiveTheme == "light");
    }

    private static void ApplyWindowTitleBar(Window window, bool isLight)
    {
        var bg = isLight ? global::Windows.UI.Color.FromArgb(255, 238, 242, 246) : global::Windows.UI.Color.FromArgb(255, 12, 17, 25);
        var fg = isLight ? global::Windows.UI.Color.FromArgb(255, 15, 23, 42) : global::Windows.UI.Color.FromArgb(255, 214, 224, 235);
        if (window.TitleBar is TitleBar caption)
        {
            caption.BackgroundColor = Color.FromRgb(bg.R, bg.G, bg.B);
            caption.ForegroundColor = Color.FromRgb(fg.R, fg.G, fg.B);
        }
        if (window.Handler?.PlatformView is not Microsoft.UI.Xaml.Window native) return;
        if (native.Content is Microsoft.UI.Xaml.FrameworkElement root)
            root.RequestedTheme = isLight ? Microsoft.UI.Xaml.ElementTheme.Light : Microsoft.UI.Xaml.ElementTheme.Dark;
        if (!Microsoft.UI.Windowing.AppWindowTitleBar.IsCustomizationSupported()) return;
        var titleBar = native.AppWindow.TitleBar;
        var hoverBg = isLight ? global::Windows.UI.Color.FromArgb(255, 224, 231, 240) : global::Windows.UI.Color.FromArgb(255, 28, 39, 54);
        var hoverFg = isLight ? global::Windows.UI.Color.FromArgb(255, 15, 23, 42) : global::Windows.UI.Color.FromArgb(255, 240, 246, 252);
        var inactiveFg = isLight ? global::Windows.UI.Color.FromArgb(255, 100, 116, 139) : global::Windows.UI.Color.FromArgb(255, 120, 138, 158);
        titleBar.BackgroundColor = bg;
        titleBar.ForegroundColor = fg;
        titleBar.InactiveBackgroundColor = bg;
        titleBar.InactiveForegroundColor = inactiveFg;
        titleBar.ButtonBackgroundColor = bg;
        titleBar.ButtonForegroundColor = fg;
        titleBar.ButtonHoverBackgroundColor = hoverBg;
        titleBar.ButtonHoverForegroundColor = hoverFg;
        titleBar.ButtonInactiveBackgroundColor = bg;
        titleBar.ButtonInactiveForegroundColor = inactiveFg;
    }
#else
    public bool IsSystemLightTheme() => Application.Current?.RequestedTheme == AppTheme.Light;
#endif

    public string ResolveEffectiveTheme(AppThemeMode mode) => mode switch
    {
        AppThemeMode.Light => "light",
        AppThemeMode.Dark => "dark",
        _ => IsSystemLightTheme() ? "light" : "dark"
    };

    public void ApplyTheme(AppThemeMode mode)
    {
        CurrentThemeMode = mode;
        var effective = ResolveEffectiveTheme(mode);
        var isLight = effective == "light";
        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (Application.Current is { } app)
            {
                app.UserAppTheme = isLight ? AppTheme.Light : AppTheme.Dark;
#if WINDOWS
                foreach (var window in app.Windows)
                    ApplyWindowTitleBar(window, isLight);
#endif
            }
            EffectiveThemeChanged?.Invoke(effective);
        });
    }
    public Task SetMinimalAsync(bool minimal) => MainThread.InvokeOnMainThreadAsync(() =>
    {
#if WINDOWS
        var window = Application.Current?.Windows.FirstOrDefault() ?? throw new InvalidOperationException("Window is unavailable.");
        var native = window.Handler?.PlatformView as Microsoft.UI.Xaml.Window ?? throw new InvalidOperationException("Window is unavailable.");
        var appWindow = native.AppWindow;
        var presenter = appWindow.Presenter as Microsoft.UI.Windowing.OverlappedPresenter;
        if (minimal)
        {
            if (_normalBounds != null) return;
            _wasMaximized = presenter?.State == Microsoft.UI.Windowing.OverlappedPresenterState.Maximized;
            if (_wasMaximized) presenter!.Restore();
            _normalBounds = new(appWindow.Position.X, appWindow.Position.Y, appWindow.Size.Width, appWindow.Size.Height);
            _normalMinimumWidth = window.MinimumWidth;
            _normalMinimumHeight = window.MinimumHeight;
            window.MinimumWidth = 350;
            window.MinimumHeight = 280;
            var area = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(appWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Primary).WorkArea;
            var scale = native.Content?.XamlRoot?.RasterizationScale ?? 1;
            var width = Math.Min(area.Width, (int)Math.Round(420 * scale));
            var height = Math.Min(area.Height, (int)Math.Round(500 * scale));
            appWindow.MoveAndResize(new(area.X + area.Width - width, area.Y + area.Height - height, width, height));
        }
        else if (_normalBounds is { } bounds)
        {
            appWindow.MoveAndResize(bounds);
            window.MinimumWidth = _normalMinimumWidth;
            window.MinimumHeight = _normalMinimumHeight;
            if (_wasMaximized) presenter?.Maximize();
            _normalBounds = null;
        }
#endif
    });
    public async Task<string?> ReadClipboardAsync() => await Clipboard.Default.GetTextAsync();

    public void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { Path.GetFullPath(path) }, UseShellExecute = true });
    }

    public void ShowFile(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException(L.Get("FileMissing"));
        Process.Start(new ProcessStartInfo("explorer.exe")
        {
            Arguments = "/select,\"" + Path.GetFullPath(path).Replace("\"", "") + "\"",
            UseShellExecute = true
        });
    }

    public void OpenFile(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException(L.Get("FileMissing"));
        Process.Start(new ProcessStartInfo(Path.GetFullPath(path)) { UseShellExecute = true });
    }

    public void OpenUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new ArgumentException(L.Get("InvalidUrl"));
        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }

    public async Task<string?> PickFolderAsync(Window? owner = null)
    {
#if WINDOWS
        var picker = new Windows.Storage.Pickers.FolderPicker();
        picker.FileTypeFilter.Add("*");
        var window = (Microsoft.UI.Xaml.Window)(owner ?? Application.Current!.Windows[0]).Handler!.PlatformView!;
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(window));
        var result = await picker.PickSingleFolderAsync();
        return result?.Path;
#else
        return await Task.FromResult<string?>(null);
#endif
    }

    public async Task<string?> PickTextFileAsync()
    {
#if WINDOWS
        var picker = new Windows.Storage.Pickers.FileOpenPicker();
        picker.FileTypeFilter.Add(".txt");
        var window = (Microsoft.UI.Xaml.Window)Application.Current!.Windows[0].Handler!.PlatformView!;
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(window));
        var result = await picker.PickSingleFileAsync();
        return result == null ? null : await Windows.Storage.FileIO.ReadTextAsync(result);
#else
        return await Task.FromResult<string?>(null);
#endif
    }
}
