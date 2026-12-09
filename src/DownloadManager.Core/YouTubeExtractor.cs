using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using L = DownloadManager.Core.Localization.Messages;

namespace DownloadManager.Core;

internal sealed record YouTubeStream(int Itag, string Url, string? Cipher, string Mime, int Height, long Bitrate, long? Length, bool Audio, bool Video, DateTimeOffset? Modified, bool Hls = false, string? AudioGroup = null);
internal sealed record YouTubeManifest(string VideoId, string Title, IReadOnlyList<YouTubeStream> Streams, string? PlayerSource);

/// <summary>Flux's own watch-page/player API parser. All requests use the caller's proxy-aware client.</summary>
internal sealed class YouTubeExtractor(HttpClient http)
{
    internal const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Safari/537.36";
    private const int MaxDocumentBytes = 8_000_000;
    internal static Dictionary<string, string> Query(string value) => value.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
        .Select(p => p.Split('=', 2)).GroupBy(p => WebUtility.UrlDecode(p[0]), StringComparer.Ordinal)
        .ToDictionary(g => g.Key, g => WebUtility.UrlDecode(g.Last().Length > 1 ? g.Last()[1] : ""), StringComparer.Ordinal);
    internal static string WithQuery(Uri uri, Dictionary<string, string> query) => new UriBuilder(uri) { Query = string.Join("&", query.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value))) }.Uri.AbsoluteUri;
    internal static string VideoId(string url)
    {
        if (!YouTubeMedia.IsYouTube(url)) throw new ArgumentException(L.Get("InvalidUrl"));
        var uri = new Uri(url);
        var pieces = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var id = uri.Host.Equals("youtu.be", StringComparison.OrdinalIgnoreCase) ? pieces.FirstOrDefault() :
            pieces.FirstOrDefault() is "shorts" or "embed" or "live" ? pieces.ElementAtOrDefault(1) : Query(uri.Query).GetValueOrDefault("v");
        if (id == null || !Regex.IsMatch(id, "^[A-Za-z0-9_-]{11}$", RegexOptions.CultureInvariant)) throw new ArgumentException(L.Get("InvalidYouTubeUrl"));
        return id;
    }
    internal static JsonElement? JsonAfter(string source, string marker)
    {
        var offset = 0;
        while ((offset = source.IndexOf(marker, offset, StringComparison.Ordinal)) >= 0)
        {
            offset += marker.Length;
            var start = source.IndexOf('{', offset);
            if (start < 0 || start - offset > 60) continue;
            try
            {
                var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(source[start..]));
                using var doc = JsonDocument.ParseValue(ref reader);
                return doc.RootElement.Clone();
            }
            catch (JsonException) { }
        }
        return null;
    }
    internal static string? String(JsonElement element, string name) => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    internal static long? Number(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return null;
        return long.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
    }
    private static string? ConfigString(string html, string name)
    {
        var match = Regex.Match(html, "\"" + Regex.Escape(name) + "\"\\s*:\\s*(\"(?:\\\\.|[^\"\\\\])*\")", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        return match.Success ? JsonSerializer.Deserialize<string>(match.Groups[1].Value) : null;
    }
    internal static HttpRequestMessage Request(HttpMethod method, string url)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.UserAgent.ParseAdd(UserAgent);
        request.Headers.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
        request.Headers.Referrer = new Uri("https://www.youtube.com/");
        request.Headers.TryAddWithoutValidation("Origin", "https://www.youtube.com");
        return request;
    }
    private async Task<string> ReadAsync(HttpRequestMessage request, CancellationToken token)
    {
        using (request)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                response.EnsureSuccessStatusCode();
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                using var buffer = new MemoryStream();
                var block = new byte[32 * 1024];
                int count;
                while ((count = await stream.ReadAsync(block, timeout.Token)) > 0)
                { if (buffer.Length + count > MaxDocumentBytes) throw YouTubePlayerScript.Unsupported(); buffer.Write(block, 0, count); }
                return Encoding.UTF8.GetString(buffer.ToArray());
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new TimeoutException(L.Get("HeaderTimeout")); }
        }
    }
    internal static IReadOnlyList<YouTubeStream> ParseStreams(JsonElement player, string videoId)
    {
        var status = player.TryGetProperty("playabilityStatus", out var playback) ? String(playback, "status") : null;
        if (status != "OK") throw new InvalidDataException(status == "LOGIN_REQUIRED" ? L.Get("YouTubeLoginRequired") : L.Get("MediaDownloadFailed"));
        if (!player.TryGetProperty("videoDetails", out var details) || String(details, "videoId") != videoId) throw YouTubePlayerScript.Unsupported();
        if (details.TryGetProperty("isLive", out var live) && live.ValueKind == JsonValueKind.True ||
            player.TryGetProperty("microformat", out var micro) && micro.TryGetProperty("playerMicroformatRenderer", out var renderer) &&
            renderer.TryGetProperty("liveBroadcastDetails", out var broadcast) && broadcast.TryGetProperty("isLiveNow", out var liveNow) && liveNow.ValueKind == JsonValueKind.True)
            throw new InvalidDataException(L.Get("YouTubeLiveUnsupported"));
        var streams = new List<YouTubeStream>();
        if (!player.TryGetProperty("streamingData", out var data)) return streams;
        foreach (var key in new[] { "formats", "adaptiveFormats" })
        {
            if (!data.TryGetProperty(key, out var formats)) continue;
            foreach (var format in formats.EnumerateArray())
            {
                if (format.TryGetProperty("drmFamilies", out _) || format.TryGetProperty("licenseInfos", out _)) continue;
                if (String(format, "type") == "FORMAT_STREAM_TYPE_OTF" || format.TryGetProperty("targetDurationSec", out _)) continue;
                var mime = String(format, "mimeType") ?? "";
                var url = String(format, "url") ?? "";
                var cipher = String(format, "signatureCipher") ?? String(format, "cipher");
                if (string.IsNullOrWhiteSpace(cipher)) cipher = null;
                if (url.Length == 0 && cipher == null) continue;
                var video = mime.StartsWith("video/", StringComparison.Ordinal);
                var audio = mime.StartsWith("audio/", StringComparison.Ordinal) || Number(format, "audioChannels") is > 0 || String(format, "audioQuality") != null;
                if (!audio && !video) continue;
                var modified = Number(format, "lastModified");
                streams.Add(new((int)(Number(format, "itag") ?? 0), url, cipher, mime, (int)(Number(format, "height") ?? 0), Number(format, "bitrate") ?? 0,
                    Number(format, "contentLength"), audio, video, modified is > 0 and < 253402300800000000 ? DateTimeOffset.FromUnixTimeMilliseconds(modified.Value / 1000) : null));
            }
        }
        return streams;
    }
    public async Task<YouTubeManifest> ExtractAsync(string url, CancellationToken token, bool televisionClient = false)
    {
        try { return await ExtractCoreAsync(url, token, televisionClient); }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or FormatException)
        { throw YouTubePlayerScript.Unsupported(); }
    }
    private async Task<YouTubeManifest> ExtractCoreAsync(string url, CancellationToken token, bool televisionClient)
    {
        var id = VideoId(url);
        var html = await ReadAsync(Request(HttpMethod.Get, "https://www.youtube.com/watch?v=" + id + "&hl=en"), token);
        var player = JsonAfter(html, "ytInitialPlayerResponse");
        var sourceUrl = ConfigString(html, "jsUrl") ?? ConfigString(html, "PLAYER_JS_URL");
        if (sourceUrl == null)
        {
            var match = Regex.Match(html, "<script[^>]+src=[\"'](?<url>/s/player/[^\"']+base\\.js)[\"']", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            if (match.Success) sourceUrl = WebUtility.HtmlDecode(match.Groups["url"].Value);
        }
        var visitor = ConfigString(html, "VISITOR_DATA");
        var script = null as string;
        async Task<string?> LoadScriptAsync(string? candidateJs = null)
        {
            var jsPath = candidateJs ?? sourceUrl;
            if (script != null || string.IsNullOrWhiteSpace(jsPath)) return script;
            var uri = new Uri(new Uri("https://www.youtube.com"), jsPath);
            if (uri.Scheme != "https" || uri.Host != "www.youtube.com" || !uri.AbsolutePath.StartsWith("/s/player/", StringComparison.Ordinal)) throw YouTubePlayerScript.Unsupported();
            script = await ReadAsync(Request(HttpMethod.Get, uri.AbsoluteUri), token);
            return script;
        }
        static bool HasFormats(JsonElement value) => value.TryGetProperty("streamingData", out var data) &&
            new[] { "formats", "adaptiveFormats" }.Any(key => data.TryGetProperty(key, out var formats) && formats.ValueKind == JsonValueKind.Array &&
                formats.EnumerateArray().Any(f => String(f, "url") != null || String(f, "signatureCipher") != null || String(f, "cipher") != null));
        static bool IsOk(JsonElement? value) => value is { } v && v.TryGetProperty("playabilityStatus", out var st) && String(st, "status") == "OK";
        static bool IsLoginRequired(JsonElement? value) => value is { } v && v.TryGetProperty("playabilityStatus", out var st) && String(st, "status") == "LOGIN_REQUIRED";

        if (!televisionClient)
        {
            // HLS avoids the preview-limited HTTP formats currently returned by some
            // clients. Keep the watch visitor and the caller's transport for every step.
            var request = Request(HttpMethod.Post, "https://www.youtube.com/youtubei/v1/player?prettyPrint=false");
            const string agent = "Mozilla/5.0 (Macintosh; Intel Mac OS X 15_7_3) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/26.0 Safari/605.1.15";
            request.Headers.UserAgent.Clear(); request.Headers.UserAgent.ParseAdd(agent);
            request.Headers.TryAddWithoutValidation("X-Youtube-Client-Name", "101");
            request.Headers.TryAddWithoutValidation("X-Youtube-Client-Version", "1.02");
            request.Content = JsonContent.Create(new { videoId = id, contentCheckOk = true, racyCheckOk = true,
                context = new { client = new { clientName = "VISIONOS", clientVersion = "1.02", deviceMake = "Apple", deviceModel = "RealityDevice17,1",
                    osName = "visionOS", osVersion = "26.5.23O471", userAgent = agent, hl = "en", visitorData = visitor } } });
            try
            {
                using var document = JsonDocument.Parse(await ReadAsync(request, token));
                var vision = document.RootElement;
                if (vision.TryGetProperty("playabilityStatus", out var state) && String(state, "status") == "OK" &&
                    vision.TryGetProperty("streamingData", out var data) && String(data, "hlsManifestUrl") is { } hls)
                {
                    ParseStreams(vision, id); // Validate the video identity and reject ongoing live content.
                    var streams = await YouTubeHls.ReadMasterAsync(http, hls, token);
                    if (streams.Count > 0) return new(id, String(vision.GetProperty("videoDetails"), "title") ?? id, streams, null);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TimeoutException or InvalidDataException)
            { token.ThrowIfCancellationRequested(); /* Ordinary HTTP formats remain a fallback. */ }
        }
        if (televisionClient)
        {
            var js = await LoadScriptAsync();
            var timestamp = js == null ? null : YouTubePlayerScript.ExtractTimestamp(js);
            var request = Request(HttpMethod.Post, "https://www.youtube.com/youtubei/v1/player?prettyPrint=false");
            request.Headers.TryAddWithoutValidation("X-Youtube-Client-Name", "7");
            request.Headers.TryAddWithoutValidation("X-Youtube-Client-Version", "7.20260311.12.00");
            request.Content = JsonContent.Create(new { videoId = id, contentCheckOk = true, racyCheckOk = true,
                context = new { client = new { clientName = "TVHTML5", clientVersion = "7.20260311.12.00", hl = "en",
                    userAgent = "Mozilla/5.0 (SMART-TV; LINUX; Tizen 6.0) AppleWebKit/537.36 (KHTML, like Gecko) Version/6.0 TV Safari/537.36", osName = "Tizen", osVersion = "6.0", platform = "TV" } },
                playbackContext = new { contentPlaybackContext = new { signatureTimestamp = timestamp } } });
            using var document = JsonDocument.Parse(await ReadAsync(request, token));
            player = document.RootElement.Clone();
        }
        // Re-request with the page's own client context and timestamp when streaming data is
        // absent. No third-party extraction service or stored ephemeral stream URL is used.
        if (!televisionClient && (player == null || !HasFormats(player.Value)))
        {
            var context = JsonAfter(html, "\"INNERTUBE_CONTEXT\":");
            if (context != null && context.Value.TryGetProperty("client", out _))
            {
                int? timestamp = await LoadScriptAsync() is { } js ? YouTubePlayerScript.ExtractTimestamp(js) : null;
                var apiKey = ConfigString(html, "INNERTUBE_API_KEY");
                var request = Request(HttpMethod.Post, "https://www.youtube.com/youtubei/v1/player?prettyPrint=false" + (apiKey == null ? "" : "&key=" + Uri.EscapeDataString(apiKey)));
                request.Content = JsonContent.Create(new { context = context.Value, videoId = id, contentCheckOk = true, racyCheckOk = true,
                    playbackContext = new { contentPlaybackContext = new { signatureTimestamp = timestamp } } });
                try
                {
                    using var document = JsonDocument.Parse(await ReadAsync(request, token));
                    player = document.RootElement.Clone();
                }
                catch (Exception ex) when (ex is HttpRequestException or TimeoutException or JsonException)
                { token.ThrowIfCancellationRequested(); }
            }
        }
        if (!televisionClient && (!IsOk(player) || !HasFormats(player!.Value)))
        {
            var sawLoginRequired = IsLoginRequired(player);
            async Task<JsonElement?> ProbeFallbackClientAsync(string clientIdHeader, string clientVersionHeader, string? userAgent, bool stripWebOrigin, object payload)
            {
                try
                {
                    var req = Request(HttpMethod.Post, "https://www.youtube.com/youtubei/v1/player?prettyPrint=false");
                    if (stripWebOrigin) { req.Headers.Referrer = null; req.Headers.Remove("Origin"); }
                    if (!string.IsNullOrWhiteSpace(userAgent)) { req.Headers.UserAgent.Clear(); req.Headers.UserAgent.ParseAdd(userAgent); }
                    req.Headers.TryAddWithoutValidation("X-Youtube-Client-Name", clientIdHeader);
                    req.Headers.TryAddWithoutValidation("X-Youtube-Client-Version", clientVersionHeader);
                    req.Content = JsonContent.Create(payload);
                    using var document = JsonDocument.Parse(await ReadAsync(req, token));
                    var root = document.RootElement.Clone();
                    if (IsLoginRequired(root)) sawLoginRequired = true;
                    return root;
                }
                catch (Exception ex) when (ex is HttpRequestException or TimeoutException or JsonException or InvalidDataException)
                {
                    token.ThrowIfCancellationRequested();
                    return null;
                }
            }

            // Try anonymous mobile, TV, and embedded player clients when WEB/VISIONOS returns
            // LOGIN_REQUIRED, bot checks, or SABR-only responses.
            var vr = await ProbeFallbackClientAsync("28", "1.65.10",
                "com.google.android.apps.youtube.vr.oculus/1.65.10 (Linux; U; Android 12L; en_US; Quest 3; Build/SQ3A.220605.009.A1) gzip", true,
                new { videoId = id, contentCheckOk = true, racyCheckOk = true,
                    context = new { client = new { clientName = "ANDROID_VR", clientVersion = "1.65.10", androidSdkVersion = 32, deviceMake = "Oculus", deviceModel = "Quest 3", osName = "Android", osVersion = "12L", hl = "en", visitorData = visitor } } });
            if (IsOk(vr) && HasFormats(vr!.Value)) player = vr;

            if (!IsOk(player) || !HasFormats(player!.Value))
            {
                const string iosUa = "com.google.ios.youtube/20.10.4 (iPhone16,2; U; CPU iOS 18_3_2 like Mac OS X)";
                var ios = await ProbeFallbackClientAsync("5", "20.10.4", iosUa, true,
                    new { videoId = id, contentCheckOk = true, racyCheckOk = true,
                        context = new { client = new { clientName = "IOS", clientVersion = "20.10.4", deviceMake = "Apple", deviceModel = "iPhone16,2", platform = "MOBILE", osName = "iPhone", osVersion = "18.3.2.22D82", userAgent = iosUa, hl = "en", visitorData = visitor } } });
                if (IsOk(ios) && ios!.Value.TryGetProperty("streamingData", out var iosData) && String(iosData, "hlsManifestUrl") is { } iosHls)
                {
                    try
                    {
                        ParseStreams(ios.Value, id);
                        var iosHlsStreams = await YouTubeHls.ReadMasterAsync(http, iosHls, token);
                        if (iosHlsStreams.Count > 0) return new(id, String(ios.Value.GetProperty("videoDetails"), "title") ?? id, iosHlsStreams, null);
                    }
                    catch (Exception ex) when (ex is HttpRequestException or TimeoutException or InvalidDataException) { token.ThrowIfCancellationRequested(); }
                }
                if (IsOk(ios) && HasFormats(ios!.Value)) player = ios;
            }

            if (!IsOk(player) || !HasFormats(player!.Value))
            {
                int? timestamp = null;
                try { timestamp = await LoadScriptAsync() is { } js ? YouTubePlayerScript.ExtractTimestamp(js) : null; }
                catch (Exception ex) when (ex is HttpRequestException or TimeoutException or InvalidDataException) { token.ThrowIfCancellationRequested(); }

                foreach (var (cNameHdr, cVerHdr, payload) in new (string, string, object)[]
                {
                    ("85", "2.0", new { videoId = id, contentCheckOk = true, racyCheckOk = true,
                        context = new { client = new { clientName = "TVHTML5_SIMPLY_EMBEDDED_PLAYER", clientVersion = "2.0", clientScreen = "EMBED", hl = "en",
                            userAgent = "Mozilla/5.0 (SMART-TV; LINUX; Tizen 6.0) AppleWebKit/537.36 (KHTML, like Gecko) Version/6.0 TV Safari/537.36", osName = "Tizen", osVersion = "6.0", platform = "TV", visitorData = visitor },
                            thirdParty = new { embedUrl = "https://www.youtube.com/" } },
                        playbackContext = new { contentPlaybackContext = new { signatureTimestamp = timestamp } } }),
                    ("7", "7.20260311.12.00", new { videoId = id, contentCheckOk = true, racyCheckOk = true,
                        context = new { client = new { clientName = "TVHTML5", clientVersion = "7.20260311.12.00", hl = "en",
                            userAgent = "Mozilla/5.0 (SMART-TV; LINUX; Tizen 6.0) AppleWebKit/537.36 (KHTML, like Gecko) Version/6.0 TV Safari/537.36", osName = "Tizen", osVersion = "6.0", platform = "TV", visitorData = visitor } },
                        playbackContext = new { contentPlaybackContext = new { signatureTimestamp = timestamp } } }),
                    ("56", "1.20260311.01.00", new { videoId = id, contentCheckOk = true, racyCheckOk = true,
                        context = new { client = new { clientName = "WEB_EMBEDDED_PLAYER", clientVersion = "1.20260311.01.00", hl = "en", userAgent = UserAgent, visitorData = visitor },
                            thirdParty = new { embedUrl = "https://www.youtube.com/" } },
                        playbackContext = new { contentPlaybackContext = new { signatureTimestamp = timestamp } } })
                })
                {
                    var candidate = await ProbeFallbackClientAsync(cNameHdr, cVerHdr, null, false, payload);
                    if (IsOk(candidate) && HasFormats(candidate!.Value)) { player = candidate; break; }
                }
            }

            if (player == null || (!IsOk(player) && sawLoginRequired))
                throw sawLoginRequired ? new InvalidDataException(L.Get("YouTubeLoginRequired")) : YouTubePlayerScript.Unsupported();
        }
        var parsed = ParseStreams(player!.Value, id);
        if (parsed.Count == 0) throw new InvalidDataException(L.Get("YouTubeNoStreams"));
        if (parsed.Any(s => s.Cipher != null || Query(new Uri(s.Url).Query).ContainsKey("n"))) await LoadScriptAsync();
        var title = String(player.Value.GetProperty("videoDetails"), "title") ?? id;
        return new(id, title, parsed, script);
    }

    public async Task<YouTubeManifest> ExtractFromSeedAsync(YouTubeSeed seed, string url, CancellationToken token)
    {
        var id = VideoId(url);
        if (!string.Equals(seed.VideoId, id, StringComparison.Ordinal))
            throw YouTubePlayerScript.Unsupported();

        if (!string.IsNullOrWhiteSpace(seed.HlsManifestUrl))
        {
            var hlsStreams = await YouTubeHls.ReadMasterAsync(http, seed.HlsManifestUrl, token);
            if (hlsStreams.Count > 0)
                return new(id, string.IsNullOrWhiteSpace(seed.Title) ? id : seed.Title.Trim(), hlsStreams, null);
        }

        var streams = new List<YouTubeStream>();
        foreach (var group in new[] { seed.Formats, seed.AdaptiveFormats })
        {
            if (group == null) continue;
            foreach (var format in group)
            {
                var mime = format.MimeType ?? "";
                var fUrl = format.Url ?? "";
                var cipher = !string.IsNullOrWhiteSpace(format.SignatureCipher) ? format.SignatureCipher : format.Cipher;
                if (fUrl.Length > 0 && (!Uri.TryCreate(fUrl, UriKind.Absolute, out var fUri) || fUri.Scheme != "https"))
                    fUrl = "";
                if (fUrl.Length == 0 && cipher == null) continue;
                var video = mime.StartsWith("video/", StringComparison.Ordinal);
                var audio = mime.StartsWith("audio/", StringComparison.Ordinal) || format.AudioChannels is > 0 || !string.IsNullOrWhiteSpace(format.AudioQuality);
                if (!audio && !video) continue;
                long? len = long.TryParse(format.ContentLength, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedLen) ? parsedLen : null;
                var mod = long.TryParse(format.LastModified, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedMod) ? parsedMod : (long?)null;
                streams.Add(new(format.Itag, fUrl, cipher, mime, format.Height ?? 0, format.Bitrate ?? 0, len, audio, video,
                    mod is > 0 and < 253402300800000000 ? DateTimeOffset.FromUnixTimeMilliseconds(mod.Value / 1000) : null));
            }
        }

        if (streams.Count == 0)
            throw new InvalidDataException(seed.Status == "LOGIN_REQUIRED" ? L.Get("YouTubeLoginRequired") : L.Get("YouTubeNoStreams"));

        string? script = null;
        if (streams.Any(s => s.Cipher != null || Query(new Uri(s.Url).Query).ContainsKey("n")))
        {
            if (string.IsNullOrWhiteSpace(seed.JsUrl)) throw YouTubePlayerScript.Unsupported();
            var uri = new Uri(new Uri("https://www.youtube.com"), seed.JsUrl);
            if (uri.Scheme != "https" || uri.Host != "www.youtube.com" || !uri.AbsolutePath.StartsWith("/s/player/", StringComparison.Ordinal))
                throw YouTubePlayerScript.Unsupported();
            script = await ReadAsync(Request(HttpMethod.Get, uri.AbsoluteUri), token);
        }
        return new(id, string.IsNullOrWhiteSpace(seed.Title) ? id : seed.Title.Trim(), streams, script);
    }
    internal static (YouTubeStream Video, YouTubeStream? Audio) Select(YouTubeManifest manifest, string choice)
    {
        if (choice == "mp3")
        {
            var preferredGroup = manifest.Streams.Where(s => s.Video).OrderByDescending(s => s.Height).ThenByDescending(s => s.Bitrate).FirstOrDefault()?.AudioGroup;
            var audio = manifest.Streams.Where(s => s.Audio).OrderBy(s => s.Video).ThenByDescending(s => s.AudioGroup == preferredGroup).ThenByDescending(s => s.Bitrate).FirstOrDefault();
            return (audio ?? throw new InvalidDataException(L.Get("YouTubeNoStreams")), null);
        }
        var height = choice == "best" ? int.MaxValue : int.TryParse(choice, out var limit) && limit is > 0 and <= 16384 ? limit : throw new ArgumentException(L.Get("InvalidMediaChoice"));
        var video = manifest.Streams.Where(s => s.Video && s.Height <= height).OrderByDescending(s => s.Height).ThenByDescending(s => s.Bitrate).FirstOrDefault()
            ?? throw new InvalidDataException(L.Get("YouTubeNoStreams"));
        return video.Audio ? (video, null) : (video, manifest.Streams.Where(s => s.Audio && !s.Video && s.AudioGroup == video.AudioGroup).OrderByDescending(s => s.Bitrate).FirstOrDefault()
            ?? throw new InvalidDataException(L.Get("YouTubeNoStreams")));
    }
    internal static string Resolve(YouTubeStream stream, string? script, CancellationToken token)
    {
        var cipher = string.IsNullOrWhiteSpace(stream.Cipher) ? null : stream.Cipher;
        var uri = new Uri(cipher == null ? stream.Url : Query(cipher).GetValueOrDefault("url") ?? throw YouTubePlayerScript.Unsupported());
        if (uri.Scheme != "https" || !(uri.Host.EndsWith(".googlevideo.com", StringComparison.OrdinalIgnoreCase) || uri.Host == "googlevideo.com")) throw YouTubePlayerScript.Unsupported();
        return cipher != null || Query(uri.Query).ContainsKey("n") ? script == null ? throw YouTubePlayerScript.Unsupported() : YouTubePlayerScript.For(script).Resolve(stream.Url, cipher, token) : uri.AbsoluteUri;
    }
}
