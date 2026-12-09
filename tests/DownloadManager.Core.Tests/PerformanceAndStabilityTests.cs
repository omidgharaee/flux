using System.Collections.Concurrent;
using System.Net;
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

internal static class PerformanceAndStabilityTests
{
    public static async Task RunAsync(string root, Func<string, Func<Task>, Task> test)
    {
        var payload = new byte[4 * 1024 * 1024];
        new Random(99).NextBytes(payload);
        var expectedHash = SHA256.HashData(payload);

        var singleFailCount = 0;
        var siblingHits = new ConcurrentDictionary<long, int>();
        var activeCount = 0;
        var rateLimitHits = 0;
        var hungTriggered = 0;
        var zombieTriggered = 0;
        var preHeaderHangTriggered = 0;
        var delayedHeaderTriggered = 0;
        var flakyDisconnects = 0;
        var redirectVersion = 1;
        var redirectCalls = 0;

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();

        app.MapGet("/perf/{mode}/file.bin", async (HttpContext ctx, string mode) =>
        {
            var range = RangeHeaderValue.TryParse(ctx.Request.Headers.Range, out var parsed) ? parsed.Ranges.Single() : null;
            var from = range?.From ?? 0;
            var to = range?.To ?? payload.Length - 1;
            var probe = range?.From == 0 && range.To == 0;
            ctx.Response.Headers.ETag = "\"perf-v1\"";

            if (mode == "single-seg-retry" && !probe)
            {
                if (from <= 16384)
                {
                    var n = Interlocked.Increment(ref singleFailCount);
                    if (n == 1) { ctx.Response.StatusCode = 503; return; }
                }
                else
                {
                    siblingHits.AddOrUpdate(from, 1, (_, c) => c + 1);
                }
            }

            if (mode == "ratelimit" && !probe)
            {
                var cur = Interlocked.Increment(ref activeCount);
                try
                {
                    if (cur > 3)
                    {
                        Interlocked.Increment(ref rateLimitHits);
                        ctx.Response.StatusCode = 429;
                        ctx.Response.Headers.RetryAfter = "0";
                        return;
                    }
                    await ServeRange(ctx, payload, from, to, chunkSize: 32768, delayMs: 4);
                    return;
                }
                finally { Interlocked.Decrement(ref activeCount); }
            }

            if (mode == "hung-zero" && !probe && from == 0 && Interlocked.Exchange(ref hungTriggered, 1) == 0)
            {
                ctx.Response.StatusCode = 206;
                ctx.Response.Headers.ContentRange = $"bytes {from}-{to}/{payload.Length}";
                ctx.Response.ContentLength = to - from + 1;
                await ctx.Response.Body.WriteAsync(payload.AsMemory((int)from, 4096), ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                try { await Task.Delay(Timeout.Infinite, ctx.RequestAborted); } catch (OperationCanceledException) { }
                return;
            }

            if (mode == "zombie-tail" && !probe && from == 0 && Interlocked.Exchange(ref zombieTriggered, 1) == 0)
            {
                ctx.Response.StatusCode = 206;
                ctx.Response.Headers.ContentRange = $"bytes {from}-{to}/{payload.Length}";
                ctx.Response.ContentLength = to - from + 1;
                for (var offset = from; offset <= to && !ctx.RequestAborted.IsCancellationRequested; offset += 256)
                {
                    var count = (int)Math.Min(256, to - offset + 1);
                    await ctx.Response.Body.WriteAsync(payload.AsMemory((int)offset, count), ctx.RequestAborted);
                    await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                    try { await Task.Delay(300, ctx.RequestAborted); } catch (OperationCanceledException) { break; }
                }
                return;
            }

            if (mode == "redirect-v1" && !probe)
            {
                Interlocked.Exchange(ref redirectVersion, 2);
                ctx.Response.StatusCode = 403;
                return;
            }

            if (mode == "tiny-chunks" && !probe)
            {
                await ServeRange(ctx, payload, from, to, chunkSize: 3000, delayMs: 1);
                return;
            }

            if (mode == "preheader-hang" && !probe && from == 0 && Interlocked.Exchange(ref preHeaderHangTriggered, 1) == 0)
            {
                try { await Task.Delay(Timeout.Infinite, ctx.RequestAborted); } catch (OperationCanceledException) { }
                return;
            }

            if (mode == "delayed-header" && !probe && from == 0 && Interlocked.Exchange(ref delayedHeaderTriggered, 1) == 0)
            {
                try { await Task.Delay(1000, ctx.RequestAborted); } catch (OperationCanceledException) { return; }
                ctx.Response.StatusCode = 206;
                ctx.Response.Headers.ContentRange = $"bytes {from}-{to}/{payload.Length}";
                ctx.Response.ContentLength = to - from + 1;
                for (var offset = from; offset <= to && !ctx.RequestAborted.IsCancellationRequested; offset += 1024)
                {
                    var count = (int)Math.Min(1024, to - offset + 1);
                    await ctx.Response.Body.WriteAsync(payload.AsMemory((int)offset, count), ctx.RequestAborted);
                    await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                    try { await Task.Delay(25, ctx.RequestAborted); } catch (OperationCanceledException) { break; }
                }
                return;
            }

            if (mode == "flaky-progress" && !probe)
            {
                var disconnectCount = Interlocked.Increment(ref flakyDisconnects);
                if (disconnectCount <= 4 && to - from + 1 > 400_000)
                {
                    ctx.Response.StatusCode = 206;
                    ctx.Response.Headers.ContentRange = $"bytes {from}-{to}/{payload.Length}";
                    ctx.Response.ContentLength = to - from + 1;
                    await ctx.Response.Body.WriteAsync(payload.AsMemory((int)from, 360_000), ctx.RequestAborted);
                    await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                    try { await Task.Delay(40, ctx.RequestAborted); } catch (OperationCanceledException) { return; }
                    ctx.Abort();
                    return;
                }
            }

            if (mode == "single-seg-retry" && !probe && from == 0 && Volatile.Read(ref singleFailCount) == 2)
            {
                ctx.Response.StatusCode = 206;
                ctx.Response.Headers.ContentRange = $"bytes {from}-{to}/{payload.Length}";
                ctx.Response.ContentLength = to - from + 1;
                await ctx.Response.Body.WriteAsync(payload.AsMemory((int)from, 16384), ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                ctx.Abort();
                return;
            }

            await ServeRange(ctx, payload, from, to, chunkSize: mode == "single-seg-retry" && !probe ? 65536 : 262144, delayMs: mode == "single-seg-retry" && !probe ? 6 : 0);
        });

        app.MapGet("/perf-redirect", () =>
        {
            Interlocked.Increment(ref redirectCalls);
            var target = Volatile.Read(ref redirectVersion) == 1 ? "redirect-v1" : "redirect-v2";
            return Results.Redirect($"/perf/{target}/file.bin");
        });

        var multiNetIps = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var disconnectTrigger = 0;
        var noRangeAbortTrigger = 0;
        Action? onNicBDisconnect = null;

        app.MapGet("/multi-net/{mode}/file.bin", async (HttpContext ctx, string mode) =>
        {
            var clientIp = ctx.Connection.RemoteIpAddress?.MapToIPv4().ToString() ?? "unknown";
            multiNetIps.AddOrUpdate($"{mode}:{clientIp}", 1, (_, n) => n + 1);
            var range = RangeHeaderValue.TryParse(ctx.Request.Headers.Range, out var parsed) ? parsed.Ranges.Single() : null;
            var isProbe = range is { From: 0, To: 0 };

            if (mode == "ipblock" && clientIp == "127.0.0.2")
            {
                ctx.Response.StatusCode = 403;
                return;
            }

            if (mode == "norange")
            {
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/octet-stream";
                ctx.Response.ContentLength = payload.Length;
                if (!isProbe && Interlocked.Exchange(ref noRangeAbortTrigger, 1) == 0)
                {
                    await ctx.Response.Body.WriteAsync(payload.AsMemory(0, 128 * 1024), ctx.RequestAborted);
                    await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                    ctx.Abort();
                    return;
                }
                for (var offset = 0; offset < payload.Length; offset += 256 * 1024)
                {
                    var count = Math.Min(256 * 1024, payload.Length - offset);
                    await ctx.Response.Body.WriteAsync(payload.AsMemory(offset, count), ctx.RequestAborted);
                    await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                }
                return;
            }

            if (mode == "disconnect" && !isProbe && clientIp == "127.0.0.2")
            {
                if (Interlocked.Exchange(ref disconnectTrigger, 1) == 0)
                {
                    var fromD = range?.From ?? 0;
                    var toD = range?.To ?? payload.Length - 1;
                    ctx.Response.StatusCode = range != null ? 206 : 200;
                    if (range != null) ctx.Response.Headers.ContentRange = $"bytes {fromD}-{toD}/{payload.Length}";
                    ctx.Response.ContentType = "application/octet-stream";
                    ctx.Response.ContentLength = toD - fromD + 1;
                    var first = (int)Math.Min(64 * 1024, toD - fromD + 1);
                    await ctx.Response.Body.WriteAsync(payload.AsMemory((int)fromD, first), ctx.RequestAborted);
                    await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                    onNicBDisconnect?.Invoke();
                }
                await Task.Delay(Timeout.Infinite, ctx.RequestAborted);
                return;
            }

            var from = range?.From ?? 0;
            var to = range?.To ?? payload.Length - 1;
            var delay = !isProbe && mode == "slowtemp" ? 50 : !isProbe && mode == "agg" ? 20 : 0;
            var chunk = !isProbe && mode == "slowtemp" ? 64 * 1024 : !isProbe && mode == "agg" ? 128 * 1024 : 256 * 1024;
            await ServeRange(ctx, payload, from, to, chunk, delay);
        });

        await app.StartAsync();
        var baseUrl = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();

        EngineOptions Opts(string name) => new(Path.Combine(root, "perf-" + name, "state"), Path.Combine(root, "perf-" + name, "files"))
        {
            MinimumSegmentSize = 128 * 1024,
            RetryDelay = TimeSpan.FromMilliseconds(20),
            HeaderTimeout = TimeSpan.FromSeconds(5),
            IdleTimeout = TimeSpan.FromSeconds(5)
        };

        await test("Segment transient failures retry locally without cancelling healthy siblings", async () =>
        {
            singleFailCount = 0;
            siblingHits.Clear();
            await using var engine = new DownloadEngine(Opts("seg-retry") with { RetryCount = 4 });
            await engine.InitializeAsync();
            await engine.UpdateSettingsAsync(engine.Settings with { DownloadRetryCount = 0 });
            var id = await engine.AddAsync(new($"{baseUrl}/perf/single-seg-retry/file.bin", Connections: 8));
            var job = await Finish(engine, id);
            AssertHash(job, expectedHash);
            Assert(singleFailCount >= 3, "Segment 0 did not perform local retries");
            Assert(siblingHits.Count > 0 && siblingHits.Values.All(c => c == 1), "Healthy sibling segments were unnecessarily restarted");
        });

        await test("HTTP 429 rate-limiting adapts concurrency without failing", async () =>
        {
            rateLimitHits = 0;
            await using var engine = new DownloadEngine(Opts("ratelimit") with { RetryCount = 8, RetryDelay = TimeSpan.FromMilliseconds(25) });
            await engine.InitializeAsync();
            await engine.UpdateSettingsAsync(engine.Settings with { DownloadRetryCount = 0 });
            var id = await engine.AddAsync(new($"{baseUrl}/perf/ratelimit/file.bin", Connections: 16));
            var job = await Finish(engine, id);
            AssertHash(job, expectedHash);
            Assert(rateLimitHits > 0, "Fixture did not trigger 429 rate limiting");
        });

        await test("Hung socket times out and recovers without failing the job", async () =>
        {
            hungTriggered = 0;
            await using var engine = new DownloadEngine(Opts("hung") with { IdleTimeout = TimeSpan.FromSeconds(1.5), RetryCount = 3 });
            await engine.InitializeAsync();
            await engine.UpdateSettingsAsync(engine.Settings with { DownloadRetryCount = 0 });
            var id = await engine.AddAsync(new($"{baseUrl}/perf/hung-zero/file.bin", Connections: 8));
            var job = await Finish(engine, id);
            AssertHash(job, expectedHash);
            Assert(hungTriggered == 1, "Hung socket path was not exercised");
        });

        await test("Zombie slow tail connection is rescued without waiting for IdleTimeout", async () =>
        {
            zombieTriggered = 0;
            await using var engine = new DownloadEngine(Opts("zombie") with { IdleTimeout = TimeSpan.FromSeconds(45), RetryCount = 0 });
            await engine.InitializeAsync();
            await engine.UpdateSettingsAsync(engine.Settings with { DownloadRetryCount = 0 });
            var id = await engine.AddAsync(new($"{baseUrl}/perf/zombie-tail/file.bin", Connections: 8));
            var job = await Finish(engine, id);
            AssertHash(job, expectedHash);
            Assert(zombieTriggered == 1, "Zombie tail socket was not exercised");
        });

        await test("Write coalescing and double-buffering stay byte-exact across pause and resume", async () =>
        {
            await using var engine = new DownloadEngine(Opts("coalesce") with { BufferSize = 64 * 1024 });
            var id = await engine.AddAsync(new($"{baseUrl}/perf/tiny-chunks/file.bin", Connections: 4));
            await WaitFor(engine, id, j => j.Status == DownloadStatus.Downloading && j.DownloadedBytes >= 500_000);
            await engine.PauseAsync(id);
            var pausedBytes = engine.GetDownloads().Single(j => j.Id == id).DownloadedBytes;
            Assert(pausedBytes > 0 && pausedBytes < payload.Length, "Did not pause mid-download");
            await engine.ResumeAsync(id);
            var job = await Finish(engine, id);
            AssertHash(job, expectedHash);
        });

        await test("Expired redirect refreshes once across parallel workers", async () =>
        {
            redirectVersion = 1;
            redirectCalls = 0;
            await using var engine = new DownloadEngine(Opts("singleflight") with { RetryCount = 0 });
            await engine.InitializeAsync();
            await engine.UpdateSettingsAsync(engine.Settings with { DownloadRetryCount = 0 });
            var id = await engine.AddAsync(new($"{baseUrl}/perf-redirect", Connections: 8));
            var job = await Finish(engine, id);
            AssertHash(job, expectedHash);
            Assert(redirectCalls is >= 2 and <= 3, $"Expected singleflight redirect refresh (2-3 calls), saw {redirectCalls}");
        });

        await test("Delta persistence preserves unrelated history and increments StateVersion", async () =>
        {
            var opts = Opts("delta-save");
            Guid activeId;
            var seed = new List<DownloadData>();
            for (var i = 0; i < 30; i++)
            {
                seed.Add(new DownloadData
                {
                    Id = Guid.NewGuid(),
                    Url = $"{baseUrl}/perf/ok/file.bin",
                    FileName = $"hist-{i:00}.bin",
                    Directory = opts.DefaultDownloadDirectory,
                    Status = DownloadStatus.Completed,
                    TotalBytes = 100,
                    Connections = 1,
                    CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-i),
                    Segments = [new SegmentData { Start = 0, End = 99, DownloadedBytes = 100 }]
                });
            }
            Directory.CreateDirectory(opts.StateDirectory);
            var store = new DownloadStore(opts.StateDirectory);
            await store.InitializeAsync();
            await store.SaveAsync(new DownloadSettings { DownloadDirectory = opts.DefaultDownloadDirectory }, seed);

            await using (var engine = new DownloadEngine(opts))
            {
                await engine.InitializeAsync();
                var v0 = engine.StateVersion;
                activeId = await engine.AddAsync(new($"{baseUrl}/perf/ok/file.bin", "fresh.bin", Connections: 4));
                Assert(engine.StateVersion > v0, "StateVersion did not advance on AddAsync");
                var job = await Finish(engine, activeId);
                AssertHash(job, expectedHash);
            }

            await using var restored = new DownloadEngine(opts);
            await restored.InitializeAsync();
            var all = restored.GetDownloads();
            Assert(all.Count == 31, $"Expected 31 persisted jobs, got {all.Count}");
            Assert(all.Any(j => j.Id == activeId && j.Status == DownloadStatus.Completed), "New completed job missing after delta save");
            Assert(all.Count(j => j.FileName.StartsWith("hist-", StringComparison.Ordinal)) == 30, "Historical jobs lost after delta save");
        });

        await test("YouTube parallel stream transfer and HLS high concurrency retry transient chunk failures", async () =>
        {
            var mediaBytes = new byte[5 * 1024 * 1024];
            new Random(123).NextBytes(mediaBytes);
            using var mediaHandler = new ParallelMediaHandler(mediaBytes);
            using var mediaHttp = new HttpClient(mediaHandler);
            var stream = new YouTubeStream(137, "https://fixture.googlevideo.com/videoplayback", null, "video/mp4", 1080, 2_000_000, mediaBytes.Length, false, true, DateTimeOffset.FromUnixTimeSeconds(1700000000));
            var manifest = new YouTubeManifest("BaW_jenozKc", "parallel", [stream], null);
            var mediaDir = Path.Combine(root, "perf-yt-parallel");
            Directory.CreateDirectory(mediaDir);
            var outFile = await YouTubeMedia.DownloadStreamAsync(mediaHttp, manifest, stream, mediaDir, (_, _) => { }, default, connections: 4);
            Assert(mediaHandler.PeakConcurrent >= 2, $"Expected parallel chunk requests, peak was {mediaHandler.PeakConcurrent}");
            Assert(mediaHandler.TransientTriggered == 1, "Transient chunk failure was not exercised");
            Assert(SHA256.HashData(await File.ReadAllBytesAsync(outFile)).SequenceEqual(SHA256.HashData(mediaBytes)), "Parallel YouTube stream bytes mismatch");

            using var hlsHandler = new ConcurrentHlsHandler();
            using var hlsHttp = new HttpClient(hlsHandler);
            var hlsStream = new YouTubeStream(-1, "https://fixture.googlevideo.com/media.m3u8", null, "video/mp4", 720, 1_000_000, null, true, true, null, true);
            var hlsDir = Path.Combine(root, "perf-hls-parallel");
            await YouTubeHls.DownloadAsync(hlsHttp, hlsStream, hlsDir, (_, _) => { }, default, maxConnections: 8);
            Assert(hlsHandler.PeakConcurrent > 4, $"Expected HLS concurrency > 4, peak was {hlsHandler.PeakConcurrent}");
            Assert(hlsHandler.TransientTriggered == 1, "HLS per-segment transient retry was not exercised");
            Assert(Directory.GetFiles(hlsDir, "*.ts").Length == 12, "Missing HLS segment files");
        });

        await test("Hung pre-header socket is rescued before HeaderTimeout without failing", async () =>
        {
            preHeaderHangTriggered = 0;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await using var engine = new DownloadEngine(Opts("preheader") with { HeaderTimeout = TimeSpan.FromSeconds(25), IdleTimeout = TimeSpan.FromSeconds(25), RetryCount = 0 });
            await engine.InitializeAsync();
            await engine.UpdateSettingsAsync(engine.Settings with { DownloadRetryCount = 0 });
            var id = await engine.AddAsync(new($"{baseUrl}/perf/preheader-hang/file.bin", Connections: 8));
            var job = await Finish(engine, id);
            AssertHash(job, expectedHash);
            Assert(preHeaderHangTriggered == 1, "Pre-header hang was not exercised");
            Assert(watch.Elapsed < TimeSpan.FromSeconds(14), $"Pre-header hang waited for full HeaderTimeout ({watch.Elapsed.TotalSeconds:F1}s)");
            if (OperatingSystem.IsWindows())
                Assert((File.GetAttributes(job.DestinationPath) & FileAttributes.SparseFile) == 0, "Completed file retained sparse attribute");
        });

        await test("Idle workers stay available to split segments whose headers arrive late", async () =>
        {
            delayedHeaderTriggered = 0;
            await using var engine = new DownloadEngine(Opts("delayed-header") with { HeaderTimeout = TimeSpan.FromSeconds(15), IdleTimeout = TimeSpan.FromSeconds(30), RetryCount = 0 });
            await engine.InitializeAsync();
            await engine.UpdateSettingsAsync(engine.Settings with { DownloadRetryCount = 0 });
            var id = await engine.AddAsync(new($"{baseUrl}/perf/delayed-header/file.bin", Connections: 8));
            var job = await Finish(engine, id);
            AssertHash(job, expectedHash);
            Assert(delayedHeaderTriggered == 1, "Delayed header path was not exercised");
            Assert(job.Segments.Count > 8, $"Idle workers exited before helping delayed slow segment (segments={job.Segments.Count})");
        });

        await test("Repeated transient disconnects after forward progress reset segment retry budget", async () =>
        {
            flakyDisconnects = 0;
            await using var engine = new DownloadEngine(Opts("flaky-progress") with { RetryCount = 1 });
            await engine.InitializeAsync();
            await engine.UpdateSettingsAsync(engine.Settings with { DownloadRetryCount = 0 });
            var id = await engine.AddAsync(new($"{baseUrl}/perf/flaky-progress/file.bin", Connections: 1));
            var job = await Finish(engine, id);
            AssertHash(job, expectedHash);
            Assert(flakyDisconnects == 5, $"Expected 5 attempts across 4 resets, saw {flakyDisconnects}");
        });

        await test("Adaptive concurrency gate recovers automatically after rate-limit cooldown", async () =>
        {
            var gate = new AdaptiveConcurrencyGate(8, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(40));
            for (var i = 0; i < 4; i++) await gate.AcquireAsync(default);
            gate.ReportRateLimit();
            Assert(gate.CurrentLimit == 4, $"Expected halved limit 4, got {gate.CurrentLimit}");
            gate.TryRecover();
            Assert(gate.CurrentLimit == 4, "Recovered prematurely before rate-limit cooldown");
            var waiter = gate.AcquireAsync(default).AsTask();
            Assert(!waiter.IsCompleted, "Waiter acquired permit beyond halved limit");
            await Task.Delay(70);
            gate.TryRecover();
            Assert(gate.CurrentLimit == 5, $"Expected recovered limit 5, got {gate.CurrentLimit}");
            await waiter.WaitAsync(TimeSpan.FromSeconds(1));
            for (var i = 0; i < 5; i++) gate.Release();
        });

        await test("Network interfaces persist across restart and strict single-route fails when offline", async () =>
        {
            var nicAUp = 1;
            var opts = Opts("net-persist") with
            {
                RetryCount = 1,
                RetryDelay = TimeSpan.FromMilliseconds(10),
                ResolveNetworkBinding = id => id switch
                {
                    "nic-a" when Volatile.Read(ref nicAUp) == 1 => new(IPAddress.Loopback, null, null, null, AllowLoopback: true),
                    _ => null
                }
            };
            Guid id;
            string dest;
            await using (var engine = new DownloadEngine(opts))
            {
                await engine.InitializeAsync();
                id = await engine.AddAsync(new($"{baseUrl}/multi-net/ok/file.bin", "pinned.bin", Connections: 4, NetworkInterfaces: ["nic-a"]));
                var done = await WaitFor(engine, id, d => d.Status == DownloadStatus.Completed);
                dest = done.DestinationPath;
                Assert(done.NetworkInterfaces is ["nic-a"], $"Expected persisted ['nic-a'], got [{string.Join(',', done.NetworkInterfaces ?? [])}]");
            }
            Assert(SHA256.HashData(await File.ReadAllBytesAsync(dest)).SequenceEqual(expectedHash), "Pinned single-route SHA mismatch");

            await using (var reloaded = new DownloadEngine(opts))
            {
                await reloaded.InitializeAsync();
                var snap = reloaded.GetDownloads().Single(d => d.Id == id);
                Assert(snap.NetworkInterfaces is ["nic-a"], $"Reloaded snapshot lost NetworkInterfaces: [{string.Join(',', snap.NetworkInterfaces ?? [])}]");

                Volatile.Write(ref nicAUp, 0);
                var failId = await reloaded.AddAsync(new($"{baseUrl}/multi-net/ok/file.bin", "pinned-offline.bin", Connections: 2, NetworkInterfaces: ["nic-a"]));
                var deadline = DateTime.UtcNow.AddSeconds(10);
                DownloadSnapshot? failed = null;
                while (DateTime.UtcNow < deadline)
                {
                    failed = reloaded.GetDownloads().Single(d => d.Id == failId);
                    if (failed.Status == DownloadStatus.Failed) break;
                    if (failed.Status == DownloadStatus.Completed) throw new Exception("Pinned offline route silently fell back to default route");
                    await Task.Delay(25);
                }
                Assert(failed?.Status == DownloadStatus.Failed, $"Expected pinned offline download to fail cleanly, got {failed?.Status}");
            }
        });

        await test("Multi-internet aggregates work across multiple adapters with byte-exact SHA-256", async () =>
        {
            var opts = Opts("net-agg") with
            {
                MinimumSegmentSize = 256 * 1024,
                ResolveNetworkBinding = id => id switch
                {
                    "nic-a" => new(IPAddress.Parse("127.0.0.1"), null, null, null, AllowLoopback: true),
                    "nic-b" => new(IPAddress.Parse("127.0.0.2"), null, null, null, AllowLoopback: true),
                    _ => null
                }
            };
            await using var engine = new DownloadEngine(opts);
            await engine.InitializeAsync();
            var id = await engine.AddAsync(new($"{baseUrl}/multi-net/agg/file.bin", "agg.bin", Connections: 4, NetworkInterfaces: ["nic-a", "nic-b"]));
            var done = await WaitFor(engine, id, d => d.Status == DownloadStatus.Completed);
            Assert(SHA256.HashData(await File.ReadAllBytesAsync(done.DestinationPath)).SequenceEqual(expectedHash), "Multi-internet aggregate SHA mismatch");
            Assert(multiNetIps.GetValueOrDefault("agg:127.0.0.1") > 0 && multiNetIps.GetValueOrDefault("agg:127.0.0.2") > 0,
                $"Expected traffic on both routes, got 127.0.0.1={multiNetIps.GetValueOrDefault("agg:127.0.0.1")}, 127.0.0.2={multiNetIps.GetValueOrDefault("agg:127.0.0.2")}");
        });

        await test("Multi-internet mid-download adapter disconnect seamlessly fails over to healthy adapter", async () =>
        {
            var nicBUp = 1;
            Volatile.Write(ref disconnectTrigger, 0);
            onNicBDisconnect = () => Volatile.Write(ref nicBUp, 0);
            var opts = Opts("net-disconnect") with
            {
                IdleTimeout = TimeSpan.FromSeconds(45),
                MinimumSegmentSize = 512 * 1024,
                ResolveNetworkBinding = id => id switch
                {
                    "nic-a" => new(IPAddress.Parse("127.0.0.1"), null, null, null, AllowLoopback: true),
                    "nic-b" when Volatile.Read(ref nicBUp) == 1 => new(IPAddress.Parse("127.0.0.2"), null, null, null, AllowLoopback: true),
                    _ => null
                }
            };
            await using var engine = new DownloadEngine(opts);
            await engine.InitializeAsync();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var id = await engine.AddAsync(new($"{baseUrl}/multi-net/disconnect/file.bin", "failover.bin", Connections: 4, NetworkInterfaces: ["nic-a", "nic-b"]));
            var done = await WaitFor(engine, id, d => d.Status == DownloadStatus.Completed);
            sw.Stop();
            onNicBDisconnect = null;
            Assert(sw.Elapsed < TimeSpan.FromSeconds(15), $"Disconnect failover took too long ({sw.Elapsed.TotalSeconds:F1}s); watchdog did not rescue dead route promptly");
            Assert(SHA256.HashData(await File.ReadAllBytesAsync(done.DestinationPath)).SequenceEqual(expectedHash), "Disconnect failover SHA mismatch");
        });

        await test("Multi-internet excludes IP-locked 403 adapter and finishes on working adapter", async () =>
        {
            var opts = Opts("net-ipblock") with
            {
                ResolveNetworkBinding = id => id switch
                {
                    "nic-a" => new(IPAddress.Parse("127.0.0.1"), null, null, null, AllowLoopback: true),
                    "nic-b" => new(IPAddress.Parse("127.0.0.2"), null, null, null, AllowLoopback: true),
                    _ => null
                }
            };
            await using var engine = new DownloadEngine(opts);
            await engine.InitializeAsync();
            var id = await engine.AddAsync(new($"{baseUrl}/multi-net/ipblock/file.bin", "ipblock.bin", Connections: 4, NetworkInterfaces: ["nic-b", "nic-a"]));
            var done = await WaitFor(engine, id, d => d.Status == DownloadStatus.Completed);
            Assert(SHA256.HashData(await File.ReadAllBytesAsync(done.DestinationPath)).SequenceEqual(expectedHash), "403 route exclusion SHA mismatch");
        });

        await test("Multi-internet handles non-range server failover cleanly from offset 0", async () =>
        {
            Volatile.Write(ref noRangeAbortTrigger, 0);
            var opts = Opts("net-norange") with
            {
                ResolveNetworkBinding = id => id switch
                {
                    "nic-a" => new(IPAddress.Parse("127.0.0.1"), null, null, null, AllowLoopback: true),
                    "nic-b" => new(IPAddress.Parse("127.0.0.2"), null, null, null, AllowLoopback: true),
                    _ => null
                }
            };
            await using var engine = new DownloadEngine(opts);
            await engine.InitializeAsync();
            var id = await engine.AddAsync(new($"{baseUrl}/multi-net/norange/file.bin", "norange.bin", Connections: 4, NetworkInterfaces: ["nic-a", "nic-b"]));
            var done = await WaitFor(engine, id, d => d.Status == DownloadStatus.Completed);
            Assert(Volatile.Read(ref noRangeAbortTrigger) == 1, "Expected initial non-range stream abort to exercise offset-0 reset");
            Assert(SHA256.HashData(await File.ReadAllBytesAsync(done.DestinationPath)).SequenceEqual(expectedHash), "Non-range route failover SHA mismatch");
        });

        await test("NetworkAdapters enumerates active adapters and normalizes selections", async () =>
        {
            var adapters = NetworkAdapters.GetAvailableAdapters();
            Assert(adapters.Count(a => a.IsPrimary) <= 1, "At most one primary network adapter can be flagged");
            if (adapters.Count > 0)
            {
                Assert(adapters[0].IsPrimary, "Primary adapter must be ordered first");
                Assert(adapters.All(a => !string.IsNullOrWhiteSpace(a.Id) && !string.IsNullOrWhiteSpace(a.Name)), "Adapters must have non-empty id and name");
            }
            var normalized = NetworkAdapters.NormalizeSelection(["  NIC-B ", "nic-a", "nic-b", ""]);
            Assert(normalized.SequenceEqual(["NIC-B", "nic-a"]), $"Unexpected normalization: [{string.Join(',', normalized)}]");
            await Task.CompletedTask;
        });

        await test("Temporary directory isolates partials across pause/restart and supports cross-volume atomic move", async () =>
        {
            var baseOpts = Opts("temp-isolation") with { ForceCrossVolumeMove = true };
            var tempA = Path.Combine(root, "isolated-temp-a");
            var tempB = Path.Combine(root, "isolated-temp-b");
            Guid id;
            await using (var engine = new DownloadEngine(baseOpts))
            {
                await engine.InitializeAsync();
                await engine.UpdateSettingsAsync(engine.Settings with { TemporaryDirectory = tempA });
                id = await engine.AddAsync(new($"{baseUrl}/multi-net/slowtemp/file.bin", "cross-move.bin", Connections: 2));
                await WaitFor(engine, id, d => d.Status == DownloadStatus.Downloading && d.DownloadedBytes > 100_000);
                var partialFiles = Directory.GetFiles(Path.Combine(tempA, ".flux-partials"));
                Assert(partialFiles.Length == 1, $"Expected partial inside tempA, found {partialFiles.Length}");
                Assert(!Directory.Exists(Path.Combine(baseOpts.DefaultDownloadDirectory, ".flux-partials")),
                    "Destination directory should not receive .flux-partials when TemporaryDirectory is set");
                await engine.PauseAsync(id);
                await engine.UpdateSettingsAsync(engine.Settings with { TemporaryDirectory = tempB });
            }
            await using (var resumed = new DownloadEngine(baseOpts))
            {
                await resumed.InitializeAsync();
                await resumed.ResumeAsync(id);
                var done = await WaitFor(resumed, id, d => d.Status == DownloadStatus.Completed);
                Assert(SHA256.HashData(await File.ReadAllBytesAsync(done.DestinationPath)).SequenceEqual(expectedHash), "Cross-volume moved SHA mismatch");
                Assert(done.DestinationPath.StartsWith(baseOpts.DefaultDownloadDirectory, StringComparison.OrdinalIgnoreCase), "Final file did not land in destination directory");
                Assert(!Directory.EnumerateFiles(Path.Combine(tempA, ".flux-partials")).Any(), "Partial file remained in tempA after completion");
                Assert(!Directory.EnumerateFiles(baseOpts.DefaultDownloadDirectory, ".flux-moving-*").Any(), "Staging temp file remained in destination directory");
            }
        });

        await test("Removing paused download cleans partial from custom temporary directory", async () =>
        {
            var opts = Opts("temp-remove");
            var tempDir = Path.Combine(root, "temp-remove-store");
            await using var engine = new DownloadEngine(opts);
            await engine.InitializeAsync();
            await engine.UpdateSettingsAsync(engine.Settings with { TemporaryDirectory = tempDir });
            var id = await engine.AddAsync(new($"{baseUrl}/multi-net/slowtemp/file.bin", "remove-me.bin", Connections: 1));
            await WaitFor(engine, id, d => d.Status == DownloadStatus.Downloading && d.DownloadedBytes > 64_000);
            await engine.RemoveAsync(id);
            Assert(!Directory.EnumerateFiles(Path.Combine(tempDir, ".flux-partials")).Any(), "Removed partial left behind in custom temporary directory");
        });

        await app.StopAsync();
    }

    private static async Task ServeRange(HttpContext ctx, byte[] payload, long from, long to, int chunkSize, int delayMs)
    {
        if (ctx.Request.Headers.ContainsKey("Range"))
        {
            ctx.Response.StatusCode = 206;
            ctx.Response.Headers.ContentRange = $"bytes {from}-{to}/{payload.Length}";
        }
        else { from = 0; to = payload.Length - 1; }
        ctx.Response.ContentType = "application/octet-stream";
        ctx.Response.ContentLength = to - from + 1;
        for (var offset = from; offset <= to;)
        {
            var count = (int)Math.Min(chunkSize, to - offset + 1);
            await ctx.Response.Body.WriteAsync(payload.AsMemory((int)offset, count), ctx.RequestAborted);
            await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            offset += count;
            if (delayMs > 0 && offset <= to) await Task.Delay(delayMs, ctx.RequestAborted);
        }
    }

    private static void Assert(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static async Task<DownloadSnapshot> WaitFor(DownloadEngine engine, Guid id, Func<DownloadSnapshot, bool> predicate)
    {
        var deadline = DateTime.UtcNow.AddSeconds(25);
        while (DateTime.UtcNow < deadline)
        {
            var job = engine.GetDownloads().Single(j => j.Id == id);
            if (predicate(job)) return job;
            if (job.Status == DownloadStatus.Failed) throw new Exception("Download failed: " + job.Error);
            await Task.Delay(20);
        }
        throw new TimeoutException("Download timed out in status: " + engine.GetDownloads().Single(j => j.Id == id).Status);
    }
    private static Task<DownloadSnapshot> Finish(DownloadEngine engine, Guid id) => WaitFor(engine, id, j => j.Status == DownloadStatus.Completed);
    private static void AssertHash(DownloadSnapshot job, byte[] expectedHash)
    {
        Assert(SHA256.HashData(File.ReadAllBytes(job.DestinationPath)).SequenceEqual(expectedHash), "SHA-256 mismatch");
    }

    private sealed class ParallelMediaHandler(byte[] bytes) : HttpMessageHandler
    {
        private int _active, _peak, _transient;
        public int PeakConcurrent => _peak;
        public int TransientTriggered => _transient;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var cur = Interlocked.Increment(ref _active);
            int p;
            do { p = _peak; if (cur <= p) break; } while (Interlocked.CompareExchange(ref _peak, cur, p) != p);
            try
            {
                await Task.Delay(35, token);
                var range = request.Headers.Range!.Ranges.Single();
                var start = range.From!.Value;
                var end = Math.Min(range.To ?? bytes.Length - 1, bytes.Length - 1);
                if (start == 1024 * 1024 && Interlocked.Exchange(ref _transient, 1) == 0)
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(bytes, (int)start, (int)(end - start + 1))
                };
                response.Content.Headers.ContentLength = end - start + 1;
                response.Content.Headers.ContentRange = new(start, end, bytes.Length);
                return response;
            }
            finally { Interlocked.Decrement(ref _active); }
        }
    }

    private sealed class ConcurrentHlsHandler : HttpMessageHandler
    {
        private int _active, _peak, _transient;
        private readonly byte[] _segmentBytes = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        public int PeakConcurrent => _peak;
        public int TransientTriggered => _transient;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith(".m3u8"))
            {
                var lines = string.Join('\n', Enumerable.Range(0, 12).Select(i => $"#EXTINF:1,\nseg{i}.ts"));
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"#EXTM3U\n{lines}\n#EXT-X-ENDLIST") };
            }
            var cur = Interlocked.Increment(ref _active);
            int p;
            do { p = _peak; if (cur <= p) break; } while (Interlocked.CompareExchange(ref _peak, cur, p) != p);
            try
            {
                await Task.Delay(50, token);
                if (request.RequestUri.AbsolutePath.EndsWith("seg3.ts") && Interlocked.Exchange(ref _transient, 1) == 0)
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(_segmentBytes) };
            }
            finally { Interlocked.Decrement(ref _active); }
        }
    }
}
