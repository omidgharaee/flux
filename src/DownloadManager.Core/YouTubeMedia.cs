using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using L = DownloadManager.Core.Localization.Messages;

namespace DownloadManager.Core;

public sealed record MediaChoice(string Id, string Label, long? Size, string? Url = null, string? FileExtension = null);
public sealed record MediaDetails(string Title, IReadOnlyList<MediaChoice> Choices);
public sealed record YouTubeSeedFormat(
    int Itag,
    string? MimeType,
    string? Url,
    string? SignatureCipher,
    string? Cipher,
    int? Height,
    long? Bitrate,
    string? ContentLength,
    string? LastModified,
    int? AudioChannels,
    string? AudioQuality);
public sealed record YouTubeSeed(
    string VideoId,
    string? Title,
    string? Status,
    string? JsUrl,
    string? HlsManifestUrl,
    IReadOnlyList<YouTubeSeedFormat>? Formats,
    IReadOnlyList<YouTubeSeedFormat>? AdaptiveFormats);

public static class YouTubeMedia
{
    private static readonly ConcurrentDictionary<string, (YouTubeSeed Seed, DateTimeOffset CachedAt)> SeedCache = new(StringComparer.Ordinal);
    private static readonly TimeSpan SeedLifetime = TimeSpan.FromHours(1);

    public static bool IsYouTube(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" && string.IsNullOrEmpty(u.UserInfo) &&
        (u.Host.Equals("youtu.be", StringComparison.OrdinalIgnoreCase) || u.Host.Equals("youtube.com", StringComparison.OrdinalIgnoreCase) || u.Host.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase));

    internal static void CacheSeed(YouTubeSeed? seed)
    {
        if (seed == null || string.IsNullOrWhiteSpace(seed.VideoId)) return;
        var now = DateTimeOffset.UtcNow;
        if (SeedCache.Count >= 32)
        {
            foreach (var entry in SeedCache)
            {
                if (now - entry.Value.CachedAt > SeedLifetime || SeedCache.Count >= 32)
                    SeedCache.TryRemove(entry.Key, out _);
            }
        }
        SeedCache[seed.VideoId] = (seed, now);
    }

    internal static YouTubeSeed? TryGetCachedSeed(string url)
    {
        try
        {
            var id = YouTubeExtractor.VideoId(url);
            if (!SeedCache.TryGetValue(id, out var entry)) return null;
            if (DateTimeOffset.UtcNow - entry.CachedAt <= SeedLifetime) return entry.Seed;
            SeedCache.TryRemove(id, out _);
        }
        catch (ArgumentException) { }
        return null;
    }

    public static async Task<MediaDetails> InspectAsync(string url, ProxySettings proxy, CancellationToken token)
    {
        proxy = proxy.Normalize(); proxy.Validate();
        var transport = new DownloadTransport(proxy, new EngineOptions("", ""));
        try { return await InspectAsync(url, transport.Client, token); }
        finally { transport.Release(); }
    }
    internal static async Task<MediaDetails> InspectAsync(string url, HttpClient http, CancellationToken token, YouTubeSeed? seed = null)
    {
        CacheSeed(seed);
        var extractor = new YouTubeExtractor(http);
        YouTubeManifest manifest;
        if (seed != null)
        {
            try { manifest = await extractor.ExtractFromSeedAsync(seed, url, token); }
            catch (Exception ex) when (ex is InvalidDataException or HttpRequestException or TimeoutException)
            {
                manifest = await extractor.ExtractAsync(url, token);
            }
        }
        else
        {
            try
            {
                manifest = await extractor.ExtractAsync(url, token);
            }
            catch (Exception ex) when (ex is InvalidDataException or HttpRequestException or TimeoutException && TryGetCachedSeed(url) is { } cached)
            {
                manifest = await extractor.ExtractFromSeedAsync(cached, url, token);
            }
        }
        var choices = new List<MediaChoice>();
        foreach (var (id, label) in new[] { ("best", L.Get("BestVideoQuality")) }
            .Concat(manifest.Streams.Where(s => s.Video && s.Height > 0).Select(s => s.Height).Distinct().OrderDescending().Select(h => (h.ToString(System.Globalization.CultureInfo.InvariantCulture), h + "p")))
            .Append(("mp3", "MP3 · " + L.Get("AudioOnly"))))
        {
            try
            {
                var (video, audio) = YouTubeExtractor.Select(manifest, id);
                long? size = id == "mp3" ? null : audio == null ? video.Length : video.Length + audio.Length;
                choices.Add(new(id, label, size));
            }
            catch (InvalidDataException) { }
        }
        if (choices.Count == 0) throw new InvalidDataException(L.Get("YouTubeNoStreams"));
        return new(manifest.Title, choices);
    }

