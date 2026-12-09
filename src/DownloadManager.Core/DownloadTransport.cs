using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;

namespace DownloadManager.Core;

// One pooled client per configuration. Retired pools survive until their active downloads finish.
internal sealed class DownloadTransport
{
    private static readonly int[] HostSlotCounters = new int[64];
    private int _references = 1;
    public HttpClient Client { get; }
    public string? NetworkInterfaceId { get; }

    public DownloadTransport(ProxySettings proxy, EngineOptions options, string? networkInterfaceId = null)
    {
        NetworkInterfaceId = string.IsNullOrWhiteSpace(networkInterfaceId) ? null : networkInterfaceId.Trim();
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = 256,
            EnableMultipleHttp2Connections = true,
            InitialHttp2StreamWindowSize = 4 * 1024 * 1024,
            ConnectTimeout = TimeSpan.FromSeconds(12),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            UseCookies = false,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
            UseProxy = proxy.Mode != ProxyMode.Direct,
            Proxy = proxy.CreateProxy()
        };
        if (NetworkInterfaceId != null)
        {
            var id = NetworkInterfaceId;
            handler.ConnectCallback = (context, ct) => ConnectWithBindingAsync(context, id, options, ct);
        }
        else if (proxy.Mode == ProxyMode.Direct)
        {
            handler.ConnectCallback = ConnectWithHappyEyeballsAsync;
        }
        options.ConfigureHttpHandler?.Invoke(handler);
        Client = new(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        Client.DefaultRequestHeaders.UserAgent.ParseAdd("FluxDownloadManager/1.0");
        Client.DefaultRequestHeaders.AcceptEncoding.ParseAdd("identity");
    }

    private static ValueTask<Stream> ConnectWithHappyEyeballsAsync(
        SocketsHttpConnectionContext context,
        CancellationToken cancellationToken) =>
        ConnectCoreAsync(context, null, cancellationToken);

    private static ValueTask<Stream> ConnectWithBindingAsync(
        SocketsHttpConnectionContext context,
        string interfaceId,
        EngineOptions options,
        CancellationToken cancellationToken)
    {
        var binding = options.ResolveNetworkBinding != null
            ? options.ResolveNetworkBinding(interfaceId)
            : NetworkAdapters.ResolveBinding(interfaceId);
        if (binding == null)
            throw new SocketException((int)SocketError.NetworkUnreachable);
        return ConnectCoreAsync(context, binding, cancellationToken);
    }

    private static async ValueTask<Stream> ConnectCoreAsync(
        SocketsHttpConnectionContext context,
        NetworkBinding? binding,
        CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host;
        var port = context.DnsEndPoint.Port;
        if (IPAddress.TryParse(host, out var literal))
            return await ConnectSingleAsync(literal, port, binding, cancellationToken).ConfigureAwait(false);

        var addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        if (addresses.Length == 0)
            throw new SocketException((int)SocketError.HostNotFound);

        var candidates = OrderAddresses(host, addresses, binding);
        if (candidates.Count == 0)
            throw new SocketException((int)SocketError.AddressFamilyNotSupported);
        if (candidates.Count == 1)
            return await ConnectSingleAsync(candidates[0], port, binding, cancellationToken).ConfigureAwait(false);

        return await RaceConnectAsync(candidates, port, binding, cancellationToken).ConfigureAwait(false);
    }

