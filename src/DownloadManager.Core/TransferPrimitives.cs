using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Authentication;
using L = DownloadManager.Core.Localization.Messages;

namespace DownloadManager.Core;

internal sealed class RateLimitedHttpException(HttpStatusCode statusCode, TimeSpan? retryAfter)
    : HttpRequestException(L.Format("HttpError", (int)statusCode), null, statusCode)
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

internal static class TransferRetry
{
    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(30);

    public static void EnsureSuccess(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            throw new RateLimitedHttpException(response.StatusCode, TryGetRetryAfter(response.Headers));
        response.EnsureSuccessStatusCode();
    }

    public static bool IsTransient(Exception ex, CancellationToken token) => !token.IsCancellationRequested && ex switch
    {
        HttpRequestException { InnerException: AuthenticationException } => false,
        HttpRequestException { StatusCode: { } status } => status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)status >= 500,
        HttpRequestException or TimeoutException => true,
        _ => false
    };

    public static bool IsRateLimited(Exception ex) =>
        ex is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable };

    public static TimeSpan GetDelay(int attempt, TimeSpan baseDelay, Exception? error = null)
    {
        var exponentialMs = Math.Min(15_000d, baseDelay.TotalMilliseconds * Math.Pow(2, Math.Max(0, attempt)));
        var jitterFactor = 0.8 + Random.Shared.NextDouble() * 0.4;
        var delayMs = exponentialMs * jitterFactor;
        if (error is RateLimitedHttpException { RetryAfter: { } retryAfter })
            delayMs = Math.Max(delayMs, Math.Min(MaxRetryAfter.TotalMilliseconds, retryAfter.TotalMilliseconds));
        return TimeSpan.FromMilliseconds(Math.Max(0, delayMs));
    }

    public static TimeSpan? TryGetRetryAfter(HttpResponseHeaders headers)
    {
        if (headers.RetryAfter is not { } retryAfter) return null;
        TimeSpan? raw = retryAfter.Delta ?? (retryAfter.Date is { } date ? date - DateTimeOffset.UtcNow : null);
        if (raw is not { } delay || delay <= TimeSpan.Zero) return null;
        return delay > MaxRetryAfter ? MaxRetryAfter : delay;
    }
}

/// <summary>AIMD concurrency gate that backs off on HTTP 429/503 and recovers once transfers stay healthy.</summary>
internal sealed class AdaptiveConcurrencyGate(int maxWorkers, TimeSpan? rateLimitCooldown = null, TimeSpan? adjustCooldown = null)
{
    private readonly object _gate = new();
    private readonly Queue<TaskCompletionSource> _waiters = new();
    private readonly int _max = Math.Max(1, maxWorkers);
    private readonly TimeSpan _rateLimitCooldown = rateLimitCooldown ?? TimeSpan.FromSeconds(6);
    private readonly TimeSpan _adjustCooldown = adjustCooldown ?? TimeSpan.FromSeconds(5);
    private int _limit = Math.Max(1, maxWorkers);
    private int _active;
    private int _successStreak;
    private long _lastAdjustTicks = Stopwatch.GetTimestamp();
    private long _lastRateLimitTicks;
    private long _lastHalveTicks;

    public int CurrentLimit { get { lock (_gate) return _limit; } }

    public ValueTask AcquireAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        TaskCompletionSource waiter;
        lock (_gate)
        {
            if (_active < _limit)
            {
                _active++;
                return ValueTask.CompletedTask;
            }
            waiter = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Enqueue(waiter);
        }
        return WaitAsync(waiter, token);
    }

    private static async ValueTask WaitAsync(TaskCompletionSource waiter, CancellationToken token)
    {
        using var reg = token.Register(static state => ((TaskCompletionSource)state!).TrySetCanceled(), waiter);
        await waiter.Task.ConfigureAwait(false);
    }

    public void Release()
    {
        List<TaskCompletionSource>? toWake = null;
        lock (_gate)
        {
            if (_active > 0) _active--;
            while (_active < _limit && _waiters.TryDequeue(out var next))
            {
                if (next.Task.IsCompleted) continue;
                _active++;
                (toWake ??= []).Add(next);
            }
        }
        if (toWake != null)
            foreach (var next in toWake)
                if (!next.TrySetResult())
                    Release();
    }

    public void ReportRateLimit()
    {
        lock (_gate)
        {
            var now = Stopwatch.GetTimestamp();
            _lastRateLimitTicks = now;
            if (_limit > 1 && (_lastHalveTicks == 0 || Stopwatch.GetElapsedTime(_lastHalveTicks, now) >= TimeSpan.FromSeconds(1.2)))
            {
                _limit = Math.Max(1, _limit / 2);
                _successStreak = 0;
                _lastAdjustTicks = now;
                _lastHalveTicks = now;
            }
        }
    }

    public void ReportSuccess()
    {
        List<TaskCompletionSource>? toWake = null;
        lock (_gate)
        {
            if (_limit >= _max) return;
            _successStreak++;
            var now = Stopwatch.GetTimestamp();
            if (_lastRateLimitTicks != 0 && Stopwatch.GetElapsedTime(_lastRateLimitTicks, now) < TimeSpan.FromSeconds(4)) return;
            if (_successStreak >= _limit * 2 && Stopwatch.GetElapsedTime(_lastAdjustTicks, now) >= TimeSpan.FromSeconds(5))
            {
                _limit++;
                _successStreak = 0;
                _lastAdjustTicks = now;
                while (_active < _limit && _waiters.TryDequeue(out var next))
                {
                    if (next.Task.IsCompleted) continue;
                    _active++;
                    (toWake ??= []).Add(next);
                }
            }
        }
        if (toWake != null)
            foreach (var next in toWake)
                if (!next.TrySetResult())
                    Release();
    }

    /// <summary>Allows long-running segments to probe higher concurrency after rate limiting clears.</summary>
    public void TryRecover()
    {
        TaskCompletionSource? toWake = null;
        lock (_gate)
        {
            if (_limit >= _max) return;
            var now = Stopwatch.GetTimestamp();
            if (_lastRateLimitTicks != 0 && Stopwatch.GetElapsedTime(_lastRateLimitTicks, now) < _rateLimitCooldown) return;
            if (Stopwatch.GetElapsedTime(_lastAdjustTicks, now) < _adjustCooldown) return;
            if (_active < _limit) return;
            _limit++;
            _successStreak = 0;
            _lastAdjustTicks = now;
            while (_waiters.TryDequeue(out var next))
            {
                if (next.Task.IsCompleted) continue;
                _active++;
                toWake = next;
                break;
            }
        }
        if (toWake != null && !toWake.TrySetResult())
            Release();
    }
}

