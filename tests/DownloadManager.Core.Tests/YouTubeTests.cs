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
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

internal static class YouTubeTests
{
    private const string Id = "BaW_jenozKc";
    private const string Url = "https://www.youtube.com/watch?v=" + Id;
    private const string Player = "var helper={reverse:function(a){a.reverse()}};var sig=function(a){a=a.split(\"\");helper.reverse(a);return a.join(\"\")};var nfn=function(a){return a.split(\"\").reverse().join(\"\")};var arr=[nfn];function request(a){var b=a.get(\"n\");b=arr[0](b)};var settings={signatureTimestamp:20123};";
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    public static async Task RunAsync(string root, Func<string, Func<Task>, Task> test)
    {
        await test("YouTube link parsing rejects unrelated domains and invalid IDs", () =>
        {
            foreach (var link in new[] { Url, "https://youtu.be/" + Id, "https://www.youtube.com/shorts/" + Id }) Check(YouTubeExtractor.VideoId(link) == Id, "Video ID mismatch");
            Check(!YouTubeMedia.IsYouTube("https://youtube.com.evil.example/watch?v=" + Id), "Accepted lookalike host");
            try { YouTubeExtractor.VideoId("https://youtube.com/playlist?list=test"); throw new Exception("Accepted playlist"); } catch (ArgumentException) { }
            return Task.CompletedTask;
        });
        await test("Native player parser resolves signature and n function dependencies", () =>
        {
            var player = new YouTubePlayerScript(Player);
            var resolved = player.Resolve("", "url=" + Uri.EscapeDataString("https://test.googlevideo.com/videoplayback?n=abc") + "&s=xyz&sp=sig", CancellationToken.None);
            var values = YouTubeExtractor.Query(new Uri(resolved).Query);
            Check(values["sig"] == "zyx" && values["n"] == "cba" && player.Timestamp == 20123, "Player transform incorrect");
            try { new YouTubePlayerScript("var data={}").Resolve("https://test.googlevideo.com/videoplayback?n=x", null, default); throw new Exception("Unsupported player was silently accepted"); } catch (InvalidDataException) { }
            return Task.CompletedTask;
        });
        await test("Native player parser supports URL adapter signatures", () =>
        {
            const string script = "var g={};g.U=function(raw){this.p={n:raw.split('n=')[1]}};g.U.prototype.get=function(k){return this.p[k]};g.U.prototype.set=function(k,v){this.p[k]=v};var reverse=function(x){return x.split('').reverse().join('')};var adapt=function(url,k='',s=''){url=new g.U(url);url.set('alr','yes');url.set(k,reverse(s));url.set('n',reverse(url.get('n')));return url};";
            var player = new YouTubePlayerScript(script);
            var resolved = player.Resolve("", "url=" + Uri.EscapeDataString("https://test.googlevideo.com/videoplayback?n=abc") + "&s=xyz&sp=sig", default);
            var values = YouTubeExtractor.Query(new Uri(resolved).Query);
            Check(values["sig"] == "zyx" && values["n"] == "cba", "URL adapter failed");
            return Task.CompletedTask;
        });
        await test("Native player parser handles decoy alr functions, ES6 classes, Closure prototype aliases and empty query params", () =>
        {
            const string script = """
                var _yt_player={};(function(g){
                var w;w="raw;parsed;map;set;n;toString".split(";");
                var Other=function(){};
                var El=function(q){this.q=q};
                g.G=El.prototype;
                g.G.toString=function(){return this.q};
                g.G=Other.prototype;
                g.G.toString=function(){throw Error("wrong prototype alias");};
                g.yl=function(u){var i=u.indexOf("?");this.C=new El(i>=0?u.slice(i+1):"");};
                g.yl.prototype.clone=function(){return new g.yl("?"+this.C.toString());};
                var zG=function(val){a:{try{return val.split("").reverse().join("");}catch(l){break a;}}return val;};
                var parseInto=function(obj){
                  if(!obj[w[0]])return;
                  var u=new g.yl(obj[w[0]]);
                  var rawQ=u.C[w[5]]();
                  var prev=obj[w[2]];
                  var m={};
                  for(var part of rawQ.split("&")){if(!part)continue;var kv=part.split("=");m[kv[0]]=kv[1]||"";}
                  Object.assign(m,prev);
                  obj[w[2]]=m;
                  obj[w[0]]="";
                  if(obj[w[2]][w[4]])obj[w[2]][w[4]]=zG(obj[w[2]][w[4]]);
                };
                g.gI=function(a,b,c){var d=new Other();d.set("alr","yes");return d;};
                g.Kz=class{
                  constructor(a,b=!1){this[w[0]]=a;this[w[2]]={};}
                  set(a,b){this[w[2]][a]=b;}
                  get(a){parseInto(this);return this[w[2]][a]||null;}
                  lf(){parseInto(this);return "ok";}
                };
                var sigFn=function(x){return x.split("").reverse().join("");};
                yI=function(a,b="",c=""){a=new g.Kz(a,!0);a.set("alr","yes");c&&(a[w[3]](b,encodeURIComponent(sigFn(decodeURIComponent(c)))));return a;};
                })(_yt_player);
                """;
            var player = new YouTubePlayerScript(script);
            var urlWithEmptyParam = "https://test.googlevideo.com/videoplayback?n=abc123&xtags=&itag=140";
            var resolvedBoth = player.Resolve("", "url=" + Uri.EscapeDataString(urlWithEmptyParam) + "&s=xyz987&sp=sig", default);
            var qBoth = YouTubeExtractor.Query(new Uri(resolvedBoth).Query);
            Check(qBoth["sig"] == "789zyx" && qBoth["n"] == "321cba", "Modern ES6/alias adapter (s+n) failed");
            var resolvedNOnly = player.Resolve(urlWithEmptyParam, null, default);
            var qN = YouTubeExtractor.Query(new Uri(resolvedNOnly).Query);
            Check(qN["n"] == "321cba", "Modern ES6/alias adapter (n-only) failed");
            return Task.CompletedTask;
        });
        await test("Player script execution has bounded runtime and no CLR access", () =>
        {
            var script = "var sig=function(a){a=a.split(\"\");while(true){}return a.join(\"\")};";
            var timer = Stopwatch.StartNew();
            try { new YouTubePlayerScript(script).Resolve("", "url=" + Uri.EscapeDataString("https://test.googlevideo.com/videoplayback") + "&s=x", default); throw new Exception("Unbounded script completed"); } catch (InvalidDataException) { }
            Check(timer.Elapsed < TimeSpan.FromSeconds(6), "Script execution was not bounded");
            var isolated = new YouTubePlayerScript("var sig=function(a){a=a.split(\"\");return [typeof System,typeof importNamespace].join(\"\")};");
            var result = isolated.Resolve("", "url=" + Uri.EscapeDataString("https://test.googlevideo.com/videoplayback") + "&s=x", default);
            Check(YouTubeExtractor.Query(new Uri(result).Query)["signature"] == "undefinedundefined", "CLR access was exposed to the player");
            return Task.CompletedTask;
        });
        await test("Native media range download pauses, resumes and validates range responses", async () =>
        {
            var directory = Path.Combine(root, "native-ranges"); Directory.CreateDirectory(directory);
            var bytes = new byte[5 * 1024 * 1024]; new Random(71).NextBytes(bytes);
            using var handler = new RangeHandler(bytes);
            using var http = new HttpClient(handler);
            var stream = new YouTubeStream(140, "https://fixture.googlevideo.com/videoplayback", null, "audio/mp4", 0, 128000, bytes.Length, true, false, DateTimeOffset.FromUnixTimeSeconds(1700000000));
            var manifest = new YouTubeManifest(Id, "ranges", [stream], null);
            using var pause = new CancellationTokenSource();
            try
            {
                await YouTubeMedia.DownloadStreamAsync(http, manifest, stream, directory, (count, _) => { if (count >= 256 * 1024) pause.Cancel(); }, pause.Token);
                throw new Exception("Transfer ignored pause");
            }
            catch (OperationCanceledException) when (pause.IsCancellationRequested) { }
            var checkpoint = new FileInfo(Directory.GetFiles(directory).Single()).Length;
            Check(checkpoint is > 0 && checkpoint < bytes.Length, "Pause did not preserve a partial file");
            handler.Offsets.Clear();
            var output = await YouTubeMedia.DownloadStreamAsync(http, manifest, stream, directory, (_, _) => { }, default);
            Check(handler.Offsets.First() == checkpoint, "Resume did not reuse partial data");
            Check(SHA256.HashData(await File.ReadAllBytesAsync(output)).SequenceEqual(SHA256.HashData(bytes)), "Resumed media bytes are corrupt");
            handler.InvalidRange = true;
            try
            {
                await YouTubeMedia.DownloadStreamAsync(http, manifest, stream with { Modified = stream.Modified?.AddDays(1) }, directory, (_, _) => { }, default);
                throw new Exception("Accepted an invalid media range");
            }
            catch (InvalidDataException) { }
        });

        var work = Path.Combine(root, "youtube-native"); Directory.CreateDirectory(work);
        var ffmpeg = Path.Combine(AppContext.BaseDirectory, "MediaTools", "ffmpeg.exe");
        var audioPath = Path.Combine(work, "tone.m4a"); var videoPath = Path.Combine(work, "video.mp4");
        await Generate(ffmpeg, ["-f", "lavfi", "-i", "sine=frequency=440:duration=0.3", "-c:a", "aac", audioPath]);
        await Generate(ffmpeg, ["-f", "lavfi", "-i", "color=c=black:s=64x64:d=0.3", "-an", "-c:v", "libx264", videoPath]);
        var combinedPath = Path.Combine(work, "combined.mp4");
        await Generate(ffmpeg, ["-i", videoPath, "-i", audioPath, "-c", "copy", combinedPath]);
        var audio = await File.ReadAllBytesAsync(audioPath); var video = await File.ReadAllBytesAsync(videoPath); var combined = await File.ReadAllBytesAsync(combinedPath);
        using var certificate = TestCertificates.Create();
        var builder = WebApplication.CreateBuilder(); builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => l.UseHttps(certificate)));
        await using var app = builder.Build();
        var visits = new ConcurrentQueue<string>();
        var fallback = false;
        var loginGateMode = 0; // 0: off, 1: block VISIONOS/WEB/VR/IOS until TVHTML5_SIMPLY_EMBEDDED_PLAYER, 2: block all anonymous clients
        var expireFailures = 0;
        object Format(int itag, string mime, int height, byte[] content) => new
        {
            itag, mimeType = mime, height, bitrate = itag == 140 ? 128000 : 1000000, contentLength = content.Length.ToString(), lastModified = "1700000000000000",
            signatureCipher = "url=" + Uri.EscapeDataString($"https://fixture.googlevideo.com/videoplayback?itag={itag}&n=abc") + "&s=xyz&sp=sig",
            audioChannels = itag is 140 or 18 ? 2 : 0
        };
        string PlayerJson() => JsonSerializer.Serialize(new { playabilityStatus = new { status = "OK" }, videoDetails = new { videoId = Id, title = "Native fixture" }, streamingData = new { formats = new[] { Format(18, "video/mp4", 360, combined) }, adaptiveFormats = new[] { Format(140, "audio/mp4", 0, audio), Format(137, "video/mp4", 1080, video) } } });
        app.Run(async context =>
        {
            visits.Enqueue(context.Request.Path);
            if (context.Request.Path == "/watch")
            {
                var json = loginGateMode > 0
                    ? JsonSerializer.Serialize(new { playabilityStatus = new { status = "LOGIN_REQUIRED" }, videoDetails = new { videoId = Id } })
                    : fallback
                        ? JsonSerializer.Serialize(new { playabilityStatus = new { status = "OK" }, videoDetails = new { videoId = Id } })
                        : PlayerJson();
                await context.Response.WriteAsync("<script>ytcfg.set({\"jsUrl\":\"/s/player/fixture/base.js\",\"VISITOR_DATA\":\"v-fixture\",\"INNERTUBE_CONTEXT\":{\"client\":{\"clientName\":\"WEB\",\"clientVersion\":\"fixture\"}}});var ytInitialPlayerResponse=" + json + ";</script>"); return;
            }
            if (context.Request.Path == "/s/player/fixture/base.js") { await context.Response.WriteAsync(Player); return; }
            if (context.Request.Path == "/youtubei/v1/player")
            {
                using var body = await JsonDocument.ParseAsync(context.Request.Body);
                var clientName = body.RootElement.GetProperty("context").GetProperty("client").GetProperty("clientName").GetString();
                if (loginGateMode == 2 || (loginGateMode == 1 && clientName is "VISIONOS" or "WEB" or "ANDROID_VR" or "IOS"))
                { await context.Response.WriteAsJsonAsync(new { playabilityStatus = new { status = "LOGIN_REQUIRED" } }); return; }
                if (loginGateMode == 1 && clientName == "TVHTML5_SIMPLY_EMBEDDED_PLAYER")
                {
                    Check(body.RootElement.GetProperty("playbackContext").GetProperty("contentPlaybackContext").GetProperty("signatureTimestamp").GetInt32() == 20123, "Fallback client missing timestamp");
                    await context.Response.WriteAsync(PlayerJson()); return;
                }
                if (clientName == "VISIONOS")
                { await context.Response.WriteAsJsonAsync(new { playabilityStatus = new { status = "UNPLAYABLE" } }); return; }
                Check(body.RootElement.GetProperty("context").GetProperty("client").GetProperty("clientVersion").GetString() == "fixture", "Client context not preserved");
                Check(body.RootElement.GetProperty("playbackContext").GetProperty("contentPlaybackContext").GetProperty("signatureTimestamp").GetInt32() == 20123, "Timestamp not sent");
                await context.Response.WriteAsync(PlayerJson()); return;
            }
            if (context.Request.Path == "/videoplayback")
            {
                if (expireFailures > 0) { expireFailures--; context.Response.StatusCode = 403; return; }
                if (context.Request.Query["n"] != "cba" || context.Request.Query["sig"] != "zyx") { context.Response.StatusCode = 403; return; }
                var content = context.Request.Query["itag"] == "140" ? audio : context.Request.Query["itag"] == "18" ? combined : video;
                var range = context.Request.GetTypedHeaders().Range?.Ranges.Single();
                var start = range?.From ?? 0; var end = Math.Min(range?.To ?? content.Length - 1, content.Length - 1);
                if (start >= content.Length) { context.Response.StatusCode = 416; return; }
                context.Response.StatusCode = range == null ? 200 : 206;
                if (range != null) context.Response.Headers.ContentRange = $"bytes {start}-{end}/{content.Length}";
                context.Response.ContentLength = end - start + 1;
                await context.Response.Body.WriteAsync(content.AsMemory((int)start, (int)(end - start + 1))); return;
            }
            context.Response.StatusCode = 404;
        });
        await app.StartAsync();
        var port = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()).Port;
        EngineOptions Options(string name) => new(Path.Combine(work, name, "state"), Path.Combine(work, name, "files"))
        {
            ConfigureHttpHandler = handler => handler.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, _) => cert != null && certificate.GetCertHashString() == cert.GetCertHashString()
        };
        foreach (var protocol in Enum.GetValues<ProxyProtocol>())
        {
            await test($"YouTube metadata, API, player and media use {protocol} proxy", async () =>
            {
                await using var proxy = new LocalTestProxy(protocol, "native-user", "native-password") { DestinationOverride = (_, _) => ("127.0.0.1", port) };
                var options = Options(protocol.ToString()) with
                {
                    ConfigureHttpHandler = handler => handler.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, _) => cert != null && (certificate.GetCertHashString() == cert.GetCertHashString() || proxy.Certificate.GetCertHashString() == cert.GetCertHashString())
                };
                await using var engine = new DownloadEngine(options);
                await engine.InitializeAsync();
                await engine.UpdateSettingsAsync(engine.Settings with { Proxy = proxy.Settings });
                fallback = true;
                var details = await engine.GetYouTubeDetailsAsync(Url);
                Check(details.Title == "Native fixture" && details.Choices.Any(c => c.Id == "mp3") && details.Choices.Any(c => c.Id == "1080" && c.Size == audio.Length + video.Length), "Metadata/size incorrect");
                fallback = false;
                var id = await engine.AddAsync(new(Url, "tone.mp3", MediaChoice: "mp3"));
                var completed = await Finish(engine, id);
                Check(File.Exists(completed.DestinationPath) && completed.DestinationPath.EndsWith(".mp3") && new FileInfo(completed.DestinationPath).Length > 0, "MP3 failed");
                Check((proxy.Requests > 0 || proxy.Tunnels > 0) && visits.Contains("/youtubei/v1/player") && visits.Contains("/videoplayback"), "Requests bypassed expected paths");
                Check(proxy.Authenticated > 0, "Metadata/media proxy authentication was not used");
            });
        }
        await test("Per-download proxy overrides main proxy for inspection and video merge", async () =>
        {
            await using var proxy = new LocalTestProxy(ProxyProtocol.Http) { DestinationOverride = (_, _) => ("127.0.0.1", port) };
            await using var engine = new DownloadEngine(Options("override"));
            await engine.InitializeAsync();
            await engine.UpdateSettingsAsync(engine.Settings with { Proxy = new ProxySettings { Mode = ProxyMode.Manual, Host = "127.0.0.1", Port = 1 } });
            var details = await engine.GetYouTubeDetailsAsync(Url, proxy.Settings);
            var id = await engine.AddAsync(new(Url, details.Title + ".mkv", Proxy: proxy.Settings, MediaChoice: "1080"));
            var result = await Finish(engine, id);
            Check(result.DestinationPath.EndsWith(".mkv") && new FileInfo(result.DestinationPath).Length > 0, "Video merge failed");
        });
        await test("Expired YouTube stream address is re-extracted through the same proxy", async () =>
        {
            await using var proxy = new LocalTestProxy(ProxyProtocol.Http) { DestinationOverride = (_, _) => ("127.0.0.1", port) };
            await using var engine = new DownloadEngine(Options("expired"));
            var watchCount = visits.Count(path => path == "/watch");
            expireFailures = 1;
            var id = await engine.AddAsync(new(Url, "refreshed.mp3", Proxy: proxy.Settings, MediaChoice: "mp3"));
            await Finish(engine, id);
            Check(visits.Count(path => path == "/watch") >= watchCount + 2, "Expired stream URL was not refreshed");
        });
        await test("LOGIN_REQUIRED falls back to TV/VR/iOS clients and rescues fully blocked videos via browser seed", async () =>
        {
            await using var proxy = new LocalTestProxy(ProxyProtocol.Http) { DestinationOverride = (_, _) => ("127.0.0.1", port) };
            var opt = Options("login-fallback") with
            {
                ConfigureHttpHandler = handler => handler.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, _) => cert != null && (certificate.GetCertHashString() == cert.GetCertHashString() || proxy.Certificate.GetCertHashString() == cert.GetCertHashString())
            };
            await using var engine = new DownloadEngine(opt);
            await engine.InitializeAsync();
            await engine.UpdateSettingsAsync(engine.Settings with { Proxy = proxy.Settings });

            loginGateMode = 1;
            var recovered = await engine.GetYouTubeDetailsAsync(Url);
            Check(recovered.Choices.Any(c => c.Id == "1080") && recovered.Choices.Any(c => c.Id == "mp3"), "LOGIN_REQUIRED did not fall back to TVHTML5_SIMPLY_EMBEDDED_PLAYER");

            loginGateMode = 2;
            var failedAll = false;
            try { await engine.GetYouTubeDetailsAsync(Url); }
            catch (InvalidDataException) { failedAll = true; }
            Check(failedAll, "Expected InvalidDataException when all anonymous clients require sign-in");

            var seed = new YouTubeSeed(
                Id,
                "Seeded Video",
                "OK",
                "/s/player/fixture/base.js",
                null,
                [new(18, "video/mp4", null, "url=" + Uri.EscapeDataString("https://fixture.googlevideo.com/videoplayback?itag=18&n=abc") + "&s=xyz&sp=sig", null, 360, 1000000, combined.Length.ToString(), "1700000000000000", 2, "AUDIO_QUALITY_LOW")],
                [new(140, "audio/mp4", null, "url=" + Uri.EscapeDataString("https://fixture.googlevideo.com/videoplayback?itag=140&n=abc") + "&s=xyz&sp=sig", null, 0, 128000, audio.Length.ToString(), "1700000000000000", 2, "AUDIO_QUALITY_MEDIUM"),
                 new(137, "video/mp4", null, "url=" + Uri.EscapeDataString("https://fixture.googlevideo.com/videoplayback?itag=137&n=abc") + "&s=xyz&sp=sig", null, 1080, 1000000, video.Length.ToString(), "1700000000000000", 0, null)]);
            var probed = await engine.ProbeBrowserMediaAsync(new(Url, Url, "Seeded Video", Url, null, seed));
            Check(probed.Ok && probed.Title == "Seeded Video" && probed.Choices.Any(c => c.Id == "1080") && probed.Choices.Any(c => c.Id == "mp3"), "Browser seed probe failed");

            var dlId = await engine.AddAsync(new(Url, "seeded.mp3", MediaChoice: "mp3"));
            var dlDone = await Finish(engine, dlId);
            Check(File.Exists(dlDone.DestinationPath) && new FileInfo(dlDone.DestinationPath).Length > 0, "Download using cached browser seed failed");
            loginGateMode = 0;
        });
        await app.StopAsync();
    }
    private static async Task<DownloadSnapshot> Finish(DownloadEngine engine, Guid id)
    {
        var until = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < until)
        {
            var item = engine.GetDownloads().Single(d => d.Id == id);
            if (item.Status == DownloadStatus.Completed) return item;
            if (item.Status == DownloadStatus.Failed) throw new Exception(item.Error);
            await Task.Delay(40);
        }
        throw new TimeoutException("YouTube fixture did not complete");
    }
    private static async Task Generate(string exe, string[] args)
    {
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-y" }.Concat(args)) info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!; await process.WaitForExitAsync(); Check(process.ExitCode == 0, "Fixture generation failed");
    }
    private sealed class RangeHandler(byte[] bytes) : HttpMessageHandler
    {
        public List<long> Offsets { get; } = [];
        public bool InvalidRange { get; set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var range = request.Headers.Range!.Ranges.Single();
            var start = range.From!.Value; var end = Math.Min(range.To ?? bytes.Length - 1, bytes.Length - 1);
            Offsets.Add(start);
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(bytes, (int)start, (int)(end - start + 1)) };
            response.Content.Headers.ContentRange = new(InvalidRange ? start + 1 : start, end, bytes.Length);
            return Task.FromResult(response);
        }
    }
}
