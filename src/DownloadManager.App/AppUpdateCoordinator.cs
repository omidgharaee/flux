using System.Reflection;
using DownloadManager.Core;
using L = DownloadManager.Core.Localization.Messages;

namespace DownloadManager.App;

public sealed class AppUpdateCoordinator : IAsyncDisposable
{
    private readonly DownloadEngine _engine;
    private readonly SemaphoreSlim _checkGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private DateOnly? _lastCheckedDate;
    private DateTime? _nextScheduledCheckLocal;
    private string? _lastNotifiedTag;
    private Task? _schedulerTask;
    private int _started;

    public string CurrentVersion { get; }
    public AppUpdateInfo? LatestUpdate { get; private set; }
    public AppUpdateInfo? PendingModalUpdate { get; private set; }
    public string? LastError { get; private set; }
    public bool IsChecking { get; private set; }

    public event Action<AppUpdateInfo>? UpdateAvailable;
    public event Action<Guid, AppUpdateInfo>? UpdateDownloadStarted;
    public event Action? StateChanged;

    public AppUpdateCoordinator(DownloadEngine engine)
    {
        _engine = engine;
        CurrentVersion = ResolveCurrentVersion();
    }

    public static string ResolveCurrentVersion()
    {
        var assembly = typeof(AppUpdateCoordinator).Assembly;
        var info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info) && AppUpdater.TryParseVersion(info, out _))
            return AppUpdater.NormalizeVersionLabel(info);
        var asmVer = assembly.GetName().Version;
        return asmVer != null ? $"{asmVer.Major}.{asmVer.Minor}.{Math.Max(0, asmVer.Build)}" : "1.0.0";
    }

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        _nextScheduledCheckLocal = ComputeNextCheckLocal(DateTime.Now, _engine.Settings.AutoUpdateCheckTime, _lastCheckedDate);
        _schedulerTask = RunDailySchedulerAsync(_lifetime.Token);
    }

    public void NotifyScheduleChanged()
    {
        var now = DateTime.Now;
        if (TimeOnly.TryParseExact(_engine.Settings.AutoUpdateCheckTime, "HH:mm", out var configured) &&
            TimeOnly.FromDateTime(now) <= configured &&
            _lastCheckedDate == DateOnly.FromDateTime(now))
        {
            // User explicitly moved today's check time into the future: allow checking at the new time today.
            _lastCheckedDate = null;
        }
        _nextScheduledCheckLocal = ComputeNextCheckLocal(now, _engine.Settings.AutoUpdateCheckTime, _lastCheckedDate);
    }

    public void DismissPendingModal()
    {
        PendingModalUpdate = null;
        StateChanged?.Invoke();
    }

    public async Task<AppUpdateInfo?> CheckNowAsync(bool fromScheduler = false, CancellationToken token = default)
    {
        await _checkGate.WaitAsync(token);
        try
        {
            IsChecking = true;
            LastError = null;
            StateChanged?.Invoke();

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, token);
            var info = await _engine.CheckForUpdatesAsync(CurrentVersion, linked.Token);
            LatestUpdate = info;
            LastError = null;

            if (info.HasUpdate)
            {
                if (fromScheduler && _engine.Settings.AutoDownloadUpdates && AppUpdater.IsOfficialInstaller(info))
                {
                    var queuedId = await StartUpdateDownloadAsync(info, onlyIfNotAlreadyQueued: true);
                    if (queuedId is { } id)
                        UpdateDownloadStarted?.Invoke(id, info);
                }
                else if (!fromScheduler || !string.Equals(_lastNotifiedTag, info.TagName, StringComparison.OrdinalIgnoreCase))
                {
                    _lastNotifiedTag = info.TagName;
                    PendingModalUpdate = info;
                    UpdateAvailable?.Invoke(info);
                }
            }
            return info;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || _lifetime.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return null;
        }
        finally
        {
            IsChecking = false;
            StateChanged?.Invoke();
            _checkGate.Release();
        }
    }

    public async Task<Guid?> StartUpdateDownloadAsync(AppUpdateInfo info, bool onlyIfNotAlreadyQueued = false)
    {
        if (string.IsNullOrWhiteSpace(info.DownloadUrl) || !AppUpdater.IsOfficialInstaller(info))
            return null;

        if (onlyIfNotAlreadyQueued)
        {
            var existing = _engine.GetDownloads().FirstOrDefault(d =>
                d.IsAppUpdate &&
                string.Equals(d.AppUpdateVersion, info.TagName, StringComparison.OrdinalIgnoreCase) &&
                d.Status is DownloadStatus.Queued or DownloadStatus.Connecting or DownloadStatus.Downloading
                    or DownloadStatus.Pausing or DownloadStatus.Paused or DownloadStatus.Retrying
                    or DownloadStatus.Scheduled or DownloadStatus.Completed);
            if (existing != null) return null;
        }

        var stem = Path.GetFileNameWithoutExtension(info.AssetName ?? "Flux-Installer.exe");
        var ext = Path.GetExtension(info.AssetName ?? "Flux-Installer.exe");
        if (string.IsNullOrWhiteSpace(ext)) ext = ".exe";
        var fileName = $"{stem}-{info.TagName}{ext}";

        PendingModalUpdate = null;
        var id = await _engine.AddAsync(new DownloadRequest(
            info.DownloadUrl,
            FileName: fileName,
            IsAppUpdate: true,
            AppUpdateVersion: info.TagName, UpdateSha256: info.Sha256));
        StateChanged?.Invoke();
        return id;
    }

    private async Task RunDailySchedulerAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                var settings = _engine.Settings;
                if (!settings.AutoCheckUpdates)
                {
                    _nextScheduledCheckLocal = null;
                    continue;
                }

                var now = DateTime.Now;
                _nextScheduledCheckLocal ??= ComputeNextCheckLocal(now, settings.AutoUpdateCheckTime, _lastCheckedDate);
                if (now >= _nextScheduledCheckLocal.Value)
                {
                    _lastCheckedDate = DateOnly.FromDateTime(now);
                    _nextScheduledCheckLocal = ComputeNextCheckLocal(now, settings.AutoUpdateCheckTime, _lastCheckedDate);
                    await CheckNowAsync(fromScheduler: true, token);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    internal static DateTime ComputeNextCheckLocal(DateTime nowLocal, string? checkTimeText, DateOnly? lastCheckedDate)
    {
        if (!TimeOnly.TryParseExact(checkTimeText ?? AppUpdater.DefaultCheckTime, "HH:mm", out var target))
            target = new TimeOnly(10, 0);

        var today = DateOnly.FromDateTime(nowLocal);
        var todayTarget = today.ToDateTime(target);
        if (lastCheckedDate == today || nowLocal > todayTarget)
            return today.AddDays(1).ToDateTime(target);
        return todayTarget;
    }

    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync();
        try { if (_schedulerTask != null) await _schedulerTask; } catch (OperationCanceledException) { }
        _checkGate.Dispose();
        _lifetime.Dispose();
    }
}