/// <summary>Shares a resolved redirect target across parallel segment workers so expired signed links refresh once.</summary>
internal sealed class RedirectCoordinator(Uri originalUri, Uri resolvedUri) : IDisposable
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private Uri _resolvedUri = resolvedUri;
    private long _generation;

    public Uri OriginalUri { get; } = originalUri;

    public bool HasRedirect
    {
        get { lock (_gate) return !OriginalUri.Equals(_resolvedUri); }
    }

    public Uri GetCurrent(out long generation)
    {
        lock (_gate)
        {
            generation = _generation;
            return _resolvedUri;
        }
    }

    /// <summary>
    /// Coordinates redirect refresh across concurrent workers. Returns a non-null ticket when this caller
    /// should probe <see cref="OriginalUri"/>, or null when another worker already refreshed the target.
    /// </summary>
    public async Task<RefreshTicket?> BeginRefreshAsync(long seenGeneration, CancellationToken token)
    {
        await _refreshLock.WaitAsync(token).ConfigureAwait(false);
        lock (_gate)
        {
            if (_generation != seenGeneration)
            {
                _refreshLock.Release();
                return null;
            }
        }
        return new RefreshTicket(this);
    }

    private void Commit(Uri? newResolvedUri)
    {
        if (newResolvedUri != null && !newResolvedUri.Equals(OriginalUri))
        {
            lock (_gate)
            {
                _resolvedUri = newResolvedUri;
                _generation++;
            }
        }
    }

    public void Dispose() => _refreshLock.Dispose();

    internal sealed class RefreshTicket(RedirectCoordinator owner) : IDisposable
    {
        private int _released;

        public void Commit(Uri? newResolvedUri) => owner.Commit(newResolvedUri);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                owner._refreshLock.Release();
        }
    }
}

/// <summary>Sliding-window throughput meter for smooth speed and ETA calculation.</summary>
internal sealed class TransferMeter
{
    private const double WindowSeconds = 2.5;
    private readonly Queue<(long Timestamp, long Bytes)> _samples = new(16);
    private long _lastBytes;

    public double Speed { get; private set; }

    public void Sample(long bytes, bool active)
    {
        if (!active)
        {
            _samples.Clear();
            _lastBytes = bytes;
            Speed = 0;
            return;
        }
        var now = Stopwatch.GetTimestamp();
        if (bytes < _lastBytes)
            _samples.Clear();
        _lastBytes = bytes;
        _samples.Enqueue((now, bytes));
        while (_samples.Count > 2)
        {
            var oldest = _samples.Peek();
            if (Stopwatch.GetElapsedTime(oldest.Timestamp, now).TotalSeconds <= WindowSeconds) break;
            _samples.Dequeue();
        }
        if (_samples.Count < 2)
        {
            Speed = 0;
            return;
        }
        var anchor = _samples.Peek();
        var elapsed = Stopwatch.GetElapsedTime(anchor.Timestamp, now).TotalSeconds;
        Speed = elapsed >= 0.1 ? Math.Max(0, bytes - anchor.Bytes) / elapsed : 0;
    }
}

internal sealed class RouteSlot(
    string? interfaceId,
    DownloadTransport transport,
    AdaptiveConcurrencyGate concurrency,
    bool ownsTransport)
{
    public string? InterfaceId { get; } = interfaceId;
    public DownloadTransport Transport { get; } = transport;
    public AdaptiveConcurrencyGate Concurrency { get; } = concurrency;
    public bool OwnsTransport { get; } = ownsTransport;
    public int ActiveWorkers;
    public double SpeedBps;
    public int ConsecutiveFailures;
    public long CooldownUntilTicks;
    public bool PermanentlyExcluded;
}