    internal static async Task<string> DownloadAsync(string url, string choice, string workDirectory, HttpClient http, Action<long, long?> progress, CancellationToken token, Action<string>? notice = null, int connections = 8, int retryCount = 3)
    {
        var ffmpeg = Path.Combine(AppContext.BaseDirectory, "MediaTools", "ffmpeg.exe");
        if (!File.Exists(ffmpeg)) throw new IOException(L.Get("MediaToolsMissing"));
        Directory.CreateDirectory(workDirectory);
        for (var refresh = 0; ; refresh++)
        {
            var extractor = new YouTubeExtractor(http);
            YouTubeManifest manifest;
            try
            {
                manifest = await extractor.ExtractAsync(url, token, televisionClient: refresh == 2);
            }
            catch (Exception ex) when (ex is InvalidDataException or HttpRequestException or TimeoutException && TryGetCachedSeed(url) is { } cached)
            {
                manifest = await extractor.ExtractFromSeedAsync(cached, url, token);
            }
            var selectedManifest = refresh == 1 && manifest.Streams.Any(s => s.Audio && s.Video) ? manifest with { Streams = manifest.Streams.Where(s => s.Audio && s.Video).ToArray() } : manifest;
            var (video, audio) = YouTubeExtractor.Select(selectedManifest, choice);
            if (refresh > 0) notice?.Invoke(L.Get("YouTubeCompatibilityFallback"));
            var total = audio == null ? video.Length : video.Length + audio.Length;
            try
            {
                // Reject preview-only adaptive responses before downloading partial content.
                var previewChecks = new[] { video, audio }.OfType<YouTubeStream>().Where(s => s.Length is > 1).ToArray();
                if (previewChecks.Length > 0)
                {
                    await Task.WhenAll(previewChecks.Select(async candidate =>
                    {
                        using var check = YouTubeExtractor.Request(HttpMethod.Get, YouTubeExtractor.Resolve(candidate, manifest.PlayerSource, token));
                        check.Headers.Range = new(candidate.Length!.Value - 1, candidate.Length.Value - 1);
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token); timeout.CancelAfter(TimeSpan.FromSeconds(20));
                        try { using var response = await http.SendAsync(check, HttpCompletionOption.ResponseHeadersRead, timeout.Token); TransferRetry.EnsureSuccess(response); }
                        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new TimeoutException(L.Get("HeaderTimeout")); }
                    }));
                }
                string first;
                string? second = null;
                if (audio == null)
                {
                    first = await DownloadStreamAsync(http, manifest, video, workDirectory, (count, size) => progress(count, total ?? size), token, connections, retryCount);
                }
                else
                {
                    var videoConns = Math.Max(1, (connections * 3 + 3) / 4);
                    var audioConns = Math.Max(1, connections - videoConns);
                    long videoBytes = 0, audioBytes = 0;
                    var progressGate = new object();
                    using var pairCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    var videoTask = DownloadStreamAsync(http, manifest, video, workDirectory, (count, _) =>
                    {
                        lock (progressGate) { videoBytes = count; progress(videoBytes + audioBytes, total); }
                    }, pairCts.Token, videoConns, retryCount);
                    var audioTask = DownloadStreamAsync(http, manifest, audio, workDirectory, (count, _) =>
                    {
                        lock (progressGate) { audioBytes = count; progress(videoBytes + audioBytes, total); }
                    }, pairCts.Token, audioConns, retryCount);
                    try
                    {
                        var results = await Task.WhenAll(videoTask, audioTask);
                        first = results[0];
                        second = results[1];
                    }
                    catch
                    {
                        await pairCts.CancelAsync();
                        var fault = videoTask.IsFaulted ? videoTask.Exception?.InnerException : audioTask.Exception?.InnerException;
                        if (fault != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(fault).Throw();
                        throw;
                    }
                }
                return await ConvertAsync(ffmpeg, first, second, choice == "mp3", workDirectory, token);
            }
            catch (HttpRequestException ex) when (refresh < 2 && ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Gone)
            { token.ThrowIfCancellationRequested(); /* Signed stream addresses may expire between extraction and transfer. */ }
        }
    }

    internal static async Task<string> DownloadStreamAsync(HttpClient http, YouTubeManifest manifest, YouTubeStream stream, string workDirectory, Action<long, long?> progress, CancellationToken token, int connections = 1, int retryCount = 3)
    {
        if (stream.Hls) return await YouTubeHls.DownloadAsync(http, stream, workDirectory, progress, token, connections, retryCount: retryCount);
        var address = YouTubeExtractor.Resolve(stream, manifest.PlayerSource, token);
        // Re-extract on resume. Only reuse byte ranges with the same video/format/version.
        var name = $"{manifest.VideoId}-{stream.Itag}-{stream.Length ?? 0}-{stream.Modified?.ToUnixTimeMilliseconds() ?? 0}.part";
        var path = Path.Combine(workDirectory, name);
        await using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, 128 * 1024, FileOptions.Asynchronous);
        if (stream.Modified == null || stream.Length == null || file.Length > stream.Length) file.SetLength(0);
        var offset = file.Length; file.Position = offset;
        long? total = stream.Length;
        var chunkSize = 1024 * 1024;
        progress(offset, total);

        if (connections > 1 && total is { } knownTotal && knownTotal - offset > chunkSize)
        {
            await DownloadChunksParallelAsync(http, address, file, offset, knownTotal, connections, progress, token, retryCount);
            await file.FlushAsync(token);
            return path;
        }

        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            var attempt = 0;
            while (total == null || offset < total)
            {
                using var request = YouTubeExtractor.Request(HttpMethod.Get, address);
                var end = total is { } length ? Math.Min(length - 1, offset + chunkSize - 1) : offset + chunkSize - 1;
                request.Headers.Range = new(offset, end);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                try
                {
                    using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                    // Certain Googlevideo servers reject large requested byte ranges, even
                    // though the same signed address works for a smaller range.
                    if (response.StatusCode == HttpStatusCode.Forbidden && chunkSize > 64 * 1024)
                    { chunkSize /= 2; continue; }
                    TransferRetry.EnsureSuccess(response);
                    if (response.Content.Headers.ContentEncoding.Any(e => e != "identity")) throw new InvalidDataException(L.Get("UnexpectedEncoding"));
                    if (response.StatusCode == HttpStatusCode.PartialContent)
                    {
                        var range = response.Content.Headers.ContentRange;
                        if (range?.From != offset || range.To == null || range.To != end && range.To != range.Length - 1 || total != null && range.Length != total) throw new InvalidDataException(L.Get("InvalidRange"));
                        total ??= range.Length;
                    }
                    else if (response.StatusCode == HttpStatusCode.OK)
                    {
                        file.SetLength(0); file.Position = 0; offset = 0;
                        if (total != null && response.Content.Headers.ContentLength is { } contentLength && contentLength != total) throw new InvalidDataException(L.Get("InvalidResponseLength"));
                        total ??= response.Content.Headers.ContentLength;
                    }
                    else throw new InvalidDataException(L.Get("InvalidFullResponse"));
                    await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
                    long received = 0;
                    while (true)
                    {
                        timeout.CancelAfter(TimeSpan.FromSeconds(45));
                        int count;
                        try { count = await body.ReadAsync(buffer, timeout.Token); }
                        catch (IOException ex) { throw new HttpRequestException(L.Get("NetworkReadFailed"), ex); }
                        if (count == 0) break;
                        if (response.Content.Headers.ContentRange?.To is { } last && offset + count > last + 1 || total != null && offset + count > total) throw new InvalidDataException(L.Get("InvalidResponseLength"));
                        await file.WriteAsync(buffer.AsMemory(0, count), token);
                        offset += count; received += count; progress(offset, total);
                    }
                    if (response.Content.Headers.ContentLength is { } expected && received != expected || response.StatusCode == HttpStatusCode.PartialContent && response.Content.Headers.ContentRange?.To + 1 != offset) throw new HttpRequestException(L.Get("PrematureDisconnect"));
                    if (response.StatusCode == HttpStatusCode.OK) { if (total != null && offset != total) throw new HttpRequestException(L.Get("PrematureDisconnect")); break; }
                    if (received == 0) throw new HttpRequestException(L.Get("PrematureDisconnect"));
                    attempt = 0;
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    var timeoutEx = new TimeoutException(L.Get("IdleTimeout"));
                    if (attempt >= retryCount) throw timeoutEx;
                    await Task.Delay(TransferRetry.GetDelay(attempt++, TimeSpan.FromMilliseconds(400), timeoutEx), token);
                }
                catch (Exception ex) when (TransferRetry.IsTransient(ex, token) && attempt < retryCount)
                {
                    await Task.Delay(TransferRetry.GetDelay(attempt++, TimeSpan.FromMilliseconds(400), ex), token);
                }
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
        await file.FlushAsync(token);
        return path;
    }

    private static async Task DownloadChunksParallelAsync(
        HttpClient http,
        string address,
        FileStream file,
        long startOffset,
        long totalBytes,
        int connections,
        Action<long, long?> progress,
        CancellationToken token, int retryCount)
    {
        var workerCount = Math.Clamp(connections, 2, 16);
        var maxWindowBytes = workerCount * 4L * 1024 * 1024;
        var chunkSize = 1024 * 1024;
        var gate = new object();
        var requeue = new PriorityQueue<(long Start, long End), long>();
        var completed = new SortedDictionary<long, (byte[] Buffer, int Length)>();
        var nextAssign = startOffset;
        var commitOffset = startOffset;
        using var windowSignal = new SemaphoreSlim(0);
        using var writeLock = new SemaphoreSlim(1, 1);
        using var workersCts = CancellationTokenSource.CreateLinkedTokenSource(token);

        async Task<(long Start, long End)?> NextChunkAsync(CancellationToken ct)
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                lock (gate)
                {
                    if (requeue.TryDequeue(out var retryChunk, out _))
                    {
                        if (retryChunk.Start - commitOffset < maxWindowBytes)
                            return retryChunk;
                        requeue.Enqueue(retryChunk, retryChunk.Start);
                    }
                    else if (nextAssign >= totalBytes)
                    {
                        return null;
                    }
                    else if (nextAssign - commitOffset < maxWindowBytes)
                    {
                        var start = nextAssign;
                        var end = Math.Min(totalBytes - 1, start + chunkSize - 1);
                        nextAssign = end + 1;
                        return (start, end);
                    }
                }
                await windowSignal.WaitAsync(ct);
            }
        }

        async Task FlushOrderedAsync()
        {
            await writeLock.WaitAsync(token);
            try
            {
                while (true)
                {
                    (byte[] Buffer, int Length) item;
                    long expectedStart;
                    lock (gate)
                    {
                        expectedStart = commitOffset;
                        if (!completed.Remove(expectedStart, out item)) break;
                    }
                    try
                    {
                        await file.WriteAsync(item.Buffer.AsMemory(0, item.Length), token);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(item.Buffer);
                    }
                    lock (gate) commitOffset += item.Length;
                    progress(commitOffset, totalBytes);
                    windowSignal.Release();
                }
            }
            finally { writeLock.Release(); }
        }

        async Task WorkerAsync()
        {
            while (true)
            {
                var next = await NextChunkAsync(workersCts.Token);
                if (next is not var (chunkStart, chunkEnd)) return;

                var expectedLength = (int)(chunkEnd - chunkStart + 1);
                var chunkBuffer = ArrayPool<byte>.Shared.Rent(expectedLength);
                var returned = false;
                try
                {
                    var written = 0;
                    for (var attempt = 0; ; attempt++)
                    {
                        var headerTimeout = attempt == 0 ? TimeSpan.FromSeconds(12) : attempt == 1 ? TimeSpan.FromSeconds(20) : TimeSpan.FromSeconds(30);
                        var readTimeout = attempt == 0 ? TimeSpan.FromSeconds(15) : attempt == 1 ? TimeSpan.FromSeconds(25) : TimeSpan.FromSeconds(45);
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(workersCts.Token);
                        timeout.CancelAfter(headerTimeout);
                        try
                        {
                            var requestOffset = chunkStart + written;
                            using var request = YouTubeExtractor.Request(HttpMethod.Get, address);
                            request.Headers.Range = new(requestOffset, chunkEnd);
                            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                            if (response.StatusCode == HttpStatusCode.Forbidden && written == 0 && expectedLength > 64 * 1024)
                            {
                                var half = expectedLength / 2;
                                var splitEnd = chunkStart + half - 1;
                                lock (gate)
                                {
                                    chunkSize = Math.Max(64 * 1024, Math.Min(chunkSize, half));
                                    requeue.Enqueue((splitEnd + 1, chunkEnd), splitEnd + 1);
                                }
                                chunkEnd = splitEnd;
                                expectedLength = half;
                                attempt--;
                                continue;
                            }
                            TransferRetry.EnsureSuccess(response);
                            if (response.Content.Headers.ContentEncoding.Any(e => e != "identity")) throw new InvalidDataException(L.Get("UnexpectedEncoding"));
                            var range = response.Content.Headers.ContentRange;
                            if (response.StatusCode != HttpStatusCode.PartialContent || range?.From != requestOffset ||
                                range.To != chunkEnd || range.Length != totalBytes)
                                throw new InvalidDataException(L.Get("InvalidRange"));
                            if (response.Content.Headers.ContentLength is { } contentLen && contentLen != chunkEnd - requestOffset + 1)
                                throw new InvalidDataException(L.Get("InvalidResponseLength"));

                            await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
                            while (written < expectedLength)
                            {
                                timeout.CancelAfter(readTimeout);
                                int count;
                                try { count = await body.ReadAsync(chunkBuffer.AsMemory(written, expectedLength - written), timeout.Token); }
                                catch (IOException ex) { throw new HttpRequestException(L.Get("NetworkReadFailed"), ex); }
                                if (count == 0) break;
                                written += count;
                            }
                            if (written < expectedLength) throw new HttpRequestException(L.Get("PrematureDisconnect"));
                            break;
                        }
                        catch (OperationCanceledException) when (!workersCts.IsCancellationRequested)
                        {
                            var timeoutEx = new TimeoutException(L.Get("IdleTimeout"));
                            if (attempt >= retryCount) throw timeoutEx;
                            await Task.Delay(TransferRetry.GetDelay(attempt, TimeSpan.FromMilliseconds(400), timeoutEx), workersCts.Token);
                        }
                        catch (Exception ex) when (TransferRetry.IsTransient(ex, workersCts.Token) && attempt < retryCount)
                        {
                            await Task.Delay(TransferRetry.GetDelay(attempt, TimeSpan.FromMilliseconds(400), ex), workersCts.Token);
                        }
                    }

                    bool shouldFlush;
                    lock (gate)
                    {
                        completed[chunkStart] = (chunkBuffer, expectedLength);
                        returned = true;
                        shouldFlush = chunkStart == commitOffset;
                    }
                    if (shouldFlush) await FlushOrderedAsync();
                }
                finally
                {
                    if (!returned) ArrayPool<byte>.Shared.Return(chunkBuffer);
                }
            }
        }

        try
        {
            var tasks = Enumerable.Range(0, workerCount).Select(_ => WorkerAsync()).ToArray();
            try { await Task.WhenAll(tasks); }
            catch
            {
                await workersCts.CancelAsync();
                token.ThrowIfCancellationRequested();
                var cause = tasks.FirstOrDefault(t => t.IsFaulted)?.Exception?.InnerException;
                if (cause != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cause).Throw();
                throw;
            }
            await FlushOrderedAsync();
        }
        finally
        {
            lock (gate)
            {
                foreach (var entry in completed.Values)
                    ArrayPool<byte>.Shared.Return(entry.Buffer);
                completed.Clear();
            }
        }
    }

    internal static async Task<bool> HasStreamAsync(string ffmpegPath, string mediaPath, string streamSelector, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(mediaPath) || !File.Exists(mediaPath)) return false;
        var ffprobe = Path.Combine(Path.GetDirectoryName(ffmpegPath) ?? Path.Combine(AppContext.BaseDirectory, "MediaTools"), "ffprobe.exe");
        if (!File.Exists(ffprobe))
            ffprobe = Path.Combine(AppContext.BaseDirectory, "MediaTools", "ffprobe.exe");
        if (!File.Exists(ffprobe)) throw new IOException(L.Get("MediaToolsMissing"));

        var info = new ProcessStartInfo(ffprobe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        info.ArgumentList.Add("-v");
        info.ArgumentList.Add("error");
        info.ArgumentList.Add("-select_streams");
        info.ArgumentList.Add(streamSelector);
        info.ArgumentList.Add("-show_entries");
        info.ArgumentList.Add("stream=codec_type");
        info.ArgumentList.Add("-of");
        info.ArgumentList.Add("csv=p=0");
        info.ArgumentList.Add(mediaPath);

        using var process = new Process { StartInfo = info };
        token.ThrowIfCancellationRequested();
        process.Start();
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(token);
            var stdout = (await Task.WhenAll(output, errors))[0];
            return process.ExitCode == 0 && !string.IsNullOrWhiteSpace(stdout);
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(true); } catch (InvalidOperationException) { }
                await process.WaitForExitAsync();
            }
        }
    }

    internal static async Task<string> ConvertAsync(string ffmpeg, string first, string? second, bool mp3, string workDirectory, CancellationToken token, string? videoExtension = null)
    {
        string audioMap = "0:a:0";
        if (mp3)
        {
            if (second != null && await HasStreamAsync(ffmpeg, second, "a", token))
                audioMap = "1:a:0";
            else if (await HasStreamAsync(ffmpeg, first, "a", token))
                audioMap = "0:a:0";
            else
                throw new InvalidDataException(L.Get("MediaNoAudioStream"));
        }

        var ext = mp3 ? ".mp3" : string.IsNullOrWhiteSpace(videoExtension) ? ".mkv" : videoExtension;
        var final = Path.Combine(workDirectory, "media" + ext);
        var temporary = Path.Combine(workDirectory, "converting" + ext);
        var info = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        void Add(params string[] args) { foreach (var arg in args) info.ArgumentList.Add(arg); }
        Add("-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-protocol_whitelist", "file,pipe", "-i", first);
        if (second != null) Add("-protocol_whitelist", "file,pipe", "-i", second);
        if (mp3) Add("-map", audioMap, "-vn", "-c:a", "libmp3lame", "-q:a", "2");
        else { Add("-map", "0:v:0", "-map", second == null ? "0:a:0?" : "1:a:0?", "-c", "copy"); }
        Add(temporary);
        using var process = new Process { StartInfo = info };
        token.ThrowIfCancellationRequested(); process.Start();
        var errors = process.StandardError.ReadToEndAsync(); var output = process.StandardOutput.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(token); await Task.WhenAll(errors, output);
            if (process.ExitCode != 0 || !File.Exists(temporary) || new FileInfo(temporary).Length == 0) throw new IOException(L.Get("MediaConversionFailed"));
            token.ThrowIfCancellationRequested(); File.Move(temporary, final, true); return final;
        }
        finally
        {
            if (!process.HasExited) { try { process.Kill(true); } catch (InvalidOperationException) { } await process.WaitForExitAsync(); }
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
