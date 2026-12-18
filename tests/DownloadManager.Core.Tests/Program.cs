using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using DownloadManager.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;

// Executable integration suite: real HTTP, real parallel file I/O, no external test dependencies.
await using var fixture = await Fixture.StartAsync();
if (args.Contains("--serve"))
{
    Console.WriteLine("UI_FIXTURE_URL=" + fixture.Url("demo"));
    await fixture.WaitForShutdownAsync();
    return 0;
}
var root = Path.Combine(Path.GetTempPath(), "Flux.Tests." + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var failures = new List<string>();
var passed = 0;
try
{
    if (args.Contains("--perf-only"))
    {
        await PerformanceAndStabilityTests.RunAsync(root, Test);
        return failures.Count == 0 ? 0 : 1;
    }
    if (args.Contains("--youtube-only"))
    {
        await YouTubeTests.RunAsync(root, Test);
        await YouTubeHlsTests.RunAsync(root, Test);
        return failures.Count == 0 ? 0 : 1;
    }
    if (args.Contains("--youtube-smoke"))
    {
        await Test("YouTube metadata and MP3 conversion", async () =>
        {
            var url = args.FirstOrDefault(a => a.StartsWith("--youtube-url=", StringComparison.Ordinal))?.Split('=', 2)[1] ?? "https://www.youtube.com/watch?v=jNQXAC9IVRw";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            var proxy = args.Contains("--socks-test") ? new ProxySettings { Mode = ProxyMode.Manual, Protocol = ProxyProtocol.Socks5, Host = "127.0.0.1", Port = 10809 } : new ProxySettings();
            var details = await YouTubeMedia.InspectAsync(url, proxy, timeout.Token);
            Console.WriteLine($"YouTube metadata: {details.Choices.Count} formats, MP3 available; proxy={proxy.Protocol}/{proxy.Mode}");
            if (args.Contains("--youtube-stream-diagnostics"))
            {
                var transport = new DownloadTransport(proxy, Options("diagnostic"));
                try
                {
                    var manifest = await new YouTubeExtractor(transport.Client).ExtractAsync(url, timeout.Token);
                    foreach (var selection in new[] { "mp3", "720" })
                    {
                        var stream = YouTubeExtractor.Select(manifest, selection).Video;
                        if (stream.Hls)
                        {
                            using var playlistRequest = YouTubeExtractor.Request(HttpMethod.Get, stream.Url);
                            using var playlistResponse = await transport.Client.SendAsync(playlistRequest, timeout.Token);
                            playlistResponse.EnsureSuccessStatusCode();
                            var playlist = YouTubeHls.ParseMedia(await playlistResponse.Content.ReadAsStringAsync(timeout.Token), stream.Url);
                            Console.WriteLine($"HLS {selection}: {playlist.Segments.Count} segments, {playlist.Segments.Sum(s => s.Duration):F2} seconds");
                            foreach (var resource in new[] { playlist.Segments.First().Media, playlist.Segments.Last().Media })
                            {
                                using var request = YouTubeExtractor.Request(HttpMethod.Get, resource.Url);
                                if (resource.Offset != null) request.Headers.Range = new(resource.Offset, resource.Offset + resource.Length - 1);
                                using var response = await transport.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                                Console.WriteLine($"HLS {selection} boundary segment: {(int)response.StatusCode}");
                                response.EnsureSuccessStatusCode();
                            }
                            continue;
                        }
                        var resolved = YouTubeExtractor.Resolve(stream, manifest.PlayerSource, timeout.Token);
                        var query = YouTubeExtractor.Query(new Uri(resolved).Query);
                        Console.WriteLine($"Stream {stream.Itag}: client={query.GetValueOrDefault("c")}, n={query.ContainsKey("n")}, cipher={stream.Cipher != null}, keys={string.Join(',', query.Keys)}");
                        foreach (var agent in new[] { YouTubeExtractor.UserAgent, "com.google.android.apps.youtube.vr.oculus/1.65.10 (Linux; U; Android 12L; en_US; Quest 3)" })
                        {
                            using var request = YouTubeExtractor.Request(HttpMethod.Get, resolved);
                            request.Headers.UserAgent.Clear(); request.Headers.UserAgent.ParseAdd(agent);
                            request.Headers.Range = new(0, 0);
                            using var response = await transport.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                            Console.WriteLine($"Stream {stream.Itag} probe ({(agent == YouTubeExtractor.UserAgent ? "web" : "vr")}): {(int)response.StatusCode}");
                        }
                        foreach (var end in new[] { 65535L, Math.Min(stream.Length!.Value - 1, 4 * 1024 * 1024 - 1) })
                        {
                            using var request = YouTubeExtractor.Request(HttpMethod.Get, resolved);
                            request.Headers.Range = new(0, end);
                            using var response = await transport.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                            Console.WriteLine($"Stream {stream.Itag} range 0-{end}: {(int)response.StatusCode}");
                        }
                        foreach (var offset in new[] { 0L, 983040L })
                        {
                            var values = YouTubeExtractor.Query(new Uri(resolved).Query);
                            values["range"] = $"{offset}-{offset + 65535}";
                            using var request = YouTubeExtractor.Request(HttpMethod.Get, YouTubeExtractor.WithQuery(new Uri(resolved), values));
                            using var response = await transport.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                            Console.WriteLine($"Stream {stream.Itag} query range {offset}: {(int)response.StatusCode}, bytes={response.Content.Headers.ContentLength}, range={response.Content.Headers.ContentRange}");
                        }
                    }
                }
                finally { transport.Release(); }
                return;
            }
            Assert(details.Choices.Any(c => c.Id == "mp3"), "MP3 choice missing");
            var options = Options("youtube-smoke");
            var keep = args.FirstOrDefault(a => a.StartsWith("--keep-media=", StringComparison.Ordinal))?.Split('=', 2)[1];
            if (keep != null) options = options with { DefaultDownloadDirectory = Path.GetFullPath(keep) };
            await using var engine = new DownloadEngine(options);
            async Task<DownloadSnapshot> MediaFinish(Guid jobId)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
                var nextReport = DateTime.UtcNow;
                while (true)
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    var item = Get(engine, jobId);
                    if (item.Status == DownloadStatus.Completed) { if (keep != null) Console.WriteLine("OUTPUT=" + item.DestinationPath); return item; }
                    if (item.Status == DownloadStatus.Failed) throw new Exception(item.Error);
                    if (DateTime.UtcNow >= nextReport) { Console.WriteLine($"Media: {item.Status}, {item.DownloadedBytes} / {item.TotalBytes} bytes"); nextReport = DateTime.UtcNow.AddSeconds(10); }
                    await Task.Delay(100, timeout.Token);
                }
            }
            if (!args.Contains("--video-only"))
            {
                var id = await engine.AddAsync(new(url, details.Title + ".mp3", Proxy: proxy, MediaChoice: "mp3"));
                var finished = await MediaFinish(id);
                Assert(Path.GetExtension(finished.DestinationPath) == ".mp3" && new FileInfo(finished.DestinationPath).Length > 0, "MP3 output is missing");
            }
            var quality = details.Choices.Where(c => int.TryParse(c.Id, out var height) && height <= 720).FirstOrDefault()?.Id ?? "best";
            var videoId = await engine.AddAsync(new(url, details.Title + ".mkv", Proxy: proxy, MediaChoice: quality));
            var video = await MediaFinish(videoId);
            Assert(Path.GetExtension(video.DestinationPath) == ".mkv" && new FileInfo(video.DestinationPath).Length > 0, "Merged video output is missing");
        });
        return failures.Count == 0 ? 0 : 1;
    }
    if (!args.Contains("--proxy-only") && !args.Contains("--storage-only"))
    {
    await Test("Full responses use actual lengths and read chunked transfers through EOF", async () =>
    {
        await using var engine = NewEngine("changed-size");
        foreach (var mode in new[] { "changed-size", "zero-probe", "changed-known" })
        {
            var done = await Finish(engine, await engine.AddAsync(new(fixture.Url(mode))));
            AssertHash(done, fixture.Bytes);
            Assert(done.TotalBytes == fixture.Bytes.Length, "Used stale probe size");
        }
    });
    await Test("Zero retries disables probe and segment retries and stalled probe bodies time out", async () =>
    {
        await using var engine = new DownloadEngine(Options("no-retry") with { IdleTimeout = TimeSpan.FromMilliseconds(400) });
        await engine.InitializeAsync();
        await engine.UpdateSettingsAsync(engine.Settings with { DownloadRetryCount = 0 });
        foreach (var mode in new[] { "probe500", "segment500", "stalled-probe" })
        {
            var id = await engine.AddAsync(new(fixture.Url(mode), Connections: 1));
            var job = await WaitFor(engine, id, d => d.Status == DownloadStatus.Failed).WaitAsync(TimeSpan.FromSeconds(6));
            Assert(!File.Exists(job.DestinationPath), "Published a failed download");
            Assert(fixture.Requests.Count(r => r.Mode == mode) == (mode == "segment500" ? 2 : 1), "Retried " + mode);
        }
    });
    await Test("Pause all during completion preserves the final state", async () =>
    {
        await using var engine = NewEngine("completion-race");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        engine.DownloadCompleted += _ => { entered.TrySetResult(); release.Wait(TimeSpan.FromSeconds(10)); };
        var id = await engine.AddAsync(new(fixture.Url("empty")));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var pause = engine.PauseAllAsync();
        release.Set();
        await pause;
        Assert(Get(engine, id).Status == DownloadStatus.Completed, "Completed file stuck in Pausing");
    });
    await Test("Batch links keep URL path case and balanced punctuation", () =>
    {
        string[] urls = ["https://example.org/File.zip", "https://example.org/file.zip", "https://example.org/a?q=(a)"];
        Assert(BatchUrls.Extract(string.Join('\n', urls.Append(urls[0]))).SequenceEqual(urls), "Batch links corrupted");
        return Task.CompletedTask;
    });
    await Test("Size, media probe and redownload use the custom proxy", async () =>
    {
        await using var proxy = new LocalTestProxy(ProxyProtocol.Http);
        await using var engine = NewEngine("proxy-reuse");
        var url = fixture.Url("range");
        await engine.GetRemoteSizeAsync(url, proxy: proxy.Settings);
        Assert(proxy.Requests == 1, "Size bypassed proxy");
        await engine.ProbeBrowserMediaAsync(new(url, Candidates: [new(url, MimeType: "video/mp4")]), proxy: proxy.Settings);
        Assert(proxy.Requests > 1, "Media probe bypassed proxy");
        var first = await Finish(engine, await engine.AddAsync(new(url, Connections: 1, Proxy: proxy.Settings)));
        var count = proxy.Requests;
        AssertHash(await Finish(engine, await engine.RedownloadAsync(first.Id)), fixture.Bytes);
        Assert(proxy.Requests >= count + 2, "Redownload bypassed proxy");
    });
    await Test("Parallel ranges produce an exact SHA-256 match", async () =>
    {
        await using var engine = NewEngine("ranges");
        var completion = new TaskCompletionSource<DownloadSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var notifications = 0;
        engine.DownloadCompleted += snapshot => { Interlocked.Increment(ref notifications); completion.TrySetResult(snapshot); };
        await engine.InitializeAsync();
        var id = await engine.AddAsync(new(fixture.Url("range"), Connections: 8));
        var job = await Finish(engine, id);
        Assert(job.Segments.Count >= 8, "Expected at least 8 segments");
        Assert(fixture.PeakConnections > 1, "Transfers did not overlap");
        AssertHash(job, fixture.Bytes);
        var notified = await completion.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert(notified.Id == id && notified.Status == DownloadStatus.Completed && File.Exists(notified.DestinationPath), "Completion notification was raised before the file was ready");
        Assert(notifications == 1, "Completion notification was duplicated");
        if (args.Contains("--completion-only")) return;
    });
    if (args.Contains("--completion-only")) return failures.Count == 0 ? 0 : 1;
    await Test("Named queues are independent, persist and pause active members", async () =>
    {
        var options = Options("named-queues");
        var next = DateTime.Today.AddDays(1);
        var weekly = new DownloadSchedule(Guid.NewGuid(), "Night", new TimeOnly(0, 15), null, 1 << (int)next.DayOfWeek);
        Assert(weekly.RequireNext().LocalDateTime == next.AddMinutes(15) && !weekly.Shutdown, "Wrong weekly occurrence");
        var once = new DownloadSchedule(Guid.NewGuid(), "Tomorrow", new TimeOnly(12, 30), DateOnly.FromDateTime(next), 0);
        Guid a, b;
        await using (var first = new DownloadEngine(options))
        {
            await first.SaveScheduleAsync(weekly);
            await first.SaveScheduleAsync(once);
            a = await first.AddAsync(new(fixture.Url("slow"), ScheduleId: weekly.Id));
            b = await first.AddAsync(new(fixture.Url("range"), ScheduleId: once.Id));
            await first.SaveScheduleAsync(once with { Time = new TimeOnly(13, 30) });
            Assert(Get(first,b).ScheduledAt?.LocalDateTime == next.AddHours(13.5), "Edit did not propagate");
            await first.StartScheduleAsync(weekly.Id);
            await WaitFor(first, a, j => j.Status == DownloadStatus.Downloading && j.DownloadedBytes > 50000);
            await first.StopScheduleAsync(weekly.Id);
            Assert(Get(first,a).Status == DownloadStatus.Paused && Get(first,b).Status == DownloadStatus.Scheduled, "Stop affected wrong queue");
        }
        await using var engine = new DownloadEngine(options);
        await engine.InitializeAsync();
        Assert(engine.Schedules.Count == 2 && !engine.Schedules.Single(q => q.Id == weekly.Id).Enabled &&
            Get(engine,a).ScheduleId == weekly.Id, "Lost schedule state");
        await engine.DeleteScheduleAsync(weekly.Id);
        Assert(Get(engine,a) is { ScheduleId: null, Status: DownloadStatus.Paused }, "Delete lost the paused job");
        var signal = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.ShutdownRequested += id => signal.TrySetResult(id);
        await engine.SaveScheduleAsync(once with { Shutdown = true });
        await engine.StartScheduleAsync(once.Id);
        AssertHash(await Finish(engine,b), fixture.Bytes);
        Assert(await signal.Task.WaitAsync(TimeSpan.FromSeconds(5)) == once.Id, "Missing shutdown signal");
        await engine.DeleteScheduleAsync(once.Id);
        Assert(!engine.CanShutdown(once.Id), "Deleted queue still authorized shutdown");
    });
    await Test("Hangfire starts a scheduled download and persists its schedule", async () =>
    {
        await using var engine = NewEngine("scheduled");
        await engine.InitializeAsync();
        var due = DateTimeOffset.UtcNow.AddSeconds(3);
        var id = await engine.AddAsync(new(fixture.Url("range"), Connections: 4, ScheduledAt: due));
        Assert(Get(engine, id).Status == DownloadStatus.Scheduled, "Download was not marked scheduled");
        await Task.Delay(1200);
        Assert(Get(engine, id).Status == DownloadStatus.Scheduled, "Scheduled download started early");
        await engine.UpdateScheduleAsync(id, DateTimeOffset.UtcNow.AddSeconds(4));
        await Task.Delay(2200);
        Assert(Get(engine, id).Status == DownloadStatus.Scheduled, "An obsolete scheduled job started the download");
        AssertHash(await Finish(engine, id), fixture.Bytes);
    });
    await Test("Interrupted scheduled download resumes after restart", async () =>
    {
        var options = Options("scheduled-interrupted");
        Guid id;
        await using (var first = new DownloadEngine(options))
        {
            id = await first.AddAsync(new(fixture.Url("slow"), Connections: 4, ScheduledAt: DateTimeOffset.UtcNow.AddSeconds(2)));
            await WaitFor(first, id, j => j.Status == DownloadStatus.Downloading && j.DownloadedBytes > 100_000);
        }
        await using var restored = new DownloadEngine(options);
        await restored.InitializeAsync();
        AssertHash(await Finish(restored, id), fixture.Bytes);
    });
    await Test("Pausing a scheduled download releases the sequential queue", async () =>
    {
        var options = Options("scheduled-pause-queue");
        await using var engine = new DownloadEngine(options);
        var due = DateTimeOffset.UtcNow.AddSeconds(2);
        var first = await engine.AddAsync(new(fixture.Url("slow"), Connections: 4, ScheduledAt: due));
        var second = await engine.AddAsync(new(fixture.Url("range"), Connections: 4, ScheduledAt: due));
        await WaitFor(engine, first, j => j.Status == DownloadStatus.Downloading && j.DownloadedBytes > 100_000);
        Assert(Get(engine, second).Status == DownloadStatus.Scheduled, "Second scheduled download started before the first paused");
        var active = engine.GetActiveSummaries();
        Assert(active.Count == 1 && active[0].Id == first && active[0].DownloadedBytes > 0 &&
            active[0].Progress > 0 && active[0].Segments.Count == 0, "Tray should show only the running transfer");
        await engine.PauseAsync(first);
        AssertHash(await Finish(engine, second), fixture.Bytes);
        Assert(Get(engine, first).Status == DownloadStatus.Paused, "First download did not stay paused");
        Assert(engine.GetActiveSummaries().Count == 0, "Paused or completed downloads kept the tray icon visible");
    });
    await Test("Pause all stops active and scheduled downloads and preserves future schedules", async () =>
    {
        await using var engine = NewEngine("scheduled-pause-all");
        var first = await engine.AddAsync(new(fixture.Url("slow"), Connections: 4, ScheduledAt: DateTimeOffset.UtcNow.AddSeconds(2)));
        var next = await engine.AddAsync(new(fixture.Url("range"), Connections: 4, ScheduledAt: DateTimeOffset.UtcNow.AddSeconds(3)));
        var future = await engine.AddAsync(new(fixture.Url("range"), Connections: 4, ScheduledAt: DateTimeOffset.UtcNow.AddMinutes(5)));
        await WaitFor(engine, first, j => j.Status == DownloadStatus.Downloading && j.DownloadedBytes > 100_000);
        await engine.PauseAllAsync();
        await Task.Delay(3000);
        Assert(new[] { first, next, future }.All(id => Get(engine, id).Status == DownloadStatus.Paused), "A stopped download started automatically");
        await engine.ResumeAsync(future);
        Assert(Get(engine, future).Status == DownloadStatus.Scheduled, "Resuming a future schedule discarded its start time");
    });
    await Test("Cancel all schedules prevents later automatic starts", async () =>
    {
        var options = Options("cancel-schedules");
        Guid first, second;
        await using (var engine = new DownloadEngine(options))
        {
            var due = DateTimeOffset.UtcNow.AddSeconds(3);
            first = await engine.AddAsync(new(fixture.Url("range"), ScheduledAt: due));
            second = await engine.AddAsync(new(fixture.Url("range"), ScheduledAt: due));
            await engine.CancelAllScheduledAsync();
            await Task.Delay(4000);
            Assert(Get(engine, first).Status == DownloadStatus.ScheduleCancelled && Get(engine, second).Status == DownloadStatus.ScheduleCancelled, "Cancelled schedules started");
        }
        await using var restored = new DownloadEngine(options);
        await restored.InitializeAsync();
        Assert(Get(restored, first).Status == DownloadStatus.ScheduleCancelled && Get(restored, second).Status == DownloadStatus.ScheduleCancelled, "Cancelled status was not persisted");
        await restored.UpdateScheduleAsync(first, DateTimeOffset.UtcNow.AddSeconds(3));
        Assert(Get(restored, first).Status == DownloadStatus.Scheduled, "Rescheduling did not restore scheduled status");
        await restored.StartCancelledAsync(second);
        AssertHash(await Finish(restored, second), fixture.Bytes);
        AssertHash(await Finish(restored, first), fixture.Bytes);
    });
    await Test("StartNow starts scheduled download immediately and paused schedule can be rescheduled", async () =>
    {
        await using var engine = NewEngine("scheduled-startnow");
        var first = await engine.AddAsync(new(fixture.Url("range"), ScheduledAt: DateTimeOffset.UtcNow.AddHours(1)));
        await engine.StartNowAsync(first);
        AssertHash(await Finish(engine, first), fixture.Bytes);

        var second = await engine.AddAsync(new(fixture.Url("range"), ScheduledAt: DateTimeOffset.UtcNow.AddHours(1)));
        await engine.PauseAsync(second);
        Assert(Get(engine, second).Status == DownloadStatus.Paused, "Scheduled job did not pause");
        await engine.UpdateScheduleAsync(second, DateTimeOffset.UtcNow.AddSeconds(2));
        Assert(Get(engine, second).Status == DownloadStatus.Scheduled, "Paused scheduled job was not rescheduled");
        AssertHash(await Finish(engine, second), fixture.Bytes);
    });
    await Test("Sequential scheduler runs overdue jobs by ScheduledAt order and unblocks when toggled parallel", async () =>
    {
        var options = Options("scheduled-overdue-order");
        Directory.CreateDirectory(options.StateDirectory);
        var store = new DownloadStore(options.StateDirectory);
        await store.InitializeAsync();
        var baseTime = DateTimeOffset.UtcNow;
        var laterDueCreatedFirst = new DownloadData
        {
            Id = Guid.NewGuid(), Url = fixture.Url("range"), FileName = "later-due.bin", Directory = options.DefaultDownloadDirectory,
            Connections = 4, Status = DownloadStatus.Scheduled, IsScheduled = true,
            ScheduledAt = baseTime.AddMinutes(-1), ScheduleToken = Guid.NewGuid(), CreatedAt = baseTime.AddMinutes(-10)
        };
        var earlierDueCreatedSecond = new DownloadData
        {
            Id = Guid.NewGuid(), Url = fixture.Url("slow"), FileName = "earlier-due.bin", Directory = options.DefaultDownloadDirectory,
            Connections = 4, Status = DownloadStatus.Scheduled, IsScheduled = true,
            ScheduledAt = baseTime.AddMinutes(-2), ScheduleToken = Guid.NewGuid(), CreatedAt = baseTime.AddMinutes(-5)
        };
        await store.SaveAsync(new DownloadSettings { DownloadDirectory = options.DefaultDownloadDirectory, ScheduledDownloadsSequential = true }, [laterDueCreatedFirst, earlierDueCreatedSecond]);

        await using var engine = new DownloadEngine(options);
        await engine.InitializeAsync();
        await WaitFor(engine, earlierDueCreatedSecond.Id, j => j.Status == DownloadStatus.Downloading && j.DownloadedBytes > 50_000);
        Assert(Get(engine, laterDueCreatedFirst.Id).Status == DownloadStatus.Scheduled, "Later overdue job bypassed earlier ScheduledAt order");
        await engine.UpdateSettingsAsync(engine.Settings with { ScheduledDownloadsSequential = false });
        AssertHash(await Finish(engine, laterDueCreatedFirst.Id), fixture.Bytes);
        AssertHash(await Finish(engine, earlierDueCreatedSecond.Id), fixture.Bytes);
    });
    if (args.Contains("--schedule-only")) return failures.Count == 0 ? 0 : 1;
    await Test("Pause and resume reuse already written byte ranges", async () =>
    {
        await using var engine = NewEngine("resume");
        var id = await engine.AddAsync(new(fixture.Url("slow"), Connections: 4));
        await WaitFor(engine, id, j => j.DownloadedBytes > 100_000 && j.Status == DownloadStatus.Downloading);
        await engine.PauseAsync(id);
        var paused = Get(engine, id);
        Assert(paused.Status == DownloadStatus.Paused && paused.DownloadedBytes < fixture.Bytes.Length, "Not paused part-way");
        var count = paused.DownloadedBytes;
        await Task.Delay(100);
        Assert(Get(engine, id).DownloadedBytes == count, "Writes continued after pause");
        var requests = fixture.Requests.Count;
        await engine.ResumeAsync(id);
        var job = await Finish(engine, id);
        Assert(fixture.Requests.Skip(requests).Any(r => r.Mode == "slow" && r.Start > 0 && r.Start % (fixture.Bytes.Length / 4) != 0), "Resume did not request remaining bytes");
        AssertHash(job, fixture.Bytes);
    });
    await Test("Idle workers split the slowest remaining segment without corrupting the file", async () =>
    {
        await using var engine = NewEngine("adaptive");
        var before = fixture.SlowOriginBytes;
        var id = await engine.AddAsync(new(fixture.Url("imbalance"), Connections: 4));
        var job = await Finish(engine, id);
        Assert(job.Segments.Count > 4, "Slow segment was not split");
        Assert(fixture.SlowOriginBytes - before < 900_000, "Other workers did not meaningfully assist the slow connection");
        AssertHash(job, fixture.Bytes);
    });
    await Test("Dynamically split downloads pause and resume safely", async () =>
    {
        await using var engine = NewEngine("adaptive-resume");
        var id = await engine.AddAsync(new(fixture.Url("imbalance"), Connections: 4));
        await WaitFor(engine, id, j => j.Segments.Count > 4 && j.Status == DownloadStatus.Downloading);
        await engine.PauseAsync(id);
        var paused = Get(engine, id);
        Assert(paused.Status == DownloadStatus.Paused && paused.Segments.Count > 4, "Split download did not pause");
        await engine.ResumeAsync(id);
        AssertHash(await Finish(engine, id), fixture.Bytes);
    });
    await Test("Adaptive splitting remains byte-exact under repeated pause/resume races", async () =>
    {
        for (var iteration = 0; iteration < 3; iteration++)
        {
            var options = Options("adaptive-stress-" + iteration) with { MinimumSegmentSize = 32 * 1024, BufferSize = 16 * 1024 };
            await using var engine = new DownloadEngine(options);
            var id = await engine.AddAsync(new(fixture.Url("imbalance"), Connections: 8));
            await WaitFor(engine, id, j => j.Segments.Count > 8 && j.Status == DownloadStatus.Downloading);
            await engine.PauseAsync(id);
            await engine.ResumeAsync(id);
            AssertHash(await Finish(engine, id), fixture.Bytes);
        }
    });
    await Test("A checkpoint with more than 32 segments resumes without discarding progress", async () =>
    {
        var options = Options("many-segments");
        Directory.CreateDirectory(options.StateDirectory);
        var store = new DownloadStore(options.StateDirectory);
        await store.InitializeAsync();
        var id = Guid.NewGuid();
        var job = new DownloadData
        {
            Id = id, Url = fixture.Url("many"), FileName = "many.bin", Directory = options.DefaultDownloadDirectory,
            Status = DownloadStatus.Paused, Connections = 4, TotalBytes = fixture.Bytes.Length,
            SupportsRanges = true, ETag = "\"v1\"", CreatedAt = DateTimeOffset.UtcNow,
            Segments = Enumerable.Range(0, 64).Select(i => new SegmentData
            {
                Start = i * 65536L, End = (i + 1) * 65536L - 1, DownloadedBytes = i == 0 ? 65536 : 0
            }).ToList()
        };
        Directory.CreateDirectory(Path.GetDirectoryName(job.PartialPath)!);
        await using (var partial = new FileStream(job.PartialPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            partial.SetLength(fixture.Bytes.Length);
            await partial.WriteAsync(fixture.Bytes.AsMemory(0, 65536));
        }
        await store.SaveAsync(new DownloadSettings { DownloadDirectory = options.DefaultDownloadDirectory }, [job]);
        await using var engine = new DownloadEngine(options);
        await engine.InitializeAsync();
        Assert(Get(engine, id).DownloadedBytes == 65536, "Checkpoint was not loaded");
        await engine.ResumeAsync(id);
        var completed = await Finish(engine, id);
        Assert(completed.Segments.Count == 64 && completed.Notice == null, "Checkpoint was discarded");
        AssertHash(completed, fixture.Bytes);
    });
    await Test("Restart restores paused work and resumes it", async () =>
    {
        var options = Options("restart");
        Guid id;
        long before;
        await using (var engine = new DownloadEngine(options))
        {
            id = await engine.AddAsync(new(fixture.Url("slow"), Connections: 4));
            await WaitFor(engine, id, j => j.DownloadedBytes > 100_000);
            await engine.DisposeAsync();
            before = Get(engine, id).DownloadedBytes;
        }
        await using var restored = new DownloadEngine(options);
        await restored.InitializeAsync();
        Assert(Get(restored, id).Status == DownloadStatus.Paused, "Restored download is not paused");
        Assert(Get(restored, id).DownloadedBytes == before, "Checkpoint lost bytes");
        await restored.ResumeAsync(id);
        AssertHash(await Finish(restored, id), fixture.Bytes);
    });
    await Test("Changed ETag restarts safely instead of mixing file versions", async () =>
    {
        await using var engine = NewEngine("etag");
        var id = await engine.AddAsync(new(fixture.Url("change"), Connections: 4));
        await WaitFor(engine, id, j => j.DownloadedBytes > 100_000);
        await engine.PauseAsync(id);
        fixture.Version = 2;
        await engine.ResumeAsync(id);
        var job = await Finish(engine, id);
        Assert(job.Notice != null, "Missing changed-file notice");
        AssertHash(job, fixture.ChangedBytes);
        fixture.Version = 1;
    });
    await Test("A server without ranges uses a single stream", async () =>
    {
        await using var engine = NewEngine("single");
        var id = await engine.AddAsync(new(fixture.Url("single"), Connections: 16));
        var job = await Finish(engine, id);
        Assert(job.Segments.Count == 1 && !job.SupportsResume, "Incorrect single-stream metadata");
        AssertHash(job, fixture.Bytes);
    });
    await Test("Unknown Content-Length streams through EOF", async () =>
    {
        await using var engine = NewEngine("unknown");
        var id = await engine.AddAsync(new(fixture.Url("unknown")));
        var job = await Finish(engine, id);
        Assert(job.TotalBytes == fixture.Bytes.Length, "Final size missing");
        AssertHash(job, fixture.Bytes);
    });
    await Test("Transient HTTP failures are retried", async () =>
    {
        await using var engine = NewEngine("retry");
        var id = await engine.AddAsync(new(fixture.Url("retry"), Connections: 4));
        AssertHash(await Finish(engine, id), fixture.Bytes);
        Assert(fixture.RetryFailures > 0, "Fixture did not exercise retry");
    });
    await Test("Parallel segments reuse the resolved redirect without repeated negotiation", async () =>
    {
        await using var engine = NewEngine("redirect");
        var before = fixture.RedirectRequests;
        var id = await engine.AddAsync(new(fixture.RedirectUrl("stable"), Connections: 8));
        AssertHash(await Finish(engine, id), fixture.Bytes);
        Assert(fixture.RedirectRequests - before == 1, "Each segment repeated the original redirect");
    });
    await Test("Expired signed redirects refresh through the original URL", async () =>
    {
        await using var engine = new DownloadEngine(Options("redirect-refresh") with { RetryCount = 0 });
        var before = fixture.ExpiredRedirectRequests;
        var id = await engine.AddAsync(new(fixture.RedirectUrl("expired"), Connections: 4));
        AssertHash(await Finish(engine, id), fixture.Bytes);
        Assert(fixture.ExpiredRedirectRequests - before >= 2, "Expired signed URL was not refreshed");
    });
    await Test("A redirected endpoint that stops honoring Range refreshes through the original URL", async () =>
    {
        await using var engine = new DownloadEngine(Options("redirect-range-refresh") with { RetryCount = 0 });
        var id = await engine.AddAsync(new(fixture.RedirectUrl("expired-200"), Connections: 4));
        AssertHash(await Finish(engine, id), fixture.Bytes);
        Assert(fixture.ExpiredOkRedirectRequests >= 2, "Ignored range was not refreshed through the original URL");
    });
    await Test("A truncated connection resumes from the last written offset", async () =>
    {
        await using var engine = NewEngine("disconnect");
        var id = await engine.AddAsync(new(fixture.Url("disconnect"), Connections: 4));
        AssertHash(await Finish(engine, id), fixture.Bytes);
        Assert(fixture.Disconnections > 0, "Fixture did not disconnect");
    });
    await Test("Malformed Content-Range is rejected without publishing a file", async () =>
    {
        await using var engine = NewEngine("bad-range");
        var id = await engine.AddAsync(new(fixture.Url("bad-range"), Connections: 4));
        var job = await WaitFor(engine, id, j => j.Status == DownloadStatus.Failed);
        Assert(!File.Exists(job.DestinationPath), "Corrupted file was published");
        Assert(job.Error?.Contains("Range") == true, "Missing protocol error");
    });
    await Test("An ignored range is rejected instead of corrupting the file", async () =>
    {
        await using var engine = NewEngine("ignored-range");
        var id = await engine.AddAsync(new(fixture.Url("ignored-range"), Connections: 4));
        var job = await WaitFor(engine, id, j => j.Status == DownloadStatus.Failed);
        Assert(!File.Exists(job.DestinationPath), "Invalid file was published");
    });
    await Test("Empty files complete correctly", async () =>
    {
        await using var engine = NewEngine("empty");
        var id = await engine.AddAsync(new(fixture.Url("empty")));
        var job = await Finish(engine, id);
        Assert(new FileInfo(job.DestinationPath).Length == 0 && job.Progress == 100, "Invalid empty-file result");
    });
    await Test("Duplicate names never overwrite existing files", async () =>
    {
        await using var engine = NewEngine("names");
        var first = await engine.AddAsync(new(fixture.Url("range"), "same.bin", 4));
        var second = await engine.AddAsync(new(fixture.Url("range"), "same.bin", 4));
        var a = await Finish(engine, first);
        var b = await Finish(engine, second);
        Assert(a.DestinationPath != b.DestinationPath, "Paths collided");
        AssertHash(a, fixture.Bytes); AssertHash(b, fixture.Bytes);
        await engine.RemoveAsync(first);
        Assert(File.Exists(a.DestinationPath), "Removing history deleted a completed file");
    });
    await Test("A download can use a separate folder without changing the default", async () =>
    {
        var directory = Path.Combine(root, "chosen-folder");
        var options = Options("selected-folder");
        Guid selected;
        await using (var engine = new DownloadEngine(options))
        {
            selected = await engine.AddAsync(new(fixture.Url("range"), "selected.bin", 4, directory));
            var job = await Finish(engine, selected);
            Assert(job.DestinationPath == Path.Combine(directory, "selected.bin"), "Selected folder was not used");
            AssertHash(job, fixture.Bytes);
            Assert(engine.Settings.DownloadDirectory == options.DefaultDownloadDirectory, "Default folder changed");
            var defaultId = await engine.AddAsync(new(fixture.Url("range"), "default.bin", 4));
            AssertHash(await Finish(engine, defaultId), fixture.Bytes);
            Assert(Get(engine, defaultId).DestinationPath == Path.Combine(options.DefaultDownloadDirectory, "default.bin"), "Default folder was not used");
            var rejected = false;
            try { await engine.AddAsync(new(fixture.Url("range"), DownloadDirectory: "relative-folder")); } catch (ArgumentException) { rejected = true; }
            Assert(rejected, "Relative folder was accepted");
        }
        await using var restored = new DownloadEngine(options);
        await restored.InitializeAsync();
        Assert(Get(restored, selected).DestinationPath == Path.Combine(directory, "selected.bin"), "Selected folder was not persisted");
        Assert(restored.Settings.DownloadDirectory == options.DefaultDownloadDirectory, "Default folder was not persisted");
    });
    await Test("Queue honors the simultaneous download limit and removal cleans partial data", async () =>
    {
        await using var engine = NewEngine("queue");
        await engine.InitializeAsync();
        await engine.UpdateSettingsAsync(engine.Settings with { SimultaneousDownloads = 1 });
        var a = await engine.AddAsync(new(fixture.Url("slow"), "first.bin", 1));
        var b = await engine.AddAsync(new(fixture.Url("slow"), "second.bin", 1));
        await WaitFor(engine, a, j => j.DownloadedBytes > 30_000);
        Assert(Get(engine, b).Status == DownloadStatus.Queued, "Queue exceeded its limit");
        await engine.PauseAsync(b);
        await engine.RemoveAsync(a);
        Assert(!engine.GetDownloads().Any(j => j.Id == a), "Job not removed");
        Assert(!Directory.GetFiles(Path.Combine(Options("queue").DefaultDownloadDirectory, ".flux-partials")).Any(), "Partial file left behind");
    });
    await Test("Single remove supports optional disk deletion and ClearHistoryAsync removes only history", async () =>
    {
        var opts = Options("remove-history-modes");
        string keepPath, deletePath, clearKeepPath;
        await using (var engine = new DownloadEngine(opts))
        {
            await engine.InitializeAsync();
            var keepId = await engine.AddAsync(new(fixture.Url("range"), "keep.bin", 2));
            keepPath = (await Finish(engine, keepId)).DestinationPath;
            await engine.RemoveAsync(keepId, deleteFile: false);
            Assert(!engine.GetDownloads().Any(j => j.Id == keepId) && File.Exists(keepPath), "History-only remove deleted the downloaded file");

            var delId = await engine.AddAsync(new(fixture.Url("range"), "erase.bin", 2));
            deletePath = (await Finish(engine, delId)).DestinationPath;
            await engine.RemoveAsync(delId, deleteFile: true);
            Assert(!engine.GetDownloads().Any(j => j.Id == delId) && !File.Exists(deletePath), "Remove with deleteFile=true left file on disk");

            var clearDoneId = await engine.AddAsync(new(fixture.Url("range"), "clear-keep.bin", 2));
            clearKeepPath = (await Finish(engine, clearDoneId)).DestinationPath;
            var activeId = await engine.AddAsync(new(fixture.Url("slow"), "clear-active.bin", 1));
            var scheduledId = await engine.AddAsync(new(fixture.Url("range"), "clear-sched.bin", 1, ScheduledAt: DateTimeOffset.UtcNow.AddHours(1)));
            await WaitFor(engine, activeId, j => j.DownloadedBytes > 16_384);
            Assert(Get(engine, scheduledId).Status == DownloadStatus.Scheduled, "Scheduled item missing before ClearHistory");

            await engine.ClearHistoryAsync();
            Assert(engine.GetDownloads().Count == 0, "ClearHistoryAsync did not clear all jobs");
            Assert(File.Exists(clearKeepPath), "ClearHistoryAsync deleted a completed file");
            var partialsDir = Path.Combine(opts.DefaultDownloadDirectory, ".flux-partials");
            Assert(!Directory.Exists(partialsDir) || !Directory.EnumerateFiles(partialsDir).Any(), "ClearHistoryAsync left partial files behind");
        }
        await using var reopened = new DownloadEngine(opts);
        await reopened.InitializeAsync();
        Assert(reopened.GetDownloads().Count == 0 && File.Exists(clearKeepPath), "Cleared history returned after restart or deleted completed file");
    });
    await Test("Content-Disposition chooses the real download filename", async () =>
    {
        await using var engine = NewEngine("disposition");
        Assert(await engine.GetSuggestedFileNameAsync(fixture.Url("disposition")) == "fixture artifact.bin", "Suggested name did not use Content-Disposition");
        var id = await engine.AddAsync(new(fixture.Url("disposition")));
        var job = await Finish(engine, id);
        Assert(job.FileName == "fixture artifact.bin", "Header filename not applied");
        AssertHash(job, fixture.Bytes);
    });
    await Test("HTTP 404 is surfaced without repeated retries", async () =>
    {
        await using var engine = NewEngine("missing");
        var before = fixture.Requests.Count;
        var id = await engine.AddAsync(new(fixture.Url("missing")));
        var job = await WaitFor(engine, id, j => j.Status == DownloadStatus.Failed);
        Assert(job.Error?.Contains("404") == true, "Missing HTTP error detail");
        Assert(fixture.Requests.Skip(before).Count(r => r.Mode == "missing") == 1, "Permanent error was retried");
    });
    await Test("URL validation, reserved names and one engine per state directory", async () =>
    {
        await using var engine = NewEngine("validation");
        var rejected = false;
        try { await engine.AddAsync(new("file:///etc/passwd")); } catch (ArgumentException) { rejected = true; }
        Assert(rejected, "Non-HTTP URL was accepted");
        Assert(DownloadEngine.CleanFileName("../../CON.exe") == "_CON.exe", "Unsafe filename");
        await using var competing = NewEngine("validation");
        rejected = false;
        try { await competing.InitializeAsync(); } catch (IOException) { rejected = true; }
        Assert(rejected, "Competing engine obtained the state lock");
    });
    }
    if (!args.Contains("--storage-only"))
        await ProxyTests.RunAsync(root, fixture.Url("range"), fixture.Url("slow"), fixture.HttpsUrl("range"), fixture.Bytes, fixture.Certificate, Test);
    if (!args.Contains("--proxy-only"))
    {
        await Test("YouTube MP3 selection survives a scheduled-download restart", async () =>
        {
            var options = Options("youtube-persist");
            Guid id;
            await using (var first = new DownloadEngine(options))
                id = await first.AddAsync(new("https://www.youtube.com/watch?v=BaW_jenozKc", ScheduledAt: DateTimeOffset.UtcNow.AddHours(1), MediaChoice: "mp3"));
            await using var restored = new DownloadEngine(options);
            await restored.InitializeAsync();
            Assert(Get(restored, id).MediaChoice == "mp3" && Get(restored, id).Status == DownloadStatus.Scheduled, "Media choice or schedule was lost");
        });
        await StorageAndBridgeTests.RunAsync(root, Test);
        await AppUpdateTests.RunAsync(root, Test);
        await GenericMediaTests.RunAsync(root, Test);
        await PerformanceAndStabilityTests.RunAsync(root, Test);
    }
}
finally
{
    // Only this test's freshly created unique directory is removed.
    if (Path.GetFullPath(root).StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase)) Directory.Delete(root, true);
}
Console.WriteLine($"\n{passed} passed, {failures.Count} failed.");
foreach (var failure in failures) Console.WriteLine(failure);
return failures.Count == 0 ? 0 : 1;

