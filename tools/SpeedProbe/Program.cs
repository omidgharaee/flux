using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using DownloadManager.Core;
using Microsoft.Win32;

if (args.Length < 1 || !Uri.TryCreate(args[0], UriKind.Absolute, out var source)) throw new ArgumentException("Provide a public HTTP(S) download URL.");
var mode = args.ElementAtOrDefault(1) ?? "network";
using var http = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.None, MaxConnectionsPerServer = 64, UseCookies = false })
{ Timeout = Timeout.InfiniteTimeSpan };
http.DefaultRequestHeaders.UserAgent.ParseAdd("FluxDownloadManager/1.0");
http.DefaultRequestHeaders.AcceptEncoding.ParseAdd("identity");
using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
if (mode == "compare")
{
    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
    using var idm = Registry.CurrentUser.OpenSubKey(@"Software\DownloadManager") ?? throw new InvalidOperationException("IDM settings not found");
    var host = (string?)idm.GetValue("HttpsProxy");
    var port = Convert.ToInt32(idm.GetValue("HttpsPort"));
    if (host is not ("127.0.0.1" or "localhost") || port is < 1 or > 65535) throw new InvalidOperationException("IDM proxy is not a configured loopback HTTP proxy.");
    foreach (var route in args.ElementAtOrDefault(2) == "direct-only" ? new[] { "direct" } : new[] { "system", "idm-configured", "direct" })
    {
        using var handler = new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.None, MaxConnectionsPerServer = 64, UseCookies = false, UseProxy = route != "direct",
            Proxy = route == "idm-configured" ? new WebProxy(new UriBuilder("http", host, port).Uri) : null };
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("FluxDownloadManager/1.0");
        client.DefaultRequestHeaders.AcceptEncoding.ParseAdd("identity");
        using var interval = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        interval.CancelAfter(TimeSpan.FromSeconds(20));
        var clock = Stopwatch.StartNew();
        long bytes = 0;
        int responses = 0, errors = 0;
        var headers = new double[8];
        var tasks = Enumerable.Range(0, 8).Select(async i =>
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, source);
                var start = i * 8L * 1024 * 1024;
                request.Headers.Range = new(start, start + 2L * 1024 * 1024 - 1);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, interval.Token);
                if (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange?.From != start) throw new InvalidDataException();
                headers[i] = clock.Elapsed.TotalSeconds;
                Interlocked.Increment(ref responses);
                await using var stream = await response.Content.ReadAsStreamAsync(interval.Token);
                var buffer = new byte[256 * 1024];
                int read;
                while ((read = await stream.ReadAsync(buffer, interval.Token)) != 0) Interlocked.Add(ref bytes, read);
            }
            catch (OperationCanceledException) when (interval.IsCancellationRequested) { }
            catch (Exception) { Interlocked.Increment(ref errors); }
        }).ToArray();
        await Task.WhenAll(tasks);
        var elapsed = clock.Elapsed.TotalSeconds;
        var completedHeaders = headers.Where(x => x > 0).Order().ToArray();
        Console.WriteLine($"Route={route}; bytes={bytes}; elapsed={elapsed:F2}s; speed={bytes / 1048576d / elapsed:F2} MiB/s; response headers={responses}/8; failures={errors}; first/last header={(responses > 0 ? completedHeaders.First().ToString("F2") : "—")}/{(responses > 0 ? completedHeaders.Last().ToString("F2") : "—")}s");
    }
}
else if (mode == "network")
{
    using var probe = new HttpRequestMessage(HttpMethod.Get, source);
    probe.Headers.Range = new(0, 0);
    var clock = Stopwatch.StartNew();
    using var metadata = await http.SendAsync(probe, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
    metadata.EnsureSuccessStatusCode();
    var resolved = metadata.RequestMessage!.RequestUri!;
    var length = metadata.Content.Headers.ContentRange?.Length ?? throw new InvalidOperationException("Server does not support range requests.");
    Console.WriteLine($"Probe: {clock.Elapsed.TotalSeconds:F2}s; bytes={length}; redirected={source.Host != resolved.Host}; HTTP {metadata.Version}");
    // Alternate identical disjoint ranges; never print the signed redirect URL.
    foreach (var (name, target) in new[] { ("original URL", source), ("resolved URL", resolved) })
    {
        const int connections = 8;
        const int chunk = 2 * 1024 * 1024;
        var trial = Stopwatch.StartNew();
        var headers = new double[connections];
        var tasks = Enumerable.Range(0, connections).Select(async i =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, target);
            long start = i * (length / connections);
            request.Headers.Range = new(start, Math.Min(length - 1, start + chunk - 1));
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange?.From != start)
                throw new InvalidDataException("Range response was invalid.");
            headers[i] = trial.Elapsed.TotalSeconds;
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            await stream.CopyToAsync(Stream.Null, 256 * 1024, timeout.Token);
            return response.Content.Headers.ContentRange!.To!.Value - start + 1;
        }).ToArray();
        var sizes = await Task.WhenAll(tasks);
        Console.WriteLine($"{name}: {sizes.Sum() / 1048576d:F1} MiB in {trial.Elapsed.TotalSeconds:F2}s, {sizes.Sum() / 1048576d / trial.Elapsed.TotalSeconds:F2} MiB/s; headers min/median/max={headers.Min():F2}/{headers.Order().ElementAt(connections / 2):F2}/{headers.Max():F2}s");
    }
}
else if (mode == "engine")
{
    var connections = args.Length > 2 ? int.Parse(args[2]) : 8;
    var seconds = args.Length > 3 ? int.Parse(args[3]) : 35;
    var root = args.Length > 5 ? Path.GetFullPath(args[5]) : Path.Combine(Path.GetFullPath("artifacts"), "speed-bench", Guid.NewGuid().ToString("N"));
    var fileName = args.Length > 6 ? DownloadEngine.CleanFileName(args[6]) : "speed-probe.bin";
    await using var engine = new DownloadEngine(new(Path.Combine(root, "state"), Path.Combine(root, "files")));
    await engine.InitializeAsync();
    if (args.ElementAtOrDefault(4) == "direct")
        await engine.UpdateSettingsAsync(engine.Settings with { Proxy = engine.Settings.Proxy with { Mode = ProxyMode.Direct } });
    var watch = Stopwatch.StartNew();
    var id = await engine.AddAsync(new(source.ToString(), fileName, connections));
    DownloadSnapshot job;
    while (true)
    {
        await Task.Delay(1000);
        job = engine.GetDownloads().Single(d => d.Id == id);
        if ((int)watch.Elapsed.TotalSeconds % 5 == 0)
            Console.WriteLine($"{watch.Elapsed.TotalSeconds:F0}s: {job.Status}, {job.DownloadedBytes / 1048576d:F2} MiB, current {job.BytesPerSecond / 1048576d:F2} MiB/s, segments {job.Segments.Count}");
        if (job.Status is DownloadStatus.Completed or DownloadStatus.Failed || watch.Elapsed.TotalSeconds >= seconds) break;
    }
    if (job.Status is not (DownloadStatus.Completed or DownloadStatus.Failed))
    {
        await engine.PauseAsync(id);
        job = engine.GetDownloads().Single(d => d.Id == id);
    }
    Console.WriteLine($"Engine: route={args.ElementAtOrDefault(4) ?? "system"}; connections={connections}; status={job.Status}; bytes={job.DownloadedBytes}; elapsed={watch.Elapsed.TotalSeconds:F2}s; average={job.DownloadedBytes / 1048576d / watch.Elapsed.TotalSeconds:F2} MiB/s; error={(job.Error == null ? "none" : "download failed; detail omitted")}");
    if (job.Status == DownloadStatus.Failed) Environment.ExitCode = 1;
}
else throw new ArgumentException("Use network or engine mode.");
