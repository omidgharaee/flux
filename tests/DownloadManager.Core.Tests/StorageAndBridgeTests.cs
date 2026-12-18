using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using DownloadManager.Core;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

internal static class StorageAndBridgeTests
{
    public static async Task RunAsync(string root, Func<string, Func<Task>, Task> test)
    {
        await test("Browser file types filter requests and persist across restart", async () =>
        {
            var options = Options("browser-types");
            var pipeName = "flux-types-" + Guid.NewGuid().ToString("N");
            await using (var engine = new DownloadEngine(options))
            {
                await engine.InitializeAsync();
                Assert(BrowserFileTypes.Matches(engine.Settings.BrowserFileTypes, "ARCHIVE.ZIP", "https://example.com/download"), "Default ZIP was not allowed");
                Assert(!BrowserFileTypes.Matches(engine.Settings.BrowserFileTypes, "page.html", "https://example.com/page.html"), "HTML was allowed by default");
                await engine.UpdateSettingsAsync(engine.Settings with { BrowserFileTypes = ".PDF\u060C zip\nTAR.GZ\u061B pdf" });
                Assert(engine.Settings.BrowserFileTypes == "pdf, zip, tar.gz", "Extensions were not normalized");
                Assert(await BrowserFileTypes.ReadSavedAsync(options.StateDirectory) == "pdf, zip, tar.gz", "Offline allowlist did not use committed SQLite settings");
                Assert(BrowserFileTypes.Matches(engine.Settings.BrowserFileTypes, "archive.TAR.GZ", "https://example.com/download"), "Compound extension did not match");
                Assert(!BrowserFileTypes.Matches(engine.Settings.BrowserFileTypes, "archive.zip.exe", "https://example.com/archive.zip"), "Filename suffix was bypassed");
                Assert(BrowserFileTypes.Matches(engine.Settings.BrowserFileTypes, null, "https://example.com/report.PDF?token=abc"), "URL fallback failed");
                var invalid = false;
                try { await engine.UpdateSettingsAsync(engine.Settings with { BrowserFileTypes = "zip, *.exe" }); } catch (ArgumentException) { invalid = true; }
                Assert(invalid && engine.Settings.BrowserFileTypes == "pdf, zip, tar.gz", "Invalid list changed settings");
                await using var inbox = new BrowserInbox(pipeName, (url, name) => Task.FromResult(BrowserFileTypes.Matches(engine.Settings.BrowserFileTypes, name, url)));
                using var signal = new SemaphoreSlim(0);
                inbox.RequestReceived += () => signal.Release();
                inbox.Start();
                Assert(!await RunHost(pipeName, "https://example.com/movie.mp4", "movie.mp4"), "Unmatched file was accepted");
                Assert(!await signal.WaitAsync(TimeSpan.FromMilliseconds(300)), "Unmatched file opened the download prompt");
                var accepted = RunHost(pipeName, "https://example.com/archive.zip", "archive.zip");
                Assert(await signal.WaitAsync(TimeSpan.FromSeconds(10)), "Matching file did not reach the prompt");
                (inbox.TakeNext() ?? throw new Exception("Matching request missing")).Complete(true);
                Assert(await accepted, "Matching file could not be accepted");
                await engine.UpdateSettingsAsync(engine.Settings with { BrowserFileTypes = "" });
                Assert(!await RunHost(pipeName, "https://example.com/archive.zip", "archive.zip"), "Empty list did not disable detection");
                await engine.UpdateSettingsAsync(engine.Settings with { BrowserFileTypes = "pdf, zip, tar.gz" });
            }
            await using var restored = new DownloadEngine(options);
            await restored.InitializeAsync();
            Assert(restored.Settings.BrowserFileTypes == "pdf, zip, tar.gz", "Browser file types did not survive restart");
        });
        await test("Browser file types migration preserves existing settings", async () =>
        {
            var options = Options("browser-types-upgrade");
            await using (var initial = new DownloadEngine(options))
            {
                await initial.InitializeAsync();
                await initial.UpdateSettingsAsync(initial.Settings with { ConnectionsPerDownload = 7 });
            }
            await using (var connection = new SqliteConnection($"Data Source={Path.Combine(options.StateDirectory, "downloads.db")};Pooling=False"))
            {
                await connection.OpenAsync();
                using var command = connection.CreateCommand();
                command.CommandText = "ALTER TABLE Settings DROP COLUMN BrowserFileTypes; DELETE FROM __EFMigrationsHistory WHERE MigrationId = '20261028150000_AddBrowserFileTypes'";
                await command.ExecuteNonQueryAsync();
            }
            await using var upgraded = new DownloadEngine(options);
            await upgraded.InitializeAsync();
            Assert(upgraded.Settings.ConnectionsPerDownload == 7 && upgraded.Settings.BrowserFileTypes == BrowserFileTypes.Default, "Migration changed settings or failed to populate defaults");
        });
        await test("Language changes localize errors and survive restart", async () =>
        {
            var options = Options("language");
            try
            {
                await using (var engine = new DownloadEngine(options))
                {
                    await engine.InitializeAsync();
                    Assert(engine.Settings.Language == "en", "Default language must be English");
                    var english = DownloadManager.Core.Localization.Messages.Get("InvalidUrl");
                    await engine.UpdateSettingsAsync(engine.Settings with { Language = "fa" });
                    var persian = DownloadManager.Core.Localization.Messages.Get("InvalidUrl");
                    Assert(english != persian && english == "Enter a valid direct HTTP or HTTPS link.", "Resource culture did not change");
                    try { await engine.AddAsync(new("file:///invalid")); throw new Exception("Invalid URL accepted"); }
                    catch (ArgumentException ex) { Assert(ex.Message == persian, "Engine error did not use selected language"); }
                    Assert(DownloadManager.Core.Localization.Messages.TranslateSaved(english) == persian, "Historical message did not change language");
                    DownloadManager.Core.Localization.Messages.SetLanguage("en");
                    var http = DownloadManager.Core.Localization.Messages.Format("HttpError", 404);
                    DownloadManager.Core.Localization.Messages.SetLanguage("fa");
                    Assert(DownloadManager.Core.Localization.Messages.TranslateSaved(http) == DownloadManager.Core.Localization.Messages.Format("HttpError", 404), "Formatted historical error did not translate");
                }
                DownloadManager.Core.Localization.Messages.SetLanguage("en");
                await using var restored = new DownloadEngine(options);
                await restored.InitializeAsync();
                Assert(restored.Settings.Language == "fa" && DownloadManager.Core.Localization.Messages.Culture.Name == "fa", "Language was not restored from SQLite");
                await restored.UpdateSettingsAsync(restored.Settings with { Language = "en" });
                Assert(DownloadManager.Core.Localization.Messages.Culture.Name == "en", "Switching back to English failed");
            }
            finally { DownloadManager.Core.Localization.Messages.SetLanguage("en"); }
        });
        await test("Theme preference persists across restart and rejects invalid values", async () =>
        {
            var options = Options("theme");
            await using (var engine = new DownloadEngine(options))
            {
                await engine.InitializeAsync();
                Assert(engine.Settings.Theme == AppThemeMode.System, "Default theme must follow System");
                await engine.UpdateSettingsAsync(engine.Settings with { Theme = AppThemeMode.Dark });
                try { await engine.UpdateSettingsAsync(engine.Settings with { Theme = (AppThemeMode)99 }); throw new Exception("Invalid theme accepted"); }
                catch (ArgumentException) { }
                Assert(engine.Settings.Theme == AppThemeMode.Dark, "Validation failure mutated theme");
            }
            await using (var restored = new DownloadEngine(options))
            {
                await restored.InitializeAsync();
                Assert(restored.Settings.Theme == AppThemeMode.Dark, "Dark theme was not restored");
                await restored.UpdateSettingsAsync(restored.Settings with { Theme = AppThemeMode.Light });
            }
            await using var light = new DownloadEngine(options);
            await light.InitializeAsync();
            Assert(light.Settings.Theme == AppThemeMode.Light, "Light theme was not restored from SQLite");
        });
        await test("Temporary directory setting validates and persists across restart", async () =>
        {
            var options = Options("temp-dir-settings");
            var customTemp = Path.Combine(root, "temp-custom-root");
            await using (var engine = new DownloadEngine(options))
            {
                await engine.InitializeAsync();
                Assert(engine.Settings.TemporaryDirectory == "", "Default TemporaryDirectory must be empty");
                try { await engine.UpdateSettingsAsync(engine.Settings with { TemporaryDirectory = "relative/temp" }); throw new Exception("Relative temp path accepted"); }
                catch (ArgumentException) { }
                await engine.UpdateSettingsAsync(engine.Settings with { TemporaryDirectory = customTemp });
                Assert(engine.Settings.TemporaryDirectory == Path.GetFullPath(customTemp), "TemporaryDirectory did not normalize");
            }
            await using (var restored = new DownloadEngine(options))
            {
                await restored.InitializeAsync();
                Assert(restored.Settings.TemporaryDirectory == Path.GetFullPath(customTemp), "TemporaryDirectory did not persist");
                await restored.UpdateSettingsAsync(restored.Settings with { TemporaryDirectory = "" });
            }
            await using var cleared = new DownloadEngine(options);
            await cleared.InitializeAsync();
            Assert(cleared.Settings.TemporaryDirectory == "", "Cleared TemporaryDirectory did not persist");
        });
        await test("SQLite pagination filters and counts across pages", async () =>
        {
            var options = Options("pages");
            Directory.CreateDirectory(options.StateDirectory);
            var store = new DownloadStore(options.StateDirectory);
            await store.InitializeAsync();
            var jobs = Enumerable.Range(0, 25).Select(i => new DownloadData
            {
                Id = Guid.NewGuid(), Url = "https://example.com/file", FileName = $"sample{i:00}." + (i % 2 == 0 ? "pdf" : "zip"),
                Directory = options.DefaultDownloadDirectory, Connections = 1, Status = DownloadStatus.Completed,
                CreatedAt = DateTimeOffset.UtcNow.AddMinutes(i)
            }).ToList();
            await store.SaveAsync(new DownloadSettings { DownloadDirectory = options.DefaultDownloadDirectory }, jobs);
            var first = await store.PageAsync("completed", "document", "sample", 1, 5);
            var second = await store.PageAsync("completed", "document", "sample", 2, 5);
            Assert(first.Total == 13 && first.Ids.Count == 5 && second.Ids.Count == 5 && !first.Ids.Intersect(second.Ids).Any(), "Pagination or filtered count failed");
            var all = await store.PageAsync("completed", "document", "sample", 1, 0);
            Assert(all.Ids.Count == 13 && all.Ids[0] == jobs[24].Id, "All or ordering failed");
            var search = await store.PageAsync("all", "all", "sample03", 1, 10);
            Assert(search.Total == 1 && search.Ids.Single() == jobs[3].Id, "Search failed");
        });
        await test("Legacy JSON migrates into relational SQLite tables and preserves the original", async () =>
        {
            var options = Options("legacy");
            Directory.CreateDirectory(options.StateDirectory);
            var id = Guid.NewGuid();
            var json = LegacyJson(options.DefaultDownloadDirectory, id);
            var legacy = Path.Combine(options.StateDirectory, "downloads.json");
            await File.WriteAllTextAsync(legacy, json);
            await using (var engine = new DownloadEngine(options))
            {
                await engine.InitializeAsync();
                var job = engine.GetDownloads().Single();
                Assert(job.Id == id && job.Status == DownloadStatus.Paused && job.DownloadedBytes == 25, "Download or segment was not migrated");
                Assert(engine.Settings.ConnectionsPerDownload == 4 && engine.Settings.Proxy.Mode == ProxyMode.Direct, "Settings were not migrated");
            }
            var backup = Directory.GetFiles(options.StateDirectory, "downloads.json.migrated-*.bak").Single();
            Assert(await File.ReadAllTextAsync(backup) == json && !File.Exists(legacy), "Legacy backup was not preserved");
            await using var connection = new SqliteConnection($"Data Source={Path.Combine(options.StateDirectory, "downloads.db")};Pooling=False");
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT (SELECT COUNT(*) FROM Settings), (SELECT COUNT(*) FROM Downloads), (SELECT COUNT(*) FROM Segments), sqlite_version()";
            await using var reader = await command.ExecuteReaderAsync();
            Assert(await reader.ReadAsync() && reader.GetInt32(0) == 1 && reader.GetInt32(1) == 1 && reader.GetInt32(2) == 1, "Database tables missing data");
            Assert(Version.Parse(reader.GetString(3)) >= new Version(3, 50, 2), "SQLite native library is outdated");
            await reader.DisposeAsync();
            await connection.DisposeAsync();
            await File.WriteAllTextAsync(legacy, "{ invalid old file }");
            await using var restored = new DownloadEngine(options);
            await restored.InitializeAsync();
            Assert(restored.GetDownloads().Single().Id == id, "A later legacy file replaced the database");
        });
        await test("Existing system proxy setting requires a fresh explicit choice once", async () =>
        {
            var options = Options("proxy-upgrade");
            await using (var engine = new DownloadEngine(options))
            {
                await engine.InitializeAsync();
                await engine.UpdateSettingsAsync(engine.Settings with { Proxy = new() { Mode = ProxyMode.System } });
            }
            await using (var connection = new SqliteConnection($"Data Source={Path.Combine(options.StateDirectory, "downloads.db")};Pooling=False"))
            {
                await connection.OpenAsync();
                using var command = connection.CreateCommand();
                command.CommandText = "DELETE FROM __EFMigrationsHistory WHERE MigrationId = '20261027210000_RequireExplicitSystemProxy'";
                await command.ExecuteNonQueryAsync();
            }
            await using (var upgraded = new DownloadEngine(options))
            {
                await upgraded.InitializeAsync();
                Assert(upgraded.Settings.Proxy.Mode == ProxyMode.Direct, "Old system proxy mode remained enabled");
                await upgraded.UpdateSettingsAsync(upgraded.Settings with { Proxy = new() { Mode = ProxyMode.System } });
            }
            await using var restored = new DownloadEngine(options);
            await restored.InitializeAsync();
            Assert(restored.Settings.Proxy.Mode == ProxyMode.System, "Explicit system proxy choice did not survive restart");
        });
        await test("RecommendedConnections detects hardware tiers and allows settings override", async () =>
        {
            const long GiB = 1024L * 1024L * 1024L;
            Assert(DownloadSettings.RecommendedConnectionsFor(2, 2L * GiB) == 8, "Expected 8 connections for low-tier hardware");
            Assert(DownloadSettings.RecommendedConnectionsFor(4, 4L * GiB) == 16, "Expected 16 connections for mid-tier hardware");
            Assert(DownloadSettings.RecommendedConnectionsFor(8, 16L * GiB) == 32, "Expected 32 connections for high-tier hardware");
            Assert(DownloadSettings.RecommendedConnectionsFor(12, 2L * GiB) == 8, "Expected RAM threshold to guard 32 connections");

            var options = Options("recommended-connections");
            await using (var fresh = new DownloadEngine(options))
            {
                await fresh.InitializeAsync();
                Assert(fresh.Settings.ConnectionsPerDownload == DownloadSettings.RecommendedConnections(), "Fresh install did not use system-recommended connection count");
                await fresh.UpdateSettingsAsync(fresh.Settings with { ConnectionsPerDownload = 12 });
            }
            await using var reopened = new DownloadEngine(options);
            await reopened.InitializeAsync();
            Assert(reopened.Settings.ConnectionsPerDownload == 12, "Manual connection override was not preserved across restart");
        });
        await test("Failed migration preserves the original and can be retried", async () =>
        {
            var options = Options("invalid");
            Directory.CreateDirectory(options.StateDirectory);
            var legacy = Path.Combine(options.StateDirectory, "downloads.json");
            await File.WriteAllTextAsync(legacy, "{ broken json");
            await using (var engine = new DownloadEngine(options))
            {
                var failed = false;
                try { await engine.InitializeAsync(); } catch (InvalidDataException) { failed = true; }
                Assert(failed && await File.ReadAllTextAsync(legacy) == "{ broken json", "Invalid legacy file was altered");
            }
            var id = Guid.NewGuid();
            await File.WriteAllTextAsync(legacy, LegacyJson(options.DefaultDownloadDirectory, id));
            await using var retry = new DownloadEngine(options);
            await retry.InitializeAsync();
            Assert(retry.GetDownloads().Single().Id == id, "Retry did not migrate the repaired legacy file");
        });
        await test("Long duplicate names and existing numbered files survive restart", async () =>
        {
            var opts = Options("long-names");
            var name = new string('a', 176) + ".zip";
            await using (var engine = new DownloadEngine(opts))
            {
                var request = new DownloadRequest("https://example.org/file", name, ScheduledAt: DateTimeOffset.UtcNow.AddDays(1));
                await engine.AddAsync(request);
                await engine.AddAsync(request);
                Assert(engine.GetDownloads().All(j => j.FileName.Length <= 180), "Suffix exceeded filename limit");
            }
            var store = new DownloadStore(opts.StateDirectory);
            var jobs = (await store.LoadAsync())!.Value.Jobs;
            Assert(jobs.Count == 2 && jobs[0].FileName != jobs[1].FileName, "Duplicate not resolved");
            jobs[0].FileName = new string('a', 176) + " (1).zip";
            jobs[0].Status = DownloadStatus.Completed;
            await File.WriteAllTextAsync(jobs[0].FinalPath, "old");
            jobs[1].Status = DownloadStatus.Downloading;
            jobs[1].IsScheduled = false;
            jobs[1].ScheduledAt = null;
            await store.SaveDeltaAsync(null, jobs, []);
            await using var restored = new DownloadEngine(opts);
            await restored.InitializeAsync();
            Assert(File.Exists(restored.GetDownloads().Single(j => j.Status == DownloadStatus.Completed).DestinationPath), "Lost original file");
            Assert((await restored.GetPageAsync("paused", "all", "", 1, 10)).Total == 1 &&
                   (await restored.GetPageAsync("active", "all", "", 1, 10)).Total == 0, "Stale status after crash");
        });
        await test("Settings commit failure is visible and can be retried", async () =>
        {
            var opts = Options("settings-commit");
            await using var engine = new DownloadEngine(opts);
            await engine.InitializeAsync();
            await using var db = new SqliteConnection($"Data Source={Path.Combine(opts.StateDirectory, "downloads.db")};Pooling=False");
            await db.OpenAsync();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "CREATE TRIGGER no_settings BEFORE DELETE ON Settings BEGIN SELECT RAISE(ABORT,'disk error'); END";
            await cmd.ExecuteNonQueryAsync();
            var change = engine.Settings with { Language = "fa" };
            var failed = false;
            try { await engine.UpdateSettingsAsync(change); } catch (IOException) { failed = true; }
            Assert(failed && engine.Settings.Language == "en", "Failed settings published");
            cmd.CommandText = "DROP TRIGGER no_settings";
            await cmd.ExecuteNonQueryAsync();
            await engine.UpdateSettingsAsync(change);
            Assert(engine.Settings.Language == "fa", "Retry failed");
        });
        await test("A failed SQLite checkpoint rolls back the entire transaction", async () =>
        {
            var options = Options("rollback");
            Directory.CreateDirectory(options.StateDirectory);
            var store = new DownloadStore(options.StateDirectory);
            await store.InitializeAsync();
            var settings = new DownloadSettings { DownloadDirectory = options.DefaultDownloadDirectory };
            var job = new DownloadData { Id = Guid.NewGuid(), Url = "https://example.com/file", FileName = "file.bin", Directory = options.DefaultDownloadDirectory, Connections = 2 };
            await store.SaveAsync(settings, [job]);
            var broken = job.Copy();
            broken.Segments = [new() { Start = 0, End = 10 }, new() { Start = 0, End = 10 }];
            var failed = false;
            try { await store.SaveAsync(settings with { ConnectionsPerDownload = 5 }, [broken]); }
            catch (Exception ex) when (ex is InvalidOperationException or DbUpdateException or SqliteException) { failed = true; }
            var loaded = await store.LoadAsync();
            Assert(failed && loaded?.Settings.ConnectionsPerDownload == settings.ConnectionsPerDownload && loaded?.Jobs.Single().Id == job.Id, "Failed checkpoint changed existing data");
        });
        await test("Browser bridge passes accepted and rejected downloads over a user-only pipe", async () =>
        {
            var pipeName = "flux-test-" + Guid.NewGuid().ToString("N");
            await using var inbox = new BrowserInbox(pipeName);
            using var signal = new SemaphoreSlim(0);
            inbox.RequestReceived += () => signal.Release();
            inbox.Start();
            var accepted = RunHost(pipeName, "https://example.com/file.zip", @"C:\unsafe\file.zip");
            Assert(await signal.WaitAsync(TimeSpan.FromSeconds(10)), "No incoming browser request");
            var request = inbox.TakeNext() ?? throw new Exception("No request in inbox");
            Assert(request.Url == "https://example.com/file.zip" && request.FileName == "file.zip", "Browser payload was not sanitized");
            request.Complete(true);
            Assert(await accepted, "Accepted browser download was not acknowledged");
            var rejected = RunHost(pipeName, "https://example.com/other.zip", "other.zip");
            Assert(await signal.WaitAsync(TimeSpan.FromSeconds(10)), "No second browser request");
            var next = inbox.TakeNext() ?? throw new Exception("No second request in inbox");
            next.Complete(false);
            Assert(!await rejected, "Rejected browser download was accepted");
            Assert(!await RunHost(pipeName, "file:///etc/passwd", "bad"), "Unsupported browser URL was accepted");
        });
        await test("Browser selections reject unsafe URLs and preserve distinct URLs", async () =>
        {
            var pipe = "flux-selection-" + Guid.NewGuid().ToString("N");
            await using var inbox = new BrowserInbox(pipe, allowDownload: (_, _) => Task.FromResult(false));
            inbox.Start();
            var urls = new[] { "https://example.org/get?x=1&b=3", "https://example.org/A.zip" };
            using var result = await RunHostPayload(pipe, new { action = "openBatch", links = urls.Append(urls[0]) });
            Assert(result.RootElement.GetProperty("accepted").GetBoolean(), "Selection not acknowledged");
            var batch = inbox.TakeNext();
            Assert(batch?.Links?.SequenceEqual(urls) == true && !batch.IsExpired, "Missing selection");
            batch!.Complete(true);
            using var bad = await RunHostPayload(pipe, new { action = "openBatch", links = urls.Append("file:///bad") });
            Assert(!bad.RootElement.GetProperty("accepted").GetBoolean() && inbox.TakeNext() == null, "Unsafe link accepted");
        });
        await test("Browser bridge probes media qualities and hands off openMedia payloads", async () =>
        {
            var pipeName = "flux-media-" + Guid.NewGuid().ToString("N");
            YouTubeSeed? seenSeed = null;
            await using var inbox = new BrowserInbox(
                pipeName,
                probeMedia: (req, _) =>
                {
                    seenSeed = req.Seed;
                    return Task.FromResult(new MediaProbeResult(
                        true,
                        "Probed Title",
                        req.Url,
                        [new("hls:1080", "1080p · MP4", null, req.Url, ".mp4"), new("mp3", "MP3 · Audio only", null, req.Url, ".mp3")]));
                });
            using var signal = new SemaphoreSlim(0);
            inbox.RequestReceived += () => signal.Release();
            inbox.Start();

            using var probeResp = await RunHostPayload(pipeName, new
            {
                action = "probeMedia",
                url = "https://www.youtube.com/watch?v=BaW_jenozKc",
                pageUrl = "https://www.youtube.com/watch?v=BaW_jenozKc",
                title = "Probed Title",
                referrer = "https://www.youtube.com/watch?v=BaW_jenozKc",
                candidates = new[] { new { url = "https://www.youtube.com/watch?v=BaW_jenozKc" } },
                seed = new
                {
                    videoId = "BaW_jenozKc",
                    title = "Probed Title",
                    status = "OK",
                    jsUrl = "/s/player/fixture/base.js",
                    formats = new[] { new { itag = 18, mimeType = "video/mp4", url = "https://fixture.googlevideo.com/videoplayback?itag=18", height = 360, bitrate = 500000L } }
                }
            });
            var probeRoot = probeResp.RootElement;
            Assert(probeRoot.GetProperty("accepted").GetBoolean() && probeRoot.GetProperty("ok").GetBoolean(), "probeMedia was not accepted");
            Assert(probeRoot.GetProperty("title").GetString() == "Probed Title", "probeMedia title mismatch");
            Assert(probeRoot.GetProperty("choices").GetArrayLength() == 2, "probeMedia choices mismatch");
            Assert(seenSeed?.VideoId == "BaW_jenozKc" && seenSeed.JsUrl == "/s/player/fixture/base.js" && seenSeed.Formats?.Count == 1, "BrowserBridge did not forward YouTubeSeed");

            var openTask = RunHostPayload(pipeName, new
            {
                action = "openMedia",
                url = "https://video.example/master.m3u8",
                filename = @"..\unsafe\Probed Title.mp3",
                referrer = "https://video.example/watch",
                mediaChoice = "mp3",
                mediaTitle = "Probed Title",
                choices = new[]
                {
                    new { id = "hls:1080", label = "1080p · MP4", size = (long?)null, url = "https://video.example/master.m3u8", fileExtension = ".mp4" },
                    new { id = "mp3", label = "MP3 · Audio only", size = (long?)null, url = "https://video.example/master.m3u8", fileExtension = ".mp3" }
                }
            });
            Assert(await signal.WaitAsync(TimeSpan.FromSeconds(10)), "No incoming openMedia request");
            var openReq = inbox.TakeNext() ?? throw new Exception("No openMedia request in inbox");
            Assert(openReq.Action == "openMedia" && openReq.MediaChoice == "mp3" && openReq.Referrer == "https://video.example/watch", "openMedia fields lost");
            Assert(openReq.FileName == "Probed Title.mp3" && openReq.MediaDetails?.Choices.Count == 2, "openMedia details/sanitization failed");
            openReq.Complete(true);
            using var openResp = await openTask;
            Assert(openResp.RootElement.GetProperty("accepted").GetBoolean(), "openMedia was not acknowledged");
        });

        EngineOptions Options(string name) => new(Path.Combine(root, "storage-" + name, "state"), Path.Combine(root, "storage-" + name, "files"));
    }

