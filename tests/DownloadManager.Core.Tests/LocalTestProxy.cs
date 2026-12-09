using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using DownloadManager.Core;

// Small, real forwarding proxies used only by integration tests. No OS proxy/trust settings change.
internal sealed class LocalTestProxy : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentBag<Task> _connections = [];
    private readonly Task _accept;
    private int _requests, _authenticated, _tunnels;
    private readonly string? _username, _password;
    public ProxyProtocol Protocol { get; }
    public X509Certificate2 Certificate { get; } = TestCertificates.Create();
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public int Requests => Volatile.Read(ref _requests);
    public int Authenticated => Volatile.Read(ref _authenticated);
    public int Tunnels => Volatile.Read(ref _tunnels);
    // A fixture may route reserved HTTPS names to its local origin without changing DNS.
    public Func<string, int, (string Host, int Port)>? DestinationOverride { get; init; }

    public LocalTestProxy(ProxyProtocol protocol, string? username = null, string? password = null)
    {
        Protocol = protocol;
        _username = username;
        _password = password;
        _listener.Start();
        _accept = AcceptAsync();
    }
    public ProxySettings Settings => new()
    {
        Mode = ProxyMode.Manual, Protocol = Protocol, Host = "127.0.0.1", Port = Port,
        Username = _username ?? "", Password = _password ?? ""
    };

    private async Task AcceptAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                _connections.Add(HandleAsync(client));
            }
        }
        catch (OperationCanceledException) { }
        catch (SocketException) when (_stop.IsCancellationRequested) { }
    }
    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                Stream stream = client.GetStream();
                if (Protocol == ProxyProtocol.Https)
                {
                    var tls = new SslStream(stream, false);
                    stream = tls;
                    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = Certificate, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                    }, _stop.Token);
                }
                await using (stream)
                {
                    if (Protocol == ProxyProtocol.Socks5) await HandleSocksAsync(stream);
                    else await HandleHttpAsync(stream);
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or AuthenticationException) { }
        }
    }
    private async Task HandleHttpAsync(Stream client)
    {
        var header = new List<byte>();
        var one = new byte[1];
        while (header.Count < 64 * 1024)
        {
            await client.ReadExactlyAsync(one, _stop.Token);
            header.Add(one[0]);
            if (header.Count >= 4 && header[^4] == 13 && header[^3] == 10 && header[^2] == 13 && header[^1] == 10) break;
        }
        Interlocked.Increment(ref _requests);
        var lines = Encoding.ASCII.GetString(header.ToArray()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (_username != null)
        {
            var expected = "Proxy-Authorization: Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(_username + ":" + _password));
            if (!lines.Any(l => l.Equals(expected, StringComparison.OrdinalIgnoreCase)))
            {
                await client.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"fixture\"\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), _stop.Token);
                return;
            }
            Interlocked.Increment(ref _authenticated);
        }
        var parts = lines[0].Split(' ');
        var connect = parts[0] == "CONNECT";
        var destination = new Uri(connect ? "http://" + parts[1] : parts[1]);
        using var target = new TcpClient();
        var route = DestinationOverride?.Invoke(destination.Host, destination.Port) ?? (destination.Host, destination.Port);
        await target.ConnectAsync(route.Item1, route.Item2, _stop.Token);
        await using var targetStream = target.GetStream();
        if (connect)
        {
            Interlocked.Increment(ref _tunnels);
            await client.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n"), _stop.Token);
            await TunnelAsync(client, targetStream);
        }
        else
        {
            var forwarded = new StringBuilder($"{parts[0]} {destination.PathAndQuery} HTTP/1.1\r\n");
            foreach (var line in lines.Skip(1).Where(l => !l.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase) && !l.StartsWith("Connection:", StringComparison.OrdinalIgnoreCase)))
                forwarded.Append(line).Append("\r\n");
            forwarded.Append("Connection: close\r\n\r\n");
            await targetStream.WriteAsync(Encoding.ASCII.GetBytes(forwarded.ToString()), _stop.Token);
            await targetStream.CopyToAsync(client, _stop.Token);
        }
    }
    private async Task HandleSocksAsync(Stream client)
    {
        var greeting = new byte[2];
        await client.ReadExactlyAsync(greeting, _stop.Token);
        if (greeting[0] != 5) throw new IOException("Expected SOCKS5");
        var methods = new byte[greeting[1]];
        await client.ReadExactlyAsync(methods, _stop.Token);
        var method = (byte)(_username == null ? 0 : 2);
        if (!methods.Contains(method)) { await client.WriteAsync(new byte[] { 5, 255 }, _stop.Token); return; }
        await client.WriteAsync(new byte[] { 5, method }, _stop.Token);
        if (method == 2)
        {
            var auth = new byte[2];
            await client.ReadExactlyAsync(auth, _stop.Token);
            var username = new byte[auth[1]];
            await client.ReadExactlyAsync(username, _stop.Token);
            var size = new byte[1];
            await client.ReadExactlyAsync(size, _stop.Token);
            var password = new byte[size[0]];
            await client.ReadExactlyAsync(password, _stop.Token);
            var success = Encoding.UTF8.GetString(username) == _username && Encoding.UTF8.GetString(password) == _password;
            await client.WriteAsync(new byte[] { 1, (byte)(success ? 0 : 1) }, _stop.Token);
            if (!success) return;
            Interlocked.Increment(ref _authenticated);
        }
        var request = new byte[4];
        await client.ReadExactlyAsync(request, _stop.Token);
        if (request[0] != 5 || request[1] != 1) throw new IOException("Expected SOCKS CONNECT");
        var sizeBytes = new byte[1];
        var domain = request[3] == 3;
        if (domain) await client.ReadExactlyAsync(sizeBytes, _stop.Token);
        var address = new byte[domain ? sizeBytes[0] : request[3] == 1 ? 4 : 16];
        await client.ReadExactlyAsync(address, _stop.Token);
        var host = domain ? Encoding.ASCII.GetString(address) : new IPAddress(address).ToString();
        var portBytes = new byte[2];
        await client.ReadExactlyAsync(portBytes, _stop.Token);
        var port = portBytes[0] * 256 + portBytes[1];
        using var target = new TcpClient();
        var route = DestinationOverride?.Invoke(host, port) ?? (host, port);
        await target.ConnectAsync(route.Item1, route.Item2, _stop.Token);
        Interlocked.Increment(ref _tunnels);
        await using var targetStream = target.GetStream();
        await client.WriteAsync(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 0 }, _stop.Token);
        await TunnelAsync(client, targetStream, countHttpRequests: true);
    }
    private async Task TunnelAsync(Stream client, Stream target, bool countHttpRequests = false)
    {
        using var tunnel = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        var toTarget = countHttpRequests ? CopyRequestsAsync(client, target, tunnel.Token) : client.CopyToAsync(target, tunnel.Token);
        var toClient = target.CopyToAsync(client, tunnel.Token);
        await Task.WhenAny(toTarget, toClient);
        await tunnel.CancelAsync();
        try { await Task.WhenAll(toTarget, toClient); } catch (OperationCanceledException) { }
    }
    private async Task CopyRequestsAsync(Stream from, Stream to, CancellationToken token)
    {
        var buffer = new byte[16 * 1024];
        var header = new List<byte>();
        int count;
        while ((count = await from.ReadAsync(buffer, token)) != 0)
        {
            for (var i = 0; i < count; i++)
            {
                if (header.Count >= 64 * 1024) break;
                header.Add(buffer[i]);
                if (header.Count >= 4 && header[^4] == 13 && header[^3] == 10 && header[^2] == 13 && header[^1] == 10)
                {
                    if (header.Count >= 4 && header[0] == 'G' && header[1] == 'E' && header[2] == 'T' && header[3] == ' ')
                        Interlocked.Increment(ref _requests);
                    header.Clear();
                }
            }
            await to.WriteAsync(buffer.AsMemory(0, count), token);
        }
    }
    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _accept;
        await Task.WhenAll(_connections);
        Certificate.Dispose();
        _stop.Dispose();
    }
}

internal static class TestCertificates
{
    public static X509Certificate2 Create()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost"); names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null);
    }
}
