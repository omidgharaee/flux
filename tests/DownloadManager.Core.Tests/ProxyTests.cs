using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using DownloadManager.Core;

internal static class ProxyTests
{
    public static async Task RunAsync(string root, string fileUrl, string slowUrl, string httpsUrl,
        byte[] expected, X509Certificate2 originCertificate, Func<string, Func<Task>, Task> test)
    {
        foreach (var protocol in Enum.GetValues<ProxyProtocol>())
        {
            await test($"{protocol} proxy forwards every segment with exact file contents", async () =>
            {
                await using var proxy = new LocalTestProxy(protocol);
                await using var engine = new DownloadEngine(Options(protocol.ToString(), proxy.Certificate));
                await engine.InitializeAsync();
                await engine.UpdateSettingsAsync(engine.Settings with { Proxy = proxy.Settings });
                var id = await engine.AddAsync(new(fileUrl, Connections: 4));
                CheckHash(await Finish(engine, id));
                Assert(proxy.Requests >= 5, "Probe or segments bypassed the proxy");
            });
        }
        await test("HTTP proxy CONNECT tunnels HTTPS downloads", async () =>
        {
            await using var proxy = new LocalTestProxy(ProxyProtocol.Http);
            await using var engine = new DownloadEngine(Options("connect", originCertificate));
            await engine.InitializeAsync();
            await engine.UpdateSettingsAsync(engine.Settings with { Proxy = proxy.Settings });
            var id = await engine.AddAsync(new(httpsUrl, Connections: 4));
            CheckHash(await Finish(engine, id));
            Assert(proxy.Tunnels >= 1, "No CONNECT tunnel was established");
        });
        foreach (var protocol in new[] { ProxyProtocol.Http, ProxyProtocol.Https, ProxyProtocol.Socks5 })
        {
            await test($"{protocol} proxy authentication works", async () =>
            {
                await using var proxy = new LocalTestProxy(protocol, "fixture-user", "fixture-password");
                await using var engine = new DownloadEngine(Options("auth-" + protocol, proxy.Certificate));
                await engine.InitializeAsync();
                await engine.UpdateSettingsAsync(engine.Settings with { Proxy = proxy.Settings });
                CheckHash(await Finish(engine, await engine.AddAsync(new(fileUrl, Connections: 4))));
                Assert(proxy.Authenticated >= 1, "Proxy credentials were not used");
            });
        }
        await test("System proxy mode uses the process default proxy", async () =>
        {
            var previous = HttpClient.DefaultProxy;
            await using var proxy = new LocalTestProxy(ProxyProtocol.Http);
            try
            {
                HttpClient.DefaultProxy = new WebProxy($"http://127.0.0.1:{proxy.Port}");
                await using var engine = new DownloadEngine(Options("system"));
                await engine.InitializeAsync();
                await engine.UpdateSettingsAsync(engine.Settings with { Proxy = new() { Mode = ProxyMode.System } });
                CheckHash(await Finish(engine, await engine.AddAsync(new(fileUrl, Connections: 4))));
                Assert(proxy.Requests >= 5, "System mode ignored the default proxy");
            }
            finally { HttpClient.DefaultProxy = previous; }
        });
        await test("Default direct mode bypasses an enabled system proxy", async () =>
        {
            var previous = HttpClient.DefaultProxy;
            await using var proxy = new LocalTestProxy(ProxyProtocol.Http);
            try
            {
                HttpClient.DefaultProxy = new WebProxy($"http://127.0.0.1:{proxy.Port}");
                await using var engine = new DownloadEngine(Options("direct"));
                await engine.InitializeAsync();
                Assert(engine.Settings.Proxy.Mode == ProxyMode.Direct, "Default mode is not direct");
                CheckHash(await Finish(engine, await engine.AddAsync(new(fileUrl, Connections: 4))));
                Assert(proxy.Requests == 0, "Direct mode leaked a request to the proxy");
            }
            finally { HttpClient.DefaultProxy = previous; }
        });
        await test("Changing proxy preserves active transfers and routes resumed/new work through the new proxy", async () =>
        {
            await using var first = new LocalTestProxy(ProxyProtocol.Http);
            await using var second = new LocalTestProxy(ProxyProtocol.Socks5);
            await using var engine = new DownloadEngine(Options("switch"));
            await engine.InitializeAsync();
            await engine.UpdateSettingsAsync(engine.Settings with { Proxy = first.Settings });
            var a = await engine.AddAsync(new(slowUrl, "old-route.bin", 4));
            await WaitFor(engine, a, d => d.DownloadedBytes > 100_000 && d.Status == DownloadStatus.Downloading);
            await engine.UpdateSettingsAsync(engine.Settings with { Proxy = second.Settings });
            var b = await engine.AddAsync(new(fileUrl, "new-route.bin", 4));
            CheckHash(await Finish(engine, a));
            CheckHash(await Finish(engine, b));
            Assert(first.Requests >= 5 && second.Requests >= 5, "Configuration switch lost a proxy route");
            // The old client is retired now. A later resume must acquire the current client.
            await engine.UpdateSettingsAsync(engine.Settings with { Proxy = first.Settings });
            var c = await engine.AddAsync(new(slowUrl, "resume-route.bin", 4));
            await WaitFor(engine, c, d => d.DownloadedBytes > 100_000);
            await engine.PauseAsync(c);
            await engine.UpdateSettingsAsync(engine.Settings with { Proxy = second.Settings });
            var before = second.Requests;
            await engine.ResumeAsync(c);
            CheckHash(await Finish(engine, c));
            Assert(second.Requests > before, "Resume reused the old proxy");
        });
        await test("Proxy settings survive restart; passwords never appear in SQLite", async () =>
        {
            var options = Options("proxy-persistence");
            var passwords = new TestPasswordStore();
            await using var proxy = new LocalTestProxy(ProxyProtocol.Http, "stored-user", "DO-NOT-WRITE-THIS-SECRET");
            await using (var engine = new DownloadEngine(options, passwords))
            {
                await engine.InitializeAsync();
                await engine.UpdateSettingsAsync(engine.Settings with { Proxy = proxy.Settings });
            }
            var db = await File.ReadAllBytesAsync(Path.Combine(options.StateDirectory, "downloads.db"));
            Assert(!System.Text.Encoding.UTF8.GetString(db).Contains(proxy.Settings.Password), "Password leaked to metadata");
            await using var restored = new DownloadEngine(options, passwords);
            await restored.InitializeAsync();
            Assert(restored.Settings.Proxy == proxy.Settings, "Proxy configuration was not restored");
            CheckHash(await Finish(restored, await restored.AddAsync(new(fileUrl, Connections: 4))));
            await restored.UpdateSettingsAsync(restored.Settings with { Proxy = restored.Settings.Proxy with { Password = "" } });
            Assert(passwords.Values.All(v => v.Length == 0), "Clearing the password did not clear the credential store");
        });
        await test("Bad proxy credentials fail visibly without falling back to direct access", async () =>
        {
            await using var proxy = new LocalTestProxy(ProxyProtocol.Http, "user", "right-password");
            await using var engine = new DownloadEngine(Options("auth-failure"));
            await engine.InitializeAsync();
            await engine.UpdateSettingsAsync(engine.Settings with { Proxy = proxy.Settings with { Password = "wrong-password" } });
            var id = await engine.AddAsync(new(fileUrl));
            var failed = await WaitFor(engine, id, j => j.Status == DownloadStatus.Failed);
            Assert(failed.Error?.Contains("407") == true && !File.Exists(failed.DestinationPath), "Proxy failure was hidden or bypassed");
        });
        await test("HTTPS proxy certificates are verified by default", async () =>
        {
            await using var proxy = new LocalTestProxy(ProxyProtocol.Https);
            await using var engine = new DownloadEngine(Options("untrusted-tls"));
            await engine.InitializeAsync();
            await engine.UpdateSettingsAsync(engine.Settings with { Proxy = proxy.Settings });
            var id = await engine.AddAsync(new(fileUrl));
            var failed = await WaitFor(engine, id, j => j.Status == DownloadStatus.Failed);
            Assert(!File.Exists(failed.DestinationPath) && proxy.Requests == 0, "Untrusted HTTPS proxy was accepted");
        });
        await test("Proxy validation rejects malformed endpoints without changing active settings", async () =>
        {
            await using var engine = new DownloadEngine(Options("proxy-validation"));
            await engine.InitializeAsync();
            var previous = engine.Settings;
            ProxySettings[] invalid =
            [
                new() { Mode = ProxyMode.Manual, Host = "http://127.0.0.1:8080" },
                new() { Mode = ProxyMode.Manual, Host = "127.0.0.1", Port = 0 },
                new() { Mode = ProxyMode.Manual, Host = "127.0.0.1", Port = 65536 },
                new() { Mode = ProxyMode.Manual, Host = "user:pass@proxy.example.com" },
                new() { Mode = ProxyMode.Manual, Host = "127.0.0.1", Password = "password-without-user" },
                new() { Mode = (ProxyMode)99 }
            ];
            foreach (var proxy in invalid)
            {
                var rejected = false;
                try { await engine.UpdateSettingsAsync(previous with { Proxy = proxy }); } catch (ArgumentException) { rejected = true; }
                Assert(rejected && engine.Settings == previous, "Invalid proxy settings were applied");
            }
            new ProxySettings { Mode = ProxyMode.Manual, Host = "[::1]", Protocol = ProxyProtocol.Socks5, Port = 1080 }.Validate();
        });

        EngineOptions Options(string name, X509Certificate2? certificate = null) => new(Path.Combine(root, "proxy-" + name, "state"), Path.Combine(root, "proxy-" + name, "files"))
        {
            MinimumSegmentSize = 128 * 1024, RetryCount = 0,
            HeaderTimeout = TimeSpan.FromSeconds(5), IdleTimeout = TimeSpan.FromSeconds(5),
            // Only this test-only friend assembly pins its own in-memory fixture certificates.
            ConfigureHttpHandler = certificate == null ? null : handler => handler.SslOptions.RemoteCertificateValidationCallback =
                (_, candidate, _, _) => candidate?.GetCertHashString() == certificate.GetCertHashString()
        };
        void CheckHash(DownloadSnapshot job) => Assert(SHA256.HashData(File.ReadAllBytes(job.DestinationPath)).SequenceEqual(SHA256.HashData(expected)), "Proxied download SHA-256 mismatch");
    }
    private static void Assert(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static Task<DownloadSnapshot> Finish(DownloadEngine engine, Guid id) => WaitFor(engine, id, d => d.Status == DownloadStatus.Completed);
    private static async Task<DownloadSnapshot> WaitFor(DownloadEngine engine, Guid id, Func<DownloadSnapshot, bool> predicate)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            var job = engine.GetDownloads().Single(d => d.Id == id);
            if (predicate(job)) return job;
            if (job.Status == DownloadStatus.Failed) throw new Exception(job.Error);
            await Task.Delay(20);
        }
        throw new TimeoutException("Proxied download did not reach the expected state.");
    }
    private sealed class TestPasswordStore : IProxyPasswordStore
    {
        private readonly ConcurrentDictionary<string, string> _values = [];
        public IEnumerable<string> Values => _values.Values;
        public Task<string?> GetAsync(string key) => Task.FromResult(_values.GetValueOrDefault(key));
        public Task SetAsync(string key, string password) { _values[key] = password; return Task.CompletedTask; }
    }
}