EngineOptions Options(string name) => new(Path.Combine(root, name, "state"), Path.Combine(root, name, "files"))
{
    MinimumSegmentSize = 128 * 1024, RetryDelay = TimeSpan.FromMilliseconds(20),
    HeaderTimeout = TimeSpan.FromSeconds(5), IdleTimeout = TimeSpan.FromSeconds(5)
};
DownloadEngine NewEngine(string name) => new(Options(name));
async Task Test(string name, Func<Task> action)
{
    try { await action(); passed++; Console.WriteLine("PASS " + name); }
    catch (Exception ex) { failures.Add("FAIL " + name + ": " + ex); Console.WriteLine("FAIL " + name + ": " + ex.Message); }
}
static void Assert(bool condition, string message) { if (!condition) throw new Exception(message); }
static DownloadSnapshot Get(DownloadEngine engine, Guid id) => engine.GetDownloads().Single(j => j.Id == id);
static async Task<DownloadSnapshot> WaitFor(DownloadEngine engine, Guid id, Func<DownloadSnapshot, bool> predicate)
{
    var deadline = DateTime.UtcNow.AddSeconds(25);
    while (DateTime.UtcNow < deadline)
    {
        var job = Get(engine, id);
        if (predicate(job)) return job;
        if (job.Status == DownloadStatus.Failed) throw new Exception("Download failed: " + job.Error);
        await Task.Delay(20);
    }
    throw new TimeoutException("Download did not reach the expected state: " + Get(engine, id).Status);
}
static Task<DownloadSnapshot> Finish(DownloadEngine engine, Guid id) => WaitFor(engine, id, j => j.Status == DownloadStatus.Completed);
static void AssertHash(DownloadSnapshot job, byte[] expected)
{
    Assert(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(job.DestinationPath))) == Convert.ToHexString(SHA256.HashData(expected)), "SHA-256 mismatch");
}

