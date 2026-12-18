using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace DownloadManager.Core;

internal sealed class DownloadStore(string directory)
{
    private readonly string _connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = Path.Combine(directory, "downloads.db"), Mode = SqliteOpenMode.ReadWriteCreate,
        Cache = SqliteCacheMode.Private, DefaultTimeout = 10, ForeignKeys = true, Pooling = false
    }.ToString();

    private DownloadDbContext Open() => new(new DbContextOptionsBuilder<DownloadDbContext>().UseSqlite(_connectionString).Options);

    public async Task<(List<Guid> Ids, int Total)> PageAsync(string filter, string kind, string search, int page, int size)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        var extensions = kind switch
        {
            "box" => ".zip,.rar,.7z,.gz,.tar,.bz2,.xz,.tgz,.iso",
            "document" => ".pdf,.doc,.docx,.xls,.xlsx,.ppt,.pptx,.txt,.rtf,.odt,.ods,.odp,.csv,.epub",
            "video" => ".mp4,.mkv,.mov,.webm,.avi,.wmv,.m4v,.mpeg,.mpg",
            "music" => ".mp3,.flac,.wav,.ogg,.m4a,.aac,.opus,.wma",
            "program" => ".exe,.msi,.msix,.appx,.apk,.dmg,.deb,.rpm",
            "image" => ".jpg,.jpeg,.png,.gif,.bmp,.svg,.webp,.tif,.tiff",
            _ => ""
        };
        const string allExtensions = ".zip,.rar,.7z,.gz,.tar,.bz2,.xz,.tgz,.iso,.pdf,.doc,.docx,.xls,.xlsx,.ppt,.pptx,.txt,.rtf,.odt,.ods,.odp,.csv,.epub,.mp4,.mkv,.mov,.webm,.avi,.wmv,.m4v,.mpeg,.mpg,.mp3,.flac,.wav,.ogg,.m4a,.aac,.opus,.wma,.exe,.msi,.msix,.appx,.apk,.dmg,.deb,.rpm,.jpg,.jpeg,.png,.gif,.bmp,.svg,.webp,.tif,.tiff";
        if (kind == "other") extensions = allExtensions;
        var clauses = new List<string>();
        var statuses = filter switch { "active" => "0,1,2,3,8", "scheduled" => "7", "paused" => "4", "completed" => "5", "failed" => "6", _ => "" };
        if (statuses.Length > 0) clauses.Add($"Status IN ({statuses})");
        if (!string.IsNullOrWhiteSpace(search)) { clauses.Add("instr(lower(FileName), lower($search)) > 0"); command.Parameters.AddWithValue("$search", search.Trim()); }
        if (extensions.Length > 0)
        {
            var tests = extensions.Split(',').Select((e, i) => { var key = "$ext" + i; command.Parameters.AddWithValue(key, e); return $"substr(lower(FileName), -length({key})) = {key}"; });
            clauses.Add((kind == "other" ? "NOT " : "") + "(" + string.Join(" OR ", tests) + ")");
        }
        var where = clauses.Count == 0 ? "" : " WHERE " + string.Join(" AND ", clauses);
        command.CommandText = "SELECT COUNT(*) FROM Downloads" + where;
        var total = Convert.ToInt32(await command.ExecuteScalarAsync());
        command.CommandText = "SELECT Id FROM Downloads" + where + " ORDER BY CreatedAt DESC, Id DESC" + (size > 0 ? " LIMIT $limit OFFSET $offset" : "");
        if (size > 0) { command.Parameters.AddWithValue("$limit", size); command.Parameters.AddWithValue("$offset", (long)(page - 1) * size); }
        var ids = new List<Guid>();
        await using (var reader = await command.ExecuteReaderAsync()) while (await reader.ReadAsync()) ids.Add(Guid.Parse(reader.GetString(0)));
        await transaction.CommitAsync();
        return (ids, total);
    }

    public async Task InitializeAsync()
    {
        await using var db = Open();
        await db.Database.MigrateAsync();
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;");
    }

    public async Task<(DownloadSettings Settings, List<DownloadData> Jobs)?> LoadAsync()
    {
        await using var db = Open();
        var settings = await db.Settings.AsNoTracking().SingleOrDefaultAsync(s => s.Id == 1);
        if (settings == null)
        {
            if (await db.Downloads.AnyAsync() || await db.Segments.AnyAsync())
                throw new InvalidDataException(Localization.Messages.Get("MissingSettings"));
            return null;
        }
        var jobs = await db.Downloads.AsNoTracking().Include(d => d.Segments).ToListAsync();
        return (new DownloadSettings
        {
            DownloadDirectory = settings.DownloadDirectory, TemporaryDirectory = settings.TemporaryDirectory, ConnectionsPerDownload = settings.ConnectionsPerDownload,
            SimultaneousDownloads = settings.SimultaneousDownloads, Language = settings.Language, Theme = settings.Theme, BrowserFileTypes = settings.BrowserFileTypes, ScheduledDownloadsSequential = settings.ScheduledDownloadsSequential, DownloadRetryCount = settings.DownloadRetryCount,
            AutoCheckUpdates = settings.AutoCheckUpdates,
            AutoUpdateCheckTime = AppUpdater.TryNormalizeCheckTime(settings.AutoUpdateCheckTime, out var checkTime) ? checkTime : AppUpdater.DefaultCheckTime,
            AutoDownloadUpdates = settings.AutoDownloadUpdates,
            Proxy = new() { Mode = settings.ProxyMode, Protocol = settings.ProxyProtocol, Host = settings.ProxyHost, Port = settings.ProxyPort, Username = settings.ProxyUsername }
        }, jobs.Select(j => new DownloadData
        {
            Id = j.Id, Url = j.Url, FileName = j.FileName, Directory = j.Directory, TempDirectory = j.TempDirectory, CustomFileName = j.CustomFileName,
            Status = j.Status, TotalBytes = j.TotalBytes, SupportsRanges = j.SupportsRanges, ETag = j.ETag,
            LastModified = j.LastModified, Connections = j.Connections, CreatedAt = j.CreatedAt,
            CompletedAt = j.CompletedAt, Error = j.Error, Notice = j.Notice, ScheduledAt = j.ScheduledAt, ScheduleToken = j.ScheduleToken, IsScheduled = j.IsScheduled, ScheduleId = j.ScheduleId,
            MediaChoice = j.MediaChoice, Referrer = j.Referrer, IsAppUpdate = j.IsAppUpdate, AppUpdateVersion = j.AppUpdateVersion, UpdateSha256 = j.UpdateSha256, AudioUrl = j.AudioUrl,
            NetworkInterfaces = DeserializeInterfaces(j.NetworkInterfaces),
            Proxy = j.CustomProxyMode == null ? null : new ProxySettings { Mode = j.CustomProxyMode.Value, Protocol = j.CustomProxyProtocol ?? ProxyProtocol.Http, Host = j.CustomProxyHost ?? "", Port = j.CustomProxyPort ?? 8080, Username = j.CustomProxyUsername ?? "" },
            Segments = j.Segments.OrderBy(s => s.Start).Select(s => new SegmentData
                { Start = s.Start, End = s.End, DownloadedBytes = s.DownloadedBytes }).ToList()
        }).ToList());
    }

    public async Task<List<DownloadSchedule>> LoadSchedulesAsync()
    {
        await using var db = Open();
        return await db.Schedules.AsNoTracking().OrderBy(s => s.Name).ToListAsync();
    }

    public async Task SaveAsync(DownloadSettings settings, List<DownloadData> jobs)
    {
        await using var db = Open();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Segments.ExecuteDeleteAsync();
        await db.Downloads.ExecuteDeleteAsync();
        await db.Settings.ExecuteDeleteAsync();
        db.Settings.Add(ToStoredSettings(settings));
        db.Downloads.AddRange(jobs.Select(ToStoredDownload));
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    public async Task SaveDeltaAsync(DownloadSettings? settings, IReadOnlyList<DownloadData> updatedJobs, IReadOnlyList<Guid> removedJobIds, IReadOnlyList<DownloadSchedule>? schedules = null)
    {
        await using var db = Open();
        await db.Database.ExecuteSqlRawAsync("PRAGMA synchronous=NORMAL;");
        await using var transaction = await db.Database.BeginTransactionAsync();
        if (settings != null)
        {
            await db.Settings.ExecuteDeleteAsync();
            db.Settings.Add(ToStoredSettings(settings));
        }
        if (schedules != null)
        {
            await db.Schedules.ExecuteDeleteAsync();
            db.Schedules.AddRange(schedules);
        }
        var deleteIds = removedJobIds.Concat(updatedJobs.Select(j => j.Id)).Distinct().ToArray();
        if (deleteIds.Length > 0)
            await db.Downloads.Where(d => deleteIds.Contains(d.Id)).ExecuteDeleteAsync();
        if (updatedJobs.Count > 0)
            db.Downloads.AddRange(updatedJobs.Select(ToStoredDownload));
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    private static StoredSettings ToStoredSettings(DownloadSettings settings) => new()
    {
        Id = 1, DownloadDirectory = settings.DownloadDirectory, TemporaryDirectory = settings.TemporaryDirectory, ConnectionsPerDownload = settings.ConnectionsPerDownload,
        SimultaneousDownloads = settings.SimultaneousDownloads, Language = settings.Language, Theme = settings.Theme, BrowserFileTypes = settings.BrowserFileTypes,
        ScheduledDownloadsSequential = settings.ScheduledDownloadsSequential, DownloadRetryCount = settings.DownloadRetryCount,
        AutoCheckUpdates = settings.AutoCheckUpdates, AutoUpdateCheckTime = settings.AutoUpdateCheckTime, AutoDownloadUpdates = settings.AutoDownloadUpdates,
        ProxyMode = settings.Proxy.Mode, ProxyProtocol = settings.Proxy.Protocol, ProxyHost = settings.Proxy.Host,
        ProxyPort = settings.Proxy.Port, ProxyUsername = settings.Proxy.Username
    };

    private static StoredDownload ToStoredDownload(DownloadData j) => new()
    {
        Id = j.Id, Url = j.Url, FileName = j.FileName, Directory = j.Directory, TempDirectory = j.TempDirectory, CustomFileName = j.CustomFileName,
        Status = j.Status, TotalBytes = j.TotalBytes, SupportsRanges = j.SupportsRanges, ETag = j.ETag,
        LastModified = j.LastModified, Connections = j.Connections, CreatedAt = j.CreatedAt,
        CompletedAt = j.CompletedAt, Error = j.Error, Notice = j.Notice, ScheduledAt = j.ScheduledAt, ScheduleToken = j.ScheduleToken,
        IsScheduled = j.IsScheduled, ScheduleId = j.ScheduleId, MediaChoice = j.MediaChoice, Referrer = j.Referrer,
        IsAppUpdate = j.IsAppUpdate, AppUpdateVersion = j.AppUpdateVersion, UpdateSha256 = j.UpdateSha256, AudioUrl = j.AudioUrl,
        NetworkInterfaces = j.NetworkInterfaces.Count == 0 ? null : JsonSerializer.Serialize(j.NetworkInterfaces),
        CustomProxyMode = j.Proxy?.Mode, CustomProxyProtocol = j.Proxy?.Protocol, CustomProxyHost = j.Proxy?.Host,
        CustomProxyPort = j.Proxy?.Port, CustomProxyUsername = j.Proxy?.Username,
        Segments = j.Segments.Select(s => new StoredSegment { DownloadId = j.Id, Start = s.Start, End = s.End, DownloadedBytes = s.DownloadedBytes }).ToList()
    };

    private static List<string> DeserializeInterfaces(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            var items = JsonSerializer.Deserialize<string[]>(json);
            return items == null ? [] : NetworkAdapters.NormalizeSelection(items).ToList();
        }
        catch (JsonException) { return []; }
    }
}
