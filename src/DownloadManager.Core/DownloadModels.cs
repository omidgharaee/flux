namespace DownloadManager.Core;

// Keep the existing numeric values: they are stored in SQLite.
public enum DownloadStatus { Queued, Connecting, Downloading, Pausing, Paused, Completed, Failed, Scheduled, Retrying, ScheduleCancelled }
public enum AppThemeMode { System, Dark, Light }

public sealed record DownloadSettings
{
    public const int MinConnectionsPerDownload = 1;
    public const int MaxConnectionsPerDownload = 32;
    public const int MinSimultaneousDownloads = 1;
    public const int MaxSimultaneousDownloads = 6;
    public const int DefaultSimultaneousDownloads = 3;
    public const int MinDownloadRetryCount = 0;
    public const int MaxDownloadRetryCount = 20;
    public const int DefaultDownloadRetryCount = 1;

    public string DownloadDirectory { get; init; } = "";
    public string TemporaryDirectory { get; init; } = "";
    public int ConnectionsPerDownload { get; init; } = RecommendedConnections();
    public int SimultaneousDownloads { get; init; } = DefaultSimultaneousDownloads;
    public string Language { get; init; } = "en";
    public AppThemeMode Theme { get; init; } = AppThemeMode.System;
    public string BrowserFileTypes { get; init; } = BrowserFileTypesDefaults;
    public bool ScheduledDownloadsSequential { get; init; } = true;
    public int DownloadRetryCount { get; init; } = DefaultDownloadRetryCount;
    public bool AutoCheckUpdates { get; init; } = true;
    public string AutoUpdateCheckTime { get; init; } = AppUpdater.DefaultCheckTime;
    public bool AutoDownloadUpdates { get; init; }
    private const string BrowserFileTypesDefaults = global::DownloadManager.Core.BrowserFileTypes.Default;
    public ProxySettings Proxy { get; init; } = new();

    /// <summary>Selects the optimal parallel connection cap for this machine's hardware.</summary>
    public static int RecommendedConnections() =>
        RecommendedConnectionsFor(Environment.ProcessorCount, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);

    /// <summary>Selects the optimal parallel connection cap for the given CPU and RAM profile.</summary>
    public static int RecommendedConnectionsFor(int processorCount, long totalMemoryBytes)
    {
        const long GiB = 1024L * 1024L * 1024L;
        if (totalMemoryBytes <= 0)
            return processorCount >= 8 ? 32 : processorCount >= 4 ? 16 : 8;
        if (processorCount >= 8 && totalMemoryBytes >= 8L * GiB) return 32;
        if (processorCount >= 4 && totalMemoryBytes >= 4L * GiB) return 16;
        return 8;
    }
}

public sealed record DownloadRequest(string Url, string? FileName = null, int? Connections = null, string? DownloadDirectory = null,
    DateTimeOffset? ScheduledAt = null, ProxySettings? Proxy = null, string? MediaChoice = null,
    IReadOnlyList<string>? NetworkInterfaces = null, string? TemporaryDirectory = null, string? Referrer = null,
    bool IsAppUpdate = false, string? AppUpdateVersion = null, string? UpdateSha256 = null, string? AudioUrl = null, Guid? ScheduleId = null);
public sealed record SegmentSnapshot(long Start, long? End, long DownloadedBytes)
{
    public double Progress => End is { } end ? Math.Clamp(100d * DownloadedBytes / (end - Start + 1), 0, 100) : 0;
}

public sealed record DownloadSnapshot(
    Guid Id, string Url, string FileName, string DestinationPath, DownloadStatus Status,
    long? TotalBytes, long DownloadedBytes, double BytesPerSecond, bool SupportsResume,
    int RequestedConnections, IReadOnlyList<SegmentSnapshot> Segments,
    DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt, string? Error, string? Notice,
    DateTimeOffset? ScheduledAt = null, string? MediaChoice = null,
    IReadOnlyList<string>? NetworkInterfaces = null, string? Referrer = null,
    bool IsAppUpdate = false, string? AppUpdateVersion = null, string? UpdateSha256 = null, Guid? ScheduleId = null, string? ScheduleName = null)
{
    public double Progress => TotalBytes is > 0 ? Math.Clamp(100d * DownloadedBytes / TotalBytes.Value, 0, 100) : Status == DownloadStatus.Completed ? 100 : 0;
    public TimeSpan? Remaining => BytesPerSecond > 0 && TotalBytes is { } total
        ? TimeSpan.FromSeconds(Math.Max(0, total - DownloadedBytes) / BytesPerSecond) : null;
    public bool IsActive => Status is DownloadStatus.Connecting or DownloadStatus.Downloading or DownloadStatus.Pausing or DownloadStatus.Retrying;
}

