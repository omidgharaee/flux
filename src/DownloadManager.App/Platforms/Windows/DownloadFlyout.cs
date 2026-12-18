using System.Runtime.InteropServices;
using DownloadManager.App.Components.Shared;
using DownloadManager.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using C = Microsoft.UI.Xaml.Controls;
using X = Microsoft.UI.Xaml;
using Brush = Microsoft.UI.Xaml.Media.SolidColorBrush;
using L = DownloadManager.Core.Localization.Messages;
using PointInt32 = Windows.Graphics.PointInt32;

namespace DownloadManager.App;

/// <summary>Lightweight, on-demand WinUI window anchored to the notification area.</summary>
internal sealed class DownloadFlyout : IDisposable
{
    private readonly TrayService _tray;
    private readonly DownloadEngine _engine;
    private readonly DesktopActions _desktop;
    private readonly Action _open;
    private readonly DispatcherQueueTimer _timer;
    private X.Window? _window;
    private PointInt32 _anchor;
    private bool _disposed;
    private string? _theme, _language;
    private Guid[] _ids = [];
    private readonly List<Row> _rows = [];
    private C.TextBlock? _speed;

    public DownloadFlyout(TrayService tray, DownloadEngine engine, DesktopActions desktop,
        DispatcherQueue dispatcher, Action open)
    {
        _tray = tray;
        _engine = engine;
        _desktop = desktop;
        _open = open;
        _timer = dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(650);
        _timer.Tick += Tick;
        _timer.Start();
    }

    private void Tick(DispatcherQueueTimer sender, object args)
    {
        if (_disposed) return;
        var jobs = _engine.GetActiveSummaries();
        if (jobs.Count == 0)
        {
            _tray.SetDownloadProgress(0, null);
            Dismiss();
            return;
        }
        var speed = Display.Bytes(jobs.Sum(j => j.BytesPerSecond)) + "/s";
        var percent = jobs.All(j => j.TotalBytes > 0)
            ? (int)Math.Clamp(100 * jobs.Sum(j => (double)j.DownloadedBytes) / jobs.Sum(j => (double)j.TotalBytes!.Value), 0, 100)
            : -1;
        var progress = percent < 0 ? "" : $"  ·  {percent}%";
        _tray.SetDownloadProgress(percent, $"Flux  ·  {L.Get("ActiveDownloads")} ({jobs.Count}){progress}  ·  {speed}");
        if (_window != null) Refresh(jobs, speed);
    }

