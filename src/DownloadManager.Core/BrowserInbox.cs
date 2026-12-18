using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
namespace DownloadManager.Core;

public sealed class BrowserDownload
{
    public string[]? Links { get; init; }
    public string? Action { get; init; }
    public bool Activate { get; init; }
    public string Url { get; init; } = "";
    public string? FileName { get; init; }
    public string? Referrer { get; init; }
    public string? MediaChoice { get; init; }
    public MediaDetails? MediaDetails { get; init; }
    public string? PageUrl { get; init; }
    public string? Title { get; init; }
    public IReadOnlyList<MediaCandidate>? Candidates { get; init; }
    public YouTubeSeed? Seed { get; init; }
    internal TaskCompletionSource<bool> Decision { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool IsExpired => Decision.Task.IsCompleted;
    public bool Complete(bool accepted) => Decision.TrySetResult(accepted);
}

public sealed class BrowserInbox : IAsyncDisposable
{
    private static readonly JsonSerializerOptions PipeJson = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions CamelJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly ConcurrentQueue<BrowserDownload> _requests = new();
    private readonly ConcurrentDictionary<Task, byte> _handlers = new();
    private readonly CancellationTokenSource _stop = new();
    private Task? _server;
    private int _pending;
    private readonly string _pipeName;
    private readonly Func<string, string?, Task<bool>>? _allowDownload;
    private readonly Func<MediaProbeRequest, CancellationToken, Task<MediaProbeResult>>? _probeMedia;
    public BrowserInbox(
        string? pipeName = null,
        Func<string, string?, Task<bool>>? allowDownload = null,
        Func<MediaProbeRequest, CancellationToken, Task<MediaProbeResult>>? probeMedia = null)
    {
        _pipeName = pipeName ?? PipeName;
        _allowDownload = allowDownload;
        _probeMedia = probeMedia;
    }
    public event Action? RequestReceived;
    public event Action? ActivationRequested;
    public static string PipeName => "flux-download-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Environment.UserDomainName + "\\" + Environment.UserName)))[..24];

