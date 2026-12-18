using System.Buffers;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using L = DownloadManager.Core.Localization.Messages;

namespace DownloadManager.Core;

/// <summary>Native, finite HLS downloads. FFmpeg only reads the resulting local playlist.</summary>
internal static class YouTubeHls
{
    internal sealed record Resource(string Url, long? Offset = null, long? Length = null);
    internal sealed record HlsKey(string Uri, byte[]? Iv);
    internal sealed record Segment(Resource Media, double Duration, Resource? Init, bool Discontinuity, HlsKey? Key = null, long SequenceNumber = 0);
    internal sealed record Playlist(IReadOnlyList<Segment> Segments, long Sequence);
    private const int MaxManifestBytes = 8_000_000;

    internal static Uri Address(string value, Uri? parent = null, bool allowAnyHost = false)
    {
        if (!Uri.TryCreate(parent, value, out var uri) || uri.UserInfo.Length != 0)
            throw YouTubePlayerScript.Unsupported();
        if (allowAnyHost)
        {
            if (uri.Scheme is not ("http" or "https")) throw YouTubePlayerScript.Unsupported();
            return uri;
        }
        if (uri.Scheme != "https" || uri.Port != 443 ||
            !(uri.Host.Equals("googlevideo.com", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".googlevideo.com", StringComparison.OrdinalIgnoreCase)))
            throw YouTubePlayerScript.Unsupported();
        return uri;
    }
    private static string[] Lines(string text)
    {
        var lines = text.TrimStart('\uFEFF').Split('\n').Select(l => l.Trim()).Where(l => l.Length != 0).ToArray();
        if (lines.Length == 0 || lines[0] != "#EXTM3U") throw YouTubePlayerScript.Unsupported();
        return lines;
    }
    internal static Dictionary<string, string> Attributes(string text)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var index = 0;
        while (index < text.Length)
        {
            var equals = text.IndexOf('=', index);
            if (equals <= index) throw YouTubePlayerScript.Unsupported();
            var name = text[index..equals].Trim(); index = equals + 1;
            string value;
            if (index < text.Length && text[index] == '"')
            {
                var end = text.IndexOf('"', ++index);
                if (end < 0) throw YouTubePlayerScript.Unsupported();
                value = text[index..end]; index = end + 1;
                if (index < text.Length && text[index] != ',') throw YouTubePlayerScript.Unsupported();
            }
            else
            {
                var end = text.IndexOf(',', index); if (end < 0) end = text.Length;
                value = text[index..end].Trim(); index = end;
            }
            if (!values.TryAdd(name, value)) throw YouTubePlayerScript.Unsupported();
            index++;
        }
        return values;
    }
    internal static async Task<string> ReadAsync(HttpClient http, string url, CancellationToken token, bool allowAnyHost = false, string? referrer = null)
    {
        var address = Address(url, null, allowAnyHost).AbsoluteUri;
        using var request = allowAnyHost
            ? GenericMedia.CreateGenericRequest(HttpMethod.Get, address, referrer)
            : YouTubeExtractor.Request(HttpMethod.Get, address);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token); timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();
            await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var output = new MemoryStream();
            var buffer = new byte[32 * 1024];
            int count;
            while ((count = await body.ReadAsync(buffer, timeout.Token)) > 0)
            {
                if (output.Length + count > MaxManifestBytes) throw YouTubePlayerScript.Unsupported();
                output.Write(buffer, 0, count);
            }
            return Encoding.UTF8.GetString(output.ToArray());
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new TimeoutException(L.Get("HeaderTimeout")); }
    }
    internal static async Task<IReadOnlyList<YouTubeStream>> ReadMasterAsync(HttpClient http, string url, CancellationToken token, bool allowAnyHost = false, string? referrer = null) =>
        ParseMaster(await ReadAsync(http, url, token, allowAnyHost, referrer), url, allowAnyHost);

    internal static IReadOnlyList<YouTubeStream> ParseMaster(string text, string url, bool allowAnyHost = false)
    {
        var parent = Address(url, null, allowAnyHost);
        var lines = Lines(text);
        if (lines.Where(l => l.StartsWith("#EXT-X-SESSION-KEY:", StringComparison.Ordinal))
            .Any(l => Attributes(l[19..]).GetValueOrDefault("METHOD") is var m && m != "NONE" && !(allowAnyHost && m == "AES-128")))
            throw new InvalidDataException(L.Get(allowAnyHost ? "GenericEncryptedUnsupported" : "YouTubeEncryptedUnsupported"));
        var audio = lines.Where(l => l.StartsWith("#EXT-X-MEDIA:", StringComparison.Ordinal)).Select(l => Attributes(l[13..]))
            .Where(a => a.GetValueOrDefault("TYPE") == "AUDIO" && a.ContainsKey("URI") && a.ContainsKey("GROUP-ID"))
            .GroupBy(a => a["GROUP-ID"]).ToDictionary(g => g.Key, g => g.OrderByDescending(a => a.GetValueOrDefault("DEFAULT") == "YES")
                .ThenByDescending(a => a.GetValueOrDefault("AUTOSELECT") == "YES").First());
        var streams = new List<YouTubeStream>();
        var id = -1;
        foreach (var (group, attributes) in audio)
            streams.Add(new(id--, Address(attributes["URI"], parent, allowAnyHost).AbsoluteUri, null, "audio/mp4", 0, 128000, null, true, false, null, true, group));
        for (var i = 0; i < lines.Length; i++)
        {
            if (!lines[i].StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal)) continue;
            var attributes = Attributes(lines[i][18..]);
            if (++i >= lines.Length || lines[i].StartsWith('#')) throw YouTubePlayerScript.Unsupported();
            var address = Address(lines[i], parent, allowAnyHost).AbsoluteUri;
            var height = attributes.GetValueOrDefault("RESOLUTION")?.Split('x').Last();
            var codecs = attributes.GetValueOrDefault("CODECS", "");
            var hasVideo = int.TryParse(height, out var size) && size > 0;
            var hasAudio = codecs.Split(',').Any(c => c.Trim().StartsWith("mp4a", StringComparison.Ordinal) || c.Trim().StartsWith("opus", StringComparison.Ordinal) || c.Trim().StartsWith("ac-3", StringComparison.Ordinal));
            var group = attributes.GetValueOrDefault("AUDIO");
            var separateAudio = group != null && audio.ContainsKey(group);
            if (allowAnyHost)
            {
                if (!hasVideo && !hasAudio && string.IsNullOrEmpty(codecs)) hasVideo = true;
                if (string.IsNullOrEmpty(codecs) && !separateAudio) hasAudio = true;
            }
            if (!hasVideo && !hasAudio) continue;
            long.TryParse(attributes.GetValueOrDefault("AVERAGE-BANDWIDTH") ?? attributes.GetValueOrDefault("BANDWIDTH"), out var bandwidth);
            streams.Add(new(id--, address, null, hasVideo ? "video/mp4" : "audio/mp4", size, bandwidth, null, hasAudio && !separateAudio,
                hasVideo, null, true, separateAudio ? group : null));
        }
        return streams;
    }

    internal static Playlist ParseMedia(string text, string url, bool allowAnyHost = false)
    {
        var parent = Address(url, null, allowAnyHost); var lines = Lines(text);
        if (!lines.Contains("#EXT-X-ENDLIST")) throw new InvalidDataException(L.Get(allowAnyHost ? "GenericLiveUnsupported" : "YouTubeLiveUnsupported"));
        var segments = new List<Segment>();
        Resource? init = null, previous = null; string? byteRange = null; HlsKey? currentKey = null;
        double? duration = null; var discontinuity = false; long sequence = 0; long index = 0;
        Resource MakeResource(string address, string? range, Resource? prior)
        {
            var absolute = Address(address, parent, allowAnyHost).AbsoluteUri;
            if (range == null) return new(absolute);
            var pieces = range.Split('@');
            if (pieces.Length > 2 || !long.TryParse(pieces[0], NumberStyles.None, CultureInfo.InvariantCulture, out var length) || length <= 0) throw YouTubePlayerScript.Unsupported();
            long offset;
            if (pieces.Length == 2)
            { if (!long.TryParse(pieces[1], NumberStyles.None, CultureInfo.InvariantCulture, out offset) || offset < 0) throw YouTubePlayerScript.Unsupported(); }
            else if (prior?.Url == absolute && prior.Offset != null && prior.Length != null) offset = checked(prior.Offset.Value + prior.Length.Value);
            else throw YouTubePlayerScript.Unsupported();
            if (offset > long.MaxValue - length) throw YouTubePlayerScript.Unsupported();
            return new(absolute, offset, length);
        }
        foreach (var line in lines.Skip(1))
        {
            if (line.StartsWith("#EXT-X-KEY:", StringComparison.Ordinal))
            {
                var keyAttr = Attributes(line[11..]);
                var method = keyAttr.GetValueOrDefault("METHOD", "");
                if (method == "NONE") currentKey = null;
                else if (allowAnyHost && method == "AES-128" && keyAttr.TryGetValue("URI", out var keyUri))
                {
                    byte[]? iv = null;
                    if (keyAttr.TryGetValue("IV", out var ivHex))
                    {
                        var cleanHex = ivHex.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? ivHex[2..] : ivHex;
                        iv = cleanHex.Length == 32 ? Convert.FromHexString(cleanHex) : throw YouTubePlayerScript.Unsupported();
                    }
                    currentKey = new HlsKey(Address(keyUri, parent, allowAnyHost: true).AbsoluteUri, iv);
                }
                else throw new InvalidDataException(L.Get(allowAnyHost ? "GenericEncryptedUnsupported" : "YouTubeEncryptedUnsupported"));
            }
            else if (line.StartsWith("#EXT-X-MAP:", StringComparison.Ordinal))
            { var map = Attributes(line[11..]); init = MakeResource(map["URI"], map.GetValueOrDefault("BYTERANGE"), init); }
            else if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
            {
                if (duration != null || !double.TryParse(line[8..].Split(',')[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value) || value <= 0)
                    throw YouTubePlayerScript.Unsupported();
                duration = value;
            }
            else if (line.StartsWith("#EXT-X-BYTERANGE:", StringComparison.Ordinal)) byteRange = line[17..];
            else if (line == "#EXT-X-DISCONTINUITY") discontinuity = true;
            else if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal))
            { if (!long.TryParse(line[22..], NumberStyles.None, CultureInfo.InvariantCulture, out sequence)) throw YouTubePlayerScript.Unsupported(); }
            else if (line is "#EXT-X-GAP" or "#EXT-X-I-FRAMES-ONLY" || line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal)) throw YouTubePlayerScript.Unsupported();
            else if (!line.StartsWith('#'))
            {
                if (duration == null || segments.Count >= 100_000) throw YouTubePlayerScript.Unsupported();
                previous = MakeResource(line, byteRange, previous);
                segments.Add(new(previous, duration.Value, init, discontinuity, currentKey, sequence + index++));
                duration = null; byteRange = null; discontinuity = false;
            }
        }
        if (segments.Count == 0 || duration != null || byteRange != null) throw YouTubePlayerScript.Unsupported();
        return new(segments, sequence);
    }

    internal static async Task<string> DownloadAsync(HttpClient http, YouTubeStream stream, string directory, Action<long, long?> progress, CancellationToken token, int maxConnections = 8, bool allowAnyHost = false, string? referrer = null, int retryCount = 3)
    {
        var playlist = ParseMedia(await ReadAsync(http, stream.Url, token, allowAnyHost, referrer), stream.Url, allowAnyHost);
        var resources = playlist.Segments.SelectMany(s => s.Init == null ? new[] { (Res: s.Media, Key: s.Key, Seq: s.SequenceNumber) } : new[] { (Res: s.Init, Key: (HlsKey?)null, Seq: 0L), (Res: s.Media, Key: s.Key, Seq: s.SequenceNumber) })
            .DistinctBy(x => (x.Res, x.Key?.Uri, x.Key?.Iv == null && x.Key != null ? x.Seq : 0L))
            .ToArray();
        Directory.CreateDirectory(directory);
        var keyCache = new System.Collections.Concurrent.ConcurrentDictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var keyUri in playlist.Segments.Select(s => s.Key?.Uri).Where(u => u != null).Distinct()!)
        {
            var keyBytes = await DownloadBytesAsync(http, keyUri!, allowAnyHost, referrer, token);
            if (keyBytes.Length != 16) throw new InvalidDataException(L.Get("GenericEncryptedUnsupported"));
            keyCache[keyUri!] = keyBytes;
        }
        var initSet = playlist.Segments.Select(s => s.Init).Where(i => i != null).ToHashSet();
        string Name(Resource r, HlsKey? k, long seq)
        {
            var keySuffix = k == null ? "" : $"\n{k.Uri}\n{(k.Iv != null ? Convert.ToHexString(k.Iv) : seq.ToString(CultureInfo.InvariantCulture))}";
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{r.Url}\n{r.Offset}\n{r.Length}{keySuffix}"))).ToLowerInvariant() +
                (initSet.Contains(r) ? ".mp4" : ".ts");
        }
        var names = new Dictionary<Segment, string>(playlist.Segments.Count);
        var initNames = new Dictionary<Resource, string>();
        foreach (var seg in playlist.Segments)
        {
            names[seg] = Name(seg.Media, seg.Key, seg.SequenceNumber);
            if (seg.Init != null && !initNames.ContainsKey(seg.Init)) initNames[seg.Init] = Name(seg.Init, null, 0);
        }
        long received = 0;
        var gate = new object();
        // Report serialization also protects the engine's progress callback from parallel writers.
        void Report(long count) { lock (gate) { received += count; progress(received, null); } }
        var concurrency = Math.Clamp(maxConnections, 1, 16);
        await Parallel.ForEachAsync(resources, new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = token }, async (item, ct) =>
        {
            var path = Path.Combine(directory, Name(item.Res, item.Key, item.Seq));
            var info = new FileInfo(path);
            if (info.Exists && info.Length > 0 && (item.Key != null || item.Res.Length == null || info.Length == item.Res.Length))
            { Report(info.Length); return; }
            var keyBytes = item.Key != null ? keyCache[item.Key.Uri] : null;
            byte[]? iv = item.Key == null ? null : item.Key.Iv ?? BuildSequenceIv(item.Seq);
            await DownloadResourceAsync(http, item.Res, path, Report, ct, allowAnyHost, referrer, keyBytes, iv, retryCount);
        });
        var local = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:6\n#EXT-X-PLAYLIST-TYPE:VOD\n");
        local.AppendLine("#EXT-X-TARGETDURATION:" + Math.Ceiling(playlist.Segments.Max(s => s.Duration)).ToString(CultureInfo.InvariantCulture));
        local.AppendLine("#EXT-X-MEDIA-SEQUENCE:" + playlist.Sequence.ToString(CultureInfo.InvariantCulture));
        Resource? currentInit = null;
        foreach (var segment in playlist.Segments)
        {
            if (segment.Discontinuity) local.AppendLine("#EXT-X-DISCONTINUITY");
            if (segment.Init != currentInit)
            {
                if (segment.Init != null) local.AppendLine("#EXT-X-MAP:URI=\"" + initNames[segment.Init] + "\"");
                currentInit = segment.Init;
            }
            local.AppendLine("#EXTINF:" + segment.Duration.ToString("R", CultureInfo.InvariantCulture) + ",");
            local.AppendLine(names[segment]);
        }
        local.AppendLine("#EXT-X-ENDLIST");
        // Only generated, relative filenames reach FFmpeg; remote URLs and keys never do.
        var output = Path.Combine(directory, "local-" + stream.Itag.ToString(CultureInfo.InvariantCulture) + ".m3u8");
        await File.WriteAllTextAsync(output, local.ToString(), new UTF8Encoding(false), token);
        return output;
    }

    private static byte[] BuildSequenceIv(long sequence)
    {
        var iv = new byte[16];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(iv.AsSpan(8), sequence);
        return iv;
    }

    private static async Task<byte[]> DownloadBytesAsync(HttpClient http, string url, bool allowAnyHost, string? referrer, CancellationToken token)
    {
        var address = Address(url, null, allowAnyHost).AbsoluteUri;
        using var request = allowAnyHost
            ? GenericMedia.CreateGenericRequest(HttpMethod.Get, address, referrer)
            : YouTubeExtractor.Request(HttpMethod.Get, address);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token); timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var response = await http.SendAsync(request, timeout.Token);
        TransferRetry.EnsureSuccess(response);
        return await response.Content.ReadAsByteArrayAsync(timeout.Token);
    }

    private static async Task DownloadResourceAsync(HttpClient http, Resource resource, string path, Action<long> progress, CancellationToken token, bool allowAnyHost = false, string? referrer = null, byte[]? aesKey = null, byte[]? aesIv = null, int retryCount = 3)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(256 * 1024);
        var temporary = path + ".partial";
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                long reported = 0;
                var headerTimeout = attempt == 0 ? TimeSpan.FromSeconds(15) : TimeSpan.FromSeconds(30);
                var readTimeout = attempt == 0 ? TimeSpan.FromSeconds(20) : TimeSpan.FromSeconds(45);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(headerTimeout);
                try
                {
                    var resAddress = Address(resource.Url, null, allowAnyHost).AbsoluteUri;
                    using var request = allowAnyHost
                        ? GenericMedia.CreateGenericRequest(HttpMethod.Get, resAddress, referrer)
                        : YouTubeExtractor.Request(HttpMethod.Get, resAddress);
                    if (resource.Offset != null) request.Headers.Range = new(resource.Offset, resource.Offset + resource.Length - 1);
                    using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                    TransferRetry.EnsureSuccess(response);
                    if (resource.Offset != null)
                    {
                        var range = response.Content.Headers.ContentRange;
                        if (response.StatusCode != HttpStatusCode.PartialContent || range?.From != resource.Offset || range.To != resource.Offset + resource.Length - 1)
                            throw new InvalidDataException(L.Get("InvalidRange"));
                    }
                    else if (response.StatusCode != HttpStatusCode.OK) throw new InvalidDataException(L.Get("InvalidFullResponse"));
                    if (response.Content.Headers.ContentEncoding.Any(e => !e.Equals("identity", StringComparison.OrdinalIgnoreCase))) throw new InvalidDataException(L.Get("UnexpectedEncoding"));
                    var expected = resource.Length ?? response.Content.Headers.ContentLength;
                    if (resource.Length != null && response.Content.Headers.ContentLength is { } length && length != resource.Length) throw new InvalidDataException(L.Get("InvalidResponseLength"));
                    await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
                    if (aesKey != null && aesIv != null)
                    {
                        using var encrypted = new MemoryStream();
                        long received = 0;
                        while (true)
                        {
                            timeout.CancelAfter(readTimeout);
                            int count;
                            try { count = await body.ReadAsync(buffer, timeout.Token); }
                            catch (IOException ex) { throw new HttpRequestException(L.Get("NetworkReadFailed"), ex); }
                            if (count == 0) break;
                            received += count;
                            if (expected != null && received > expected) throw new InvalidDataException(L.Get("InvalidResponseLength"));
                            encrypted.Write(buffer, 0, count);
                            reported += count;
                            progress(count);
                        }
                        if (received == 0 || expected != null && received != expected) throw new HttpRequestException(L.Get("PrematureDisconnect"));
                        using var aes = Aes.Create();
                        aes.Mode = CipherMode.CBC;
                        aes.Padding = PaddingMode.PKCS7;
                        aes.Key = aesKey;
                        aes.IV = aesIv;
                        using var decryptor = aes.CreateDecryptor();
                        var raw = encrypted.ToArray();
                        var plain = decryptor.TransformFinalBlock(raw, 0, raw.Length);
                        await File.WriteAllBytesAsync(temporary, plain, token);
                    }
                    else
                    {
                        await using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.Read, 256 * 1024, FileOptions.Asynchronous))
                        {
                            long received = 0;
                            while (true)
                            {
                                timeout.CancelAfter(readTimeout);
                                int count;
                                try { count = await body.ReadAsync(buffer, timeout.Token); }
                                catch (IOException ex) { throw new HttpRequestException(L.Get("NetworkReadFailed"), ex); }
                                if (count == 0) break;
                                received += count;
                                if (expected != null && received > expected) throw new InvalidDataException(L.Get("InvalidResponseLength"));
                                await output.WriteAsync(buffer.AsMemory(0, count), token);
                                reported += count;
                                progress(count);
                            }
                            if (received == 0 || expected != null && received != expected) throw new HttpRequestException(L.Get("PrematureDisconnect"));
                            await output.FlushAsync(token);
                        }
                    }
                    token.ThrowIfCancellationRequested();
                    File.Move(temporary, path, true);
                    return;
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    var timeoutEx = new TimeoutException(L.Get("IdleTimeout"));
                    if (!TransferRetry.IsTransient(timeoutEx, token) || attempt >= retryCount) throw timeoutEx;
                    if (reported > 0) progress(-reported);
                    if (File.Exists(temporary)) File.Delete(temporary);
                    await Task.Delay(TransferRetry.GetDelay(attempt, TimeSpan.FromMilliseconds(400), timeoutEx), token);
                }
                catch (Exception ex) when (TransferRetry.IsTransient(ex, token) && attempt < retryCount)
                {
                    if (reported > 0) progress(-reported);
                    if (File.Exists(temporary)) File.Delete(temporary);
                    await Task.Delay(TransferRetry.GetDelay(attempt, TimeSpan.FromMilliseconds(400), ex), token);
                }
            }
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