    public void Show(int x, int y)
    {
        if (_disposed || _window != null) return;
        var jobs = _engine.GetActiveSummaries();
        if (jobs.Count == 0) return;
        _anchor = new(x, y);
        var window = new X.Window { Title = L.Get("ActiveDownloads") };
        _window = window;
        var app = window.AppWindow;
        app.IsShownInSwitchers = false;
        if (app.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsMinimizable = presenter.IsMaximizable = presenter.IsResizable = false;
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsAlwaysOnTop = true;
        }
        // Move to the clicked monitor before converting logical units to physical pixels.
        app.Move(_anchor);
        Refresh(jobs, Display.Bytes(jobs.Sum(j => j.BytesPerSecond)) + "/s");
        window.Closed += (_, _) => { if (_window == window) ClearWindow(); };
        window.Activated += (_, e) =>
        {
            if (e.WindowActivationState == X.WindowActivationState.Deactivated)
                window.DispatcherQueue.TryEnqueue(() => { if (_window == window) Dismiss(); });
        };
        window.Activate();
        SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(window));
    }

    private void Refresh(IReadOnlyList<DownloadSnapshot> jobs, string speed)
    {
        if (_window == null) return;
        if (_theme != _desktop.EffectiveTheme || _language != L.Culture.Name || !_ids.SequenceEqual(jobs.Select(j => j.Id)))
        {
            _theme = _desktop.EffectiveTheme;
            _language = L.Culture.Name;
            _ids = jobs.Select(j => j.Id).ToArray();
            BuildPanel(_window, jobs);
        }
        _speed!.Text = "↓  " + speed;
        for (var i = 0; i < jobs.Count; i++) _rows[i].Update(jobs[i]);
    }

    private void BuildPanel(X.Window window, IReadOnlyList<DownloadSnapshot> jobs)
    {
        var light = _theme == "light";
        var background = ColorBrush(light ? 0xFFFFFF : 0x121A25);
        var line = ColorBrush(light ? 0xDFE6EF : 0x293744);
        var text = ColorBrush(light ? 0x0F172A : 0xE7EDF6);
        var muted = ColorBrush(light ? 0x475569 : 0xA1B0C4);
        var mint = ColorBrush(light ? 0x08765E : 0x66E4C3);
        var tint = ColorBrush(light ? 0xE6F7F2 : 0x16352F);
        var panel = new C.StackPanel
        {
            RequestedTheme = light ? X.ElementTheme.Light : X.ElementTheme.Dark,
            FlowDirection = _language == "fa" ? X.FlowDirection.RightToLeft : X.FlowDirection.LeftToRight,
            Background = background, BorderBrush = line, BorderThickness = new X.Thickness(1)
        };
        panel.KeyDown += (_, e) =>
        {
            if (e.Key == global::Windows.System.VirtualKey.Escape) { e.Handled = true; Dismiss(); }
        };
        var heading = new C.StackPanel { Orientation = C.Orientation.Horizontal, Spacing = 8 };
        heading.Children.Add(Label(L.Get("ActiveDownloads"), 15, text, true));
        heading.Children.Add(new C.Border
        {
            Background = tint, CornerRadius = new X.CornerRadius(12), Padding = new X.Thickness(8, 2, 8, 2),
            Child = Label(jobs.Count.ToString(), 12, mint, true)
        });
        _speed = Label("", 13, mint, true);
        _speed.FlowDirection = X.FlowDirection.LeftToRight;
        var header = Pair(heading, _speed);
        header.Margin = new X.Thickness(16, 14, 16, 12);
        panel.Children.Add(header);

        var list = new C.StackPanel();
        _rows.Clear();
        foreach (var job in jobs)
        {
            var name = Label("", 13, text, true);
            name.TextTrimming = X.TextTrimming.CharacterEllipsis;
            var suffix = Label("", 13, text, true);
            var filename = Pair(name, suffix);
            filename.ColumnSpacing = 0;
            filename.HorizontalAlignment = X.HorizontalAlignment.Left;
            filename.FlowDirection = X.FlowDirection.LeftToRight;
            var percent = Label("", 13, mint, true);
            var bar = new C.ProgressBar { Height = 6, Foreground = mint, Background = line };
            var bytes = Label("", 11, muted);
            var rate = Label("", 11, muted);
            bytes.FlowDirection = rate.FlowDirection = X.FlowDirection.LeftToRight;
            bytes.TextAlignment = _language == "fa" ? X.TextAlignment.Right : X.TextAlignment.Left;
            var item = new C.StackPanel
            {
                BorderThickness = new X.Thickness(0, 1, 0, 0), BorderBrush = line,
                Padding = new X.Thickness(16, 10, 16, 10), Spacing = 6,
                Children = { Pair(filename, percent), bar, Pair(bytes, rate) }
            };
            list.Children.Add(item);
            var row = new Row(filename, name, suffix, percent, bar, bytes, rate);
            _rows.Add(row);
            row.Update(job);
        }
        var scroll = new C.ScrollViewer { Content = list, HorizontalScrollMode = C.ScrollMode.Disabled };
        panel.Children.Add(scroll);
        var open = new C.Button
        {
            Content = L.Get("OpenFlux"), HorizontalAlignment = X.HorizontalAlignment.Stretch,
            HorizontalContentAlignment = X.HorizontalAlignment.Center,
            Foreground = mint, Background = tint, BorderThickness = new X.Thickness(0),
            CornerRadius = new X.CornerRadius(7), FontSize = 13, Height = 36,
            Margin = new X.Thickness(14, 6, 14, 12)
        };
        open.Click += (_, _) => { Dismiss(); _open(); };
        panel.Children.Add(open);
        window.Content = panel;

        var area = DisplayArea.GetFromPoint(_anchor, DisplayAreaFallback.Nearest).WorkArea;
        var scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(window)) / 96d;
        if (scale <= 0) scale = 1;
        var gap = (int)Math.Round(10 * scale);
        var width = Math.Min((int)Math.Round(400 * scale), area.Width - 2 * gap);
        var limit = area.Height - 2 * gap;
        scroll.MaxHeight = Math.Max(80, Math.Min(380, limit / scale - 116));
        panel.Measure(new global::Windows.Foundation.Size(width / scale, double.PositiveInfinity));
        var height = Math.Min(limit, (int)Math.Ceiling(panel.DesiredSize.Height * scale));
        var left = Math.Clamp(_anchor.X - width / 2, area.X + gap, area.X + area.Width - width - gap);
        var above = _anchor.Y - height - gap;
        var top = Math.Clamp(above >= area.Y + gap ? above : _anchor.Y + gap,
            area.Y + gap, area.Y + area.Height - height - gap);
        window.AppWindow.MoveAndResize(new(left, top, width, height));
    }

    private sealed record Row(C.Grid Filename, C.TextBlock Name, C.TextBlock Suffix, C.TextBlock Percent,
        C.ProgressBar Bar, C.TextBlock Bytes, C.TextBlock Rate)
    {
        private string? _lastName;

        public void Update(DownloadSnapshot job)
        {
            if (_lastName != job.FileName)
            {
                // Preserve the part number and extension when long archive names are trimmed.
                _lastName = job.FileName;
                var starts = System.Globalization.StringInfo.ParseCombiningCharacters(job.FileName);
                var split = starts.Length > 32 ? starts[^12] : job.FileName.Length;
                Name.Text = job.FileName[..split];
                Suffix.Text = job.FileName[split..];
                C.ToolTipService.SetToolTip(Filename, job.FileName);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Filename, job.FileName);
            }
            var known = job.TotalBytes > 0;
            Bar.IsIndeterminate = !known;
            Bar.Value = job.Progress;
            Percent.Text = known ? Display.Percent(job.Progress) + "%" : Display.Status(job.Status);
            Bytes.Text = Display.Bytes(job.DownloadedBytes) + (known ? " / " + Display.Bytes(job.TotalBytes) : "");
            Rate.Text = job.Status == DownloadStatus.Downloading
                ? Display.Bytes(job.BytesPerSecond) + "/s" : known ? Display.Status(job.Status) : "";
        }
    }

    private static C.Grid Pair(X.FrameworkElement first, X.FrameworkElement last)
    {
        var grid = new C.Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new C.ColumnDefinition { Width = new X.GridLength(1, X.GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new C.ColumnDefinition { Width = X.GridLength.Auto });
        C.Grid.SetColumn(last, 1);
        grid.Children.Add(first);
        grid.Children.Add(last);
        return grid;
    }

    private static C.TextBlock Label(string value, double size, Brush color, bool bold = false) => new()
    {
        Text = value, FontSize = size, Foreground = color, VerticalAlignment = X.VerticalAlignment.Center,
        FontWeight = bold ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal
    };

    private static Brush ColorBrush(int rgb) => new(global::Windows.UI.Color.FromArgb(
        255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));

    private void ClearWindow()
    {
        _window = null;
        _ids = [];
        _rows.Clear();
        _speed = null;
    }

    private void Dismiss()
    {
        if (_window == null) return;
        var window = _window;
        ClearWindow();
        window.Close();
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Stop();
        _timer.Tick -= Tick;
        Dismiss();
        _tray.SetDownloadProgress(0, null);
    }

    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
}
