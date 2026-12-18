using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using DownloadManager.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

internal static class GenericMediaTests
{
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }

    public static async Task RunAsync(string root, Func<string, Func<Task>, Task> test)
    {
        var work = Path.Combine(root, "generic-media-fixtures");
        var hlsWork = Path.Combine(work, "hls");
        var dashWork = Path.Combine(work, "dash");
        var directWork = Path.Combine(work, "direct");
        Directory.CreateDirectory(hlsWork);
        Directory.CreateDirectory(dashWork);
        Directory.CreateDirectory(directWork);

        var ffmpeg = Path.Combine(AppContext.BaseDirectory, "MediaTools", "ffmpeg.exe");

        // 1. Generate 720p & 360p HLS MPEG-TS streams (with audio), plus separate audio-only HLS
        await RunFfmpegAsync(ffmpeg, hlsWork,
            "-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", "color=c=navy:s=1280x720:d=0.6",
            "-f", "lavfi", "-i", "sine=frequency=520:duration=0.6",
            "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-shortest",
            "-f", "hls", "-hls_time", "0.3", "-hls_playlist_type", "vod", "v720.m3u8");

        await RunFfmpegAsync(ffmpeg, hlsWork,
            "-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", "color=c=green:s=640x360:d=0.6",
            "-f", "lavfi", "-i", "sine=frequency=440:duration=0.6",
            "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-shortest",
            "-f", "hls", "-hls_time", "0.3", "-hls_playlist_type", "vod", "v360.m3u8");

        // Encrypt v720 segments using AES-128-CBC to test encrypted generic HLS streams
        var hlsKey = RandomNumberGenerator.GetBytes(16);
        var hlsIv = RandomNumberGenerator.GetBytes(16);
        var v720Lines = (await File.ReadAllLinesAsync(Path.Combine(hlsWork, "v720.m3u8"))).ToList();
        var keyInserted = false;
        var encrypted720Playlist = new StringBuilder();
        using (var aes = Aes.Create())
        {
            aes.Key = hlsKey;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            foreach (var line in v720Lines)
            {
                if (!keyInserted && line.StartsWith("#EXTINF:", StringComparison.Ordinal))
                {
                    encrypted720Playlist.AppendLine($"#EXT-X-KEY:METHOD=AES-128,URI=\"hls.key\",IV=0x{Convert.ToHexString(hlsIv)}");
                    keyInserted = true;
                }
                if (!string.IsNullOrWhiteSpace(line) && !line.StartsWith('#'))
                {
                    var segName = line.Trim();
                    var segPath = Path.Combine(hlsWork, segName);
                    var encBytes = aes.EncryptCbc(await File.ReadAllBytesAsync(segPath), hlsIv, PaddingMode.PKCS7);
                    var encName = "enc-" + segName;
                    await File.WriteAllBytesAsync(Path.Combine(hlsWork, encName), encBytes);
                    encrypted720Playlist.AppendLine(encName);
                }
                else
                {
                    encrypted720Playlist.AppendLine(line);
                }
            }
        }
        await File.WriteAllTextAsync(Path.Combine(hlsWork, "v720-enc.m3u8"), encrypted720Playlist.ToString());

        // Master playlist without CODECS (typical of generic web players)
        var masterPlaylist =
            "#EXTM3U\n" +
            "#EXT-X-STREAM-INF:BANDWIDTH=2400000,RESOLUTION=1280x720\n" +
            "v720-enc.m3u8\n" +
            "#EXT-X-STREAM-INF:BANDWIDTH=800000,RESOLUTION=640x360\n" +
            "v360.m3u8\n";
        await File.WriteAllTextAsync(Path.Combine(hlsWork, "master.m3u8"), masterPlaylist);

        // 2. Generate real MPEG-DASH MPD + fMP4 chunks
        await RunFfmpegAsync(ffmpeg, dashWork,
            "-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", "color=c=darkred:s=854x480:d=0.6",
            "-f", "lavfi", "-i", "sine=frequency=660:duration=0.6",
            "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-shortest",
            "-f", "dash", "-seg_duration", "0.3", "-use_template", "1", "-use_timeline", "1", "manifest.mpd");

        // 3. Generate direct video files across distinct formats (MP4, WebM, MKV)
        await RunFfmpegAsync(ffmpeg, directWork,
            "-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", "color=c=black:s=640x360:d=0.6",
            "-f", "lavfi", "-i", "sine=frequency=440:duration=0.6",
            "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-shortest", "clip-360.mp4");

        await RunFfmpegAsync(ffmpeg, directWork,
            "-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", "color=c=blue:s=1280x720:d=0.6",
            "-f", "lavfi", "-i", "sine=frequency=550:duration=0.6",
            "-c:v", "libvpx", "-c:a", "libvorbis", "-shortest", "clip-720.webm");

        await RunFfmpegAsync(ffmpeg, directWork,
            "-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", "color=c=purple:s=1920x1080:d=0.4",
            "-f", "lavfi", "-i", "sine=frequency=600:duration=0.4",
            "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-shortest", "clip-1080.mkv");

        // 4. Split fMP4 video-only & audio-only streams (Instagram/Meta DASH direct stream pattern)
        await RunFfmpegAsync(ffmpeg, directWork,
            "-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", "color=c=teal:s=720x1280:d=0.6",
            "-an", "-c:v", "libx264", "-preset", "ultrafast",
            "-movflags", "frag_keyframe+empty_moov", "split-video-only.mp4");

        await RunFfmpegAsync(ffmpeg, directWork,
            "-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", "sine=frequency=480:duration=0.6",
            "-vn", "-c:a", "aac",
            "-movflags", "frag_keyframe+empty_moov", "split-audio-only.mp4");

        var hlsFiles = Directory.GetFiles(hlsWork).ToDictionary(p => Path.GetFileName(p), File.ReadAllBytes);
        var dashFiles = Directory.GetFiles(dashWork).ToDictionary(p => Path.GetFileName(p), File.ReadAllBytes);
        var directFiles = Directory.GetFiles(directWork).ToDictionary(p => Path.GetFileName(p), File.ReadAllBytes);

        const string expectedReferrer = "https://stream.example.test/watch/123";
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        var missingReferrerHits = new ConcurrentBag<string>();

        app.Run(async context =>
        {
            var path = context.Request.Path.Value ?? "/";
            var referer = context.Request.Headers.Referer.ToString();
            if (path.StartsWith("/protected/", StringComparison.Ordinal))
            {
                if (!string.Equals(referer, expectedReferrer, StringComparison.Ordinal))
                {
                    missingReferrerHits.Add(path + " got=" + referer);
                    context.Response.StatusCode = 403;
                    return;
                }
                path = path["/protected".Length..];
            }

            if (path == "/hls/hls.key")
            {
                await context.Response.Body.WriteAsync(hlsKey);
                return;
            }
            if (path.StartsWith("/hls/", StringComparison.Ordinal) &&
                hlsFiles.TryGetValue(path["/hls/".Length..], out var hlsBytes))
            {
                context.Response.ContentType = path.EndsWith(".m3u8", StringComparison.Ordinal)
                    ? "application/vnd.apple.mpegurl"
                    : "video/mp2t";
                await ServeWithRangeAsync(context, hlsBytes);
                return;
            }
            if (path.StartsWith("/dash/", StringComparison.Ordinal) &&
                dashFiles.TryGetValue(path["/dash/".Length..], out var dashBytes))
            {
                context.Response.ContentType = path.EndsWith(".mpd", StringComparison.Ordinal)
                    ? "application/dash+xml"
                    : "video/iso.segment";
                await ServeWithRangeAsync(context, dashBytes);
                return;
            }
            if (path == "/direct/extensionless")
            {
                context.Response.ContentType = "video/x-matroska";
                await ServeWithRangeAsync(context, directFiles["clip-1080.mkv"]);
                return;
            }
            if (path.StartsWith("/direct/", StringComparison.Ordinal) &&
                directFiles.TryGetValue(path["/direct/".Length..], out var directBytes))
            {
                context.Response.ContentType = path == "/direct/split-audio-only.mp4"
                    ? "audio/mp4"
                    : path.EndsWith(".webm", StringComparison.Ordinal)
                        ? "video/webm"
                        : path.EndsWith(".mkv", StringComparison.Ordinal)
                            ? "video/x-matroska"
                            : "video/mp4";
                await ServeWithRangeAsync(context, directBytes);
                return;
            }
            context.Response.StatusCode = 404;
        });

        await app.StartAsync();
        var port = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()).Port;
        var origin = $"http://127.0.0.1:{port}";

        try
        {
            await test("GenericMedia rejects live or DRM-protected DASH and supports all 25 video extensions", async () =>
            {
                foreach (var ext in new[] { ".mp4", ".m4v", ".mkv", ".webm", ".mov", ".avi", ".flv", ".f4v", ".wmv", ".asf", ".3gp", ".3g2", ".ogv", ".ogg", ".mpg", ".mpeg", ".m2v", ".ts", ".mts", ".m2ts", ".vob", ".rm", ".rmvb", ".divx", ".mxf" })
                    Check(GenericMedia.VideoExtensions.Contains(ext), $"Missing extension {ext}");

                using var http = new HttpClient();
                var liveFail = false;
                try
                {
                    await GenericMedia.DownloadAsync(origin + "/protected/dash/manifest.mpd", "dash:0", Path.Combine(work, "fail-ref"), null, http, (_, _) => { }, default);
                }
                catch (HttpRequestException) { liveFail = true; }
                Check(liveFail, "Missing referrer should be rejected by origin");
                Check(missingReferrerHits.Any(m => m.EndsWith("got=", StringComparison.Ordinal)), "Generic request leaked a bogus Referer header");
                missingReferrerHits.Clear();

                // Validate ParseMpd rejection of dynamic and DRM ContentProtection via temp HTTP routes
                var (secApp, secOrigin) = await StartValidationServerAsync();
                try
                {
                    var liveProbe = await GenericMedia.InspectAsync(new(secOrigin + "/live.mpd"), http, default);
                    Check(!liveProbe.Ok && !string.IsNullOrWhiteSpace(liveProbe.Error), "Dynamic MPD should not probe as supported VOD");
                    var drmProbe = await GenericMedia.InspectAsync(new(secOrigin + "/drm.mpd"), http, default);
                    Check(!drmProbe.Ok && !string.IsNullOrWhiteSpace(drmProbe.Error), "DRM-encrypted MPD should be rejected");
                }
                finally
                {
                    await secApp.StopAsync();
                    await secApp.DisposeAsync();
                }
            });

            await test("Generic HLS master without CODECS probes qualities, decrypts AES-128 segments, enforces Referrer and converts to MP3", async () =>
            {
                var options = new EngineOptions(Path.Combine(root, "gm-hls", "state"), Path.Combine(root, "gm-hls", "files"));
                await using var engine = new DownloadEngine(options);
                await engine.InitializeAsync();

                var probe = await engine.ProbeBrowserMediaAsync(new(
                    origin + "/protected/hls/master.m3u8",
                    expectedReferrer,
                    "AES Encrypted HLS Demo",
                    expectedReferrer,
                    [new(origin + "/protected/hls/master.m3u8")]));

                Check(probe.Ok && probe.Title == "AES Encrypted HLS Demo", "HLS probe failed");
                Check(probe.Choices.Any(c => c.Id == "hls:0") && probe.Choices.Any(c => c.Id == "hls:720") &&
                      probe.Choices.Any(c => c.Id == "hls:360") && probe.Choices.Any(c => c.Id == "mp3"),
                    "HLS master qualities or MP3 choice missing");

                foreach (var (choice, fileName) in new[] { ("hls:720", "aes-hls.mp4"), ("mp3", "aes-hls.mp3") })
                {
                    var id = await engine.AddAsync(new(
                        origin + "/protected/hls/master.m3u8",
                        fileName,
                        MediaChoice: choice,
                        Referrer: expectedReferrer));
                    var finished = await WaitForCompletedAsync(engine, id);
                    Check(new FileInfo(finished.DestinationPath).Length > 0, $"HLS output {fileName} was empty");
                    if (choice == "mp3")
                        Check(Path.GetExtension(finished.DestinationPath).Equals(".mp3", StringComparison.OrdinalIgnoreCase), "HLS MP3 file missing .mp3 extension");
                }
                Check(missingReferrerHits.IsEmpty, "Referrer header was missing on one or more HLS requests: " + string.Join(", ", missingReferrerHits));
            });

            await test("Generic DASH static MPD inspects resolutions, downloads video and converts audio to MP3", async () =>
            {
                var options = new EngineOptions(Path.Combine(root, "gm-dash", "state"), Path.Combine(root, "gm-dash", "files"));
                await using var engine = new DownloadEngine(options);
                await engine.InitializeAsync();

                var probe = await engine.ProbeBrowserMediaAsync(new(
                    expectedReferrer,
                    expectedReferrer,
                    "DASH Fixture",
                    expectedReferrer,
                    [new(origin + "/protected/dash/manifest.mpd")]));

                Check(probe.Ok && probe.Choices.Any(c => c.Id == "dash:480") && probe.Choices.Any(c => c.Id == "mp3"),
                    "DASH probe did not expose 480p and MP3 choices");

                foreach (var (choice, fileName) in new[] { ("dash:480", "dash-clip.mp4"), ("mp3", "dash-clip.mp3") })
                {
                    var id = await engine.AddAsync(new(
                        origin + "/protected/dash/manifest.mpd",
                        fileName,
                        MediaChoice: choice,
                        Referrer: expectedReferrer));
                    var finished = await WaitForCompletedAsync(engine, id);
                    Check(new FileInfo(finished.DestinationPath).Length > 0, $"DASH output {fileName} was empty");
                }
            });

            await test("Direct multi-format video probing (MKV/WebM/MP4), parallel download and MP3 conversion honor Referrer", async () =>
            {
                var options = new EngineOptions(Path.Combine(root, "gm-direct", "state"), Path.Combine(root, "gm-direct", "files"));
                await using var engine = new DownloadEngine(options);
                await engine.InitializeAsync();

                var probe = await engine.ProbeBrowserMediaAsync(new(
                    expectedReferrer,
                    expectedReferrer,
                    "Multi-Quality Player",
                    expectedReferrer,
                    [
                        new(origin + "/protected/direct/clip-360.mp4", "360p", 360, "video/mp4"),
                        new(origin + "/protected/direct/clip-720.webm", "720p", 720, "video/webm"),
                        new(origin + "/protected/direct/extensionless", "1080p", 1080, "video/x-matroska")
                    ]));

                Check(probe.Ok && probe.Choices.Count == 4, $"Expected 3 video qualities + MP3, got {probe.Choices.Count}");
                Check(probe.Choices[0].Label.Contains("1080p", StringComparison.Ordinal) &&
                      probe.Choices[0].Size == directFiles["clip-1080.mkv"].LongLength &&
                      probe.Choices[1].Label.Contains("720p", StringComparison.Ordinal) &&
                      probe.Choices[1].Size == directFiles["clip-720.webm"].LongLength &&
                      probe.Choices[^1].Id == "mp3",
                    "Direct candidates were not ordered with accurate file sizes and MP3");

                // Selecting direct:1 uses parallel HTTP segmented pipeline with Referrer
                var webmId = await engine.AddAsync(new(
                    probe.Choices[1].Url!,
                    "movie-720.webm",
                    Connections: 4,
                    MediaChoice: probe.Choices[1].Id,
                    Referrer: expectedReferrer));
                var webmDone = await WaitForCompletedAsync(engine, webmId);
                Check(webmDone.MediaChoice == null, "Direct video choice should use standard parallel HTTP pipeline");
                var expectedBytes = directFiles["clip-720.webm"];
                var actualBytes = await File.ReadAllBytesAsync(webmDone.DestinationPath);
                Check(actualBytes.SequenceEqual(expectedBytes), "Downloaded direct WebM bytes mismatch");

                // Selecting mp3 downloads direct MP4 and converts to valid MP3
                var mp3Id = await engine.AddAsync(new(
                    origin + "/protected/direct/clip-360.mp4",
                    "movie-audio.mp3",
                    MediaChoice: "mp3",
                    Referrer: expectedReferrer));
                var mp3Done = await WaitForCompletedAsync(engine, mp3Id);
                Check(new FileInfo(mp3Done.DestinationPath).Length > 0 && mp3Done.DestinationPath.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase),
                    "Direct video to MP3 conversion failed");
                Check(missingReferrerHits.IsEmpty, "Referrer header missing on direct requests: " + string.Join(", ", missingReferrerHits));
            });

            await test("Split direct video + audio streams mux video and extract MP3 cleanly", async () =>
            {
                var splitRoot = Path.Combine(root, "split-test");
                using var http = new HttpClient();
                await using var engine = new DownloadEngine(
                    new EngineOptions(Path.Combine(splitRoot, "state"), Path.Combine(splitRoot, "out")) { RetryDelay = TimeSpan.FromMilliseconds(20) });
                await engine.InitializeAsync();

                var efgAudio = Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"vencode_tag\":\"dash_stereo_128k_frag_2_audio\"}"));
                var splitProbe = await GenericMedia.InspectAsync(
                    new MediaProbeRequest(
                        origin + "/protected/direct/split-video-only.mp4",
                        Title: "Instagram Split Reel",
                        Referrer: expectedReferrer,
                        Candidates:
                        [
                            new(origin + "/protected/direct/split-video-only.mp4", Height: 1280, MimeType: "video/mp4"),
                            new(origin + "/protected/direct/split-audio-only.mp4?efg=" + Uri.EscapeDataString(efgAudio), MimeType: "audio/mp4")
                        ]),
                    http,
                    CancellationToken.None);

                Check(splitProbe.Ok && splitProbe.Choices.Count == 2, $"Expected mux:0 and mp3 choices, got {splitProbe.Choices.Count}");
                Check(splitProbe.Choices[0].Id == "mux:0", $"Expected mux:0 choice ID, got {splitProbe.Choices[0].Id}");
                Check(splitProbe.Choices[1].Id == "mp3" && splitProbe.Choices[1].Url!.Contains("split-audio-only.mp4", StringComparison.Ordinal),
                    "Expected mp3 choice to resolve to audio-only stream");

                // 1. Download mux:0 -> produces playable MP4 containing both video and audio
                var muxId = await engine.AddAsync(new(
                    splitProbe.Choices[0].Url!,
                    "ig-reel.mp4",
                    MediaChoice: splitProbe.Choices[0].Id,
                    Referrer: expectedReferrer));
                var muxDone = await WaitForCompletedAsync(engine, muxId);
                Check(await YouTubeMedia.HasStreamAsync(ffmpeg, muxDone.DestinationPath, "v", CancellationToken.None), "Muxed output missing video stream");
                Check(await YouTubeMedia.HasStreamAsync(ffmpeg, muxDone.DestinationPath, "a", CancellationToken.None), "Muxed output missing audio stream");

                // 2. Even if caller requests MP3 against the video-only URL, fallback resolves cached paired audio stream
                var mp3Id = await engine.AddAsync(new(
                    origin + "/protected/direct/split-video-only.mp4",
                    "ig-reel-audio.mp3",
                    MediaChoice: "mp3",
                    Referrer: expectedReferrer));
                var mp3Done = await WaitForCompletedAsync(engine, mp3Id);
                Check(new FileInfo(mp3Done.DestinationPath).Length > 0 && mp3Done.DestinationPath.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase),
                    "Split-stream MP3 extraction failed");
                Check(await YouTubeMedia.HasStreamAsync(ffmpeg, mp3Done.DestinationPath, "a", CancellationToken.None), "Converted MP3 missing audio stream");
                var scheduled = new EngineOptions(Path.Combine(splitRoot, "scheduled"), Path.Combine(splitRoot, "later"));
                Guid scheduledId;
                await using (var pending = new DownloadEngine(scheduled))
                    scheduledId = await pending.AddAsync(new(splitProbe.Choices[0].Url!, "scheduled.mp4",
                        ScheduledAt: DateTimeOffset.UtcNow.AddDays(1), MediaChoice: "mux:0", Referrer: expectedReferrer));
                var stored = (await new DownloadStore(scheduled.StateDirectory).LoadAsync())!.Value.Jobs.Single();
                Check(stored.AudioUrl == splitProbe.Choices[1].Url, "Audio pairing lost in SQLite");
                // Replace the process cache with an unpaired probe, as after a process restart.
                await GenericMedia.InspectAsync(new(splitProbe.Choices[0].Url!, Referrer: expectedReferrer), http, CancellationToken.None);
                Check(GenericMedia.GetPairedAudioUrl(splitProbe.Choices[0].Url!) == null, "Test still has cached audio");
                await using (var restored = new DownloadEngine(scheduled))
                {
                    await restored.StartNowAsync(scheduledId);
                    var done = await WaitForCompletedAsync(restored, scheduledId);
                    Check(await YouTubeMedia.HasStreamAsync(ffmpeg, done.DestinationPath, "a", CancellationToken.None), "Scheduled output missing audio");
                }

                Check(missingReferrerHits.IsEmpty, "Referrer header missing on split-stream requests");
            });

            await test("Direct video-only stream without any audio fails with MediaNoAudioStream", async () =>
            {
                var noAudioRoot = Path.Combine(root, "no-audio-test");
                await using var engine = new DownloadEngine(
                    new EngineOptions(Path.Combine(noAudioRoot, "state"), Path.Combine(noAudioRoot, "out")));
                await engine.InitializeAsync();
                await engine.UpdateSettingsAsync(engine.Settings with { DownloadRetryCount = 0 });

                var jobId = await engine.AddAsync(new(
                    origin + "/direct/split-video-only.mp4?isolated=1",
                    "silent.mp3",
                    MediaChoice: "mp3",
                    Referrer: "https://isolated.example.test/silent"));

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                DownloadSnapshot failed = null!;
                while (true)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    var snap = engine.GetDownloads().Single(d => d.Id == jobId);
                    if (snap.Status == DownloadStatus.Failed) { failed = snap; break; }
                    if (snap.Status == DownloadStatus.Completed) throw new Exception("Expected silent video-only MP3 to fail");
                    await Task.Delay(40, cts.Token);
                }
                Check(string.Equals(failed.Error, DownloadManager.Core.Localization.Messages.Get("MediaNoAudioStream"), StringComparison.Ordinal),
                    $"Unexpected error for silent video: {failed.Error}");
            });

            await test("Instagram Reel HTML extraction parses video_dash_manifest audio/video and video_versions", () =>
            {
                Check(GenericMedia.LooksLikeInstagramUrl("https://www.instagram.com/reels/Dfm7bEoPH-c/"), "Expected Reel URL recognition");
                Check(!GenericMedia.LooksLikeInstagramUrl("https://www.youtube.com/watch?v=dQw4w9WgXcQ"), "Non-Instagram URL should return false");

                var dashXml =
                    "<MPD type=\"static\" mediaPresentationDuration=\"PT5S\"><Period>" +
                    "<AdaptationSet contentType=\"video\" mimeType=\"video/mp4\"><Representation id=\"v1\" height=\"1280\" bandwidth=\"1200000\"><BaseURL>https://cdn.instagram.test/v1280.mp4</BaseURL></Representation></AdaptationSet>" +
                    "<AdaptationSet contentType=\"audio\" mimeType=\"audio/mp4\"><Representation id=\"a1\" bandwidth=\"128000\"><BaseURL>https://cdn.instagram.test/a128.mp4</BaseURL></Representation></AdaptationSet>" +
                    "</Period></MPD>";
                var escapedDash = System.Text.Json.JsonSerializer.Serialize(dashXml);
                var html =
                    "<html><head><meta property=\"og:title\" content=\"Reel &amp; Test\"></head><body>" +
                    "<script type=\"application/json\">{\"video_dash_manifest\":" + escapedDash + ",\"video_versions\":[{\"url\":\"https://cdn.instagram.test/v720.mp4\",\"height\":720}]}</script>" +
                    "</body></html>";

                var (igTitle, igCands) = GenericMedia.ExtractInstagramFromHtml(html, "https://www.instagram.com/reels/Dfm7bEoPH-c/");
                Check(igTitle == "Reel & Test", $"Unexpected Instagram title: {igTitle}");
                Check(igCands.Any(c => c.Url == "https://cdn.instagram.test/a128.mp4" && c.MimeType == "audio/mp4"), "Missing extracted DASH audio BaseURL");
                Check(igCands.Any(c => c.Url == "https://cdn.instagram.test/v1280.mp4" && c.MimeType == "video/mp4" && c.Height == 1280), "Missing extracted DASH video BaseURL");
                Check(igCands.Any(c => c.Url == "https://cdn.instagram.test/v720.mp4" && c.Height == 720), "Missing extracted video_versions entry");
                return Task.CompletedTask;
            });
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private static async Task ServeWithRangeAsync(HttpContext context, byte[] bytes)
    {
        context.Response.Headers.AcceptRanges = "bytes";
        var range = context.Request.GetTypedHeaders().Range?.Ranges.SingleOrDefault();
        if (range == null)
        {
            context.Response.StatusCode = 200;
            context.Response.ContentLength = bytes.Length;
            await context.Response.Body.WriteAsync(bytes);
            return;
        }
        var start = (int)(range.From ?? 0);
        var end = (int)Math.Min(range.To ?? bytes.Length - 1, bytes.Length - 1);
        context.Response.StatusCode = 206;
        context.Response.Headers.ContentRange = $"bytes {start}-{end}/{bytes.Length}";
        context.Response.ContentLength = end - start + 1;
        await context.Response.Body.WriteAsync(bytes.AsMemory(start, end - start + 1));
    }

    private static async Task<(WebApplication App, string Origin)> StartValidationServerAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        app.Run(async context =>
        {
            if (context.Request.Path == "/live.mpd")
                await context.Response.WriteAsync("<MPD type=\"dynamic\"><Period><AdaptationSet mimeType=\"video/mp4\"><Representation id=\"1\" bandwidth=\"500000\"><BaseURL>v.mp4</BaseURL></Representation></AdaptationSet></Period></MPD>");
            else if (context.Request.Path == "/drm.mpd")
                await context.Response.WriteAsync("<MPD type=\"static\"><Period><AdaptationSet mimeType=\"video/mp4\"><ContentProtection schemeIdUri=\"urn:uuid:edef8ba9-79d6-4ace-a3c8-27dcd51d21ed\"/><Representation id=\"1\" bandwidth=\"500000\"><BaseURL>v.mp4</BaseURL></Representation></AdaptationSet></Period></MPD>");
            else
                context.Response.StatusCode = 404;
        });
        await app.StartAsync();
        var port = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()).Port;
        return (app, $"http://127.0.0.1:{port}");
    }

    private static async Task RunFfmpegAsync(string ffmpeg, string workingDir, params string[] args)
    {
        var info = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = workingDir, RedirectStandardError = true };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var proc = Process.Start(info) ?? throw new Exception("Failed to start ffmpeg");
        var stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        Check(proc.ExitCode == 0, $"ffmpeg failed ({string.Join(" ", args)}): {stderr}");
    }

    private static async Task<DownloadSnapshot> WaitForCompletedAsync(DownloadEngine engine, Guid id)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        while (true)
        {
            cts.Token.ThrowIfCancellationRequested();
            var item = engine.GetDownloads().Single(d => d.Id == id);
            if (item.Status == DownloadStatus.Failed) throw new Exception(item.Error ?? "Download failed");
            if (item.Status == DownloadStatus.Completed) return item;
            await Task.Delay(40, cts.Token);
        }
    }
}