/// <summary>Coordinates multi-interface routing, proportional load balancing, and automatic failover.</summary>
internal sealed class RoutePool(IReadOnlyList<RouteSlot> slots, Func<string, bool> isAdapterUp) : IDisposable
{
    private readonly object _gate = new();
    private readonly IReadOnlyList<RouteSlot> _slots = slots;
    private readonly Func<string, bool> _isAdapterUp = isAdapterUp;

    public int Count => _slots.Count;
    public bool IsMultiRoute => _slots.Count > 1;
    public IReadOnlyList<RouteSlot> Slots => _slots;

    public RouteSlot? AcquireRoute(bool preferFastest, RouteSlot? avoid = null)
    {
        lock (_gate)
        {
            var now = Stopwatch.GetTimestamp();
            var candidates = _slots.Where(s => !s.PermanentlyExcluded).ToList();
            if (candidates.Count == 0) return null;
            if (candidates.Count == 1)
            {
                candidates[0].ActiveWorkers++;
                return candidates[0];
            }

            var ready = candidates
                .Where(s => s != avoid && s.CooldownUntilTicks <= now && (s.InterfaceId == null || _isAdapterUp(s.InterfaceId)))
                .ToList();

            var unthrottled = ready.Where(s => s.ActiveWorkers < s.Concurrency.CurrentLimit).ToList();
            if (unthrottled.Count > 0) ready = unthrottled;

            if (ready.Count == 0)
            {
                ready = candidates
                    .Where(s => s.InterfaceId == null || _isAdapterUp(s.InterfaceId))
                    .OrderBy(s => s == avoid ? 1 : 0)
                    .ThenBy(s => s.CooldownUntilTicks)
                    .Take(1)
                    .ToList();
            }

            if (ready.Count == 0)
            {
                ready = candidates
                    .OrderBy(s => s == avoid ? 1 : 0)
                    .ThenBy(s => s.CooldownUntilTicks)
                    .Take(1)
                    .ToList();
            }

            RouteSlot chosen;
            if (preferFastest)
            {
                chosen = ready
                    .OrderByDescending(s => s.SpeedBps)
                    .ThenBy(s => s.ActiveWorkers)
                    .First();
            }
            else
            {
                var idle = ready.FirstOrDefault(s => s.ActiveWorkers == 0);
                chosen = idle ?? ready
                    .OrderByDescending(s => (s.SpeedBps > 0 ? s.SpeedBps : 1_000_000d) / (s.ActiveWorkers + 1))
                    .ThenBy(s => s.ActiveWorkers)
                    .First();
            }

            chosen.ActiveWorkers++;
            return chosen;
        }
    }

    public void ReleaseRoute(RouteSlot slot)
    {
        lock (_gate)
        {
            if (slot.ActiveWorkers > 0) slot.ActiveWorkers--;
        }
    }

    public void RecordSuccess(RouteSlot slot, double speedBps)
    {
        lock (_gate)
        {
            slot.ConsecutiveFailures = 0;
            slot.CooldownUntilTicks = 0;
            if (speedBps > 0)
                slot.SpeedBps = slot.SpeedBps == 0 ? speedBps : 0.65 * slot.SpeedBps + 0.35 * speedBps;
        }
    }

    public void RecordSample(RouteSlot slot, double speedBps)
    {
        if (speedBps <= 0) return;
        lock (_gate)
        {
            slot.SpeedBps = slot.SpeedBps == 0 ? speedBps : 0.7 * slot.SpeedBps + 0.3 * speedBps;
        }
    }

    public bool HasHealthyAlternative(RouteSlot current)
    {
        lock (_gate)
            return _slots.Any(s => s != current && !s.PermanentlyExcluded && (s.InterfaceId == null || _isAdapterUp(s.InterfaceId)));
    }

    public bool ReportFailure(RouteSlot slot, bool isPermanentAuthBlock)
    {
        lock (_gate)
        {
            var hasAlt = _slots.Any(s => s != slot && !s.PermanentlyExcluded && (s.InterfaceId == null || _isAdapterUp(s.InterfaceId)));
            if (isPermanentAuthBlock)
            {
                if (!hasAlt) return false;
                slot.PermanentlyExcluded = true;
                return true;
            }

            slot.ConsecutiveFailures++;
            if (!hasAlt) return false;

            var adapterDown = slot.InterfaceId != null && !_isAdapterUp(slot.InterfaceId);
            var cooldownSec = adapterDown
                ? 4.0
                : Math.Min(30.0, 2.0 * Math.Pow(2, Math.Min(4, slot.ConsecutiveFailures - 1)));
            slot.CooldownUntilTicks = Stopwatch.GetTimestamp() + (long)(cooldownSec * Stopwatch.Frequency);
            return true;
        }
    }

    public bool IsSlotDown(RouteSlot? slot) =>
        slot?.InterfaceId != null && !_isAdapterUp(slot.InterfaceId);

    public void Dispose()
    {
        foreach (var slot in _slots)
            if (slot.OwnsTransport) slot.Transport.Release();
    }
}