sealed class Fixture : IAsyncDisposable
{
    private readonly WebApplication _app;
    private string _baseUrl = "";
    private string _httpsBaseUrl = "";
    public X509Certificate2 Certificate { get; }
    private int _active, _peak, _retryFailures, _disconnections, _redirectRequests, _expiredRedirectRequests, _expiredOkRedirectRequests;
    private long _slowOriginBytes;
    private readonly ConcurrentDictionary<long, bool> _failedOffsets = [];
    private readonly ConcurrentDictionary<long, bool> _cutOffsets = [];
    public int Version { get; set; } = 1;
    public byte[] Bytes { get; } = new byte[4 * 1024 * 1024];
    public byte[] ChangedBytes { get; }
    public int PeakConnections => _peak;
    public int RetryFailures => _retryFailures;
    public int Disconnections => _disconnections;
    public int RedirectRequests => _redirectRequests;
    public int ExpiredRedirectRequests => _expiredRedirectRequests;
    public int ExpiredOkRedirectRequests => _expiredOkRedirectRequests;
    public long SlowOriginBytes => Interlocked.Read(ref _slowOriginBytes);
    public ConcurrentQueue<(string Mode, long Start, long End)> Requests { get; } = [];
    private Fixture(WebApplication app, X509Certificate2 certificate)
    {
        _app = app;
        Certificate = certificate;
        new Random(42).NextBytes(Bytes);
        ChangedBytes = Bytes.Select(b => (byte)(b ^ 81)).ToArray();
    }
    public string Url(string mode) => _baseUrl + "/file/" + mode + "/file.bin";
    public string RedirectUrl(string mode) => _baseUrl + "/redirect/" + mode + "/file.bin";
    public string HttpsUrl(string mode) => _httpsBaseUrl + "/file/" + mode + "/file.bin";
    public Task WaitForShutdownAsync() => _app.WaitForShutdownAsync();
    public static async Task<Fixture> StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        var certificate = TestCertificates.Create();
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.Listen(IPAddress.Loopback, 0);
            server.Listen(IPAddress.Loopback, 0, endpoint => endpoint.UseHttps(certificate));
        });
        var app = builder.Build();
        var fixture = new Fixture(app, certificate);
        app.MapGet("/file/{mode}/file.bin", fixture.ServeAsync);
        app.MapGet("/redirect/{mode}/file.bin", (string mode) =>
        {
            var target = mode switch
            {
                "expired" => Interlocked.Increment(ref fixture._expiredRedirectRequests) == 1 ? "signed-old" : "signed-new",
                "expired-200" => Interlocked.Increment(ref fixture._expiredOkRedirectRequests) == 1 ? "signed-old-200" : "signed-new",
                _ => "range"
            };
            if (mode == "stable") Interlocked.Increment(ref fixture._redirectRequests);
            return Results.Redirect("/file/" + target + "/file.bin");
        });
        await app.StartAsync();
        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
        fixture._baseUrl = addresses.Single(a => a.StartsWith("http:"));
        fixture._httpsBaseUrl = addresses.Single(a => a.StartsWith("https:"));
        return fixture;
    }
    private async Task ServeAsync(HttpContext context, string mode)
    {
        var data = mode == "change" && Version == 2 ? ChangedBytes : Bytes;
        var requestRange = RangeHeaderValue.TryParse(context.Request.Headers.Range, out var parsed) ? parsed.Ranges.Single() : null;
        var from = requestRange?.From ?? 0;
        var to = requestRange?.To ?? data.Length - 1;
        var probe = requestRange?.From == 0 && requestRange.To == 0;
        Requests.Enqueue((mode, from, to));
        context.Response.Headers.ETag = mode == "change" && Version == 2 ? "\"v2\"" : "\"v1\"";
        if (mode is "changed-size" or "zero-probe" or "changed-known")
        {
            if (probe) context.Response.ContentLength = mode == "zero-probe" ? 0 : 16;
            else if (mode == "changed-known") context.Response.ContentLength = data.Length;
            await context.Response.Body.FlushAsync();
            await context.Response.Body.WriteAsync(data.AsMemory(0, probe ? (int)context.Response.ContentLength!.Value : data.Length));
            return;
        }
        if (mode == "probe500" || mode == "segment500" && !probe) { context.Response.StatusCode = 500; return; }
        if (mode == "stalled-probe")
        {
            context.Response.StatusCode = 206;
            context.Response.Headers.ContentRange = "bytes 0-0/512";
            context.Response.ContentLength = 1;
            await context.Response.Body.FlushAsync();
            await Task.Delay(TimeSpan.FromSeconds(15), context.RequestAborted);
            return;
        }
        if (mode == "missing") { context.Response.StatusCode = 404; return; }
        if (mode == "signed-old" && !probe) { context.Response.StatusCode = 403; return; }
        if (mode == "signed-old-200" && !probe) { context.Response.StatusCode = 200; context.Response.ContentLength = 0; return; }
        if (mode == "empty") { context.Response.StatusCode = 416; context.Response.Headers.ContentRange = "bytes */0"; return; }
        if (mode == "retry" && !probe && _failedOffsets.TryAdd(from, true))
        {
            Interlocked.Increment(ref _retryFailures);
            context.Response.StatusCode = 503; return;
        }
        if (mode == "disposition") context.Response.Headers.ContentDisposition = "attachment; filename*=UTF-8''fixture%20artifact.bin";
        var supportsRange = mode is not ("single" or "unknown") && !(mode == "ignored-range" && !probe);
        if (supportsRange && requestRange != null)
        {
            context.Response.StatusCode = 206;
            context.Response.Headers.ContentRange = $"bytes {(mode == "bad-range" && !probe ? from + 1 : from)}-{to}/{data.Length}";
        }
        else { from = 0; to = data.Length - 1; }
        context.Response.ContentType = "application/octet-stream";
        if (mode != "unknown") context.Response.ContentLength = to - from + 1;
        var active = Interlocked.Increment(ref _active);
        int peak;
        do { peak = _peak; if (active <= peak) break; } while (Interlocked.CompareExchange(ref _peak, active, peak) != peak);
        try
        {
            var cut = mode == "disconnect" && !probe && from % (data.Length / 4) == 0 && _cutOffsets.TryAdd(from, true);
            long sent = 0;
            for (var offset = from; offset <= to;)
            {
                var slowOrigin = mode == "imbalance" && from == 0 && !probe;
                var count = (int)Math.Min(slowOrigin || mode is "slow" or "change" or "demo" ? 4096 : 32768, to - offset + 1);
                await context.Response.Body.WriteAsync(data.AsMemory((int)offset, count), context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
                offset += count; sent += count;
                if (slowOrigin) Interlocked.Add(ref _slowOriginBytes, count);
                if (cut && sent >= 65536) { Interlocked.Increment(ref _disconnections); context.Abort(); return; }
                if (!probe) await Task.Delay(slowOrigin ? 20 : mode == "demo" ? 100 : mode is "slow" or "change" ? 5 : 1, context.RequestAborted);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        finally { Interlocked.Decrement(ref _active); }
    }
    public async ValueTask DisposeAsync() { await _app.StopAsync(); await _app.DisposeAsync(); Certificate.Dispose(); }
}