public sealed record EngineOptions(string StateDirectory, string DefaultDownloadDirectory)
{
    internal Action<SocketsHttpHandler>? ConfigureHttpHandler { get; init; }
    internal Func<string, NetworkBinding?>? ResolveNetworkBinding { get; init; }
    internal bool ForceCrossVolumeMove { get; init; }
    public TimeSpan HeaderTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(45);
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(1);
    // Initial budget for a new profile. The persisted user setting takes precedence.
    public int RetryCount { get; init; } = DownloadSettings.DefaultDownloadRetryCount;
    public int BufferSize { get; init; } = 512 * 1024;
    public long MinimumSegmentSize { get; init; } = 256 * 1024;
}

internal sealed class SegmentData
{
    public long Start { get; set; }
    public long? End { get; set; }
    public long Written;
    // A read/write in flight reserves this byte range so work stealing cannot overlap it.
    internal long ReservedThrough = -1;
    // Transient runtime telemetry for stall/idle watchdog and ETA-aware work stealing (not persisted).
    internal long LastActivityTicks;
    internal long AttemptStartTicks;
    internal long SpeedSampleTicks;
    internal long SpeedSampleBytes;
    internal double SpeedBps;
    internal bool HeadersReceived;
    internal int Attempt;
    internal int StallRescues;
    internal bool StallRescueTriggered;
    internal CancellationTokenSource? ActiveAttemptCts;
    internal RouteSlot? ActiveRoute;
    public long DownloadedBytes { get => Interlocked.Read(ref Written); set => Interlocked.Exchange(ref Written, value); }
    public SegmentData Copy() => new() { Start = Start, End = End, DownloadedBytes = DownloadedBytes };
}

internal sealed class DownloadData
{
    public Guid Id { get; set; }
    public string Url { get; set; } = "";
    public string FileName { get; set; } = "";
    public string Directory { get; set; } = "";
    public string? TempDirectory { get; set; }
    public bool CustomFileName { get; set; }
    public DownloadStatus Status { get; set; }
    public long? TotalBytes { get; set; }
    public bool SupportsRanges { get; set; }
    public string? ETag { get; set; }
    public DateTimeOffset? LastModified { get; set; }
    public int Connections { get; set; }
    public List<SegmentData> Segments { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? Error { get; set; }
    public string? Notice { get; set; }
    public DateTimeOffset? ScheduledAt { get; set; }
    public Guid? ScheduleToken { get; set; }
    public Guid? ScheduleId { get; set; }
    public bool IsScheduled { get; set; }
    public ProxySettings? Proxy { get; set; }
    public string? MediaChoice { get; set; }
    public string? Referrer { get; set; }
    public bool IsAppUpdate { get; set; }
    public string? AppUpdateVersion { get; set; }
    public string? UpdateSha256 { get; set; }
    public string? AudioUrl { get; set; }
    public List<string> NetworkInterfaces { get; set; } = [];

    public long BytesWritten => Segments.Sum(s => s.DownloadedBytes);
    public string FinalPath => Path.Combine(Directory, FileName);
    public string PartialBaseDirectory => Path.Combine(string.IsNullOrWhiteSpace(TempDirectory) ? Directory : TempDirectory, ".flux-partials");
    public string PartialPath => Path.Combine(PartialBaseDirectory, Id.ToString("N") + ".part");
    public string MediaWorkDirectory => Path.Combine(PartialBaseDirectory, Id.ToString("N"));
    public DownloadData Copy() => new()
    {
        Id = Id, Url = Url, FileName = FileName, Directory = Directory, TempDirectory = TempDirectory, CustomFileName = CustomFileName,
        Status = Status, TotalBytes = TotalBytes, SupportsRanges = SupportsRanges, ETag = ETag,
        LastModified = LastModified, Connections = Connections, Segments = Segments.Select(s => s.Copy()).ToList(),
        CreatedAt = CreatedAt, CompletedAt = CompletedAt, Error = Error, Notice = Notice,
        ScheduledAt = ScheduledAt, ScheduleToken = ScheduleToken, IsScheduled = IsScheduled, ScheduleId = ScheduleId, Proxy = Proxy, MediaChoice = MediaChoice,
        Referrer = Referrer, IsAppUpdate = IsAppUpdate, AppUpdateVersion = AppUpdateVersion, UpdateSha256 = UpdateSha256, AudioUrl = AudioUrl, NetworkInterfaces = [.. NetworkInterfaces]
    };
}