    private static string LegacyJson(string directory, Guid id) => JsonSerializer.Serialize(new
    {
        Version = 1,
        Settings = new { DownloadDirectory = directory, ConnectionsPerDownload = 4, SimultaneousDownloads = 2,
            Proxy = new { Mode = "Direct", Protocol = "Http", Host = "", Port = 8080, Username = "" } },
        Jobs = new[] { new { Id = id, Url = "https://example.com/archive.zip", FileName = "archive.zip", Directory = directory,
            CustomFileName = false, Status = "Downloading", TotalBytes = 100, SupportsRanges = true, ETag = "\"test\"",
            Connections = 4, CreatedAt = DateTimeOffset.UtcNow, Segments = new[] { new { Start = 0, End = 99, DownloadedBytes = 25 } } } }
    });
    private static void Assert(bool ok, string message) { if (!ok) throw new Exception(message); }
    private static async Task<bool> RunHost(string pipe, string url, string name)
    {
        using var response = await RunHostPayload(pipe, new { url, filename = name });
        return response.RootElement.GetProperty("accepted").GetBoolean();
    }

    private static async Task<JsonDocument> RunHostPayload(string pipe, object request)
    {
        var projectRoot = Directory.GetCurrentDirectory();
        var host = Path.Combine(projectRoot, "src", "DownloadManager.BrowserBridge", "bin", "Release", "net10.0-windows10.0.19041.0", "win-x64", "DownloadManager.BrowserBridge.exe");
        using var process = Process.Start(new ProcessStartInfo(host)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            CreateNoWindow = true, ArgumentList = { "--test-pipe", pipe }
        }) ?? throw new Exception("Could not start browser bridge");
        var payload = JsonSerializer.SerializeToUtf8Bytes(request);
        var prefix = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(prefix, payload.Length);
        await process.StandardInput.BaseStream.WriteAsync(prefix);
        await process.StandardInput.BaseStream.WriteAsync(payload);
        await process.StandardInput.BaseStream.FlushAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await process.StandardOutput.BaseStream.ReadExactlyAsync(prefix, timeout.Token);
        var length = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        if (length is <= 0 or > 131_072) throw new Exception("Invalid native message size");
        var data = new byte[length];
        await process.StandardOutput.BaseStream.ReadExactlyAsync(data, timeout.Token);
        await process.WaitForExitAsync(timeout.Token);
        return JsonDocument.Parse(data);
    }
}
