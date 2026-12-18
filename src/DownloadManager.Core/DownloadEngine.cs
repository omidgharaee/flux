using L = DownloadManager.Core.Localization.Messages;
using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Hangfire;
using Polly;
using SqliteStorage.Hangfire;

namespace DownloadManager.Core;

/// <summary>Native streaming engine, independent of MAUI and its UI thread.</summary>
public sealed partial class DownloadEngine : IAsyncDisposable
{
    private const int MaxSegments = 16384;
    private readonly EngineOptions _options;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _storeLock = new(1, 1);
    private readonly SemaphoreSlim _initializeLock = new(1, 1);
    private readonly SemaphoreSlim _settingsLock = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private DownloadTransport _transport;
    private readonly IProxyPasswordStore _passwordStore;
    private readonly DownloadStore _store;
    private readonly List<DownloadData> _jobs = [];
    private readonly HashSet<Guid> _pendingCreates = [];
    private readonly Dictionary<Guid, RunningDownload> _running = [];
    private readonly Dictionary<Guid, TransferMeter> _meters = [];
    private readonly HashSet<Guid> _dirtyJobs = [];
    private readonly HashSet<Guid> _removedJobs = [];
    private readonly Dictionary<Guid, (long Bytes, int Segments, DownloadStatus Status)> _lastCheckpoint = [];
    private long _stateVersion;
    private DownloadSettings _settings;
    private Task? _loop;
    private bool _initialized;
    private FileStream? _instanceLock;
    private JobStorage? _scheduleStorage;
    private BackgroundJobServer? _scheduleServer;
    private int _disposed;
    private string StatePath => Path.Combine(_options.StateDirectory, "downloads.json");
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true, Converters = { new JsonStringEnumConverter() },
        IgnoreReadOnlyProperties = true
    };

    public string? StorageWarning { get; private set; }
    public event Action<DownloadSnapshot>? DownloadCompleted;
    public long StateVersion => Interlocked.Read(ref _stateVersion);
    public DownloadSettings Settings { get { lock (_gate) return _settings with { }; } }

    public DownloadEngine(EngineOptions options, IProxyPasswordStore? passwordStore = null)
    {
        _options = options;
        _settings = new()
        {
            DownloadDirectory = Path.GetFullPath(options.DefaultDownloadDirectory),
            DownloadRetryCount = Math.Clamp(options.RetryCount, 0, DownloadSettings.MaxDownloadRetryCount)
        };
        _passwordStore = passwordStore ?? new MemoryProxyPasswordStore();
        _store = new DownloadStore(options.StateDirectory);
        _transport = new(_settings.Proxy, _options);
    }

    public async Task InitializeAsync()
    {
        await _initializeLock.WaitAsync();
        try
        {
            if (_initialized) return;
            Directory.CreateDirectory(_options.StateDirectory);
            try { _instanceLock = new FileStream(Path.Combine(_options.StateDirectory, "engine.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException ex) { throw new IOException(L.Get("EngineInUse"), ex); }
            await _store.InitializeAsync();
            _schedules = await _store.LoadSchedulesAsync();
            var stored = await _store.LoadAsync();
            var migratedLegacy = false;
            SavedState? state = stored is { } saved ? new SavedState { Settings = saved.Settings, Jobs = saved.Jobs } : null;
            if (state == null && File.Exists(StatePath))
            {
                try
                {
                    state = JsonSerializer.Deserialize<SavedState>(await File.ReadAllTextAsync(StatePath), JsonOptions)
                        ?? throw new JsonException("Empty state");
                    if (state.Version != 1) throw new JsonException("Unknown state version");
                    if (state.Settings.Proxy.Mode == ProxyMode.System)
                        state.Settings = state.Settings with { Proxy = state.Settings.Proxy with { Mode = ProxyMode.Direct } };
                    migratedLegacy = true;
                }
                catch (Exception ex) when (ex is JsonException or IOException or ArgumentException)
                {
                    throw new InvalidDataException(L.Get("LegacyReadFailed"), ex);
                }
            }
            var recovered = new List<DownloadData>();
            if (state != null)
            {
                ValidateSettings(state.Settings);
                _settings = state.Settings;
                L.SetLanguage(_settings.Language);
                foreach (var job in state.Jobs)
                {
                    if (job.Proxy is { } customProxy)
                    {
                        customProxy.Validate();
                        if (customProxy.Mode == ProxyMode.Manual && !string.IsNullOrEmpty(customProxy.Username))
                            job.Proxy = customProxy with { Password = await _passwordStore.GetAsync("download-" + job.Id.ToString("N")) ?? "" };
                    }
                    ValidateUrl(job.Url);
                    if (job.Id == Guid.Empty || _jobs.Any(j => j.Id == job.Id) ||
                        string.IsNullOrWhiteSpace(job.FileName) || job.FileName.Length > 255 || job.FileName != SanitizeFileName(job.FileName, limitLength: false) || !Path.IsPathFullyQualified(job.Directory) ||
                        (job.TempDirectory != null && !Path.IsPathFullyQualified(job.TempDirectory)) ||
                        (job.Referrer != null && (!Uri.TryCreate(job.Referrer, UriKind.Absolute, out var savedRef) || savedRef.Scheme is not ("http" or "https"))) ||
                        job.Connections is < 1 or > 32) throw new InvalidDataException(L.Get("InvalidSavedDownload"));
                    if (job.AudioUrl != null) ValidateUrl(job.AudioUrl);
                    var savedStatus = job.Status;
                    if (job.IsScheduled && job.Status is DownloadStatus.Queued or DownloadStatus.Connecting or DownloadStatus.Downloading or DownloadStatus.Retrying)
                    {
                        job.Status = DownloadStatus.Scheduled;
                        job.ScheduledAt ??= DateTimeOffset.UtcNow;
                        job.ScheduleToken ??= Guid.NewGuid();
                    }
                    else if ((job.Status is DownloadStatus.Queued or DownloadStatus.Connecting) && job.ScheduledAt != null)
                    {
                        job.Status = DownloadStatus.Scheduled;
                        job.ScheduleToken ??= Guid.NewGuid();
                    }
                    else if (job.Status is DownloadStatus.Downloading or DownloadStatus.Connecting or DownloadStatus.Pausing or DownloadStatus.Queued or DownloadStatus.Retrying)
                        job.Status = DownloadStatus.Paused;
                    if (job.Status != savedStatus) recovered.Add(job);
                    _jobs.Add(job);
                }
            }
            // The database transaction must commit before the legacy file is renamed.
            if (stored == null || migratedLegacy) await _store.SaveAsync(_settings, _jobs.Select(j => j.Copy()).ToList());
            else if (recovered.Count > 0) await _store.SaveDeltaAsync(null, recovered, []);
            if (migratedLegacy)
            {
                try { File.Move(StatePath, StatePath + ".migrated-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss") + ".bak"); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { StorageWarning = L.Get("LegacyBackupWarning"); }
            }
            var proxy = _settings.Proxy.Normalize();
            L.SetLanguage(_settings.Language);
            if (!string.IsNullOrEmpty(proxy.Host) && !string.IsNullOrEmpty(proxy.Username))
                proxy = proxy with { Password = await _passwordStore.GetAsync(proxy.PasswordKey) ?? "" };
            _settings = _settings with { Proxy = proxy };
            var transport = new DownloadTransport(proxy, _options);
            _transport.Release();
            _transport = transport;
            _initialized = true;
            _loop = Task.Run(SchedulerAsync);
            StartScheduleServer();
            await RegisterStoredSchedulesAsync();
        }
        finally { _initializeLock.Release(); }
    }

    public IReadOnlyList<NetworkAdapterInfo> GetAvailableNetworkAdapters() => NetworkAdapters.GetAvailableAdapters();

    public IReadOnlyList<DownloadSnapshot> GetDownloads()
    {
        lock (_gate)
            return _jobs.OrderByDescending(j => j.CreatedAt).Select(ToSnapshot).ToArray();
    }

    public async Task<(IReadOnlyList<DownloadSnapshot> Items, int Total)> GetPageAsync(string filter, string kind, string search, int page, int size)
    {
        await InitializeAsync();
        if (page < 1 || size < 0) throw new ArgumentOutOfRangeException(nameof(page));
        var result = await _store.PageAsync(filter, kind, search, page, size);
        return (GetSnapshotsByIds(result.Ids), result.Total);
    }

    public async Task<(IReadOnlyList<Guid> Ids, int Total)> GetPageIdsAsync(string filter, string kind, string search, int page, int size)
    {
        await InitializeAsync();
        if (page < 1 || size < 0) throw new ArgumentOutOfRangeException(nameof(page));
        return await _store.PageAsync(filter, kind, search, page, size);
    }

    public IReadOnlyList<DownloadSnapshot> GetSnapshotsByIds(IReadOnlyList<Guid> ids)
    {
        if (ids.Count == 0) return [];
        lock (_gate)
        {
            var byId = _jobs.ToDictionary(j => j.Id);
            var list = new List<DownloadSnapshot>(ids.Count);
            foreach (var id in ids)
                if (byId.TryGetValue(id, out var job))
                    list.Add(ToSnapshot(job));
            return list;
        }
    }

    /// <summary>Only running transfers, without copying history or segment details for the tray.</summary>
    public IReadOnlyList<DownloadSnapshot> GetActiveSummaries()
    {
        lock (_gate)
        {
            if (_running.Count == 0) return [];
            return _running.Values.Select(r => r.Job)
                .Where(j => j.Status is DownloadStatus.Connecting or DownloadStatus.Downloading or DownloadStatus.Retrying)
                .OrderBy(j => j.CreatedAt)
                .Select(j => ToSnapshot(j, includeSegments: false)).ToArray();
        }
    }

    private DownloadSnapshot ToSnapshot(DownloadData j) => ToSnapshot(j, includeSegments: true);

    private DownloadSnapshot ToSnapshot(DownloadData j, bool includeSegments) => new(
        j.Id, j.Url, j.FileName, j.FinalPath, j.Status, j.TotalBytes, j.BytesWritten,
        j.Status == DownloadStatus.Downloading && _meters.TryGetValue(j.Id, out var meter) ? meter.Speed : 0,
        j.SupportsRanges && (j.ETag != null || j.LastModified != null), j.Connections,
        includeSegments ? j.Segments.Select(s => new SegmentSnapshot(s.Start, s.End, s.DownloadedBytes)).ToArray() : [],
        j.CreatedAt, j.CompletedAt, j.Error, j.Notice, j.ScheduledAt, j.MediaChoice,
        j.NetworkInterfaces.ToArray(), j.Referrer, j.IsAppUpdate, j.AppUpdateVersion, j.UpdateSha256, j.ScheduleId,
        j.ScheduleId is Guid id ? _schedules.FirstOrDefault(q => q.Id == id)?.Name : null);

    public async Task<Guid> RedownloadAsync(Guid id)
    {
        await InitializeAsync();
        DownloadRequest request;
        lock (_gate)
        {
            var job = Find(id);
            request = new(job.Url, job.FileName, job.Connections, job.Directory, Proxy: job.Proxy,
                MediaChoice: job.MediaChoice, NetworkInterfaces: job.NetworkInterfaces.ToArray(),
                TemporaryDirectory: job.TempDirectory, Referrer: job.Referrer, IsAppUpdate: job.IsAppUpdate,
                AppUpdateVersion: job.AppUpdateVersion, UpdateSha256: job.UpdateSha256, AudioUrl: job.AudioUrl);
        }
        return await AddAsync(request);
    }

    public async Task<Guid> AddAsync(DownloadRequest request)
    {
        await InitializeAsync();
        ValidateUrl(request.Url);
        if (request.Connections is < DownloadSettings.MinConnectionsPerDownload or > DownloadSettings.MaxConnectionsPerDownload)
            throw new ArgumentException(L.Get("InvalidConnections"));
        var customProxy = request.Proxy?.Normalize();
        var networkInterfaces = NetworkAdapters.NormalizeSelection(request.NetworkInterfaces);
        var isYouTube = YouTubeMedia.IsYouTube(request.Url);
        var mediaChoice = isYouTube
            ? request.MediaChoice ?? "best"
            : string.IsNullOrWhiteSpace(request.MediaChoice) ? null : request.MediaChoice.Trim();
        if (mediaChoice != null && !GenericMedia.IsSupportedChoice(request.Url, mediaChoice))
            throw new ArgumentException(L.Get("InvalidMediaChoice"));
        if (!isYouTube && mediaChoice != null && mediaChoice.StartsWith("direct:", StringComparison.Ordinal))
            mediaChoice = null;
        string? referrer = null;
        if (!string.IsNullOrWhiteSpace(request.Referrer))
        {
            if (request.Referrer.Length > 4096 || !Uri.TryCreate(request.Referrer.Trim(), UriKind.Absolute, out var refUri) ||
                refUri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(refUri.UserInfo))
                throw new ArgumentException(L.Get("InvalidUrl"));
            referrer = refUri.AbsoluteUri;
        }
        var audioUrl = !isYouTube && (mediaChoice == "mp3" || mediaChoice?.StartsWith("mux:", StringComparison.Ordinal) == true)
            ? request.AudioUrl ?? GenericMedia.GetPairedAudioUrl(request.Url.Trim()) : null;
        if (audioUrl != null) ValidateUrl(audioUrl);
        customProxy?.Validate();
        if (request.ScheduledAt is { } scheduledAt && scheduledAt <= DateTimeOffset.UtcNow)
            throw new ArgumentException(L.Get("ScheduleMustBeFuture"));
        var directory = request.DownloadDirectory ?? Settings.DownloadDirectory;
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory.Trim()))
            throw new ArgumentException(L.Get("AbsoluteFolderRequired"));
        directory = Path.GetFullPath(directory.Trim());
        await EnsureWritableDirectoryAsync(directory);
        var rawTemp = request.TemporaryDirectory ?? Settings.TemporaryDirectory;
        string? tempDirectory = null;
        if (!string.IsNullOrWhiteSpace(rawTemp))
        {
            if (!Path.IsPathFullyQualified(rawTemp.Trim()))
                throw new ArgumentException(L.Get("AbsoluteTempFolderRequired"));
            tempDirectory = Path.GetFullPath(rawTemp.Trim());
            await EnsureWritableDirectoryAsync(tempDirectory);
        }
        DownloadData job;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (request.ScheduleId is Guid scheduleId)
                request = request with { ScheduledAt = ScheduleDue(scheduleId) };
            var name = !string.IsNullOrWhiteSpace(request.FileName) ? request.FileName : NameFromUrl(request.Url);
            job = new()
            {
                Id = Guid.NewGuid(), Url = request.Url.Trim(), Directory = directory, TempDirectory = tempDirectory,
                FileName = UniqueName(name, directory),
                CustomFileName = !string.IsNullOrWhiteSpace(request.FileName),
                Connections = request.Connections ?? _settings.ConnectionsPerDownload,
                Status = request.ScheduledAt == null ? DownloadStatus.Queued : DownloadStatus.Scheduled,
                ScheduledAt = request.ScheduledAt?.ToUniversalTime(),
                ScheduleToken = request.ScheduledAt == null ? null : Guid.NewGuid(),
                IsScheduled = request.ScheduledAt != null, ScheduleId = request.ScheduleId,
                Proxy = customProxy,
                MediaChoice = mediaChoice,
                Referrer = referrer,
                AudioUrl = audioUrl,
                UpdateSha256 = request.UpdateSha256,
                IsAppUpdate = request.IsAppUpdate,
                AppUpdateVersion = string.IsNullOrWhiteSpace(request.AppUpdateVersion) ? null : request.AppUpdateVersion.Trim(),
                NetworkInterfaces = [.. networkInterfaces],
                CreatedAt = DateTimeOffset.UtcNow
            };
            _jobs.Add(job);
            _pendingCreates.Add(job.Id);
            MarkJobDirty(job.Id);
        }
        if (customProxy is { Mode: ProxyMode.Manual } && !string.IsNullOrEmpty(customProxy.Username))
        {
            try { await _passwordStore.SetAsync("download-" + job.Id.ToString("N"), customProxy.Password); }
            catch { lock (_gate) { _pendingCreates.Remove(job.Id); _jobs.Remove(job); _dirtyJobs.Remove(job.Id); } throw; }
        }
        var saved = await SaveAsync();
        lock (_gate)
        {
            _pendingCreates.Remove(job.Id);
            if (!saved) { _jobs.Remove(job); _dirtyJobs.Remove(job.Id); }
        }
        if (!saved) throw new IOException(L.Get("CreateSaveFailed"));
        if (job.ScheduledAt is { } due && job.ScheduleToken is { } token) EnqueueSchedule(job.Id, token, due);
        return job.Id;
    }

    /// <summary>Changes a waiting schedule. Only not-yet-started downloads can be edited.</summary>
    public async Task UpdateScheduleAsync(Guid id, DateTimeOffset scheduledAt, Guid? scheduleId = null)
    {
        await InitializeAsync();
        if (scheduledAt <= DateTimeOffset.UtcNow) throw new ArgumentException(L.Get("ScheduleMustBeFuture"));
        Guid token;
        lock (_gate)
        {
            var job = Find(id);
            if (job.Status is not (DownloadStatus.Scheduled or DownloadStatus.ScheduleCancelled) &&
                !(job.Status == DownloadStatus.Paused && job.ScheduledAt != null))
                throw new InvalidOperationException(L.Get("ScheduleAlreadyStarted"));
            if (scheduleId is Guid key) scheduledAt = ScheduleDue(key);
            job.Status = DownloadStatus.Scheduled;
            job.IsScheduled = true;
            job.ScheduleId = scheduleId;
            job.ScheduledAt = scheduledAt.ToUniversalTime();
            job.ScheduleToken = token = Guid.NewGuid();
            _pendingCreates.Add(id);
            MarkJobDirty(id);
        }
        var saved = await SaveAsync();
        lock (_gate) _pendingCreates.Remove(id);
        if (!saved) throw new IOException(L.Get("CheckpointFailed"));
        EnqueueSchedule(id, token, scheduledAt);
    }

    internal async Task DispatchScheduledAsync(Guid id, Guid token)
    {
        if (!_initialized || _shutdown.IsCancellationRequested) return;
        var shouldSave = false;
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            var job = _jobs.FirstOrDefault(j => j.Id == id);
            if (job is null || job.Status != DownloadStatus.Scheduled || job.ScheduleToken != token || _pendingCreates.Contains(id)) return;
            if (job.ScheduledAt > now)
            {
                EnqueueSchedule(id, token, job.ScheduledAt.Value.AddMilliseconds(250));
                return;
            }
            // Sequential readiness is driven in-memory by SchedulerAsync without spamming 1s Hangfire jobs.
            if (IsSequentialBlockedLocked(job, now)) return;
            job.Status = DownloadStatus.Queued;
            // Keep ScheduledAt as an audit marker until the transfer begins; it also allows crash recovery.
            _pendingCreates.Add(id);
            MarkJobDirty(id);
            shouldSave = true;
        }
        if (!shouldSave) return;
        var saved = await SaveAsync();
        lock (_gate)
        {
            _pendingCreates.Remove(id);
            if (!saved)
            {
                var job = _jobs.FirstOrDefault(j => j.Id == id);
                if (job is not null && job.Status == DownloadStatus.Queued) { job.Status = DownloadStatus.Scheduled; MarkJobDirty(id); }
            }
        }
        if (!saved) throw new IOException(L.Get("CheckpointFailed"));
    }

    public async Task UpdateSettingsAsync(DownloadSettings settings)
    {
        await InitializeAsync();
        await _settingsLock.WaitAsync();
        try
        {
            ValidateSettings(settings);
            var tempDirectory = string.IsNullOrWhiteSpace(settings.TemporaryDirectory) ? "" : Path.GetFullPath(settings.TemporaryDirectory.Trim());
            settings = settings with
            {
                DownloadDirectory = Path.GetFullPath(settings.DownloadDirectory),
                TemporaryDirectory = tempDirectory,
                Proxy = settings.Proxy.Normalize(),
                BrowserFileTypes = BrowserFileTypes.Normalize(settings.BrowserFileTypes),
                AutoUpdateCheckTime = AppUpdater.TryNormalizeCheckTime(settings.AutoUpdateCheckTime, out var normalizedCheckTime)
                    ? normalizedCheckTime
                    : settings.AutoUpdateCheckTime
            };
            ValidateSettings(settings);
            await EnsureWritableDirectoryAsync(settings.DownloadDirectory);
            if (!string.IsNullOrEmpty(settings.TemporaryDirectory))
                await EnsureWritableDirectoryAsync(settings.TemporaryDirectory);
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            var proxy = settings.Proxy;
            var replacement = proxy == Settings.Proxy ? null : new DownloadTransport(proxy, _options);
            var hasSecret = !string.IsNullOrEmpty(proxy.Host) && !string.IsNullOrEmpty(proxy.Username);
            try
            {
                var previous = hasSecret ? await _passwordStore.GetAsync(proxy.PasswordKey) : null;
                if (hasSecret) await _passwordStore.SetAsync(proxy.PasswordKey, proxy.Password);
                try
                {
                    await _storeLock.WaitAsync();
                    try { await _store.SaveDeltaAsync(settings, [], []); }
                    finally { _storeLock.Release(); }
                }
                catch (Exception ex)
                {
                    if (hasSecret) await _passwordStore.SetAsync(proxy.PasswordKey, previous ?? "");
                    throw new IOException(L.Get("CheckpointFailed"), ex);
                }
                lock (_gate)
                {
                    if (replacement != null)
                    {
                        _transport.Release();
                        _transport = replacement;
                        replacement = null;
                    }
                    _settings = settings;
                    Interlocked.Increment(ref _stateVersion);
                    L.SetLanguage(settings.Language);
                }
            }
            finally { replacement?.Release(); }
        }
        finally { _settingsLock.Release(); }
    }

    public async Task PauseAsync(Guid id)
    {
        Task? work = null;
        lock (_gate)
        {
            var job = Find(id);
            if (_running.TryGetValue(id, out var running) && job.Status is DownloadStatus.Connecting or DownloadStatus.Downloading or DownloadStatus.Pausing or DownloadStatus.Retrying)
            {
                job.Status = DownloadStatus.Pausing;
                MarkJobDirty(id);
                running.Cancellation.Cancel();
                work = running.Task;
            }
            else if (job.Status is DownloadStatus.Queued or DownloadStatus.Scheduled)
            {
                job.Status = DownloadStatus.Paused;
                job.ScheduleToken = null;
                MarkJobDirty(id);
            }
        }
        if (work != null) await work;
        await SaveAsync();
    }

    public async Task PauseAllAsync()
    {
        await InitializeAsync();
        Task[] runningTasks;
        lock (_gate)
        {
            foreach (var job in _jobs.Where(j => j.Status is DownloadStatus.Queued or DownloadStatus.Scheduled))
            {
                job.Status = DownloadStatus.Paused;
                job.ScheduleToken = null;
                MarkJobDirty(job.Id);
            }
            foreach (var (id, running) in _running)
            {
                var job = _jobs.FirstOrDefault(j => j.Id == id);
                if (job?.Status is not (DownloadStatus.Connecting or DownloadStatus.Downloading or DownloadStatus.Retrying)) continue;
                job.Status = DownloadStatus.Pausing;
                MarkJobDirty(job.Id);
                running.Cancellation.Cancel();
            }
            runningTasks = _running.Values.Select(r => r.Task).ToArray();
        }
        await Task.WhenAll(runningTasks);
        if (!await SaveAsync()) throw new IOException(L.Get("CheckpointFailed"));
    }

    public async Task CancelAllScheduledAsync()
    {
        await InitializeAsync();
        lock (_gate)
        {
            foreach (var job in _jobs.Where(j => j.IsScheduled &&
                (j.Status is DownloadStatus.Scheduled or DownloadStatus.Queued ||
                 j.Status == DownloadStatus.Paused && j.ScheduledAt != null)))
            {
                job.ScheduleId = null;
                job.Status = DownloadStatus.ScheduleCancelled;
                job.ScheduledAt = null;
                job.ScheduleToken = null;
                MarkJobDirty(job.Id);
            }
        }
        if (!await SaveAsync()) throw new IOException(L.Get("CheckpointFailed"));
    }

    public async Task ResumeAsync(Guid id)
    {
        DateTimeOffset? due = null;
        Guid token = default;
        lock (_gate)
        {
            var job = Find(id);
            if (job.Status is not (DownloadStatus.Paused or DownloadStatus.Failed)) return;
            if (job.ScheduleId is Guid key && !FindSchedule(key).Enabled)
                throw new InvalidOperationException(L.Get("QueueStopped"));
            job.Error = null;
            if (job.IsScheduled && job.ScheduledAt is { } scheduled && scheduled > DateTimeOffset.UtcNow)
            {
                job.Status = DownloadStatus.Scheduled;
                job.ScheduleToken = token = Guid.NewGuid();
                due = scheduled;
            }
            else { job.Status = DownloadStatus.Queued; job.ScheduledAt = null; job.ScheduleToken = null; }
            MarkJobDirty(id);
        }
        await SaveAsync();
        if (due is { } scheduledAt) EnqueueSchedule(id, token, scheduledAt);
    }

    public Task StartCancelledAsync(Guid id) => StartScheduledCoreAsync(id, allowScheduled: false);

    /// <summary>Starts a waiting scheduled or cancelled-schedule download immediately.</summary>
    public Task StartNowAsync(Guid id) => StartScheduledCoreAsync(id, allowScheduled: true);

    private async Task StartScheduledCoreAsync(Guid id, bool allowScheduled)
    {
        await InitializeAsync();
        DownloadStatus previousStatus;
        Guid? previousScheduleId;
        bool previousScheduled;
        DateTimeOffset? previousDue;
        Guid? previousToken;
        lock (_gate)
        {
            var job = Find(id);
            var valid = job.Status == DownloadStatus.ScheduleCancelled || (allowScheduled && job.Status == DownloadStatus.Scheduled);
            if (!valid) throw new InvalidOperationException(L.Get("ScheduleAlreadyStarted"));
            previousStatus = job.Status;
            previousScheduled = job.IsScheduled;
            previousScheduleId = job.ScheduleId;
            job.ScheduleId = null;
            previousDue = job.ScheduledAt;
            previousToken = job.ScheduleToken;
            job.Status = DownloadStatus.Queued;
            job.IsScheduled = false;
            job.ScheduledAt = null;
            job.ScheduleToken = null;
            job.Error = null;
            _pendingCreates.Add(id);
            MarkJobDirty(id);
        }
        var saved = await SaveAsync();
        lock (_gate)
        {
            _pendingCreates.Remove(id);
            if (!saved && _jobs.FirstOrDefault(j => j.Id == id) is { Status: DownloadStatus.Queued } job)
            {
                job.Status = previousStatus;
                job.IsScheduled = previousScheduled;
                job.ScheduleId = previousScheduleId;
                job.ScheduledAt = previousDue;
                job.ScheduleToken = previousToken;
                MarkJobDirty(id);
            }
        }
        if (!saved) throw new IOException(L.Get("CheckpointFailed"));
    }

    public async Task RemoveAsync(Guid id, bool deleteFile = false)
    {
        await PauseAsync(id);
        var hadProxySecret = false;
        lock (_gate)
        {
            var job = Find(id);
            hadProxySecret = job.Proxy is { Mode: ProxyMode.Manual } && !string.IsNullOrEmpty(job.Proxy.Username);
            if (deleteFile && job.Status == DownloadStatus.Completed && File.Exists(job.FinalPath))
                File.Delete(job.FinalPath);
            CleanupJobArtifactsLocked(job);
            _jobs.Remove(job);
            _meters.Remove(id);
            MarkRemoved(id);
        }
        if (hadProxySecret)
        {
            try { await _passwordStore.SetAsync("download-" + id.ToString("N"), ""); }
            catch { /* Best-effort cleanup of per-download credential entry. */ }
        }
        await SaveAsync();
    }

    public async Task ClearHistoryAsync()
    {
        await PauseAllAsync();
        List<Guid> secretIds = [];
        lock (_gate)
        {
            if (_jobs.Count == 0) return;
            foreach (var job in _jobs.ToArray())
            {
                if (job.Proxy is { Mode: ProxyMode.Manual } && !string.IsNullOrEmpty(job.Proxy.Username))
                    secretIds.Add(job.Id);
                CleanupJobArtifactsLocked(job);
                _jobs.Remove(job);
                _meters.Remove(job.Id);
                MarkRemoved(job.Id);
            }
        }
        foreach (var id in secretIds)
        {
            try { await _passwordStore.SetAsync("download-" + id.ToString("N"), ""); }
            catch { /* Best-effort cleanup of per-download credential entry. */ }
        }
        await SaveAsync();
    }

    private static void CleanupJobArtifactsLocked(DownloadData job)
    {
        if (File.Exists(job.PartialPath)) File.Delete(job.PartialPath);
        if (job.MediaChoice != null)
        {
            var mediaWork = job.MediaWorkDirectory;
            if (Directory.Exists(mediaWork))
            {
                foreach (var partial in Directory.EnumerateFiles(mediaWork)) File.Delete(partial);
                Directory.Delete(mediaWork, false);
            }
        }
    }

    private async Task SchedulerAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        var checkpoint = Stopwatch.StartNew();
        try
        {
            while (await timer.WaitForNextTickAsync(_shutdown.Token))
            {
                lock (_gate)
                {
                    foreach (var job in _jobs)
                    {
                        if (job.Status == DownloadStatus.Downloading)
                        {
                            if (!_meters.TryGetValue(job.Id, out var meter)) _meters[job.Id] = meter = new();
                            meter.Sample(job.BytesWritten, true);
                        }
                        else if (_meters.TryGetValue(job.Id, out var meter) && meter.Speed != 0)
                        {
                            meter.Sample(0, false);
                        }
                    }
                    var now = DateTimeOffset.UtcNow;
                    foreach (var job in _jobs.Where(j => j.Status == DownloadStatus.Scheduled && j.ScheduledAt is { } at && at <= now && !_pendingCreates.Contains(j.Id)).OrderBy(ScheduleOrderKey))
                    {
                        if (IsSequentialBlockedLocked(job, now)) continue;
                        job.Status = DownloadStatus.Queued;
                        MarkJobDirty(job.Id);
                    }
                    foreach (var job in _jobs.Where(j => j.Status == DownloadStatus.Queued && !_pendingCreates.Contains(j.Id)).OrderBy(ScheduleOrderKey))
                    {
                        if (_running.Count >= _settings.SimultaneousDownloads || _shutdown.IsCancellationRequested) break;
                        if (IsSequentialBlockedLocked(job, now)) continue;
                        var transport = job.Proxy == null ? _transport : new DownloadTransport(job.Proxy, _options);
                        if (job.Proxy == null) transport.AddReference();
                        var running = new RunningDownload(job, CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token), transport);
                        job.Status = DownloadStatus.Connecting;
                        job.ScheduledAt = null;
                        job.ScheduleToken = null;
                        MarkJobDirty(job.Id);
                        _running.Add(job.Id, running);
                        running.Task = Task.Run(() => RunAsync(job, running));
                    }
                }
                if (checkpoint.Elapsed > TimeSpan.FromSeconds(2))
                {
                    await SaveAsync();
                    checkpoint.Restart();
                }
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
        catch (Exception ex)
        {
            StorageWarning = L.Get("QueueFailed") + ex.Message;
        }
    }

    private RoutePool CreateRoutePool(DownloadData job, DownloadTransport baseTransport)
    {
        var effectiveProxy = job.Proxy ?? Settings.Proxy;
        var selected = NetworkAdapters.NormalizeSelection(job.NetworkInterfaces);
        bool IsRouteUp(string id) => _options.ResolveNetworkBinding != null
            ? _options.ResolveNetworkBinding(id) != null
            : NetworkAdapters.IsAdapterUp(id);

        if (selected.Count == 0 || effectiveProxy.Mode != ProxyMode.Direct)
        {
            return new RoutePool(
                [new RouteSlot(null, baseTransport, new AdaptiveConcurrencyGate(job.Connections), ownsTransport: false)],
                _ => true);
        }

        var slots = new List<RouteSlot>(selected.Count);
        try
        {
            foreach (var id in selected)
            {
                var transport = new DownloadTransport(effectiveProxy, _options, id);
                slots.Add(new RouteSlot(id, transport, new AdaptiveConcurrencyGate(job.Connections), ownsTransport: true));
            }
            return new RoutePool(slots, IsRouteUp);
        }
        catch
        {
            foreach (var slot in slots)
                if (slot.OwnsTransport) slot.Transport.Release();
            throw;
        }
    }

    private async Task RunAsync(DownloadData job, RunningDownload running)
    {
        var cancellation = running.Cancellation.Token;
        using var routes = CreateRoutePool(job, running.Transport);
        try
        {
            var retryCount = Settings.DownloadRetryCount;
            var policy = Policy.Handle<Exception>(ex => TransferRetry.IsTransient(ex, cancellation)).WaitAndRetryAsync(job.MediaChoice == null ? 0 : retryCount,
                attempt => TransferRetry.GetDelay(attempt - 1, _options.RetryDelay),
                (ex, delay, attempt, context) => { lock (_gate) { if (!cancellation.IsCancellationRequested) { job.Status = DownloadStatus.Retrying; MarkJobDirty(job.Id); } } });
            await policy.ExecuteAsync(async token =>
            {
            lock (_gate) if (job.Status == DownloadStatus.Retrying) { job.Status = DownloadStatus.Connecting; MarkJobDirty(job.Id); }
            if (job.MediaChoice is { } selection)
            {
                lock (_gate) { job.Status = DownloadStatus.Downloading; job.Error = null; job.Segments = [new SegmentData()]; MarkJobDirty(job.Id); }
                var work = job.MediaWorkDirectory;
                var routeSlot = routes.AcquireRoute(preferFastest: true);
                string mediaFile;
                try
                {
                    if (YouTubeMedia.IsYouTube(job.Url))
                    {
                        mediaFile = await YouTubeMedia.DownloadAsync(job.Url, selection, work, routeSlot!.Transport.Client, (bytes, total) =>
                        {
                            lock (_gate) { job.Segments[0].DownloadedBytes = bytes; job.TotalBytes = total; }
                        }, token, notice => { lock (_gate) { job.Notice = notice; MarkJobDirty(job.Id); } }, job.Connections, retryCount);
                    }
                    else
                    {
                        mediaFile = await GenericMedia.DownloadAsync(job.Url, selection, work, job.Referrer, routeSlot!.Transport.Client, (bytes, total) =>
                        {
                            lock (_gate) { job.Segments[0].DownloadedBytes = bytes; job.TotalBytes = total; }
                        }, token, job.Connections, job.AudioUrl, retryCount);
                    }
                    routes.RecordSuccess(routeSlot, 0);
                }
                catch (Exception ex) when (TransferRetry.IsTransient(ex, token) && routeSlot != null && routes.HasHealthyAlternative(routeSlot))
                {
                    routes.ReportFailure(routeSlot, isPermanentAuthBlock: false);
                    throw;
                }
                finally
                {
                    if (routeSlot != null) routes.ReleaseRoute(routeSlot);
                }
                token.ThrowIfCancellationRequested();
                var baseName = CleanFileName(Path.GetFileNameWithoutExtension(job.FileName) + Path.GetExtension(mediaFile));
                var length = new FileInfo(mediaFile).Length;
                await PublishCompletedFileAsync(job, mediaFile, baseName, token, () =>
                {
                    job.TotalBytes = length;
                    job.Segments = [new SegmentData { DownloadedBytes = length }];
                });
                try
                {
                    foreach (var temporary in Directory.EnumerateFiles(work)) File.Delete(temporary);
                    Directory.Delete(work, false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Completion is not affected by optional temporary-file cleanup. */ }
            }
            else
            {
            var remote = await ProbeWithRetryAsync(routes, job.Url, token, retryCount, job.Referrer);
            cancellation.ThrowIfCancellationRequested();
            lock (_gate)
            {
                var canKeep = job.BytesWritten > 0 && remote.Ranges &&
                    job.TotalBytes == remote.Length && File.Exists(job.PartialPath) &&
                    new FileInfo(job.PartialPath).Length == remote.Length && ValidSegments(job, remote.Length) &&
                    (job.ETag != null ? job.ETag == remote.ETag : job.LastModified != null && job.LastModified == remote.LastModified);
                if (!canKeep)
                {
                    if (job.BytesWritten > 0) job.Notice = L.Get("RestartNotice");
                    job.Segments = CreateSegments(remote.Length == 0 && !remote.EmptyRange ? null : remote.Length, remote.Ranges ? job.Connections : 1);
                }
                if (!job.CustomFileName && job.BytesWritten == 0 && remote.FileName is { Length: > 0 })
                    job.FileName = UniqueName(remote.FileName, job.Directory, job.Id);
                job.TotalBytes = remote.Length;
                job.SupportsRanges = remote.Ranges;
                job.ETag = remote.ETag;
                job.LastModified = remote.LastModified;
                job.Error = null;
                if (!remote.Ranges) job.Notice = L.Get("SingleConnectionNotice");
                if (remote.Ranges && remote.ETag == null && remote.LastModified == null)
                    job.Notice = L.Get("UnsafeResumeNotice");
                MarkJobDirty(job.Id);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(job.PartialPath)!);
            using (var handle = File.OpenHandle(job.PartialPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, FileOptions.Asynchronous | FileOptions.RandomAccess))
            {
                if (job.TotalBytes is > 0) TrySetSparse(handle, true);
                RandomAccess.SetLength(handle, job.TotalBytes ?? job.BytesWritten);
                lock (_gate) { job.Status = DownloadStatus.Downloading; MarkJobDirty(job.Id); }
                if (!remote.EmptyRange)
                {
                    using var siblings = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                    using var redirects = new RedirectCoordinator(new Uri(job.Url), remote.ResolvedUri);
                    var pending = new Queue<SegmentData>(job.Segments.Where(s => s.End == null || s.DownloadedBytes < s.End - s.Start + 1));
                    var active = new HashSet<SegmentData>();
                    var totalRemainingBytes = pending.Sum(s => s.End is { } e ? Math.Max(0, e - (s.Start + s.DownloadedBytes) + 1) : _options.MinimumSegmentSize);
                    var maxUsefulWorkers = (int)Math.Clamp(totalRemainingBytes / Math.Max(1, _options.MinimumSegmentSize), 1, job.Connections);
                    var workers = pending.Count == 0 ? 0 : job.SupportsRanges ? Math.Min(job.Connections, Math.Max(pending.Count, maxUsefulWorkers)) : 1;
                    var concurrency = new AdaptiveConcurrencyGate(workers);
                    var workChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    double observedPeerSpeed = 0;
                    double observedHeaderSum = 0;
                    int observedHeaderCount = 0;
                    void SignalWorkLocked()
                    {
                        workChanged.TrySetResult();
                        workChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    }
                    void RecordHeaderLatency(double seconds)
                    {
                        lock (_gate)
                        {
                            observedHeaderSum += Math.Max(0.01, seconds);
                            observedHeaderCount++;
                            SignalWorkLocked();
                        }
                    }
                    SegmentData? TakeWorkLocked(out bool isTailSteal)
                    {
                        isTailSteal = false;
                        if (pending.TryDequeue(out var queued))
                        {
                            ResetRuntimeTelemetry(queued);
                            active.Add(queued);
                            return queued;
                        }
                        if (!job.SupportsRanges || job.Segments.Count >= MaxSegments) return null;
                        var splitMin = Math.Min(_options.MinimumSegmentSize, 128L * 1024);
                        var nowTicks = Stopwatch.GetTimestamp();
                        SegmentData? best = null;
                        double bestScore = -1;
                        long bestFree = 0;
                        bool bestStalled = false;
                        foreach (var candidate in active)
                        {
                            lock (candidate)
                            {
                                if (candidate.End is not { } end) continue;
                                var safeStart = Math.Max(candidate.Start + candidate.DownloadedBytes, candidate.ReservedThrough + 1);
                                var free = end - safeStart + 1;
                                if (free < 2 * splitMin) continue;
                                var attemptAge = candidate.AttemptStartTicks == 0 ? 0 : Stopwatch.GetElapsedTime(candidate.AttemptStartTicks, nowTicks).TotalSeconds;
                                if (!candidate.HeadersReceived && attemptAge < 1.5) continue;
                                var idleSeconds = candidate.HeadersReceived
                                    ? Stopwatch.GetElapsedTime(Volatile.Read(ref candidate.LastActivityTicks), nowTicks).TotalSeconds
                                    : attemptAge;
                                var effectiveSpeed = idleSeconds > 1.5
                                    ? candidate.SpeedBps / (1.0 + idleSeconds * idleSeconds)
                                    : candidate.SpeedBps;
                                if (candidate.HeadersReceived && effectiveSpeed > 1024 && free / effectiveSpeed < 0.75 && free < 4 * splitMin) continue;
                                var score = candidate.HeadersReceived
                                    ? (effectiveSpeed > 1024 ? free / effectiveSpeed : free / 1024.0)
                                    : free / 16384.0;
                                if (score > bestScore || (Math.Abs(score - bestScore) < 0.001 && free > bestFree))
                                {
                                    best = candidate;
                                    bestScore = score;
                                    bestFree = free;
                                    bestStalled = !candidate.HeadersReceived || idleSeconds > 2.0;
                                }
                            }
                        }
                        if (best == null) return null;
                        lock (best)
                        {
                            var end = best.End!.Value;
                            var safeStart = Math.Max(best.Start + best.DownloadedBytes, best.ReservedThrough + 1);
                            var free = end - safeStart + 1;
                            if (free < 2 * splitMin) return null;
                            var keepBytes = bestStalled ? Math.Max(splitMin, free / 4) : free / 2;
                            var split = safeStart + keepBytes;
                            best.End = split - 1;
                            var stolen = new SegmentData { Start = split, End = end };
                            ResetRuntimeTelemetry(stolen);
                            job.Segments.Insert(job.Segments.IndexOf(best) + 1, stolen);
                            active.Add(stolen);
                            MarkJobDirty(job.Id, structural: false);
                            isTailSteal = true;
                            return stolen;
                        }
                    }
                    async Task WatchdogAsync(CancellationToken watchToken)
                    {
                        using var watchTimer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
                        while (await watchTimer.WaitForNextTickAsync(watchToken))
                        {
                            List<SegmentData> snapshot;
                            int pendingCount;
                            bool anyHeaders;
                            double avgHeaderSec;
                            double peerAvgSnapshot;
                            lock (_gate)
                            {
                                if (active.Count == 0) continue;
                                snapshot = [.. active];
                                pendingCount = pending.Count;
                                anyHeaders = observedHeaderCount > 0;
                                avgHeaderSec = observedHeaderCount > 0 ? observedHeaderSum / observedHeaderCount : 0;
                                peerAvgSnapshot = observedPeerSpeed;
                            }
                            double speedSum = 0;
                            int fastCount = 0;
                            var now = Stopwatch.GetTimestamp();
                            var toCancel = new List<CancellationTokenSource>();
                            var segTelemetry = new (bool IsHealthy, double SpeedBps)[snapshot.Count];
                            for (var i = 0; i < snapshot.Count; i++)
                            {
                                var seg = snapshot[i];
                                lock (seg)
                                {
                                    var attemptAge = seg.AttemptStartTicks == 0 ? 0 : Stopwatch.GetElapsedTime(seg.AttemptStartTicks, now).TotalSeconds;
                                    var idleSeconds = Stopwatch.GetElapsedTime(Volatile.Read(ref seg.LastActivityTicks), now).TotalSeconds;
                                    var isHealthy = seg.HeadersReceived && seg.SpeedBps > 0 && attemptAge > 1.5 && idleSeconds <= 2.0;
                                    segTelemetry[i] = (isHealthy, seg.SpeedBps);
                                    if (isHealthy)
                                    {
                                        speedSum += seg.SpeedBps;
                                        fastCount++;
                                    }
                                }
                            }
                            var currentPeerAvg = fastCount > 0 ? speedSum / fastCount : 0;
                            lock (_gate)
                            {
                                if (fastCount >= 2 && currentPeerAvg > 0)
                                    observedPeerSpeed = observedPeerSpeed == 0 || currentPeerAvg > observedPeerSpeed
                                        ? currentPeerAvg
                                        : 0.9 * observedPeerSpeed + 0.1 * currentPeerAvg;
                                else if (fastCount == 1 && currentPeerAvg > observedPeerSpeed)
                                    observedPeerSpeed = currentPeerAvg;
                                peerAvgSnapshot = observedPeerSpeed;
                            }
                            if (fastCount > 0)
                            {
                                concurrency.TryRecover();
                                foreach (var slot in routes.Slots) slot.Concurrency.TryRecover();
                            }
                            var currentLimit = concurrency.CurrentLimit;
                            for (var i = 0; i < snapshot.Count; i++)
                            {
                                var seg = snapshot[i];
                                var (segHealthy, segSpeed) = segTelemetry[i];
                                var otherCount = fastCount - (segHealthy ? 1 : 0);
                                var peerAvg = otherCount > 0
                                    ? (speedSum - (segHealthy ? segSpeed : 0)) / otherCount
                                    : peerAvgSnapshot;
                                CancellationTokenSource? cancelCts = null;
                                lock (seg)
                                {
                                    if (seg.ActiveAttemptCts is not { } cts || cts.IsCancellationRequested) continue;
                                    if (routes.IsMultiRoute && seg.ActiveRoute is { } activeRoute && routes.IsSlotDown(activeRoute))
                                    {
                                        seg.StallRescueTriggered = true;
                                        cancelCts = cts;
                                        toCancel.Add(cancelCts);
                                        continue;
                                    }
                                    var attemptAge = seg.AttemptStartTicks == 0 ? 0 : Stopwatch.GetElapsedTime(seg.AttemptStartTicks, now).TotalSeconds;
                                    if (!seg.HeadersReceived)
                                    {
                                        if (workers > 1 && anyHeaders && currentLimit == workers && seg.StallRescues < 2 &&
                                            _options.HeaderTimeout > TimeSpan.FromSeconds(6))
                                        {
                                            var preHeaderLimit = Math.Clamp(avgHeaderSec * 4.0 + 4.0, 5.0, _options.HeaderTimeout.TotalSeconds * 0.5);
                                            if (attemptAge >= preHeaderLimit)
                                            {
                                                seg.StallRescues++;
                                                seg.StallRescueTriggered = true;
                                                cancelCts = cts;
                                            }
                                        }
                                        if (cancelCts != null) toCancel.Add(cancelCts);
                                        continue;
                                    }
                                    var lastActivity = Volatile.Read(ref seg.LastActivityTicks);
                                    var idleElapsed = Stopwatch.GetElapsedTime(lastActivity, now);
                                    if (idleElapsed >= _options.IdleTimeout)
                                    {
                                        seg.StallRescueTriggered = false;
                                        cancelCts = cts;
                                    }
                                    else if (job.SupportsRanges && workers > 1)
                                    {
                                        var earlyIdle = fastCount > 0 ? TimeSpan.FromSeconds(7) : TimeSpan.FromSeconds(11);
                                        if (_options.IdleTimeout > TimeSpan.FromSeconds(12) && idleElapsed >= earlyIdle)
                                        {
                                            if (fastCount > 0 && currentLimit == workers && seg.StallRescues < 3)
                                            {
                                                seg.StallRescues++;
                                                seg.StallRescueTriggered = true;
                                                cancelCts = cts;
                                            }
                                            else if (seg.Attempt < retryCount)
                                            {
                                                seg.StallRescueTriggered = false;
                                                cancelCts = cts;
                                            }
                                        }
                                        else if (pendingCount == 0 && currentLimit == workers && seg.StallRescues < 3 && seg.End is { } end &&
                                            peerAvg >= 64 * 1024)
                                        {
                                            if (seg.SpeedBps > 0 && seg.SpeedBps < peerAvg * 0.15)
                                            {
                                                var remaining = end - (seg.Start + seg.DownloadedBytes) + 1;
                                                if (attemptAge > 4.0 && remaining / seg.SpeedBps > 6.0 &&
                                                    (snapshot.Count < workers || remaining / seg.SpeedBps > 12.0))
                                                {
                                                    seg.StallRescues++;
                                                    seg.StallRescueTriggered = true;
                                                    cancelCts = cts;
                                                }
                                            }
                                            else if (seg.SpeedBps == 0 && attemptAge > 5.0 && fastCount > 0)
                                            {
                                                seg.StallRescues++;
                                                seg.StallRescueTriggered = true;
                                                cancelCts = cts;
                                            }
                                        }
                                    }
                                }
                                if (cancelCts != null) toCancel.Add(cancelCts);
                            }
                            foreach (var cts in toCancel)
                                try { cts.Cancel(); } catch (ObjectDisposedException) { }
                        }
                    }
                    async Task Worker()
                    {
                        while (true)
                        {
                            siblings.Token.ThrowIfCancellationRequested();
                            lock (_gate)
                            {
                                if (pending.Count == 0 && active.Count == 0) return;
                            }
                            await concurrency.AcquireAsync(siblings.Token);
                            SegmentData? segment;
                            Task? waitTask = null;
                            var done = false;
                            var isTailSteal = false;
                            try
                            {
                                lock (_gate)
                                {
                                    segment = TakeWorkLocked(out isTailSteal);
                                    if (segment == null)
                                    {
                                        if (pending.Count == 0 && active.Count == 0) done = true;
                                        else waitTask = workChanged.Task;
                                    }
                                }
                            }
                            catch { concurrency.Release(); throw; }
                            if (done)
                            {
                                concurrency.Release();
                                return;
                            }
                            if (segment == null)
                            {
                                concurrency.Release();
                                using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(siblings.Token);
                                var delayTask = Task.Delay(250, delayCts.Token);
                                await Task.WhenAny(waitTask!, delayTask);
                                delayCts.Cancel();
                                siblings.Token.ThrowIfCancellationRequested();
                                continue;
                            }
                            var releasedForRetry = false;
                            var segStartTicks = Stopwatch.GetTimestamp();
                            var segStartBytes = segment.DownloadedBytes;
                            try
                            {
                                await TransferSegmentAsync(routes, job, segment, redirects, concurrency, handle, siblings.Token,
                                    () => { if (!releasedForRetry) { releasedForRetry = true; concurrency.Release(); } },
                                    async ct => { if (releasedForRetry) { await concurrency.AcquireAsync(ct); releasedForRetry = false; } },
                                    RecordHeaderLatency,
                                    retryCount, preferFastestInitial: isTailSteal);
                                var segElapsed = Math.Max(0.005, Stopwatch.GetElapsedTime(segStartTicks).TotalSeconds);
                                var segDelta = segment.DownloadedBytes - segStartBytes;
                                if (segDelta >= 64 * 1024)
                                {
                                    var throughput = segDelta / segElapsed;
                                    lock (_gate) if (throughput > observedPeerSpeed) observedPeerSpeed = throughput;
                                }
                            }
                            catch { await siblings.CancelAsync(); throw; }
                            finally
                            {
                                if (!releasedForRetry) concurrency.Release();
                                lock (_gate)
                                {
                                    active.Remove(segment);
                                    SignalWorkLocked();
                                }
                            }
                        }
                    }
                    var tasks = Enumerable.Range(0, workers).Select(_ => Worker()).ToArray();
                    using var watchCts = CancellationTokenSource.CreateLinkedTokenSource(siblings.Token);
                    var watchTask = workers > 0 ? WatchdogAsync(watchCts.Token) : Task.CompletedTask;
                    try { await Task.WhenAll(tasks); }
                    catch
                    {
                        cancellation.ThrowIfCancellationRequested();
                        var cause = tasks.FirstOrDefault(t => t.IsFaulted)?.Exception?.InnerException;
                        if (cause != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cause).Throw();
                        throw;
                    }
                    finally
                    {
                        await watchCts.CancelAsync();
                        try { await watchTask; } catch (OperationCanceledException) { }
                    }
                }
                cancellation.ThrowIfCancellationRequested();
                RandomAccess.FlushToDisk(handle);
                if (job.TotalBytes is > 0) TrySetSparse(handle, false);
            }
            if (job.IsAppUpdate)
            {
                try
                {
                    await using var installer = File.OpenRead(job.PartialPath);
                    await AppUpdater.VerifyInstallerAsync(installer, job.UpdateSha256, token);
                }
                catch (InvalidDataException)
                {
                    // A failed integrity check cannot be resumed from the same bytes.
                    File.Delete(job.PartialPath);
                    throw;
                }
            }
            await PublishCompletedFileAsync(job, job.PartialPath, job.FileName, token, () => job.TotalBytes = job.BytesWritten);
            }
            // Notify outside the engine lock; presentation failures must not change file status.
            var completed = GetSnapshotsByIds([job.Id])[0];
            foreach (var handler in DownloadCompleted?.GetInvocationList() ?? [])
            {
                try { ((Action<DownloadSnapshot>)handler)(completed); }
                catch (Exception) { /* A host notification cannot invalidate a completed transfer. */ }
            }
            }, cancellation);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            lock (_gate)
            {
                if (_shutdown.IsCancellationRequested && job.IsScheduled && job.Status != DownloadStatus.Pausing)
                {
                    job.Status = DownloadStatus.Scheduled;
                    job.ScheduledAt ??= DateTimeOffset.UtcNow;
                    job.ScheduleToken = Guid.NewGuid();
                }
                else job.Status = DownloadStatus.Paused;
                MarkJobDirty(job.Id);
            }
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                job.Status = DownloadStatus.Failed;
                job.Error = ex is HttpRequestException { StatusCode: { } code }
                    ? code == HttpStatusCode.ProxyAuthenticationRequired
                        ? L.Get("ProxyAuthenticationFailed")
                        : L.Format("HttpError", (int)code)
                    : ex.Message;
                MarkJobDirty(job.Id);
            }
        }
        finally
        {
            lock (_gate)
            {
                _running.Remove(job.Id);
                running.Cancellation.Dispose();
            }
            running.Transport.Release();
            if (await SaveAsync() && job.Status == DownloadStatus.Completed && job.ScheduleId is Guid id && CanShutdown(id))
                ShutdownRequested?.Invoke(id);
        }
    }

    public async Task<string> GetSuggestedFileNameAsync(string url, CancellationToken cancellationToken = default)
        => (await GetRemoteDetailsAsync(url, cancellationToken)).FileName;

    private DownloadTransport AcquireTransport(ProxySettings? proxy = null, string? networkInterfaceId = null)
    {
        var iface = string.IsNullOrWhiteSpace(networkInterfaceId) ? null : networkInterfaceId.Trim();
        if (proxy != null || iface != null)
        {
            var effectiveProxy = proxy != null ? proxy.Normalize() : Settings.Proxy;
            effectiveProxy.Validate();
            return new DownloadTransport(effectiveProxy, _options, effectiveProxy.Mode == ProxyMode.Direct ? iface : null);
        }
        lock (_gate) { ObjectDisposedException.ThrowIf(_disposed != 0, this); _transport.AddReference(); return _transport; }
    }

    public async Task<MediaProbeResult> ProbeBrowserMediaAsync(MediaProbeRequest request, CancellationToken cancellationToken = default, ProxySettings? proxy = null)
    {
        await InitializeAsync();
        var transport = AcquireTransport(proxy);
        try { return await GenericMedia.InspectAsync(request, transport.Client, cancellationToken); }
        finally { transport.Release(); }
    }

    public async Task<AppUpdateInfo> CheckForUpdatesAsync(string currentVersion, CancellationToken cancellationToken = default, string? apiBaseUrl = null)
    {
        await InitializeAsync();
        var transport = AcquireTransport();
        try { return await AppUpdater.CheckForUpdatesAsync(currentVersion, transport.Client, cancellationToken, apiBaseUrl); }
        finally { transport.Release(); }
    }

    public async Task<MediaDetails> GetYouTubeDetailsAsync(string url, ProxySettings? proxy = null, CancellationToken cancellationToken = default, string? networkInterfaceId = null)
    {
        await InitializeAsync();
        var transport = AcquireTransport(proxy, networkInterfaceId);
        try { return await YouTubeMedia.InspectAsync(url, transport.Client, cancellationToken); }
        finally { transport.Release(); }
    }

    public async Task<(string FileName, long? Size)> GetRemoteDetailsAsync(string url, CancellationToken cancellationToken = default)
    {
        var info = await GetRemoteInfoAsync(url, null, null, cancellationToken);
        return (info.FileName, info.Size);
    }

    public async Task<(string FileName, long? Size, bool SupportsRanges, string? Format)> GetRemoteInfoAsync(string url, ProxySettings? proxy = null, string? networkInterfaceId = null, CancellationToken cancellationToken = default, string? referrer = null)
    {
        await InitializeAsync();
        ValidateUrl(url);
        var transport = AcquireTransport(proxy, networkInterfaceId);
        try
        {
            var remote = await ProbeWithRetryAsync(transport.Client, url.Trim(), cancellationToken, referrer: referrer);
            var name = CleanFileName(remote.FileName ?? NameFromUrl(remote.ResolvedUri.ToString()));
            var ext = Path.GetExtension(name).TrimStart('.');
            var format = ext.Length is > 0 and <= 12 ? ext.ToUpperInvariant()
                : remote.Mime == "application/octet-stream" ? null : remote.Mime;
            return (name, remote.Length, remote.Ranges, format);
        }
        finally { transport.Release(); }
    }

    public async Task<long?> GetRemoteSizeAsync(string url, CancellationToken cancellationToken = default, ProxySettings? proxy = null)
    {
        if (YouTubeMedia.IsYouTube(url)) return null;
        return (await GetRemoteInfoAsync(url, proxy, cancellationToken: cancellationToken)).Size;
    }

    public async Task<string> FetchPageTextAsync(string url, ProxySettings? proxy = null, CancellationToken cancellationToken = default)
    {
        await InitializeAsync();
        ValidateUrl(url);
        DownloadTransport transport;
        if (proxy != null) { proxy = proxy.Normalize(); proxy.Validate(); transport = new DownloadTransport(proxy, _options); }
        else lock (_gate) { ObjectDisposedException.ThrowIf(_disposed != 0, this); transport = _transport; transport.AddReference(); }
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            using var response = await transport.Client.GetAsync(url.Trim(), HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var reader = new StreamReader(stream);
            var buffer = new char[64 * 1024];
            var sb = new System.Text.StringBuilder();
            int read;
            while ((read = await reader.ReadAsync(buffer.AsMemory(), timeout.Token)) > 0)
            {
                if (sb.Length + read > 4_000_000) break;
                sb.Append(buffer, 0, read);
            }
            return sb.ToString();
        }
        finally { transport.Release(); }
    }

    private async Task<RemoteFile> ProbeWithRetryAsync(RoutePool routes, string url, CancellationToken token, int? maxRetries = null, string? referrer = null)
    {
        RouteSlot? avoid = null;
        var routeHops = 0;
        var maxRouteHops = Math.Max(1, routes.Count * 2);
        for (var attempt = 0; ; attempt++)
        {
            var slot = routes.AcquireRoute(preferFastest: false, avoid: avoid)
                ?? throw new HttpRequestException(L.Get("NetworkReadFailed"));
            try
            {
                var result = await ProbeOnceAsync(slot.Transport.Client, url, token, referrer);
                routes.RecordSuccess(slot, 0);
                return result;
            }
            catch (Exception ex) when (routes.IsMultiRoute && routeHops < maxRouteHops &&
                (TransferRetry.IsTransient(ex, token) ||
                 ex is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone }))
            {
                var isAuthBlock = ex is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone };
                if (routes.ReportFailure(slot, isAuthBlock))
                {
                    avoid = slot;
                    routeHops++;
                    attempt--;
                    continue;
                }
                if (TransferRetry.IsTransient(ex, token) && attempt < (maxRetries ?? Settings.DownloadRetryCount))
                    await Task.Delay(TransferRetry.GetDelay(attempt, _options.RetryDelay, ex), token);
                else
                    throw;
            }
            catch (Exception ex) when (TransferRetry.IsTransient(ex, token) && attempt < (maxRetries ?? Settings.DownloadRetryCount))
            {
                await Task.Delay(TransferRetry.GetDelay(attempt, _options.RetryDelay, ex), token);
            }
            finally
            {
                routes.ReleaseRoute(slot);
            }
        }
    }

    private async Task<RemoteFile> ProbeWithRetryAsync(HttpClient http, string url, CancellationToken token, int? maxRetries = null, string? referrer = null)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return await ProbeOnceAsync(http, url, token, referrer); }
            catch (Exception ex) when (TransferRetry.IsTransient(ex, token) && attempt < (maxRetries ?? Settings.DownloadRetryCount))
            {
                await Task.Delay(TransferRetry.GetDelay(attempt, _options.RetryDelay, ex), token);
            }
        }
    }

    private async Task<RemoteFile> ProbeOnceAsync(HttpClient http, string url, CancellationToken token, string? referrer = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new(0, 0);
        if (referrer != null && Uri.TryCreate(referrer, UriKind.Absolute, out var refUri))
            request.Headers.Referrer = refUri;
        using var response = await SendAsync(http, request, token);
        CheckEncoding(response);
        var range = response.Content.Headers.ContentRange;
        var empty = response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && range?.Length == 0;
        if (!empty) TransferRetry.EnsureSuccess(response);
        var ranges = response.StatusCode == HttpStatusCode.PartialContent;
        if (ranges && (range?.From != 0 || range.To != 0 || range.Length is not > 0))
            throw new InvalidDataException(L.Get("InvalidRange"));
        var name = response.Content.Headers.ContentDisposition?.FileNameStar ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"');
        var resolved = response.RequestMessage?.RequestUri ?? new Uri(url);
        // A zero-byte 200 may be a response specific to the probe. Confirm it with a full GET.
        var result = new RemoteFile(ranges ? range!.Length : empty ? 0 : response.Content.Headers.ContentLength,
            ranges, response.Headers.ETag is { IsWeak: false } etag ? etag.ToString() : null,
            response.Content.Headers.LastModified, name, resolved, empty, response.Content.Headers.ContentType?.MediaType);
        // Drain the 1-byte probe body so SocketsHttpHandler returns the warmed TLS socket to the pool.
        if (ranges && response.Content.Headers.ContentLength == 1)
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
            idle.CancelAfter(_options.IdleTimeout);
            try
            {
                await using var body = await response.Content.ReadAsStreamAsync(idle.Token);
                await body.CopyToAsync(Stream.Null, 1, idle.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException(L.Get("IdleTimeout"));
            }
        }
        return result;
    }

    private async Task TransferSegmentAsync(
        RoutePool routes,
        DownloadData job,
        SegmentData segment,
        RedirectCoordinator redirects,
        AdaptiveConcurrencyGate concurrency,
        SafeFileHandle handle,
        CancellationToken token,
        Action releasePermit,
        Func<CancellationToken, Task> reacquirePermitAsync,
        Action<double> recordHeaderLatency,
        int retryCount,
        bool preferFastestInitial = false)
    {
        var readBuf = ArrayPool<byte>.Shared.Rent(_options.BufferSize);
        var writeBuf = ArrayPool<byte>.Shared.Rent(_options.BufferSize);
        ValueTask pendingWrite = ValueTask.CompletedTask;
        var hasPendingWrite = false;
        var pendingWriteLength = 0;
        long diskOffset = 0;

        async ValueTask DrainWriteAsync()
        {
            if (hasPendingWrite)
            {
                hasPendingWrite = false;
                var write = pendingWrite;
                pendingWrite = ValueTask.CompletedTask;
                await write;
                Interlocked.Add(ref segment.Written, pendingWriteLength);
                diskOffset += pendingWriteLength;
                pendingWriteLength = 0;
            }
        }

        async ValueTask SafeSettlePendingWriteAsync()
        {
            if (!hasPendingWrite) return;
            hasPendingWrite = false;
            var write = pendingWrite;
            pendingWrite = ValueTask.CompletedTask;
            try
            {
                await write;
                Interlocked.Add(ref segment.Written, pendingWriteLength);
                diskOffset += pendingWriteLength;
            }
            catch { /* Handled or unwinding; never return writeBuf before I/O completes. */ }
            finally { pendingWriteLength = 0; }
        }

        RedirectCoordinator.RefreshTicket? refreshTicket = null;
        try
        {
            var forceOriginal = false;
            var progressResets = 0;
            var routeSwitches = 0;
            var preferFastestRoute = preferFastestInitial;
            RouteSlot? avoidRoute = null;
            for (var attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                await reacquirePermitAsync(token);
                var offset = segment.Start + segment.DownloadedBytes;
                long? requestedEnd;
                lock (segment) requestedEnd = segment.End;
                if (requestedEnd is { } finished && offset > finished) return;
                CancellationTokenSource? attemptCts = null;
                RouteSlot? activeSlot = null;
                var routePermitHeld = false;
                void ReleaseRouteSlot()
                {
                    if (routePermitHeld && activeSlot != null)
                    {
                        activeSlot.Concurrency.Release();
                        routePermitHeld = false;
                    }
                    if (activeSlot != null)
                    {
                        routes.ReleaseRoute(activeSlot);
                        activeSlot = null;
                    }
                }
                void ResetUnrangedSegment()
                {
                    if (job.SupportsRanges) return;
                    segment.DownloadedBytes = 0;
                    if (job.TotalBytes == null) RandomAccess.SetLength(handle, 0);
                }
                long attemptBytes = 0;
                try
                {
                    activeSlot = routes.AcquireRoute(preferFastestRoute, avoidRoute)
                        ?? throw new HttpRequestException(L.Get("NetworkReadFailed"));
                    if (routes.IsMultiRoute)
                    {
                        await activeSlot.Concurrency.AcquireAsync(token);
                        routePermitHeld = true;
                    }
                    attemptCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    var nowTicks = Stopwatch.GetTimestamp();
                    lock (segment)
                    {
                        segment.ActiveAttemptCts = attemptCts;
                        segment.ActiveRoute = activeSlot;
                        segment.HeadersReceived = false;
                        segment.Attempt = attempt;
                        segment.StallRescueTriggered = false;
                        segment.AttemptStartTicks = nowTicks;
                        segment.SpeedSampleTicks = nowTicks;
                        segment.SpeedSampleBytes = offset;
                        segment.SpeedBps = 0;
                    }
                    Volatile.Write(ref segment.LastActivityTicks, nowTicks);

                    long seenGeneration = 0;
                    var targetUri = forceOriginal ? redirects.OriginalUri : redirects.GetCurrent(out seenGeneration);
                    using var request = new HttpRequestMessage(HttpMethod.Get, targetUri);
                    if (job.Referrer != null && Uri.TryCreate(job.Referrer, UriKind.Absolute, out var refUri))
                        request.Headers.Referrer = refUri;
                    if (job.SupportsRanges)
                    {
                        request.Headers.Range = new(offset, requestedEnd);
                        if (job.ETag != null) request.Headers.IfRange = new(EntityTagHeaderValue.Parse(job.ETag));
                        else if (job.LastModified is { } modified) request.Headers.IfRange = new(modified);
                    }
                    HttpResponseMessage rawResponse;
                    try { rawResponse = await SendAsync(activeSlot.Transport.Client, request, attemptCts.Token); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        if (segment.StallRescueTriggered) throw new StallRescueException();
                        throw new TimeoutException(L.Get("HeaderTimeout"));
                    }
                    catch (TimeoutException) when (segment.StallRescueTriggered) { throw new StallRescueException(); }
                    using var response = rawResponse;
                    if (redirects.HasRedirect && !forceOriginal &&
                        (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone ||
                         job.SupportsRanges && response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.PartialContent))
                    {
                        // Release route & concurrency slot before waiting on singleflight redirect refresh to prevent lock inversion.
                        ReleaseRouteSlot();
                        releasePermit();
                        refreshTicket = await redirects.BeginRefreshAsync(seenGeneration, token);
                        forceOriginal = refreshTicket != null;
                        attempt--; // Refreshing an expired redirect does not consume a retry.
                        continue;
                    }
                    if (routes.IsMultiRoute &&
                        (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone ||
                         job.SupportsRanges && response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.PartialContent) &&
                        routeSwitches < 32 &&
                        routes.ReportFailure(activeSlot, isPermanentAuthBlock: true))
                    {
                        avoidRoute = activeSlot;
                        preferFastestRoute = true;
                        routeSwitches++;
                        ReleaseRouteSlot();
                        releasePermit();
                        attempt--;
                        continue;
                    }
                    TransferRetry.EnsureSuccess(response);
                    CheckEncoding(response);
                    if (job.SupportsRanges)
                    {
                        var range = response.Content.Headers.ContentRange;
                        if (response.StatusCode != HttpStatusCode.PartialContent || range?.From != offset ||
                            range.To != requestedEnd || range.Length != job.TotalBytes ||
                            (job.ETag != null && response.Headers.ETag is { } etag && etag.ToString() != job.ETag))
                            throw new InvalidDataException(L.Get("RangeChanged"));
                    }
                    else
                    {
                        if (response.StatusCode != HttpStatusCode.OK)
                            throw new InvalidDataException(L.Get("InvalidFullResponse"));
                        // A probe is only a hint. A full response can have changed or be chunked.
                        var actual = response.Content.Headers.ContentLength;
                        RandomAccess.SetLength(handle, actual ?? 0);
                        lock (_gate)
                        {
                            job.TotalBytes = actual;
                            segment.End = requestedEnd = actual - 1;
                        }
                    }
                    if (requestedEnd is { } end && response.Content.Headers.ContentLength is { } length && length != end - offset + 1)
                        throw new InvalidDataException(L.Get("InvalidResponseLength"));

                    if (refreshTicket != null)
                    {
                        refreshTicket.Commit(response.RequestMessage?.RequestUri);
                        refreshTicket.Dispose();
                        refreshTicket = null;
                        forceOriginal = false;
                    }

                    var headerTicks = Stopwatch.GetTimestamp();
                    Volatile.Write(ref segment.LastActivityTicks, headerTicks);
                    lock (segment)
                    {
                        segment.HeadersReceived = true;
                        segment.SpeedSampleTicks = headerTicks;
                        segment.SpeedSampleBytes = offset;
                    }
                    avoidRoute = null;
                    preferFastestRoute = false;
                    recordHeaderLatency(Stopwatch.GetElapsedTime(nowTicks, headerTicks).TotalSeconds);

                    await using var stream = await response.Content.ReadAsStreamAsync(token);
                    diskOffset = offset;
                    var buffered = 0;
                    var lastFlushTick = headerTicks;

                    async ValueTask FlushBufferAsync(CancellationToken writeToken)
                    {
                        if (hasPendingWrite) await DrainWriteAsync();
                        if (buffered > 0)
                        {
                            var lengthToWrite = buffered;
                            var writeAt = diskOffset;
                            buffered = 0;
                            lastFlushTick = Stopwatch.GetTimestamp();
                            var vt = RandomAccess.WriteAsync(handle, readBuf.AsMemory(0, lengthToWrite), writeAt, writeToken);
                            if (vt.IsCompletedSuccessfully)
                            {
                                vt.GetAwaiter().GetResult();
                                Interlocked.Add(ref segment.Written, lengthToWrite);
                                diskOffset += lengthToWrite;
                            }
                            else
                            {
                                (readBuf, writeBuf) = (writeBuf, readBuf);
                                pendingWriteLength = lengthToWrite;
                                pendingWrite = vt;
                                hasPendingWrite = true;
                            }
                        }
                    }

                    async ValueTask FlushBufferedBeforeAbortAsync()
                    {
                        await DrainWriteAsync();
                        if (buffered > 0 && job.SupportsRanges)
                        {
                            await RandomAccess.WriteAsync(handle, readBuf.AsMemory(0, buffered), diskOffset, token);
                            Interlocked.Add(ref segment.Written, buffered);
                            diskOffset += buffered;
                            buffered = 0;
                        }
                    }

                    while (true)
                    {
                        int count;
                        lock (segment)
                        {
                            var logicalOffset = diskOffset + pendingWriteLength + buffered;
                            var remaining = segment.End is { } last ? last - logicalOffset + 1 : long.MaxValue;
                            if (remaining <= 0) count = 0;
                            else
                            {
                                var space = readBuf.Length - buffered;
                                if (space == 0) count = -1;
                                else
                                {
                                    // Bound single-read reservation so slow/initial reads leave trailing bytes splittable.
                                    var maxReadSlice = segment.SpeedBps >= 2 * 1024 * 1024 ? 256 * 1024 : segment.SpeedBps >= 512 * 1024 ? 128 * 1024 : 32 * 1024;
                                    count = (int)Math.Min(Math.Min(space, maxReadSlice), remaining);
                                    segment.ReservedThrough = Math.Max(segment.ReservedThrough, logicalOffset + count - 1);
                                }
                            }
                        }
                        if (count == 0)
                        {
                            await FlushBufferAsync(token);
                            await DrainWriteAsync();
                            lock (segment) segment.ReservedThrough = -1;
                            routes.RecordSuccess(activeSlot, segment.SpeedBps);
                            activeSlot.Concurrency.ReportSuccess();
                            concurrency.ReportSuccess();
                            return;
                        }
                        if (count == -1)
                        {
                            await FlushBufferAsync(token);
                            continue;
                        }

                        int read;
                        try { read = await stream.ReadAsync(readBuf.AsMemory(buffered, count), attemptCts.Token); }
                        catch (OperationCanceledException) when (!token.IsCancellationRequested)
                        {
                            await FlushBufferedBeforeAbortAsync();
                            if (segment.StallRescueTriggered) throw new StallRescueException();
                            throw new TimeoutException(L.Get("IdleTimeout"));
                        }
                        catch (IOException ex)
                        {
                            await FlushBufferedBeforeAbortAsync();
                            throw new HttpRequestException(L.Get("NetworkReadFailed"), ex);
                        }

                        if (read == 0)
                        {
                            await FlushBufferAsync(token);
                            await DrainWriteAsync();
                            if (requestedEnd != null)
                            {
                                long? currentEnd;
                                lock (segment) currentEnd = segment.End;
                                if (currentEnd is { } targetEnd && diskOffset <= targetEnd)
                                    throw new HttpRequestException(L.Get("PrematureDisconnect"));
                            }
                            lock (segment) segment.ReservedThrough = -1;
                            routes.RecordSuccess(activeSlot, segment.SpeedBps);
                            activeSlot.Concurrency.ReportSuccess();
                            concurrency.ReportSuccess();
                            return;
                        }

                        var now = Stopwatch.GetTimestamp();
                        Volatile.Write(ref segment.LastActivityTicks, now);
                        buffered += read;
                        attemptBytes += read;

                        var sampleElapsed = Stopwatch.GetElapsedTime(segment.SpeedSampleTicks, now).TotalSeconds;
                        if (sampleElapsed >= 0.25)
                        {
                            var logicalWritten = diskOffset + pendingWriteLength + buffered;
                            var instant = Math.Max(0, logicalWritten - segment.SpeedSampleBytes) / sampleElapsed;
                            double updatedSpeed;
                            lock (segment)
                            {
                                segment.SpeedBps = segment.SpeedBps == 0 ? instant : 0.6 * segment.SpeedBps + 0.4 * instant;
                                segment.SpeedSampleTicks = now;
                                segment.SpeedSampleBytes = logicalWritten;
                                updatedSpeed = segment.SpeedBps;
                            }
                            routes.RecordSample(activeSlot, updatedSpeed);
                        }

                        if (buffered >= readBuf.Length || Stopwatch.GetElapsedTime(lastFlushTick, now).TotalMilliseconds >= 250)
                            await FlushBufferAsync(token);
                    }
                }
                catch (StallRescueException)
                {
                    await SafeSettlePendingWriteAsync();
                    refreshTicket?.Dispose();
                    refreshTicket = null;
                    forceOriginal = false;
                    if (routes.IsMultiRoute && activeSlot != null && routes.ReportFailure(activeSlot, isPermanentAuthBlock: false))
                    {
                        avoidRoute = activeSlot;
                        preferFastestRoute = true;
                    }
                    ReleaseRouteSlot();
                    releasePermit();
                    ResetUnrangedSegment();
                    attempt--;
                }
                catch (Exception ex) when (TransferRetry.IsTransient(ex, token))
                {
                    await SafeSettlePendingWriteAsync();
                    refreshTicket?.Dispose();
                    refreshTicket = null;
                    forceOriginal = false;
                    if (TransferRetry.IsRateLimited(ex))
                    {
                        if (routes.IsMultiRoute && activeSlot != null) activeSlot.Concurrency.ReportRateLimit();
                        else concurrency.ReportRateLimit();
                    }
                    else if (routes.IsMultiRoute && activeSlot != null && routeSwitches < 32 &&
                        routes.ReportFailure(activeSlot, isPermanentAuthBlock: false))
                    {
                        avoidRoute = activeSlot;
                        preferFastestRoute = true;
                        routeSwitches++;
                        ReleaseRouteSlot();
                        releasePermit();
                        ResetUnrangedSegment();
                        attempt--;
                        continue;
                    }
                    if (retryCount > 0 && job.SupportsRanges && attemptBytes >= 256 * 1024 && !TransferRetry.IsRateLimited(ex) && progressResets < 20)
                    {
                        attempt = -1;
                        progressResets++;
                    }
                    else if (attempt >= retryCount) throw;
                    ReleaseRouteSlot();
                    releasePermit();
                    ResetUnrangedSegment();
                    await Task.Delay(TransferRetry.GetDelay(Math.Max(0, attempt), _options.RetryDelay, ex), token);
                }
                finally
                {
                    await SafeSettlePendingWriteAsync();
                    ReleaseRouteSlot();
                    lock (segment)
                    {
                        segment.ActiveAttemptCts = null;
                        segment.ActiveRoute = null;
                        segment.HeadersReceived = false;
                        segment.ReservedThrough = -1;
                    }
                    attemptCts?.Dispose();
                }
            }
        }
        finally
        {
            refreshTicket?.Dispose();
            await SafeSettlePendingWriteAsync();
            lock (segment) segment.ReservedThrough = -1;
            ArrayPool<byte>.Shared.Return(readBuf);
            ArrayPool<byte>.Shared.Return(writeBuf);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpClient http, HttpRequestMessage request, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(_options.HeaderTimeout);
        try { return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new TimeoutException(L.Get("HeaderTimeout")); }
    }

    private List<SegmentData> CreateSegments(long? length, int connections)
    {
        if (length is null or 0) return [new() { Start = 0, End = length == 0 ? -1 : null }];
        var count = (int)Math.Min(connections, Math.Max(1, length.Value / _options.MinimumSegmentSize));
        var size = length.Value / count;
        return Enumerable.Range(0, count).Select(i => new SegmentData
        {
            Start = i * size, End = i == count - 1 ? length.Value - 1 : (i + 1) * size - 1
        }).ToList();
    }

    private static bool ValidSegments(DownloadData job, long? length)
    {
        if (length is not > 0 || job.Segments.Count < 1 || job.Segments.Count > MaxSegments) return false;
        long next = 0;
        foreach (var segment in job.Segments)
        {
            if (segment.Start != next || segment.End is not { } end || end < segment.Start ||
                end >= length || segment.DownloadedBytes < 0 || segment.DownloadedBytes > end - segment.Start + 1) return false;
            next = end + 1;
        }
        return next == length;
    }

    private void MarkJobDirty(Guid id, bool structural = true)
    {
        _dirtyJobs.Add(id);
        if (structural) Interlocked.Increment(ref _stateVersion);
    }

    private void MarkRemoved(Guid id)
    {
        _dirtyJobs.Remove(id);
        _removedJobs.Add(id);
        Interlocked.Increment(ref _stateVersion);
    }

    private static void ResetRuntimeTelemetry(SegmentData segment)
    {
        segment.LastActivityTicks = Stopwatch.GetTimestamp();
        segment.AttemptStartTicks = 0;
        segment.SpeedSampleTicks = 0;
        segment.SpeedSampleBytes = 0;
        segment.SpeedBps = 0;
        segment.HeadersReceived = false;
        segment.Attempt = 0;
        segment.StallRescues = 0;
        segment.StallRescueTriggered = false;
        segment.ActiveAttemptCts = null;
    }

    private async Task<bool> SaveAsync()
    {
        await _storeLock.WaitAsync();
        DownloadSchedule[]? schedules = null;
        List<DownloadData> dirtyCopies = [];
        List<Guid> removedIds = [];
        try
        {
            lock (_gate)
            {
                foreach (var id in _running.Keys)
                {
                    var job = _jobs.FirstOrDefault(j => j.Id == id);
                    if (job == null) continue;
                    var current = (job.BytesWritten, job.Segments.Count, job.Status);
                    if (!_lastCheckpoint.TryGetValue(id, out var prev) || prev != current)
                        _dirtyJobs.Add(id);
                }
                if (_schedulesDirty)
                {
                    schedules = _schedules.ToArray();
                    _schedulesDirty = false;
                }
                if (schedules == null && _dirtyJobs.Count == 0 && _removedJobs.Count == 0) return true;
                foreach (var id in _dirtyJobs)
                {
                    var job = _jobs.FirstOrDefault(j => j.Id == id);
                    if (job == null) continue;
                    var copy = job.Copy();
                    dirtyCopies.Add(copy);
                    if (_running.ContainsKey(id))
                        _lastCheckpoint[id] = (copy.BytesWritten, copy.Segments.Count, copy.Status);
                    else
                        _lastCheckpoint.Remove(id);
                }
                foreach (var id in _removedJobs)
                {
                    removedIds.Add(id);
                    _lastCheckpoint.Remove(id);
                }
                _dirtyJobs.Clear();
                _removedJobs.Clear();
            }
            await _store.SaveDeltaAsync(null, dirtyCopies, removedIds, schedules);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or DbUpdateException)
        {
            lock (_gate)
            {
                if (schedules != null) _schedulesDirty = true;
                foreach (var copy in dirtyCopies) _dirtyJobs.Add(copy.Id);
                foreach (var id in removedIds) _removedJobs.Add(id);
            }
            StorageWarning = L.Get("CheckpointFailed") + ex.Message;
            return false;
        }
        finally { _storeLock.Release(); }
    }

    private void StartScheduleServer()
    {
        var storage = new SqliteStorage.Hangfire.SqliteStorage(Path.Combine(_options.StateDirectory, "schedule.db"), new SqliteStorageOptions
        {
            QueuePollInterval = TimeSpan.FromSeconds(1),
            InvisibilityTimeout = TimeSpan.FromMinutes(5)
        });
        _scheduleStorage = storage;
        _scheduleServer = new BackgroundJobServer(new BackgroundJobServerOptions
        {
            WorkerCount = 1,
            SchedulePollingInterval = TimeSpan.FromSeconds(1),
            Activator = new ScheduleJobActivator(this)
        }, storage);
    }

    private static (DateTimeOffset Due, DateTimeOffset Created) ScheduleOrderKey(DownloadData job) =>
        (job.ScheduledAt ?? job.CreatedAt, job.CreatedAt);

    private bool IsSequentialBlockedLocked(DownloadData job, DateTimeOffset now)
    {
        if (!job.IsScheduled || !_settings.ScheduledDownloadsSequential) return false;
        var key = ScheduleOrderKey(job);
        return _jobs.Any(other =>
            other.IsScheduled && other.Id != job.Id &&
            (other.Status is DownloadStatus.Connecting or DownloadStatus.Downloading or DownloadStatus.Pausing or DownloadStatus.Retrying ||
             other.Status == DownloadStatus.Queued && (_running.ContainsKey(other.Id) || ScheduleOrderKey(other).CompareTo(key) < 0) ||
             other.Status == DownloadStatus.Scheduled && other.ScheduledAt is { } at && at <= now && ScheduleOrderKey(other).CompareTo(key) < 0));
    }

    private async Task RegisterStoredSchedulesAsync()
    {
        var now = DateTimeOffset.UtcNow;
        List<(Guid Id, Guid Token, DateTimeOffset Due)> schedules;
        lock (_gate)
            schedules = _jobs.Where(j => j.Status == DownloadStatus.Scheduled && j.ScheduleToken is not null && j.ScheduledAt is { } at && at > now)
                .Select(j => (j.Id, j.ScheduleToken!.Value, j.ScheduledAt!.Value)).ToList();
        foreach (var (id, token, due) in schedules) EnqueueSchedule(id, token, due);
        await Task.CompletedTask;
    }

    private void EnqueueSchedule(Guid id, Guid token, DateTimeOffset due)
    {
        if (_scheduleStorage is null || _shutdown.IsCancellationRequested) return;
        try
        {
            var client = new BackgroundJobClient(_scheduleStorage);
            client.Schedule<ScheduleJob>(job => job.RunAsync(id, token), due.UtcDateTime);
        }
        catch (Exception ex)
        {
            // SQLite state remains authoritative; the next app launch registers it again.
            StorageWarning = L.Get("ScheduleQueueFailed") + ex.Message;
        }
    }

    private DownloadData Find(Guid id) => _jobs.FirstOrDefault(j => j.Id == id) ?? throw new ArgumentException(L.Get("DownloadNotFound"));

    private static void CheckEncoding(HttpResponseMessage response)
    {
        if (response.Content.Headers.ContentEncoding.Any(e => !e.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException(L.Get("UnexpectedEncoding"));
    }

    private static void ValidateUrl(string url)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || !string.IsNullOrEmpty(uri.UserInfo))
            throw new ArgumentException(L.Get("InvalidUrl"));
    }

    private static void ValidateSettings(DownloadSettings settings)
    {
        if (settings.Language is not ("fa" or "en")) throw new ArgumentException(L.Get("InvalidLanguage"));
        if (!Enum.IsDefined(settings.Theme)) throw new ArgumentException(L.Get("InvalidTheme"));
        if (settings.Proxy == null) throw new ArgumentException(L.Get("InvalidProxy"));
        settings.Proxy.Validate();
        if (settings.ConnectionsPerDownload is < DownloadSettings.MinConnectionsPerDownload or > DownloadSettings.MaxConnectionsPerDownload ||
            settings.SimultaneousDownloads is < DownloadSettings.MinSimultaneousDownloads or > DownloadSettings.MaxSimultaneousDownloads)
            throw new ArgumentException(L.Get("InvalidLimits"));
        if (settings.DownloadRetryCount is < DownloadSettings.MinDownloadRetryCount or > DownloadSettings.MaxDownloadRetryCount)
            throw new ArgumentException(L.Get("InvalidRetryCount"));
        if (string.IsNullOrWhiteSpace(settings.DownloadDirectory) || !Path.IsPathFullyQualified(settings.DownloadDirectory))
            throw new ArgumentException(L.Get("AbsoluteFolderRequired"));
        if (!string.IsNullOrWhiteSpace(settings.TemporaryDirectory) && !Path.IsPathFullyQualified(settings.TemporaryDirectory))
            throw new ArgumentException(L.Get("AbsoluteTempFolderRequired"));
        if (!AppUpdater.TryNormalizeCheckTime(settings.AutoUpdateCheckTime, out _))
            throw new ArgumentException(L.Get("InvalidUpdateCheckTime"));
    }

    private static async Task EnsureWritableDirectoryAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        var check = Path.Combine(directory, ".flux-write-test-" + Guid.NewGuid().ToString("N"));
        await using var file = new FileStream(check, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    private async Task PublishCompletedFileAsync(DownloadData job, string sourcePath, string desiredFileName, CancellationToken cancellation, Action finalizeInsideGate)
    {
        var sameVolume = !_options.ForceCrossVolumeMove &&
            string.Equals(Path.GetPathRoot(Path.GetFullPath(sourcePath)), Path.GetPathRoot(Path.GetFullPath(job.Directory)), StringComparison.OrdinalIgnoreCase);
        if (sameVolume)
        {
            lock (_gate)
            {
                cancellation.ThrowIfCancellationRequested();
                Directory.CreateDirectory(job.Directory);
                job.FileName = UniqueName(desiredFileName, job.Directory, job.Id);
                File.Move(sourcePath, job.FinalPath, false);
                finalizeInsideGate();
                job.Status = DownloadStatus.Completed;
                job.CompletedAt = DateTimeOffset.UtcNow;
                MarkJobDirty(job.Id);
            }
            return;
        }

        Directory.CreateDirectory(job.Directory);
        var length = new FileInfo(sourcePath).Length;
        var stagedPath = Path.Combine(job.Directory, ".flux-moving-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            const int CopyBufferSize = 1024 * 1024;
            await using (var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, CopyBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var output = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, CopyBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                if (length > 0) output.SetLength(length);
                await input.CopyToAsync(output, CopyBufferSize, cancellation);
                await output.FlushAsync(cancellation);
            }
            lock (_gate)
            {
                cancellation.ThrowIfCancellationRequested();
                job.FileName = UniqueName(desiredFileName, job.Directory, job.Id);
                File.Move(stagedPath, job.FinalPath, false);
                finalizeInsideGate();
                job.Status = DownloadStatus.Completed;
                job.CompletedAt = DateTimeOffset.UtcNow;
                MarkJobDirty(job.Id);
            }
            try { File.Delete(sourcePath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Final output is safely committed. */ }
        }
        catch
        {
            try { if (File.Exists(stagedPath)) File.Delete(stagedPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    private string UniqueName(string name, string directory, Guid? except = null)
    {
        name = CleanFileName(name);
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        var candidate = name;
        for (var i = 1; File.Exists(Path.Combine(directory, candidate)) ||
            _jobs.Any(j => j.Id != except && j.Directory.Equals(directory, StringComparison.OrdinalIgnoreCase) && j.FileName.Equals(candidate, StringComparison.OrdinalIgnoreCase)); i++)
        {
            var suffix = $" ({i})";
            var ext = Prefix(extension, MaxNameLength - suffix.Length - 1).TrimEnd(' ', '.');
            candidate = Prefix(stem, MaxNameLength - suffix.Length - ext.Length) + suffix + ext;
        }
        return candidate;
    }

    private const int MaxNameLength = 180;
    private static string Prefix(string value, int limit)
    {
        if (value.Length <= limit) return value;
        return value[..(char.IsHighSurrogate(value[limit - 1]) ? limit - 1 : limit)];
    }

    public static string CleanFileName(string? name) => SanitizeFileName(name, limitLength: true);

    private static string SanitizeFileName(string? name, bool limitLength)
    {
        name = (name ?? "download.bin").Replace('\\', '/').Split('/').Last();
        var invalid = Path.GetInvalidFileNameChars().Concat("<>:\"/\\|?*").ToHashSet();
        name = new string(name.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        if (limitLength && name.Length > MaxNameLength)
            name = (Prefix(name, 150) + Prefix(Path.GetExtension(name), 20)).TrimEnd(' ', '.');
        if (string.IsNullOrWhiteSpace(name)) name = "download.bin";
        var stem = name.Split('.')[0].ToUpperInvariant();
        if (new[] { "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$" }.Contains(stem) ||
            (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsDigit(stem[3]))) name = "_" + (limitLength ? Prefix(name, MaxNameLength - 1).TrimEnd(' ', '.') : name);
        return name;
    }

    private static string NameFromUrl(string url)
    {
        var name = Uri.UnescapeDataString(new Uri(url.Trim()).AbsolutePath.Split('/').Last());
        return string.IsNullOrWhiteSpace(name) ? "download.bin" : name;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _scheduleServer?.Dispose();
        // Hangfire storage uses pooled short-lived SQLite connections. Releasing the pool here
        // also lets a user move or delete the app-data directory immediately after exit.
        SqliteConnection.ClearAllPools();
        await _shutdown.CancelAsync();
        if (_loop != null) await _loop;
        Task[] tasks;
        lock (_gate) tasks = _running.Values.Select(r => r.Task).ToArray();
        await Task.WhenAll(tasks);
        if (_initialized) await SaveAsync();
        _transport.Release();
        _instanceLock?.Dispose();
        _shutdown.Dispose();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        ref byte lpInBuffer,
        int nInBufferSize,
        IntPtr lpOutBuffer,
        int nOutBufferSize,
        out int lpBytesReturned,
        IntPtr lpOverlapped);

    private static void TrySetSparse(SafeFileHandle handle, bool sparse)
    {
        if (!OperatingSystem.IsWindows()) return;
        const uint FsctlSetSparse = 0x000900C4;
        byte flag = sparse ? (byte)1 : (byte)0;
        try { DeviceIoControl(handle, FsctlSetSparse, ref flag, 1, IntPtr.Zero, 0, out _, IntPtr.Zero); }
        catch { /* Filesystems without sparse support fall back to standard allocation. */ }
    }

    private sealed class StallRescueException : Exception;
    private sealed record RemoteFile(long? Length, bool Ranges, string? ETag, DateTimeOffset? LastModified, string? FileName, Uri ResolvedUri, bool EmptyRange, string? Mime);
    private sealed class RunningDownload(DownloadData job, CancellationTokenSource cancellation, DownloadTransport transport)
    {
        public DownloadData Job { get; } = job;
        public DownloadTransport Transport { get; } = transport;
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public Task Task { get; set; } = Task.CompletedTask;
    }
    private sealed class SavedState
    {
        public int Version { get; set; } = 1;
        public DownloadSettings Settings { get; set; } = new();
        public List<DownloadData> Jobs { get; set; } = [];
    }

    private sealed class ScheduleJob(DownloadEngine engine)
    {
        public Task RunAsync(Guid id, Guid token) => engine.DispatchScheduledAsync(id, token);
    }

    private sealed class ScheduleJobActivator(DownloadEngine engine) : JobActivator
    {
        public override object ActivateJob(Type jobType) => jobType == typeof(ScheduleJob)
            ? new ScheduleJob(engine) : Activator.CreateInstance(jobType) ?? throw new InvalidOperationException();
    }
}
