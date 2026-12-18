using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace DownloadManager.Core;

internal sealed class StoredSettings
{
    public int Id { get; set; } = 1;
    public string DownloadDirectory { get; set; } = "";
    public string TemporaryDirectory { get; set; } = "";
    public int ConnectionsPerDownload { get; set; }
    public int SimultaneousDownloads { get; set; }
    public string Language { get; set; } = "en";
    public AppThemeMode Theme { get; set; } = AppThemeMode.System;
    public string BrowserFileTypes { get; set; } = global::DownloadManager.Core.BrowserFileTypes.Default;
    public bool ScheduledDownloadsSequential { get; set; } = true;
    public int DownloadRetryCount { get; set; } = 1;
    public bool AutoCheckUpdates { get; set; } = true;
    public string AutoUpdateCheckTime { get; set; } = AppUpdater.DefaultCheckTime;
    public bool AutoDownloadUpdates { get; set; }
    public ProxyMode ProxyMode { get; set; }
    public ProxyProtocol ProxyProtocol { get; set; }
    public string ProxyHost { get; set; } = "";
    public int ProxyPort { get; set; }
    public string ProxyUsername { get; set; } = "";
}

internal sealed class StoredDownload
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
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? Error { get; set; }
    public string? Notice { get; set; }
    public DateTimeOffset? ScheduledAt { get; set; }
    public Guid? ScheduleToken { get; set; }
    public Guid? ScheduleId { get; set; }
    public bool IsScheduled { get; set; }
    public string? MediaChoice { get; set; }
    public string? Referrer { get; set; }
    public bool IsAppUpdate { get; set; }
    public string? AppUpdateVersion { get; set; }
    public string? UpdateSha256 { get; set; }
    public string? AudioUrl { get; set; }
    public string? NetworkInterfaces { get; set; }
    public ProxyMode? CustomProxyMode { get; set; }
    public ProxyProtocol? CustomProxyProtocol { get; set; }
    public string? CustomProxyHost { get; set; }
    public int? CustomProxyPort { get; set; }
    public string? CustomProxyUsername { get; set; }
    public List<StoredSegment> Segments { get; set; } = [];
}

internal sealed class StoredSegment
{
    public Guid DownloadId { get; set; }
    public long Start { get; set; }
    public long? End { get; set; }
    public long DownloadedBytes { get; set; }
}

internal sealed class DownloadDbContext(DbContextOptions<DownloadDbContext> options) : DbContext(options)
{
    public DbSet<DownloadSchedule> Schedules => Set<DownloadSchedule>();
    public DbSet<StoredSettings> Settings => Set<StoredSettings>();
    public DbSet<StoredDownload> Downloads => Set<StoredDownload>();
    public DbSet<StoredSegment> Segments => Set<StoredSegment>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<StoredSettings>().HasKey(s => s.Id);
        model.Entity<StoredDownload>().HasKey(d => d.Id);
        model.Entity<StoredSegment>().HasKey(s => new { s.DownloadId, s.Start });
        model.Entity<StoredDownload>().HasMany(d => d.Segments).WithOne()
            .HasForeignKey(s => s.DownloadId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class DownloadDbContextFactory : IDesignTimeDbContextFactory<DownloadDbContext>
{
    public DownloadDbContext CreateDbContext(string[] args) => new(new DbContextOptionsBuilder<DownloadDbContext>()
        .UseSqlite("Data Source=flux-design-time.db").Options);
}