    public void Start()
    {
        if (_server == null) _server = Task.Run(ListenAsync);
    }
    public BrowserDownload? TakeNext()
    {
        while (_requests.TryDequeue(out var request)) if (!request.IsExpired) return request;
        return null;
    }
    private async Task ListenAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var pipe = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try { await pipe.WaitForConnectionAsync(_stop.Token); }
                catch { await pipe.DisposeAsync(); throw; }
                var handler = HandleAsync(pipe);
                _handlers.TryAdd(handler, 0);
                _ = handler.ContinueWith(completed => _handlers.TryRemove(completed, out _),
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }
    private async Task HandleAsync(NamedPipeServerStream pipe)
    {
        await using (pipe)
        using (var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, true))
        await using (var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true) { AutoFlush = true })
        {
            BrowserDownload? pending = null;
            try
            {
                var line = await reader.ReadLineAsync(_stop.Token);
                if (line == null || line.Length > 524_288) return;
                var request = JsonSerializer.Deserialize<BrowserDownload>(line, PipeJson);
                if (request?.Activate == true)
                {
                    ActivationRequested?.Invoke();
                    await writer.WriteLineAsync("{\"accepted\":true}");
                    return;
                }
                if (string.Equals(request?.Action, "probeMedia", StringComparison.OrdinalIgnoreCase))
                {
                    await HandleProbeMediaAsync(request!, writer);
                    return;
                }
                var isMediaOpen = string.Equals(request?.Action, "openMedia", StringComparison.OrdinalIgnoreCase);
                if (request == null || !IsValidHttpUrl(request.Url, 8192))
                {
                    await writer.WriteLineAsync("{\"accepted\":false}");
                    return;
                }
                var isBatch = request.Action == "openBatch";
                if (isBatch && (request.Links is not { Length: > 0 and <= 500 } || request.Links.Any(u => !IsValidHttpUrl(u, 8192))))
                {
                    await writer.WriteLineAsync("{\"accepted\":false}");
                    return;
                }
                if (!isBatch && !isMediaOpen && _allowDownload != null && !await _allowDownload(request.Url, request.FileName))
                {
                    await writer.WriteLineAsync("{\"accepted\":false}");
                    return;
                }
                if (Interlocked.Increment(ref _pending) > 10)
                {
                    Interlocked.Decrement(ref _pending);
                    await writer.WriteLineAsync("{\"accepted\":false}");
                    return;
                }
                var safeReferrer = IsValidHttpUrl(request.Referrer, 4096) ? request.Referrer!.Trim() : null;
                pending = new BrowserDownload
                {
                    Action = request.Action,
                    Links = isBatch ? request.Links!.Distinct(StringComparer.Ordinal).ToArray() : null,
                    Url = request.Url.Trim(),
                    FileName = string.IsNullOrWhiteSpace(request.FileName) ? null : DownloadEngine.CleanFileName(request.FileName),
                    Referrer = safeReferrer,
                    MediaChoice = string.IsNullOrWhiteSpace(request.MediaChoice) ? null : request.MediaChoice.Trim(),
                    MediaDetails = SanitizeMediaDetails(request.MediaDetails)
                };
                _requests.Enqueue(pending);
                RequestReceived?.Invoke();
                if (isBatch)
                {
                    // Selection requests do not suspend a browser transfer. Acknowledge delivery immediately.
                    await writer.WriteLineAsync("{\"accepted\":true}");
                    await pending.Decision.Task.WaitAsync(_stop.Token);
                    return;
                }
                try { await pending.Decision.Task.WaitAsync(TimeSpan.FromSeconds(90), _stop.Token); }
                catch (TimeoutException) { pending.Complete(false); }
                await writer.WriteLineAsync(pending.Decision.Task.Result ? "{\"accepted\":true}" : "{\"accepted\":false}");
            }
            catch (Exception ex) when (ex is IOException or JsonException or OperationCanceledException or ObjectDisposedException) { pending?.Complete(false); }
            finally { if (pending != null) Interlocked.Decrement(ref _pending); }
        }
    }

    private async Task HandleProbeMediaAsync(BrowserDownload request, StreamWriter writer)
    {
        if (_probeMedia == null)
        {
            await writer.WriteLineAsync("{\"accepted\":false,\"ok\":false}");
            return;
        }
        var targetUrl = IsValidHttpUrl(request.Url, 8192) ? request.Url.Trim() : IsValidHttpUrl(request.PageUrl, 8192) ? request.PageUrl!.Trim() : null;
        if (targetUrl == null)
        {
            await writer.WriteLineAsync("{\"accepted\":true,\"ok\":false}");
            return;
        }
        var safeCandidates = request.Candidates?
            .Where(c => IsValidHttpUrl(c.Url, 4096))
            .Take(16)
            .ToArray();
        var probeReq = new MediaProbeRequest(
            targetUrl,
            IsValidHttpUrl(request.PageUrl, 4096) ? request.PageUrl!.Trim() : null,
            request.Title,
            IsValidHttpUrl(request.Referrer, 4096) ? request.Referrer!.Trim() : null,
            safeCandidates,
            request.Seed);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var result = await _probeMedia(probeReq, timeout.Token);
            var json = JsonSerializer.Serialize(new
            {
                accepted = true,
                ok = result.Ok,
                title = result.Title,
                mediaUrl = result.MediaUrl,
                choices = result.Choices,
                error = result.Error
            }, CamelJson);
            await writer.WriteLineAsync(json);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            await writer.WriteLineAsync("{\"accepted\":false,\"ok\":false}");
        }
        catch (Exception ex)
        {
            var errJson = JsonSerializer.Serialize(new { accepted = true, ok = false, error = ex.Message }, CamelJson);
            await writer.WriteLineAsync(errJson);
        }
    }

    private static MediaDetails? SanitizeMediaDetails(MediaDetails? details)
    {
        if (details == null || details.Choices.Count == 0) return null;
        var choices = details.Choices
            .Where(c => !string.IsNullOrWhiteSpace(c.Id) && !string.IsNullOrWhiteSpace(c.Label) &&
                        (c.Url == null || IsValidHttpUrl(c.Url, 8192)))
            .Take(24)
            .Select(c => c with { Url = c.Url?.Trim() })
            .ToArray();
        return choices.Length == 0 ? null : new MediaDetails(details.Title ?? "", choices);
    }

    private static bool IsValidHttpUrl(string? url, int maxLength) =>
        !string.IsNullOrWhiteSpace(url) && url.Length <= maxLength &&
        Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" && string.IsNullOrEmpty(uri.UserInfo);

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        while (_requests.TryDequeue(out var request)) request.Complete(false);
        if (_server != null) await _server;
        await Task.WhenAll(_handlers.Keys.ToArray());
        _stop.Dispose();
    }
}