    private static Socket CreateBoundSocket(IPAddress targetIp, NetworkBinding? binding)
    {
        var socket = new Socket(targetIp.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            if (binding != null && (!IPAddress.IsLoopback(targetIp) || binding.AllowLoopback))
            {
                if (targetIp.AddressFamily == AddressFamily.InterNetwork)
                {
                    if (binding.IPv4 == null) throw new SocketException((int)SocketError.AddressFamilyNotSupported);
                    if (OperatingSystem.IsWindows() && !binding.AllowLoopback && binding.IPv4Index is > 0)
                        socket.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)31, IPAddress.HostToNetworkOrder(binding.IPv4Index.Value));
                    socket.Bind(new IPEndPoint(binding.IPv4, 0));
                }
                else if (targetIp.AddressFamily == AddressFamily.InterNetworkV6)
                {
                    if (binding.IPv6 == null) throw new SocketException((int)SocketError.AddressFamilyNotSupported);
                    if (OperatingSystem.IsWindows() && !binding.AllowLoopback && binding.IPv6Index is > 0)
                        socket.SetSocketOption(SocketOptionLevel.IPv6, (SocketOptionName)31, binding.IPv6Index.Value);
                    socket.Bind(new IPEndPoint(binding.IPv6, 0));
                }
            }
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async ValueTask<Stream> ConnectSingleAsync(IPAddress address, int port, NetworkBinding? binding, CancellationToken cancellationToken)
    {
        var socket = CreateBoundSocket(address, binding);
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static List<IPAddress> OrderAddresses(string host, IPAddress[] addresses, NetworkBinding? binding)
    {
        var allowV4 = binding == null || binding.IPv4 != null;
        var allowV6 = binding == null || binding.IPv6 != null;
        var v4 = new List<IPAddress>(addresses.Length);
        var v6 = new List<IPAddress>(addresses.Length);
        var seen = new HashSet<IPAddress>();
        foreach (var addr in addresses)
        {
            if (!seen.Add(addr)) continue;
            if (addr.AddressFamily == AddressFamily.InterNetwork && (allowV4 || (IPAddress.IsLoopback(addr) && binding?.AllowLoopback != true))) v4.Add(addr);
            else if (addr.AddressFamily == AddressFamily.InterNetworkV6 && (allowV6 || (IPAddress.IsLoopback(addr) && binding?.AllowLoopback != true))) v6.Add(addr);
        }
        // Rotate starting index across CDN IPs for parallel workers while preferring IPv4 first
        // so broken/blackholed IPv6 routes never stall initial SYNs before Happy Eyeballs fallback.
        var slot = StringComparer.OrdinalIgnoreCase.GetHashCode(host) & 63;
        var rotation = (uint)Interlocked.Increment(ref HostSlotCounters[slot]);
        var ordered = new List<IPAddress>(Math.Min(6, addresses.Length));
        var max = Math.Max(v4.Count, v6.Count);
        for (var i = 0; i < max && ordered.Count < 6; i++)
        {
            if (i < v4.Count) ordered.Add(v4[(int)((rotation + (uint)i) % (uint)v4.Count)]);
            if (ordered.Count < 6 && i < v6.Count) ordered.Add(v6[(int)((rotation + (uint)i) % (uint)v6.Count)]);
        }
        return ordered;
    }

    private static async ValueTask<Stream> RaceConnectAsync(List<IPAddress> candidates, int port, NetworkBinding? binding, CancellationToken cancellationToken)
    {
        using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var attempts = new List<(Socket Socket, Task ConnectTask)>(candidates.Count);
        Exception? lastError = null;
        try
        {
            var nextIndex = 0;
            while (nextIndex < candidates.Count || attempts.Count > 0)
            {
                if (nextIndex < candidates.Count)
                {
                    var ip = candidates[nextIndex++];
                    var socket = CreateBoundSocket(ip, binding);
                    var task = socket.ConnectAsync(new IPEndPoint(ip, port), raceCts.Token).AsTask();
                    attempts.Add((socket, task));
                }

                var canStagger = nextIndex < candidates.Count;
                Task completed;
                if (canStagger)
                {
                    using var staggerCts = CancellationTokenSource.CreateLinkedTokenSource(raceCts.Token);
                    var delayTask = Task.Delay(250, staggerCts.Token);
                    var waitList = new Task[attempts.Count + 1];
                    for (var i = 0; i < attempts.Count; i++) waitList[i] = attempts[i].ConnectTask;
                    waitList[attempts.Count] = delayTask;
                    completed = await Task.WhenAny(waitList).ConfigureAwait(false);
                    staggerCts.Cancel();
                    if (completed == delayTask) continue;
                }
                else
                {
                    var waitList = new Task[attempts.Count];
                    for (var i = 0; i < attempts.Count; i++) waitList[i] = attempts[i].ConnectTask;
                    completed = await Task.WhenAny(waitList).ConfigureAwait(false);
                }

                var idx = attempts.FindIndex(a => a.ConnectTask == completed);
                var entry = attempts[idx];
                attempts.RemoveAt(idx);
                if (completed.IsCompletedSuccessfully)
                {
                    await raceCts.CancelAsync().ConfigureAwait(false);
                    var winner = entry.Socket;
                    CleanupAttempts(attempts);
                    return new NetworkStream(winner, ownsSocket: true);
                }
                try { entry.Socket.Dispose(); } catch { }
                lastError = completed.Exception?.InnerException ?? lastError;
                cancellationToken.ThrowIfCancellationRequested();
            }
            if (lastError != null) ExceptionDispatchInfo.Capture(lastError).Throw();
            throw new SocketException((int)SocketError.HostUnreachable);
        }
        finally
        {
            raceCts.Cancel();
            CleanupAttempts(attempts);
        }
    }

    private static void CleanupAttempts(List<(Socket Socket, Task ConnectTask)> attempts)
    {
        foreach (var (socket, task) in attempts)
        {
            try { socket.Dispose(); } catch { }
            if (!task.IsCompleted)
                _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            else if (task.IsFaulted)
                _ = task.Exception;
        }
        attempts.Clear();
    }

    public void AddReference() => Interlocked.Increment(ref _references);
    public void Release() { if (Interlocked.Decrement(ref _references) == 0) Client.Dispose(); }
}
