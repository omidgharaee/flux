using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using L = DownloadManager.Core.Localization.Messages;

namespace DownloadManager.Core;

public sealed record MediaCandidate(string Url, string? Label = null, int? Height = null, string? MimeType = null);
public sealed record MediaProbeRequest(string Url, string? PageUrl = null, string? Title = null, string? Referrer = null, IReadOnlyList<MediaCandidate>? Candidates = null, YouTubeSeed? Seed = null);
public sealed record MediaProbeResult(bool Ok, string Title, string MediaUrl, IReadOnlyList<MediaChoice> Choices, string? Error = null);

public static class GenericMedia
{
    private static readonly Regex HeightHintPattern = new(@"(?:^|[^\da-z])(2160|1440|1080|720|540|480|360|240|144)p?(?:[^\da-z]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mkv", ".webm", ".mov", ".avi", ".flv", ".f4v", ".wmv", ".asf",
        ".3gp", ".3g2", ".ogv", ".ogg", ".mpg", ".mpeg", ".m2v", ".ts", ".mts", ".m2ts",
        ".vob", ".rm", ".rmvb", ".divx", ".mxf"
    };

    internal static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".m4a", ".aac", ".opus", ".ogg", ".wav", ".flac", ".weba", ".mp4a"
    };

    private static readonly Dictionary<string, string> MimeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["video/mp4"] = ".mp4",
        ["video/m4v"] = ".m4v",
        ["video/x-m4v"] = ".m4v",
        ["video/webm"] = ".webm",
        ["video/x-matroska"] = ".mkv",
        ["video/matroska"] = ".mkv",
        ["video/quicktime"] = ".mov",
        ["video/x-msvideo"] = ".avi",
        ["video/avi"] = ".avi",
        ["video/x-flv"] = ".flv",
        ["video/flv"] = ".flv",
        ["video/x-f4v"] = ".f4v",
        ["video/x-ms-wmv"] = ".wmv",
        ["video/x-ms-asf"] = ".asf",
        ["video/3gpp"] = ".3gp",
        ["video/3gpp2"] = ".3g2",
        ["video/ogg"] = ".ogv",
        ["application/ogg"] = ".ogv",
        ["video/mpeg"] = ".mpg",
        ["video/mp2t"] = ".ts",
        ["video/dvd"] = ".vob",
        ["video/divx"] = ".divx",
        ["application/mxf"] = ".mxf",
        ["audio/mp4"] = ".m4a",
        ["audio/x-m4a"] = ".m4a",
        ["audio/m4a"] = ".m4a",
        ["audio/mpeg"] = ".mp3",
        ["audio/mp3"] = ".mp3",
        ["audio/aac"] = ".aac",
        ["audio/webm"] = ".webm",
        ["audio/ogg"] = ".ogg",
        ["audio/opus"] = ".opus",
        ["audio/wav"] = ".wav",
        ["audio/x-wav"] = ".wav",
        ["audio/flac"] = ".flac"
    };

    private sealed record DirectMediaHint(string? BestAudioUrl, IReadOnlyList<string> SiblingUrls, long ExpiresAtTicks);
    private static readonly ConcurrentDictionary<string, DirectMediaHint> DirectHintCache = new(StringComparer.Ordinal);

    public static bool IsSupportedChoice(string url, string? choice)
    {
        if (string.IsNullOrWhiteSpace(choice)) return YouTubeMedia.IsYouTube(url);
        if (YouTubeMedia.IsYouTube(url))
            return choice is "best" or "mp3" || int.TryParse(choice, out var ytH) && ytH is > 0 and <= 16384;
        if (choice is "best" or "mp3") return true;
        if ((choice.StartsWith("hls:", StringComparison.Ordinal) || choice.StartsWith("dash:", StringComparison.Ordinal)) &&
            int.TryParse(choice[(choice.IndexOf(':') + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var h) && h is >= 0 and <= 16384)
            return true;
        if ((choice.StartsWith("direct:", StringComparison.Ordinal) || choice.StartsWith("mux:", StringComparison.Ordinal)) &&
            int.TryParse(choice[(choice.IndexOf(':') + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out _))
            return true;
        return false;
    }

    public static bool LooksLikeHlsUrl(string url) => UrlHasManifestExtension(url, ".m3u8");
    public static bool LooksLikeMpdUrl(string url) => UrlHasManifestExtension(url, ".mpd");
    public static bool LooksLikeInstagramUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" &&
        (uri.Host.Equals("instagram.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.EndsWith(".instagram.com", StringComparison.OrdinalIgnoreCase)) &&
        (uri.AbsolutePath.Contains("/reel/", StringComparison.OrdinalIgnoreCase) ||
         uri.AbsolutePath.Contains("/reels/", StringComparison.OrdinalIgnoreCase) ||
         uri.AbsolutePath.Contains("/p/", StringComparison.OrdinalIgnoreCase) ||
         uri.AbsolutePath.Contains("/tv/", StringComparison.OrdinalIgnoreCase));

    private static bool UrlHasManifestExtension(string url, string ext) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        (uri.AbsolutePath.EndsWith(ext, StringComparison.OrdinalIgnoreCase) ||
         uri.AbsolutePath.Contains(ext + "/", StringComparison.OrdinalIgnoreCase) ||
         uri.Query.Contains(ext, StringComparison.OrdinalIgnoreCase));

    public static async Task<MediaProbeResult> InspectAsync(MediaProbeRequest request, HttpClient http, CancellationToken token)
    {
        var primaryUrl = FirstValidHttpUrl(request.Url, request.PageUrl);
        if (primaryUrl == null)
            return new(false, "video", request.Url, [], L.Get("InvalidUrl"));

        if (YouTubeMedia.IsYouTube(primaryUrl) || (!string.IsNullOrWhiteSpace(request.PageUrl) && YouTubeMedia.IsYouTube(request.PageUrl)))
        {
            var ytUrl = YouTubeMedia.IsYouTube(primaryUrl) ? primaryUrl : request.PageUrl!.Trim();
            var ytDetails = await YouTubeMedia.InspectAsync(ytUrl, http, token, request.Seed);
            return new(true, ytDetails.Title, ytUrl, ytDetails.Choices);
        }

        var referrer = FirstValidHttpUrl(request.Referrer, request.PageUrl);
        var title = CleanTitle(request.Title, primaryUrl);
        var candidates = CollectCandidates(request, primaryUrl);

        var (directChoices, bestAudioUrl, hlsChoices, hlsUrl, hlsError, mpdChoices, mpdUrl, mpdError) =
            await ProbeAllCandidatesAsync(candidates, referrer ?? primaryUrl, http, token);

        var instagramPageUrl = LooksLikeInstagramUrl(primaryUrl) ? primaryUrl
            : (!string.IsNullOrWhiteSpace(request.PageUrl) && LooksLikeInstagramUrl(request.PageUrl) ? request.PageUrl.Trim()
            : (referrer != null && LooksLikeInstagramUrl(referrer) ? referrer : null));

        if (instagramPageUrl != null &&
            ((directChoices.Count == 0 && hlsChoices.Count == 0 && mpdChoices.Count == 0) ||
             (directChoices.Count > 0 && bestAudioUrl == null && hlsChoices.Count == 0 && mpdChoices.Count == 0)))
        {
            var (igTitle, igCandidates) = await TryExtractInstagramMediaAsync(instagramPageUrl, http, token);
            if (!string.IsNullOrWhiteSpace(igTitle) && (string.IsNullOrWhiteSpace(request.Title) || title == CleanTitle(null, primaryUrl)))
                title = CleanTitle(igTitle, instagramPageUrl);

            if (igCandidates.Count > 0)
            {
                var merged = MergeCandidates(candidates, igCandidates);
                var igResult = await ProbeAllCandidatesAsync(merged, instagramPageUrl, http, token);
                if (igResult.DirectChoices.Count > 0 || igResult.HlsChoices.Count > 0 || igResult.MpdChoices.Count > 0 || igResult.BestAudioUrl != null)
                    (directChoices, bestAudioUrl, hlsChoices, hlsUrl, hlsError, mpdChoices, mpdUrl, mpdError) = igResult;
            }
        }

        if (directChoices.Count >= 2 && hlsChoices.Count <= 2 && mpdChoices.Count <= 2)
            return new(true, title, directChoices[0].Url ?? primaryUrl, AppendMp3(directChoices, bestAudioUrl ?? directChoices[0].Url ?? primaryUrl));

        if (hlsChoices.Count > 0 && hlsUrl != null)
            return new(true, title, hlsUrl, hlsChoices);

        if (mpdChoices.Count > 0 && mpdUrl != null)
            return new(true, title, mpdUrl, mpdChoices);

        if (directChoices.Count > 0)
            return new(true, title, directChoices[0].Url ?? primaryUrl, AppendMp3(directChoices, bestAudioUrl ?? directChoices[0].Url ?? primaryUrl));

        if (bestAudioUrl != null)
            return new(true, title, bestAudioUrl, [new("mp3", "MP3 · " + L.Get("AudioOnly"), null, bestAudioUrl, ".mp3")]);

        return new(false, title, primaryUrl, [], hlsError ?? mpdError ?? L.Get("GenericMediaFailed"));
    }

    private static async Task<(List<MediaChoice> DirectChoices, string? BestAudioUrl, IReadOnlyList<MediaChoice> HlsChoices, string? HlsUrl, string? HlsError, IReadOnlyList<MediaChoice> MpdChoices, string? MpdUrl, string? MpdError)>
        ProbeAllCandidatesAsync(List<MediaCandidate> candidates, string? referrer, HttpClient http, CancellationToken token)
    {
        var hlsCandidates = candidates
            .Where(c => LooksLikeHlsUrl(c.Url) || (c.MimeType?.Contains("mpegurl", StringComparison.OrdinalIgnoreCase) == true))
            .OrderByDescending(c => c.Url.Contains("master", StringComparison.OrdinalIgnoreCase) || c.Url.Contains("playlist", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(c => c.Url.Contains("index", StringComparison.OrdinalIgnoreCase))
            .Take(4)
            .ToArray();

        var mpdCandidates = candidates
            .Where(c => LooksLikeMpdUrl(c.Url) || (c.MimeType?.Contains("dash+xml", StringComparison.OrdinalIgnoreCase) == true))
            .Take(3)
            .ToArray();

        var directCandidates = candidates
            .Where(c => !LooksLikeHlsUrl(c.Url) && !LooksLikeMpdUrl(c.Url) &&
                        c.MimeType?.Contains("mpegurl", StringComparison.OrdinalIgnoreCase) != true &&
                        c.MimeType?.Contains("dash+xml", StringComparison.OrdinalIgnoreCase) != true)
            .Take(16)
            .ToArray();

        var directTask = ProbeDirectCandidatesAsync(directCandidates, referrer, http, token);
        var hlsTask = ProbeHlsCandidatesAsync(hlsCandidates, candidates, referrer, http, token);
        var mpdTask = ProbeMpdCandidatesAsync(mpdCandidates, referrer, http, token);

        await Task.WhenAll(directTask, hlsTask, mpdTask);

        var (directChoices, bestAudioUrl) = await directTask;
        var (hlsChoices, hlsUrl, hlsError) = await hlsTask;
        var (mpdChoices, mpdUrl, mpdError) = await mpdTask;
        return (directChoices, bestAudioUrl, hlsChoices, hlsUrl, hlsError, mpdChoices, mpdUrl, mpdError);
    }

    public static async Task<string> DownloadAsync(
        string url,
        string selection,
        string workDirectory,
        string? referrer,
        HttpClient http,
        Action<long, long?> progress,
        CancellationToken token,
        int connections = 8, string? pairedAudioUrl = null, int retryCount = 3)
    {
        var ffmpeg = Path.Combine(AppContext.BaseDirectory, "MediaTools", "ffmpeg.exe");
        if (!File.Exists(ffmpeg)) throw new IOException(L.Get("MediaToolsMissing"));
        Directory.CreateDirectory(workDirectory);

        var validReferrer = FirstValidHttpUrl(referrer, null);
        if (LooksLikeInstagramUrl(url))
        {
            var inspected = await InspectAsync(new(url, PageUrl: url, Referrer: validReferrer), http, token);
            if (!inspected.Ok || inspected.Choices.Count == 0)
                throw new InvalidDataException(inspected.Error ?? L.Get("GenericMediaFailed"));

            var chosen = selection == "mp3"
                ? inspected.Choices.FirstOrDefault(c => c.Id == "mp3")
                : selection == "best"
                    ? inspected.Choices.FirstOrDefault(c => c.Id != "mp3")
                    : inspected.Choices.FirstOrDefault(c => c.Id == selection)
                      ?? inspected.Choices.FirstOrDefault(c => c.Id != "mp3");

            if (string.IsNullOrWhiteSpace(chosen?.Url))
                throw new InvalidDataException(L.Get("GenericMediaFailed"));

            validReferrer ??= inspected.MediaUrl;
            url = chosen.Url;
            selection = chosen.Id;
        }

        if (LooksLikeMpdUrl(url) || selection.StartsWith("dash:", StringComparison.Ordinal))
            return await DownloadMpdAsync(url, selection, workDirectory, validReferrer, ffmpeg, http, progress, token, connections, retryCount);

        if (!LooksLikeHlsUrl(url) && !selection.StartsWith("hls:", StringComparison.Ordinal))
        {
            if (selection.StartsWith("mux:", StringComparison.Ordinal))
                return await DownloadMuxedDirectAsync(url, validReferrer, workDirectory, ffmpeg, http, progress, token, pairedAudioUrl, retryCount);

            if (selection != "mp3") throw new InvalidDataException(L.Get("InvalidMediaChoice"));
            return await DownloadDirectMp3Async(url, validReferrer, workDirectory, ffmpeg, http, progress, token, pairedAudioUrl, retryCount);
        }

        var manifestText = await YouTubeHls.ReadAsync(http, url, token, allowAnyHost: true, referrer: validReferrer);
        YouTubeStream video;
        YouTubeStream? audio = null;

        if (manifestText.Contains("#EXT-X-STREAM-INF:", StringComparison.Ordinal))
        {
            var streams = YouTubeHls.ParseMaster(manifestText, url, allowAnyHost: true);
            (video, audio) = SelectHlsStreams(streams, selection);
        }
        else
        {
            video = new(-1, url, null, "video/mp4", 0, 0, null, true, true, null, true);
        }

        string first;
        string? second = null;
        if (audio == null)
        {
            first = await YouTubeHls.DownloadAsync(http, video, workDirectory, progress, token, connections, allowAnyHost: true, referrer: validReferrer, retryCount: retryCount);
        }
        else
        {
            long videoBytes = 0, audioBytes = 0;
            var gate = new object();
            using var pairCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            var videoTask = YouTubeHls.DownloadAsync(http, video, workDirectory, (b, _) => { lock (gate) { videoBytes = b; progress(videoBytes + audioBytes, null); } }, pairCts.Token, Math.Max(2, (connections * 3) / 4), allowAnyHost: true, referrer: validReferrer, retryCount: retryCount);
            var audioTask = YouTubeHls.DownloadAsync(http, audio, workDirectory, (b, _) => { lock (gate) { audioBytes = b; progress(videoBytes + audioBytes, null); } }, pairCts.Token, Math.Max(1, connections / 4), allowAnyHost: true, referrer: validReferrer, retryCount: retryCount);
            try
            {
                var results = await Task.WhenAll(videoTask, audioTask);
                first = results[0];
                second = results[1];
            }
            catch
            {
                await pairCts.CancelAsync();
                throw;
            }
        }

        return await ConvertToOutputAsync(ffmpeg, first, second, mp3: selection == "mp3", workDirectory, token);
    }

    private static async Task<string> ConvertToOutputAsync(string ffmpeg, string first, string? second, bool mp3, string workDirectory, CancellationToken token)
    {
        if (mp3)
            return await YouTubeMedia.ConvertAsync(ffmpeg, first, second, mp3: true, workDirectory, token, ".mp3");

        try
        {
            return await YouTubeMedia.ConvertAsync(ffmpeg, first, second, mp3: false, workDirectory, token, ".mp4");
        }
        catch (IOException) when (!token.IsCancellationRequested)
        {
            return await YouTubeMedia.ConvertAsync(ffmpeg, first, second, mp3: false, workDirectory, token, ".mkv");
        }
    }

    private static (YouTubeStream Video, YouTubeStream? Audio) SelectHlsStreams(IReadOnlyList<YouTubeStream> streams, string selection)
    {
        if (selection == "mp3")
        {
            var standaloneAudio = streams.Where(s => s.Audio && !s.Video).OrderByDescending(s => s.Bitrate).FirstOrDefault();
            if (standaloneAudio != null) return (standaloneAudio, null);
            var lightest = streams.Where(s => s.Audio || s.Video).OrderBy(s => s.Bitrate).FirstOrDefault()
                ?? throw new InvalidDataException(L.Get("GenericMediaFailed"));
            var paired = lightest.AudioGroup == null ? null : streams.Where(s => s.Audio && !s.Video && s.AudioGroup == lightest.AudioGroup).FirstOrDefault();
            return paired != null ? (paired, null) : (lightest, null);
        }

        var videos = streams.Where(s => s.Video).ToArray();
        if (videos.Length == 0)
            throw new InvalidDataException(L.Get("GenericMediaFailed"));

        YouTubeStream picked;
        if (selection.StartsWith("hls:", StringComparison.Ordinal) &&
            int.TryParse(selection.AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out var targetHeight) &&
            targetHeight > 0)
        {
            picked = videos.Where(v => v.Height <= targetHeight).OrderByDescending(v => v.Height).ThenByDescending(v => v.Bitrate).FirstOrDefault()
                ?? videos.OrderBy(v => v.Height).ThenByDescending(v => v.Bitrate).First();
        }
        else
        {
            picked = videos.OrderByDescending(v => v.Height).ThenByDescending(v => v.Bitrate).First();
        }

        var audio = picked.AudioGroup == null
            ? null
            : streams.Where(s => s.Audio && !s.Video && s.AudioGroup == picked.AudioGroup).OrderByDescending(s => s.Bitrate).FirstOrDefault();
        return (picked, audio);
    }

    private sealed record MpdRepresentation(int Height, long Bandwidth, bool IsVideo, bool IsAudio, string[] SegmentUrls, string? DirectUrl);

    private static (List<MpdRepresentation> Videos, List<MpdRepresentation> Audios) ParseMpd(string xml, string manifestUrl)
    {
        var baseUri = new Uri(manifestUrl);
        using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, MaxCharactersFromEntities = 1024 });
        var doc = XDocument.Load(reader);
        var mpd = doc.Root ?? throw new InvalidDataException(L.Get("GenericMediaFailed"));
        if (string.Equals((string?)mpd.Attribute("type"), "dynamic", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(L.Get("GenericLiveUnsupported"));

        var mpdDuration = ParseIsoDuration((string?)mpd.Attribute("mediaPresentationDuration"));
        var period = mpd.Elements().FirstOrDefault(e => e.Name.LocalName == "Period") ?? mpd;
        var mpdBase = ResolveBase(baseUri, mpd);
        var periodBase = ResolveBase(mpdBase, period);
        var totalDuration = ParseIsoDuration((string?)period.Attribute("duration")) ?? mpdDuration;

        var videos = new List<MpdRepresentation>();
        var audios = new List<MpdRepresentation>();

        foreach (var set in period.Elements().Where(e => e.Name.LocalName == "AdaptationSet"))
        {
            if (set.Elements().Any(e => e.Name.LocalName == "ContentProtection"))
                throw new InvalidDataException(L.Get("GenericEncryptedUnsupported"));

            var setBase = ResolveBase(periodBase, set);
            var mime = ((string?)set.Attribute("mimeType") ?? "").ToLowerInvariant();
            var contentType = ((string?)set.Attribute("contentType") ?? "").ToLowerInvariant();
            var isVideoSet = contentType == "video" || mime.StartsWith("video/", StringComparison.Ordinal);
            var isAudioSet = contentType == "audio" || mime.StartsWith("audio/", StringComparison.Ordinal);
            var setTemplate = set.Elements().FirstOrDefault(e => e.Name.LocalName == "SegmentTemplate");

            foreach (var rep in set.Elements().Where(e => e.Name.LocalName == "Representation"))
            {
                if (rep.Elements().Any(e => e.Name.LocalName == "ContentProtection"))
                    throw new InvalidDataException(L.Get("GenericEncryptedUnsupported"));

                var repMime = ((string?)rep.Attribute("mimeType") ?? mime).ToLowerInvariant();
                var repVideo = isVideoSet || repMime.StartsWith("video/", StringComparison.Ordinal) || rep.Attribute("height") != null;
                var repAudio = isAudioSet || repMime.StartsWith("audio/", StringComparison.Ordinal);
                if (!repVideo && !repAudio) continue;

                var repId = (string?)rep.Attribute("id") ?? "0";
                var height = (int?)rep.Attribute("height") ?? 0;
                var bandwidth = (long?)rep.Attribute("bandwidth") ?? 0;
                var repBase = ResolveBase(setBase, rep);

                var segTemplate = rep.Elements().FirstOrDefault(e => e.Name.LocalName == "SegmentTemplate") ?? setTemplate;
                var segList = rep.Elements().FirstOrDefault(e => e.Name.LocalName == "SegmentList");
                string? directUrl = null;
                string[] segments;

                if (segTemplate != null)
                {
                    segments = ExpandSegmentTemplate(segTemplate, repBase, repId, bandwidth, totalDuration);
                }
                else if (segList != null)
                {
                    var listUrls = new List<string>();
                    var initEl = segList.Elements().FirstOrDefault(e => e.Name.LocalName == "Initialization");
                    var initSrc = (string?)initEl?.Attribute("sourceURL");
                    if (!string.IsNullOrWhiteSpace(initSrc)) listUrls.Add(ResolveValidHttp(repBase, initSrc));
                    foreach (var s in segList.Elements().Where(e => e.Name.LocalName == "SegmentURL"))
                    {
                        var media = (string?)s.Attribute("media");
                        if (!string.IsNullOrWhiteSpace(media)) listUrls.Add(ResolveValidHttp(repBase, media));
                    }
                    segments = listUrls.ToArray();
                }
                else
                {
                    var baseUrlText = (string?)rep.Elements().FirstOrDefault(e => e.Name.LocalName == "BaseURL")
                        ?? (repBase != baseUri ? repBase.AbsoluteUri : null);
                    if (string.IsNullOrWhiteSpace(baseUrlText)) continue;
                    directUrl = ResolveValidHttp(repBase, baseUrlText);
                    segments = [directUrl];
                }

                if (segments.Length == 0) continue;
                var entry = new MpdRepresentation(height, bandwidth, repVideo, repAudio, segments, directUrl);
                if (repVideo) videos.Add(entry);
                else audios.Add(entry);
            }
        }
        return (videos, audios);
    }

    private static readonly Regex SegmentPlaceholderPattern = new(@"\$(Number|Time)(?:%0(\d+)d)?\$", RegexOptions.Compiled);

    private static string[] ExpandSegmentTemplate(XElement template, Uri baseUri, string repId, long bandwidth, double? durationSec)
    {
        var urls = new List<string>();
        string Substitute(string pattern, long number, long time)
        {
            var replaced = pattern
                .Replace("$RepresentationID$", Uri.EscapeDataString(repId), StringComparison.Ordinal)
                .Replace("$Bandwidth$", bandwidth.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
            return SegmentPlaceholderPattern.Replace(replaced, match =>
            {
                var value = match.Groups[1].Value == "Number" ? number : time;
                var widthGroup = match.Groups[2];
                return widthGroup.Success && int.TryParse(widthGroup.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var w) && w <= 16
                    ? value.ToString("D" + w, CultureInfo.InvariantCulture)
                    : value.ToString(CultureInfo.InvariantCulture);
            });
        }

        var init = (string?)template.Attribute("initialization");
        if (!string.IsNullOrWhiteSpace(init))
            urls.Add(ResolveValidHttp(baseUri, Substitute(init, 0, 0)));

        var media = (string?)template.Attribute("media");
        if (string.IsNullOrWhiteSpace(media)) return [];
        var startNum = (long?)template.Attribute("startNumber") ?? 1;

        var timeline = template.Elements().FirstOrDefault(e => e.Name.LocalName == "SegmentTimeline");
        if (timeline != null)
        {
            long curTime = 0;
            long curNum = startNum;
            foreach (var s in timeline.Elements().Where(e => e.Name.LocalName == "S"))
            {
                if (s.Attribute("t") is { } tAttr && long.TryParse((string)tAttr, NumberStyles.None, CultureInfo.InvariantCulture, out var tVal))
                    curTime = tVal;
                var d = (long?)s.Attribute("d") ?? 0;
                var r = (long?)s.Attribute("r") ?? 0;
                if (d <= 0 || r < 0 || r > 50_000) throw new InvalidDataException(L.Get("GenericMediaFailed"));
                for (long k = 0; k <= r; k++)
                {
                    if (urls.Count >= 100_000) throw new InvalidDataException(L.Get("GenericMediaFailed"));
                    urls.Add(ResolveValidHttp(baseUri, Substitute(media, curNum++, curTime)));
                    curTime += d;
                }
            }
            return urls.ToArray();
        }

        var segDur = (double?)template.Attribute("duration") ?? 0;
        var timescale = (double?)template.Attribute("timescale") ?? 1;
        if (segDur <= 0 || timescale <= 0 || durationSec is not > 0) return [];
        var count = (int)Math.Ceiling(durationSec.Value / (segDur / timescale));
        if (count <= 0 || count > 100_000) return [];
        for (var i = 0; i < count; i++)
            urls.Add(ResolveValidHttp(baseUri, Substitute(media, startNum + i, 0)));
        return urls.ToArray();
    }

    private static Uri ResolveBase(Uri current, XElement element)
    {
        var raw = (string?)element.Elements().FirstOrDefault(e => e.Name.LocalName == "BaseURL");
        return string.IsNullOrWhiteSpace(raw) ? current : new Uri(ResolveValidHttp(current, raw.Trim()));
    }

    private static string ResolveValidHttp(Uri baseUri, string relativeOrAbsolute)
    {
        if (!Uri.TryCreate(baseUri, relativeOrAbsolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo))
            throw new InvalidDataException(L.Get("InvalidUrl"));
        return uri.AbsoluteUri;
    }

    private static double? ParseIsoDuration(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        try { return XmlConvert.ToTimeSpan(value.Trim()).TotalSeconds; }
        catch { return null; }
    }

    private static async Task<(List<MediaChoice> Choices, string? MpdUrl, string? Error)> ProbeMpdCandidatesAsync(
        MediaCandidate[] mpdCandidates, string? referrer, HttpClient http, CancellationToken token)
    {
        string? lastError = null;
        foreach (var candidate in mpdCandidates)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                cts.CancelAfter(TimeSpan.FromSeconds(12));
                var xml = await ReadTextAsync(http, candidate.Url, referrer, cts.Token);
                var (videos, audios) = ParseMpd(xml, candidate.Url);
                if (videos.Count == 0 && audios.Count == 0) continue;

                var heights = videos.Where(v => v.Height > 0).Select(v => v.Height).Distinct().OrderDescending().ToArray();
                var choices = new List<MediaChoice>();
                if (videos.Count > 0)
                {
                    var bestLabel = heights.Length > 0 ? $"{L.Get("BestVideoQuality")} ({heights[0]}p)" : L.Get("BestVideoQuality");
                    choices.Add(new("dash:0", bestLabel, null, candidate.Url, ".mp4"));
                    foreach (var h in heights)
                        choices.Add(new($"dash:{h}", $"{h}p · MP4", null, candidate.Url, ".mp4"));
                }
                choices.Add(new("mp3", "MP3 · " + L.Get("AudioOnly"), null, candidate.Url, ".mp3"));
                return (choices, candidate.Url, null);
            }
            catch (Exception ex) when (ex is InvalidDataException or HttpRequestException or TimeoutException or XmlException)
            {
                lastError = ex.Message;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                lastError ??= L.Get("HeaderTimeout");
            }
        }
        return ([], null, lastError);
    }

    private static async Task<string> DownloadMpdAsync(
        string url, string selection, string workDirectory, string? referrer, string ffmpeg,
        HttpClient http, Action<long, long?> progress, CancellationToken token, int connections, int retryCount)
    {
        var xml = await ReadTextAsync(http, url, referrer, token);
        var (videos, audios) = ParseMpd(xml, url);

        MpdRepresentation? videoRep = null;
        MpdRepresentation? audioRep = null;

        if (selection == "mp3")
        {
            audioRep = audios.OrderByDescending(a => a.Bandwidth).FirstOrDefault()
                ?? videos.OrderBy(v => v.Bandwidth).FirstOrDefault()
                ?? throw new InvalidDataException(L.Get("GenericMediaFailed"));
        }
        else
        {
            if (videos.Count == 0) throw new InvalidDataException(L.Get("GenericMediaFailed"));
            if (selection.StartsWith("dash:", StringComparison.Ordinal) &&
                int.TryParse(selection.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out var targetH) &&
                targetH > 0)
            {
                videoRep = videos.Where(v => v.Height <= targetH).OrderByDescending(v => v.Height).ThenByDescending(v => v.Bandwidth).FirstOrDefault()
                    ?? videos.OrderBy(v => v.Height).ThenByDescending(v => v.Bandwidth).First();
            }
            else
            {
                videoRep = videos.OrderByDescending(v => v.Height).ThenByDescending(v => v.Bandwidth).First();
            }
            audioRep = audios.OrderByDescending(a => a.Bandwidth).FirstOrDefault();
        }

        long totalBytes = 0;
        var gate = new object();
        void AddBytes(long delta) { lock (gate) { totalBytes += delta; progress(totalBytes, null); } }

        async Task<string> FetchRepAsync(MpdRepresentation rep, string tag)
        {
            var outPath = Path.Combine(workDirectory, $"dash-{tag}.mp4");
            var tempDir = Path.Combine(workDirectory, $"seg-{tag}");
            Directory.CreateDirectory(tempDir);
            var segPaths = new string[rep.SegmentUrls.Length];
            await Parallel.ForEachAsync(
                rep.SegmentUrls.Select((u, idx) => (Url: u, Index: idx)),
                new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(connections, 1, 12), CancellationToken = token },
                async (item, ct) =>
                {
                    var segPath = Path.Combine(tempDir, $"{item.Index:D6}.seg");
                    segPaths[item.Index] = segPath;
                    if (File.Exists(segPath) && new FileInfo(segPath).Length > 0)
                    {
                        AddBytes(new FileInfo(segPath).Length);
                        return;
                    }
                    await DownloadSegmentFileAsync(http, item.Url, referrer, segPath, AddBytes, ct, retryCount);
                });

            await using var concat = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None, 256 * 1024);
            foreach (var seg in segPaths)
            {
                await using var part = File.OpenRead(seg);
                await part.CopyToAsync(concat, 256 * 1024, token);
            }
            await concat.FlushAsync(token);
            return outPath;
        }

        string first;
        string? second = null;
        if (videoRep == null && audioRep != null)
        {
            first = await FetchRepAsync(audioRep, "audio");
        }
        else if (videoRep != null && audioRep == null)
        {
            first = await FetchRepAsync(videoRep, "video");
        }
        else if (videoRep != null && audioRep != null)
        {
            var vTask = FetchRepAsync(videoRep, "video");
            var aTask = FetchRepAsync(audioRep, "audio");
            var res = await Task.WhenAll(vTask, aTask);
            first = res[0];
            second = res[1];
        }
        else throw new InvalidDataException(L.Get("GenericMediaFailed"));

        return await ConvertToOutputAsync(ffmpeg, first, second, mp3: selection == "mp3", workDirectory, token);
    }

    private static async Task<string> ReadTextAsync(HttpClient http, string url, string? referrer, CancellationToken token)
    {
        using var request = CreateGenericRequest(HttpMethod.Get, url, referrer);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        using var response = await http.SendAsync(request, timeout.Token);
        TransferRetry.EnsureSuccess(response);
        return await response.Content.ReadAsStringAsync(timeout.Token);
    }

    private static async Task DownloadSegmentFileAsync(HttpClient http, string url, string? referrer, string path, Action<long> report, CancellationToken token, int retryCount)
    {
        var temp = path + ".part";
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                long reported = 0;
                try
                {
                    using var request = CreateGenericRequest(HttpMethod.Get, url, referrer);
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    cts.CancelAfter(TimeSpan.FromSeconds(30));
                    using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                    TransferRetry.EnsureSuccess(response);
                    await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
                    await using var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous);
                    var buf = ArrayPool<byte>.Shared.Rent(128 * 1024);
                    try
                    {
                        while (true)
                        {
                            cts.CancelAfter(TimeSpan.FromSeconds(40));
                            var read = await stream.ReadAsync(buf, cts.Token);
                            if (read == 0) break;
                            await output.WriteAsync(buf.AsMemory(0, read), token);
                            reported += read;
                            report(read);
                        }
                    }
                    finally { ArrayPool<byte>.Shared.Return(buf); }
                    await output.FlushAsync(token);
                    output.Close();
                    File.Move(temp, path, true);
                    return;
                }
                catch (Exception ex) when (TransferRetry.IsTransient(ex, token) && attempt < retryCount)
                {
                    if (reported > 0) report(-reported);
                    if (File.Exists(temp)) File.Delete(temp);
                    await Task.Delay(TransferRetry.GetDelay(attempt, TimeSpan.FromMilliseconds(350), ex), token);
                }
            }
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static async Task<(List<MediaChoice> Choices, string? MasterUrl, string? Error)> ProbeHlsCandidatesAsync(
        MediaCandidate[] hlsCandidates,
        List<MediaCandidate> allCandidates,
        string? referrer,
        HttpClient http,
        CancellationToken token)
    {
        string? lastError = null;
        string? mediaFallbackUrl = null;
        string? mediaFallbackLabel = null;

        foreach (var candidate in hlsCandidates)
        {
            try
            {
                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                probeCts.CancelAfter(TimeSpan.FromSeconds(12));
                var text = await YouTubeHls.ReadAsync(http, candidate.Url, probeCts.Token, allowAnyHost: true, referrer: referrer);
                if (text.Contains("#EXT-X-STREAM-INF:", StringComparison.Ordinal))
                {
                    var streams = YouTubeHls.ParseMaster(text, candidate.Url, allowAnyHost: true);
                    var videos = streams.Where(s => s.Video).ToArray();
                    if (videos.Length == 0) continue;

                    var heights = videos.Where(v => v.Height > 0).Select(v => v.Height).Distinct().OrderDescending().ToArray();
                    var choices = new List<MediaChoice>();
                    var bestLabel = heights.Length > 0 ? $"{L.Get("BestVideoQuality")} ({heights[0]}p)" : L.Get("BestVideoQuality");
                    choices.Add(new("hls:0", bestLabel, null, candidate.Url, ".mp4"));
                    foreach (var height in heights)
                        choices.Add(new($"hls:{height}", $"{height}p · MP4", null, candidate.Url, ".mp4"));
                    choices.Add(new("mp3", "MP3 · " + L.Get("AudioOnly"), null, candidate.Url, ".mp3"));
                    return (choices, candidate.Url, null);
                }

                YouTubeHls.ParseMedia(text, candidate.Url, allowAnyHost: true);
                if (mediaFallbackUrl == null)
                {
                    mediaFallbackUrl = candidate.Url;
                    var hint = candidate.Height ?? allCandidates.Select(c => c.Height).FirstOrDefault(h => h is > 0);
                    mediaFallbackLabel = hint is > 0 ? $"{hint}p · MP4" : L.Get("BestVideoQuality");
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or HttpRequestException or TimeoutException)
            {
                lastError = ex.Message;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                lastError ??= L.Get("HeaderTimeout");
            }
        }

        if (mediaFallbackUrl != null)
        {
            var choices = new List<MediaChoice>
            {
                new("hls:0", mediaFallbackLabel ?? L.Get("BestVideoQuality"), null, mediaFallbackUrl, ".mp4"),
                new("mp3", "MP3 · " + L.Get("AudioOnly"), null, mediaFallbackUrl, ".mp3")
            };
            return (choices, mediaFallbackUrl, null);
        }

        return ([], null, lastError);
    }

    private static async Task<(List<MediaChoice> Choices, string? BestAudioUrl)> ProbeDirectCandidatesAsync(
        MediaCandidate[] directCandidates,
        string? referrer,
        HttpClient http,
        CancellationToken token)
    {
        if (directCandidates.Length == 0) return ([], null);
        var probed = new List<(MediaCandidate Candidate, long? Size, string Ext, int Height, bool IsAudio, int Index)>();
        var gate = new object();

        await Parallel.ForEachAsync(directCandidates.Select((c, i) => (Candidate: c, Index: i)),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token },
            async (entry, ct) =>
            {
                try
                {
                    using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    probeCts.CancelAfter(TimeSpan.FromSeconds(8));
                    using var request = CreateGenericRequest(HttpMethod.Get, entry.Candidate.Url, referrer);
                    request.Headers.Range = new(0, 0);
                    using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, probeCts.Token);
                    if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.PartialContent) return;

                    var contentType = response.Content.Headers.ContentType?.MediaType ?? "";
                    if (IsRejectedContentType(contentType))
                        return;

                    var effectiveMime = !string.IsNullOrWhiteSpace(contentType) ? contentType : (entry.Candidate.MimeType ?? "");
                    var ext = GuessExtension(entry.Candidate.Url, effectiveMime);
                    if (ext == "" && !effectiveMime.StartsWith("video/", StringComparison.OrdinalIgnoreCase) && !effectiveMime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
                        return;
                    if (ext == "") ext = IsAudioCandidate(entry.Candidate.Url, contentType, entry.Candidate.MimeType, ext) ? ".m4a" : ".mp4";

                    long? totalSize = response.StatusCode == HttpStatusCode.PartialContent
                        ? response.Content.Headers.ContentRange?.Length
                        : response.Content.Headers.ContentLength;
                    if (totalSize is < 512) return;

                    var isAudio = IsAudioCandidate(entry.Candidate.Url, contentType, entry.Candidate.MimeType, ext);
                    var height = isAudio ? 0 : (entry.Candidate.Height ?? ExtractHeight(entry.Candidate.Label) ?? ExtractHeight(entry.Candidate.Url) ?? 0);
                    lock (gate) probed.Add((entry.Candidate, totalSize, ext, height, isAudio, entry.Index));
                }
                catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or InvalidDataException) { }
            });

        var audios = probed
            .Where(p => p.IsAudio)
            .OrderByDescending(p => p.Size ?? 0)
            .ThenBy(p => p.Index)
            .ToArray();

        var videos = probed
            .Where(p => !p.IsAudio)
            .OrderByDescending(p => p.Height)
            .ThenByDescending(p => p.Size ?? 0)
            .ThenBy(p => p.Index)
            .ToArray();

        var bestAudioUrl = audios.FirstOrDefault().Candidate?.Url;
        var allSiblingUrls = audios.Select(a => a.Candidate.Url)
            .Concat(videos.Select(v => v.Candidate.Url))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (allSiblingUrls.Length > 0)
        {
            CacheDirectHint(referrer, bestAudioUrl, allSiblingUrls);
            foreach (var v in videos)
                CacheDirectHint(v.Candidate.Url, bestAudioUrl, allSiblingUrls);
        }

        var idPrefix = bestAudioUrl != null ? "mux:" : "direct:";
        var results = new List<MediaChoice>(videos.Length);
        for (var i = 0; i < videos.Length; i++)
        {
            var item = videos[i];
            var extTag = item.Ext.TrimStart('.').ToUpperInvariant();
            var label = item.Height > 0
                ? $"{item.Height}p · {extTag}"
                : !string.IsNullOrWhiteSpace(item.Candidate.Label) ? $"{item.Candidate.Label.Trim()} · {extTag}" : $"{L.Get("BestVideoQuality")} ({extTag})";
            results.Add(new(idPrefix + i, label, item.Size, item.Candidate.Url, item.Ext));
        }
        return (results, bestAudioUrl);
    }

    private static async Task<string> DownloadMuxedDirectAsync(
        string url,
        string? referrer,
        string workDirectory,
        string ffmpeg,
        HttpClient http,
        Action<long, long?> progress,
        CancellationToken token, string? pairedAudioUrl, int retryCount)
    {
        var audioUrl = pairedAudioUrl ?? GetPairedAudioUrl(url);
        if (audioUrl == null && referrer != null && LooksLikeInstagramUrl(referrer))
        {
            var (_, igCands) = await TryExtractInstagramMediaAsync(referrer, http, token);
            if (igCands.Count > 0)
            {
                var (_, foundAudio) = await ProbeDirectCandidatesAsync(igCands.ToArray(), referrer, http, token);
                audioUrl = foundAudio;
            }
        }

        var videoPath = await DownloadDirectSourceAsync(url, referrer, workDirectory, http, progress, token, retryCount, "video.bin");
        string? audioPath = null;
        try
        {
            var hasAudio = await YouTubeMedia.HasStreamAsync(ffmpeg, videoPath, "a", token);
            if (!hasAudio && !string.IsNullOrWhiteSpace(audioUrl) && !string.Equals(audioUrl, url, StringComparison.OrdinalIgnoreCase))
            {
                long videoSize = new FileInfo(videoPath).Length;
                audioPath = await DownloadDirectSourceAsync(
                    audioUrl,
                    referrer,
                    workDirectory,
                    http,
                    (b, t) => progress(videoSize + b, t.HasValue ? videoSize + t.Value : null),
                    token,
                    retryCount, "audio.bin");
                var output = await ConvertToOutputAsync(ffmpeg, videoPath, audioPath, mp3: false, workDirectory, token);
                if (!await YouTubeMedia.HasStreamAsync(ffmpeg, output, "a", token))
                    throw new InvalidDataException(L.Get("MediaNoAudioStream"));
                return output;
            }

            if (!hasAudio) throw new InvalidDataException(L.Get("MediaNoAudioStream"));
            var ext = GuessExtension(url, "");
            if (string.IsNullOrEmpty(ext) || AudioExtensions.Contains(ext)) ext = ".mp4";
            var finalPath = Path.Combine(workDirectory, "media" + ext);
            File.Move(videoPath, finalPath, true);
            return finalPath;
        }
        finally
        {
            try { if (File.Exists(videoPath)) File.Delete(videoPath); } catch { }
            try { if (audioPath != null && File.Exists(audioPath)) File.Delete(audioPath); } catch { }
        }
    }

    private static async Task<string> DownloadDirectMp3Async(
        string url,
        string? referrer,
        string workDirectory,
        string ffmpeg,
        HttpClient http,
        Action<long, long?> progress,
        CancellationToken token, string? pairedAudioUrl, int retryCount)
    {
        var sourcePath = await DownloadDirectSourceAsync(url, referrer, workDirectory, http, progress, token, retryCount, "source.bin");
        var extraFiles = new List<string>();
        try
        {
            if (await YouTubeMedia.HasStreamAsync(ffmpeg, sourcePath, "a", token))
                return await YouTubeMedia.ConvertAsync(ffmpeg, sourcePath, null, mp3: true, workDirectory, token, ".mp3");

            var candidatesToTry = new List<string>();
            if (pairedAudioUrl != null) candidatesToTry.Add(pairedAudioUrl);
            var hint = GetDirectHint(url) ?? GetDirectHint(referrer);
            if (hint != null)
            {
                if (!string.IsNullOrWhiteSpace(hint.BestAudioUrl) && hint.BestAudioUrl != pairedAudioUrl)
                    candidatesToTry.Add(hint.BestAudioUrl);
                foreach (var sibling in hint.SiblingUrls)
                {
                    if (!candidatesToTry.Contains(sibling, StringComparer.OrdinalIgnoreCase))
                        candidatesToTry.Add(sibling);
                }
            }

            if (candidatesToTry.Count == 0 && referrer != null && LooksLikeInstagramUrl(referrer))
            {
                var (_, igCands) = await TryExtractInstagramMediaAsync(referrer, http, token);
                if (igCands.Count > 0)
                {
                    var (_, foundAudio) = await ProbeDirectCandidatesAsync(igCands.ToArray(), referrer, http, token);
                    if (!string.IsNullOrWhiteSpace(foundAudio))
                        candidatesToTry.Add(foundAudio);
                    foreach (var c in igCands)
                    {
                        if (!candidatesToTry.Contains(c.Url, StringComparer.OrdinalIgnoreCase))
                            candidatesToTry.Add(c.Url);
                    }
                }
            }

            var idx = 0;
            foreach (var altUrl in candidatesToTry)
            {
                if (string.Equals(altUrl, url, StringComparison.OrdinalIgnoreCase) || LooksLikeHlsUrl(altUrl) || LooksLikeMpdUrl(altUrl))
                    continue;
                try
                {
                    var altPath = await DownloadDirectSourceAsync(altUrl, referrer, workDirectory, http, progress, token, retryCount, $"alt_{idx++}.bin");
                    extraFiles.Add(altPath);
                    if (await YouTubeMedia.HasStreamAsync(ffmpeg, altPath, "a", token))
                        return await YouTubeMedia.ConvertAsync(ffmpeg, altPath, null, mp3: true, workDirectory, token, ".mp3");
                }
                catch (Exception ex) when (ex is HttpRequestException or TimeoutException or InvalidDataException) { }
            }

            throw new InvalidDataException(L.Get("MediaNoAudioStream"));
        }
        finally
        {
            try { if (File.Exists(sourcePath)) File.Delete(sourcePath); } catch { }
            foreach (var f in extraFiles)
            {
                try { if (File.Exists(f)) File.Delete(f); } catch { }
            }
        }
    }

    private static IReadOnlyList<MediaChoice> AppendMp3(List<MediaChoice> videoChoices, string url)
    {
        var list = new List<MediaChoice>(videoChoices.Count + 1);
        list.AddRange(videoChoices);
        list.Add(new("mp3", "MP3 · " + L.Get("AudioOnly"), null, url, ".mp3"));
        return list;
    }

    private static async Task<string> DownloadDirectSourceAsync(
        string url,
        string? referrer,
        string workDirectory,
        HttpClient http,
        Action<long, long?> progress,
        CancellationToken token,
        int retryCount, string fileName = "source.bin")
    {
        var path = Path.Combine(workDirectory, fileName);
        var tempPath = path + ".part";
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    using var request = CreateGenericRequest(HttpMethod.Get, url, referrer);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(30));
                    using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                    TransferRetry.EnsureSuccess(response);

                    var contentType = response.Content.Headers.ContentType?.MediaType ?? "";
                    if (IsRejectedContentType(contentType))
                        throw new InvalidDataException(L.Get("GenericMediaFailed"));

                    var total = response.Content.Headers.ContentLength;
                    await using var stream = await response.Content.ReadAsStreamAsync(token);
                    await using (var output = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.Read, 128 * 1024, FileOptions.Asynchronous))
                    {
                        long downloaded = 0;
                        while (true)
                        {
                            timeout.CancelAfter(TimeSpan.FromSeconds(45));
                            int read;
                            try { read = await stream.ReadAsync(buffer, timeout.Token); }
                            catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new TimeoutException(L.Get("IdleTimeout")); }
                            catch (IOException ex) { throw new HttpRequestException(L.Get("NetworkReadFailed"), ex); }
                            if (read == 0) break;
                            await output.WriteAsync(buffer.AsMemory(0, read), token);
                            downloaded += read;
                            progress(downloaded, total);
                        }
                        if (downloaded == 0)
                            throw new HttpRequestException(L.Get("NetworkReadFailed"));
                        await output.FlushAsync(token);
                    }
                    File.Move(tempPath, path, true);
                    return path;
                }
                catch (Exception ex) when (attempt < retryCount && TransferRetry.IsTransient(ex, token))
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                    await Task.Delay(TransferRetry.GetDelay(attempt, TimeSpan.FromMilliseconds(350), ex), token);
                }
            }
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static bool IsRejectedContentType(string contentType) =>
        contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
        contentType.Contains("html", StringComparison.OrdinalIgnoreCase) ||
        contentType.Contains("json", StringComparison.OrdinalIgnoreCase) ||
        contentType.Contains("xml", StringComparison.OrdinalIgnoreCase) ||
        contentType.Contains("javascript", StringComparison.OrdinalIgnoreCase);

    private static bool IsAudioCandidate(string url, string contentType, string? candidateMime, string ext)
    {
        if (contentType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) ||
            candidateMime?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true ||
            AudioExtensions.Contains(ext))
            return true;

        var efg = TryDecodeMetaEfg(url);
        return efg != null &&
               (efg.Contains("_audio", StringComparison.OrdinalIgnoreCase) ||
                efg.Contains("\"audio\"", StringComparison.OrdinalIgnoreCase));
    }

    private static string? TryDecodeMetaEfg(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Query))
            return null;
        var match = Regex.Match(uri.Query, @"(?:^|[?&])efg=([^&]+)", RegexOptions.IgnoreCase);
        if (!match.Success) return null;
        try
        {
            var raw = Uri.UnescapeDataString(match.Groups[1].Value).Replace('-', '+').Replace('_', '/');
            var pad = (4 - raw.Length % 4) % 4;
            if (pad > 0) raw = raw.PadRight(raw.Length + pad, '=');
            return Encoding.UTF8.GetString(Convert.FromBase64String(raw));
        }
        catch { return null; }
    }

    private static void CacheDirectHint(string? key, string? bestAudioUrl, IReadOnlyList<string> siblingUrls)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        if (DirectHintCache.Count >= 256)
        {
            var now = DateTime.UtcNow.Ticks;
            foreach (var k in DirectHintCache.Where(kv => kv.Value.ExpiresAtTicks <= now).Select(kv => kv.Key).ToArray())
                DirectHintCache.TryRemove(k, out _);
            if (DirectHintCache.Count >= 256)
                DirectHintCache.Clear();
        }
        DirectHintCache[key.Trim()] = new(bestAudioUrl, siblingUrls, DateTime.UtcNow.AddMinutes(30).Ticks);
    }

    internal static string? GetPairedAudioUrl(string url) => GetDirectHint(url)?.BestAudioUrl;

    private static DirectMediaHint? GetDirectHint(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        if (DirectHintCache.TryGetValue(key.Trim(), out var entry))
        {
            if (entry.ExpiresAtTicks > DateTime.UtcNow.Ticks) return entry;
            DirectHintCache.TryRemove(key.Trim(), out _);
        }
        return null;
    }

    private static List<MediaCandidate> MergeCandidates(List<MediaCandidate> existing, List<MediaCandidate> extra)
    {
        var seen = new HashSet<string>(existing.Select(c => c.Url), StringComparer.OrdinalIgnoreCase);
        var merged = new List<MediaCandidate>(existing.Count + extra.Count);
        merged.AddRange(existing);
        foreach (var c in extra)
        {
            if (merged.Count >= 24) break;
            if (seen.Add(c.Url)) merged.Add(c);
        }
        return merged;
    }

    internal static async Task<(string? Title, List<MediaCandidate> Candidates)> TryExtractInstagramMediaAsync(
        string pageUrl,
        HttpClient http,
        CancellationToken token)
    {
        var urls = new List<string> { pageUrl };
        if (Uri.TryCreate(pageUrl, UriKind.Absolute, out var uri))
        {
            var cleanPath = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
            if (cleanPath.Length > uri.GetLeftPart(UriPartial.Authority).Length)
            {
                if (!string.Equals(cleanPath + "/", pageUrl, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(cleanPath, pageUrl, StringComparison.OrdinalIgnoreCase))
                    urls.Add(cleanPath + "/");
                if (!cleanPath.EndsWith("/embed/captioned", StringComparison.OrdinalIgnoreCase))
                    urls.Add(cleanPath + "/embed/captioned/");
            }
        }

        string? foundTitle = null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<MediaCandidate>();

        foreach (var targetUrl in urls.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                using var req = CreateGenericRequest(HttpMethod.Get, targetUrl, "https://www.instagram.com/");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseContentRead, timeout.Token);
                if (!resp.IsSuccessStatusCode) continue;

                var html = await resp.Content.ReadAsStringAsync(timeout.Token);
                var (title, extracted) = ExtractInstagramFromHtml(html, targetUrl);
                if (string.IsNullOrWhiteSpace(foundTitle) && !string.IsNullOrWhiteSpace(title))
                    foundTitle = title;

                foreach (var c in extracted)
                {
                    if (seen.Add(c.Url)) results.Add(c);
                }
                if (results.Count > 0) break;
            }
            catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException) { }
        }

        return (foundTitle, results);
    }

    internal static (string? Title, List<MediaCandidate> Candidates) ExtractInstagramFromHtml(string html, string baseUrl)
    {
        if (string.IsNullOrWhiteSpace(html)) return (null, []);
        string? title = null;
        var titleMatch = Regex.Match(html, @"<meta[^>]+property=[""']og:title[""'][^>]+content=[""']([^""']+)[""']", RegexOptions.IgnoreCase);
        if (!titleMatch.Success)
            titleMatch = Regex.Match(html, @"<meta[^>]+content=[""']([^""']+)[""'][^>]+property=[""']og:title[""']", RegexOptions.IgnoreCase);
        if (!titleMatch.Success)
            titleMatch = Regex.Match(html, @"<title[^>]*>([^<]+)</title>", RegexOptions.IgnoreCase);
        if (titleMatch.Success)
            title = WebUtility.HtmlDecode(titleMatch.Groups[1].Value).Trim();

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<MediaCandidate>();
        void Add(string? url, int? height, string? mime)
        {
            if (string.IsNullOrWhiteSpace(url)) return;
            var decoded = WebUtility.HtmlDecode(url).Trim();
            if (!Uri.TryCreate(decoded, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) return;
            if (seen.Add(u.AbsoluteUri))
                list.Add(new(u.AbsoluteUri, height > 0 ? $"{height}p" : null, height, mime));
        }

        foreach (Match m in Regex.Matches(html, @"""video_dash_manifest""\s*:\s*""((?:\\.|[^""\\])+)""", RegexOptions.IgnoreCase))
        {
            var mpdXml = UnescapeJsonString(m.Groups[1].Value);
            if (string.IsNullOrWhiteSpace(mpdXml) || !mpdXml.Contains("<MPD", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                var (videos, audios) = ParseMpd(mpdXml, baseUrl);
                foreach (var a in audios)
                    if (a.DirectUrl != null) Add(a.DirectUrl, null, "audio/mp4");
                foreach (var v in videos)
                    if (v.DirectUrl != null) Add(v.DirectUrl, v.Height > 0 ? v.Height : null, "video/mp4");
            }
            catch { }
        }

        foreach (Match m in Regex.Matches(html, @"""video_versions""\s*:\s*\[", RegexOptions.IgnoreCase))
        {
            var arrJson = ExtractBalancedBracket(html, m.Index + m.Length - 1, '[', ']');
            if (arrJson == null) continue;
            try
            {
                using var doc = JsonDocument.Parse(arrJson);
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    if (!item.TryGetProperty("url", out var urlProp) || urlProp.ValueKind != JsonValueKind.String) continue;
                    int? h = item.TryGetProperty("height", out var hProp) && hProp.TryGetInt32(out var hVal) && hVal > 0 ? hVal : null;
                    Add(urlProp.GetString(), h, "video/mp4");
                }
            }
            catch { }
        }

        foreach (Match m in Regex.Matches(html, @"<meta[^>]+property=[""']og:video(?::secure_url)?[""'][^>]+content=[""']([^""']+)[""']", RegexOptions.IgnoreCase))
            Add(m.Groups[1].Value, null, "video/mp4");
        foreach (Match m in Regex.Matches(html, @"<meta[^>]+content=[""']([^""']+)[""'][^>]+property=[""']og:video(?::secure_url)?[""']", RegexOptions.IgnoreCase))
            Add(m.Groups[1].Value, null, "video/mp4");

        if (list.Count == 0)
        {
            foreach (Match m in Regex.Matches(html, @"""video_url""\s*:\s*""((?:\\.|[^""\\])+)""", RegexOptions.IgnoreCase))
                Add(UnescapeJsonString(m.Groups[1].Value), null, "video/mp4");
        }

        return (title, list);
    }

    private static string? UnescapeJsonString(string raw)
    {
        try { return JsonSerializer.Deserialize<string>("\"" + raw + "\""); }
        catch { return null; }
    }

    private static string? ExtractBalancedBracket(string text, int startIdx, char open, char close)
    {
        if (startIdx < 0 || startIdx >= text.Length || text[startIdx] != open) return null;
        var depth = 0;
        var inString = false;
        var escaped = false;
        for (var i = startIdx; i < text.Length && i - startIdx < 64 * 1024; i++)
        {
            var ch = text[i];
            if (inString)
            {
                if (escaped) escaped = false;
                else if (ch == '\\') escaped = true;
                else if (ch == '"') inString = false;
            }
            else
            {
                if (ch == '"') inString = true;
                else if (ch == open) depth++;
                else if (ch == close && --depth == 0)
                    return text[startIdx..(i + 1)];
            }
        }
        return null;
    }

    private static List<MediaCandidate> CollectCandidates(MediaProbeRequest request, string primaryUrl)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<MediaCandidate>();
        void TryAdd(string? url, string? label, int? height, string? mime)
        {
            if (string.IsNullOrWhiteSpace(url) || url.Length > 4096) return;
            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo)) return;
            var clean = uri.AbsoluteUri;
            if (seen.Add(clean)) list.Add(new(clean, label, height, mime));
        }
        if (request.Candidates != null)
        {
            foreach (var c in request.Candidates)
            {
                if (list.Count >= 24) break;
                TryAdd(c.Url, c.Label, c.Height, c.MimeType);
            }
        }
        TryAdd(primaryUrl, null, null, null);
        return list;
    }

    private static string? FirstValidHttpUrl(string? primary, string? fallback)
    {
        foreach (var candidate in new[] { primary, fallback })
        {
            if (string.IsNullOrWhiteSpace(candidate) || candidate.Length > 4096) continue;
            if (Uri.TryCreate(candidate.Trim(), UriKind.Absolute, out var uri) &&
                uri.Scheme is "http" or "https" && string.IsNullOrEmpty(uri.UserInfo))
                return uri.AbsoluteUri;
        }
        return null;
    }

    private static string CleanTitle(string? title, string fallbackUrl)
    {
        if (!string.IsNullOrWhiteSpace(title))
        {
            var trimmed = Regex.Replace(title, @"\s+", " ").Trim();
            if (trimmed.Length > 120) trimmed = trimmed[..120].Trim();
            if (trimmed.Length > 0) return trimmed;
        }
        if (Uri.TryCreate(fallbackUrl, UriKind.Absolute, out var uri))
        {
            var seg = Uri.UnescapeDataString(uri.AbsolutePath.Split('/').LastOrDefault() ?? "");
            var stem = Path.GetFileNameWithoutExtension(seg);
            if (!string.IsNullOrWhiteSpace(stem)) return stem;
        }
        return "video";
    }

    internal static string GuessExtension(string url, string contentType)
    {
        if (MimeExtensions.TryGetValue(contentType, out var mimeExt)) return mimeExt;
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var ext = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
            if (VideoExtensions.Contains(ext) || AudioExtensions.Contains(ext)) return ext;
        }
        return "";
    }

    internal static HttpRequestMessage CreateGenericRequest(HttpMethod method, string url, string? referrer)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.UserAgent.ParseAdd(YouTubeExtractor.UserAgent);
        request.Headers.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
        if (!string.IsNullOrWhiteSpace(referrer) &&
            Uri.TryCreate(referrer.Trim(), UriKind.Absolute, out var refUri) &&
            refUri.Scheme is "http" or "https" &&
            string.IsNullOrEmpty(refUri.UserInfo))
        {
            request.Headers.Referrer = refUri;
            request.Headers.TryAddWithoutValidation("Origin", refUri.GetLeftPart(UriPartial.Authority));
        }
        return request;
    }

    private static int? ExtractHeight(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var match = HeightHintPattern.Match(text);
        return match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var h) ? h : null;
    }
}
