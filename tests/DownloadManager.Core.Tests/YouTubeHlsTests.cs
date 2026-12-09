using DownloadManager.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;

internal static class YouTubeHlsTests
{
    private const string Id = "BaW_jenozKc";
    private const string Origin = "https://fixture.googlevideo.com/";
    private const string Master = "#EXTM3U\n#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"main\",NAME=\"Main, audio\",DEFAULT=YES,URI=\"audio.m3u8\"\n#EXT-X-STREAM-INF:BANDWIDTH=1000000,CODECS=\"avc1.4d401f,mp4a.40.2\",RESOLUTION=64x64,AUDIO=\"main\"\nvideo.m3u8\n";
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    public static async Task RunAsync(string root, Func<string, Func<Task>, Task> test)
    {
        await test("HLS master preserves quoted attributes and matching audio renditions", () =>
        {
            var streams = YouTubeHls.ParseMaster(Master, Origin + "master.m3u8");
            var manifest = new YouTubeManifest(Id, "HLS", streams, null);
            var pair = YouTubeExtractor.Select(manifest, "64");
            Check(pair.Video.Hls && pair.Video.Height == 64 && !pair.Video.Audio && pair.Audio?.Url == Origin + "audio.m3u8", "Wrong HLS audio/video pairing");
            Check(YouTubeExtractor.Select(manifest, "mp3").Video is { Audio: true, Video: false, Hls: true }, "MP3 should use the audio rendition");
            try { YouTubeHls.ParseMaster("#EXTM3U\n#EXT-X-SESSION-KEY:METHOD=SAMPLE-AES,URI=\"key\"\n" + Master[8..], Origin + "master.m3u8"); throw new Exception("Encrypted master accepted"); }
            catch (InvalidDataException) { }
            return Task.CompletedTask;
        });
        await test("HLS media parses initialization ranges, implicit offsets and discontinuities", () =>
        {
            var media = YouTubeHls.ParseMedia("#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:12\n#EXT-X-MAP:URI=\"single.mp4\",BYTERANGE=\"100@0\"\n#EXTINF:2.5,\n#EXT-X-BYTERANGE:200@100\nsingle.mp4\n#EXT-X-DISCONTINUITY\n#EXTINF:1.25,\n#EXT-X-BYTERANGE:150\nsingle.mp4\n#EXT-X-ENDLIST", Origin + "video.m3u8");
            Check(media.Sequence == 12 && media.Segments.Count == 2 && media.Segments[0].Init is { Offset: 0, Length: 100 } &&
                media.Segments[1].Media is { Offset: 300, Length: 150 } && media.Segments[1].Discontinuity, "HLS range parsing failed");
            return Task.CompletedTask;
        });
        await test("HLS rejects live, encrypted, incomplete and untrusted playlists", () =>
        {
            foreach (var value in new[] {
                "#EXTM3U\n#EXTINF:1,\npart.ts", // Ongoing live.
                "#EXTM3U\n#EXT-X-KEY:METHOD=AES-128,URI=\"key\"\n#EXTINF:1,\npart.ts\n#EXT-X-ENDLIST",
                "#EXTM3U\n#EXTINF:1,\n#EXT-X-ENDLIST",
                "#EXTM3U\n#EXTINF:1,\n#EXT-X-BYTERANGE:10\npart.ts\n#EXT-X-ENDLIST",
                "#EXTM3U\n#EXTINF:1,\nhttps://other.example/media\n#EXT-X-ENDLIST",
                "#EXTM3U\n#EXTINF:1,\nfile:///C:/test.mp4\n#EXT-X-ENDLIST" })
            {
                try { YouTubeHls.ParseMedia(value, Origin + "video.m3u8"); throw new Exception("Unsafe/incomplete playlist accepted"); }
                catch (InvalidDataException) { }
            }
            return Task.CompletedTask;
        });
        await test("HLS keeps only complete segments and resumes without fetching them again", async () =>
        {
            var directory = Path.Combine(root, "hls-resume");
            using var handler = new SegmentHandler(); using var http = new HttpClient(handler);
            var stream = new YouTubeStream(-1, Origin + "media.m3u8", null, "audio/mp4", 0, 0, null, true, false, null, true);
            var output = await YouTubeHls.DownloadAsync(http, stream, directory, (_, _) => { }, default);
            var local = await File.ReadAllTextAsync(output);
            Check(!local.Contains("https://") && !local.Contains("BYTERANGE") && local.Contains("#EXT-X-ENDLIST"), "FFmpeg input contains remote URLs");
            Check(Directory.GetFiles(directory, "*.ts").All(p => File.ReadAllBytes(p).SequenceEqual(handler.Bytes)), "Downloaded segment is corrupt");
            var transfers = handler.Transfers;
            await YouTubeHls.DownloadAsync(http, stream, directory, (_, _) => { }, default);
            Check(transfers == handler.Transfers, "Complete chunks were fetched again");
            var interrupted = Path.Combine(root, "hls-interrupted");
            handler.Truncate = true;
            try { await YouTubeHls.DownloadAsync(http, stream, interrupted, (_, _) => { }, default); throw new Exception("Truncated segment accepted"); }
            catch (HttpRequestException) { }
            Check(Directory.GetFiles(interrupted, "*.partial").Length == 0 && Directory.GetFiles(interrupted, "*.ts").Length == 0, "Incomplete chunks marked complete");
            handler.Truncate = false;
            await YouTubeHls.DownloadAsync(http, stream, interrupted, (_, _) => { }, default);
        });
        await test("HLS validates byte-range responses and honors cancellation", async () =>
        {
            using var handler = new SegmentHandler { ByteRange = true }; using var http = new HttpClient(handler);
            var stream = new YouTubeStream(-1, Origin + "media.m3u8", null, "video/mp4", 64, 0, null, true, true, null, true);
            await YouTubeHls.DownloadAsync(http, stream, Path.Combine(root, "hls-range"), (_, _) => { }, default);
            handler.InvalidRange = true;
            try { await YouTubeHls.DownloadAsync(http, stream, Path.Combine(root, "hls-bad-range"), (_, _) => { }, default); throw new Exception("Invalid range accepted"); }
            catch (InvalidDataException) { }
            handler.InvalidRange = false;
            using var pause = new CancellationTokenSource();
            var directory = Path.Combine(root, "hls-pause");
            try { await YouTubeHls.DownloadAsync(http, stream, directory, (_, _) => pause.Cancel(), pause.Token); throw new Exception("Pause ignored"); }
            catch (OperationCanceledException) when (pause.IsCancellationRequested) { }
            Check(!Directory.EnumerateFiles(directory, "*.partial").Any(), "Pause left unfinished segments");
            await YouTubeHls.DownloadAsync(http, stream, directory, (_, _) => { }, default);
        });

        var work = Path.Combine(root, "hls-integration"); Directory.CreateDirectory(work);
        var ffmpeg = Path.Combine(AppContext.BaseDirectory, "MediaTools", "ffmpeg.exe");
        foreach (var audio in new[] { true, false })
        {
            var info = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = work };
            foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", audio ? "sine=frequency=440:duration=0.5" : "color=c=black:s=64x64:d=0.5" }
                .Concat(audio ? new[] { "-c:a", "aac" } : new[] { "-an", "-c:v", "libx264" })
                .Concat(["-f", "hls", "-hls_time", "0.2", "-hls_segment_type", "fmp4", "-hls_flags", "single_file", audio ? "audio.m3u8" : "video.m3u8"])) info.ArgumentList.Add(arg);
            using var process = Process.Start(info)!; await process.WaitForExitAsync(); Check(process.ExitCode == 0, "HLS fixture generation failed");
        }
        var content = Directory.GetFiles(work).ToDictionary(p => Path.GetFileName(p), File.ReadAllBytes);
        using var certificate = TestCertificates.Create();
        var builder = WebApplication.CreateBuilder(); builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => l.UseHttps(certificate)));
        await using var app = builder.Build();
        var visits = new ConcurrentQueue<string>(); var expire = 0;
        app.Run(async context =>
        {
            visits.Enqueue(context.Request.Path);
            if (context.Request.Path == "/watch")
            {
                await context.Response.WriteAsync("<script>ytcfg.set({\"VISITOR_DATA\":\"fixture-visitor\"});var ytInitialPlayerResponse={\"playabilityStatus\":{\"status\":\"OK\"},\"videoDetails\":{\"videoId\":\"" + Id + "\"}};</script>"); return;
            }
            if (context.Request.Path == "/youtubei/v1/player")
            {
                using var body = await JsonDocument.ParseAsync(context.Request.Body);
                var client = body.RootElement.GetProperty("context").GetProperty("client");
                Check(client.GetProperty("clientName").GetString() == "VISIONOS" && client.GetProperty("visitorData").GetString() == "fixture-visitor", "HLS client lost the visitor context");
                Check(context.Request.Headers["X-Youtube-Client-Name"] == "101", "Incorrect client identity");
                await context.Response.WriteAsJsonAsync(new { playabilityStatus = new { status = "OK" }, videoDetails = new { videoId = Id, title = "HLS fixture" }, streamingData = new { hlsManifestUrl = Origin + "master.m3u8" } }); return;
            }
            if (context.Request.Path == "/master.m3u8") { await context.Response.WriteAsync(Master); return; }
            if (content.TryGetValue(context.Request.Path.Value!.TrimStart('/'), out var bytes))
            {
                if (context.Request.Path.Value.EndsWith(".m4s") && Interlocked.CompareExchange(ref expire, 0, 1) == 1) { context.Response.StatusCode = 403; return; }
                var range = context.Request.GetTypedHeaders().Range?.Ranges.Single();
                var start = range?.From ?? 0; var end = Math.Min(range?.To ?? bytes.Length - 1, bytes.Length - 1);
                context.Response.StatusCode = range == null ? 200 : 206;
                if (range != null) context.Response.Headers.ContentRange = $"bytes {start}-{end}/{bytes.Length}";
                context.Response.ContentLength = end - start + 1;
                await context.Response.Body.WriteAsync(bytes.AsMemory((int)start, (int)(end - start + 1))); return;
            }
            context.Response.StatusCode = 404;
        });
        await app.StartAsync();
        var port = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()).Port;
        foreach (var protocol in Enum.GetValues<ProxyProtocol>())
        {
            await test($"Native HLS metadata, segments, video and MP3 use {protocol} proxy", async () =>
            {
                await using var proxy = new LocalTestProxy(protocol, "hls-user", "hls-password") { DestinationOverride = (_, _) => ("127.0.0.1", port) };
                var options = new EngineOptions(Path.Combine(work, protocol.ToString(), "state"), Path.Combine(work, protocol.ToString(), "files"))
                { ConfigureHttpHandler = h => h.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, _) => cert != null && (cert.GetCertHashString() == certificate.GetCertHashString() || cert.GetCertHashString() == proxy.Certificate.GetCertHashString()) };
                await using var engine = new DownloadEngine(options);
                await engine.InitializeAsync(); await engine.UpdateSettingsAsync(engine.Settings with { Proxy = proxy.Settings });
                var url = "https://www.youtube.com/watch?v=" + Id;
                var details = await engine.GetYouTubeDetailsAsync(url);
                Check(details.Title == "HLS fixture" && details.Choices.Any(c => c.Id == "mp3") && details.Choices.Any(c => c.Id == "64"), "HLS choices incorrect");
                var watchCount = visits.Count(v => v == "/watch"); expire = 1;
                foreach (var choice in new[] { "64", "mp3" })
                {
                    var id = await engine.AddAsync(new(url, choice == "mp3" ? "fixture.mp3" : "fixture.mkv", MediaChoice: choice));
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                    while (true)
                    {
                        timeout.Token.ThrowIfCancellationRequested();
                        var item = engine.GetDownloads().Single(d => d.Id == id);
                        if (item.Status == DownloadStatus.Failed) throw new Exception(item.Error);
                        if (item.Status == DownloadStatus.Completed) { Check(new FileInfo(item.DestinationPath).Length > 0, "HLS output missing"); break; }
                        await Task.Delay(40, timeout.Token);
                    }
                }
                Check(proxy.Authenticated > 0 && visits.Count(v => v == "/watch") >= watchCount + 3, "HLS refresh/proxy authentication failed");
            });
        }
        await app.StopAsync();
    }

    private sealed class SegmentHandler : HttpMessageHandler
    {
        public byte[] Bytes { get; } = Enumerable.Range(0, 200).Select(i => (byte)i).ToArray();
        public int Transfers;
        public bool ByteRange, InvalidRange, Truncate;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith(".m3u8"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("#EXTM3U\n#EXTINF:1,\n" + (ByteRange ? "#EXT-X-BYTERANGE:100@10\n" : "") + "part.ts\n#EXT-X-ENDLIST") });
            Interlocked.Increment(ref Transfers);
            var range = request.Headers.Range?.Ranges.Single();
            var start = (int)(range?.From ?? 0); var end = (int)(range?.To ?? Bytes.Length - 1);
            var response = new HttpResponseMessage(range == null ? HttpStatusCode.OK : HttpStatusCode.PartialContent) { Content = new ByteArrayContent(Bytes, start, Truncate ? 3 : end - start + 1) };
            response.Content.Headers.ContentLength = end - start + 1;
            if (range != null) response.Content.Headers.ContentRange = new(InvalidRange ? start + 1 : start, end, Bytes.Length);
            return Task.FromResult(response);
        }
    }
}
