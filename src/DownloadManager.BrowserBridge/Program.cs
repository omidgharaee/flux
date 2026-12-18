using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DownloadManager.Core;
using Microsoft.Win32;

// Chrome/Edge native messaging uses a 4-byte little-endian size and UTF-8 JSON on stdin/stdout.
const int MaxBridgeMessageBytes = 524_288;
var input = Console.OpenStandardInput();
var output = Console.OpenStandardOutput();
var response = "{\"accepted\":false}";
try
{
    var header = new byte[4];
    await input.ReadExactlyAsync(header);
    var length = BinaryPrimitives.ReadInt32LittleEndian(header);
    if (length is < 1 or > MaxBridgeMessageBytes) throw new InvalidDataException();
    var body = new byte[length];
    await input.ReadExactlyAsync(body);

    using var payload = JsonDocument.Parse(body);
    var root = payload.RootElement;
    var action = root.TryGetProperty("action", out var actEl) && actEl.ValueKind == JsonValueKind.String
        ? actEl.GetString()?.Trim() ?? "download"
        : "download";
    var isProbe = action.Equals("probeMedia", StringComparison.OrdinalIgnoreCase);
    var isMediaOpen = action.Equals("openMedia", StringComparison.OrdinalIgnoreCase);

    static string? OptionalString(JsonElement obj, string prop, int maxLen = 8192)
    {
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.String) return null;
        var val = el.GetString();
        return string.IsNullOrWhiteSpace(val) ? null : val.Length <= maxLen ? val : val[..maxLen];
    }
    static bool IsValidHttp(string? candidate, int maxLen = 8192) =>
        candidate != null && candidate.Length <= maxLen &&
        Uri.TryCreate(candidate.Trim(), UriKind.Absolute, out var u) &&
        u.Scheme is "http" or "https" && string.IsNullOrEmpty(u.UserInfo);

    var isBatch = action == "openBatch";
    string[]? links = null;
    if (isBatch)
    {
        var array = root.GetProperty("links");
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() is < 1 or > 500) throw new InvalidDataException();
        links = array.EnumerateArray().Select(x => x.GetString() ?? "").Distinct(StringComparer.Ordinal).ToArray();
        if (links.Any(link => !IsValidHttp(link))) throw new InvalidDataException();
    }
    var url = links?.First() ?? OptionalString(root, "url");
    var pageUrl = OptionalString(root, "pageUrl");
    if (!IsValidHttp(url))
    {
        if (isProbe && IsValidHttp(pageUrl)) url = pageUrl;
        else throw new InvalidDataException();
    }
    var fileName = OptionalString(root, "filename", 512);
    var referrer = OptionalString(root, "referrer", 4096);
    var title = OptionalString(root, "title", 512);
    var mediaChoice = OptionalString(root, "mediaChoice", 64);

    List<MediaCandidate>? candidates = null;
    if (isProbe && root.TryGetProperty("candidates", out var candEl) && candEl.ValueKind == JsonValueKind.Array)
    {
        candidates = [];
        foreach (var item in candEl.EnumerateArray())
        {
            if (candidates.Count >= 16 || item.ValueKind != JsonValueKind.Object) continue;
            var candUrl = OptionalString(item, "url", 4096);
            if (!IsValidHttp(candUrl, 4096)) continue;
            var candLabel = OptionalString(item, "label", 128);
            var candMime = OptionalString(item, "mimeType", 128);
            int? candHeight = item.TryGetProperty("height", out var hEl) && hEl.ValueKind == JsonValueKind.Number && hEl.TryGetInt32(out var hVal) && hVal is > 0 and <= 16384 ? hVal : null;
            candidates.Add(new(candUrl!, candLabel, candHeight, candMime));
        }
    }

    YouTubeSeed? seed = null;
    if (isProbe && root.TryGetProperty("seed", out var seedEl) && seedEl.ValueKind == JsonValueKind.Object)
    {
        var videoId = OptionalString(seedEl, "videoId", 32);
        if (videoId != null && System.Text.RegularExpressions.Regex.IsMatch(videoId, "^[A-Za-z0-9_-]{11}$"))
        {
            static List<YouTubeSeedFormat>? ReadSeedFormats(JsonElement parent, string propName)
            {
                if (!parent.TryGetProperty(propName, out var arr) || arr.ValueKind != JsonValueKind.Array) return null;
                var list = new List<YouTubeSeedFormat>();
                foreach (var f in arr.EnumerateArray())
                {
                    if (list.Count >= 64 || f.ValueKind != JsonValueKind.Object) continue;
                    var itag = f.TryGetProperty("itag", out var itEl) && itEl.ValueKind == JsonValueKind.Number && itEl.TryGetInt32(out var itVal) ? itVal : 0;
                    var fUrl = OptionalString(f, "url", 8192);
                    if (fUrl != null && !IsValidHttp(fUrl, 8192)) fUrl = null;
                    var sigCipher = OptionalString(f, "signatureCipher", 8192);
                    var cipher = OptionalString(f, "cipher", 8192);
                    if (fUrl == null && sigCipher == null && cipher == null) continue;
                    int? h = f.TryGetProperty("height", out var hE) && hE.ValueKind == JsonValueKind.Number && hE.TryGetInt32(out var hV) ? hV : null;
                    long? br = f.TryGetProperty("bitrate", out var bE) && bE.ValueKind == JsonValueKind.Number && bE.TryGetInt64(out var bV) ? bV : null;
                    int? ch = f.TryGetProperty("audioChannels", out var cE) && cE.ValueKind == JsonValueKind.Number && cE.TryGetInt32(out var cV) ? cV : null;
                    var lenStr = f.TryGetProperty("contentLength", out var lE) ? (lE.ValueKind == JsonValueKind.String ? OptionalString(f, "contentLength", 32) : lE.ValueKind == JsonValueKind.Number ? lE.ToString() : null) : null;
                    var modStr = f.TryGetProperty("lastModified", out var mE) ? (mE.ValueKind == JsonValueKind.String ? OptionalString(f, "lastModified", 32) : mE.ValueKind == JsonValueKind.Number ? mE.ToString() : null) : null;
                    list.Add(new(itag, OptionalString(f, "mimeType", 128), fUrl, sigCipher, cipher, h, br, lenStr, modStr, ch, OptionalString(f, "audioQuality", 64)));
                }
                return list.Count > 0 ? list : null;
            }
            var hlsUrl = OptionalString(seedEl, "hlsManifestUrl", 8192);
            if (hlsUrl != null && !IsValidHttp(hlsUrl, 8192)) hlsUrl = null;
            seed = new(
                videoId,
                OptionalString(seedEl, "title", 256),
                OptionalString(seedEl, "status", 64),
                OptionalString(seedEl, "jsUrl", 512),
                hlsUrl,
                ReadSeedFormats(seedEl, "formats"),
                ReadSeedFormats(seedEl, "adaptiveFormats"));
        }
    }

    MediaDetails? mediaDetails = null;
    if (isMediaOpen && root.TryGetProperty("choices", out var choicesEl) && choicesEl.ValueKind == JsonValueKind.Array)
    {
        var choices = new List<MediaChoice>();
        foreach (var item in choicesEl.EnumerateArray())
        {
            if (choices.Count >= 24 || item.ValueKind != JsonValueKind.Object) continue;
            var cId = OptionalString(item, "id", 64);
            var cLabel = OptionalString(item, "label", 256);
            if (cId == null || cLabel == null) continue;
            long? cSize = item.TryGetProperty("size", out var sEl) && sEl.ValueKind == JsonValueKind.Number && sEl.TryGetInt64(out var sVal) && sVal >= 0 ? sVal : null;
            var cUrl = OptionalString(item, "url", 8192);
            if (cUrl != null && !IsValidHttp(cUrl)) cUrl = null;
            var cExt = OptionalString(item, "fileExtension", 16);
            choices.Add(new(cId, cLabel, cSize, cUrl, cExt));
        }
        if (choices.Count > 0)
            mediaDetails = new(OptionalString(root, "mediaTitle", 512) ?? title ?? fileName ?? "", choices);
    }

    var pipeName = args.Length == 2 && args[0] == "--test-pipe" ? args[1] :
        "flux-download-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Environment.UserDomainName + "\\" + Environment.UserName)))[..24];
    NamedPipeClientStream pipe = new(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    try
    {
        try { await pipe.ConnectAsync(500); }
        catch (TimeoutException)
        {
            pipe.Dispose();
            if (!isBatch && !isProbe && !isMediaOpen)
            {
                // Reject non-matching automatic downloads before starting the app, using only its committed SQLite setting.
                using var settingsKey = Registry.CurrentUser.OpenSubKey(@"Software\FluxDownloadManager");
                var stateDirectory = settingsKey?.GetValue("StateDirectory") as string;
                if (!string.IsNullOrEmpty(stateDirectory))
                {
                    var fileTypes = await BrowserFileTypes.ReadSavedAsync(stateDirectory);
                    if (fileTypes != null && !BrowserFileTypes.Matches(fileTypes, fileName, url)) throw new InvalidDataException();
                }
            }
            var app = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "DownloadManager.App.exe"));
            if (!File.Exists(app)) throw new FileNotFoundException();
            using var launchLock = new Mutex(false, @"Local\FluxBrowserLaunch_" + pipeName);
            if (launchLock.WaitOne(TimeSpan.FromSeconds(5)))
            {
                try
                {
                    var running = Process.GetProcessesByName("DownloadManager.App").Any(p =>
                    {
                        try { return string.Equals(p.MainModule?.FileName, app, StringComparison.OrdinalIgnoreCase); }
                        catch { return false; }
                        finally { p.Dispose(); }
                    });
                    if (!running) Process.Start(new ProcessStartInfo(app, "--browser-start") { UseShellExecute = true });
                }
                finally { launchLock.ReleaseMutex(); }
            }
            pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(20_000);
        }
        using var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, true);
        await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
        var pipeMessage = JsonSerializer.Serialize(new
        {
            Action = action,
            Links = links,
            Url = url,
            FileName = fileName,
            Referrer = referrer,
            MediaChoice = mediaChoice,
            MediaDetails = mediaDetails,
            PageUrl = pageUrl,
            Title = title,
            Candidates = candidates,
            Seed = seed
        });
        await writer.WriteLineAsync(pipeMessage);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(isProbe ? 35 : 100));
        var line = await reader.ReadLineAsync(timeout.Token);
        if (line != null && line.Length <= MaxBridgeMessageBytes)
        {
            using var result = JsonDocument.Parse(line);
            if (isProbe) response = line;
            else if (result.RootElement.TryGetProperty("accepted", out var accepted) && accepted.ValueKind == JsonValueKind.True)
                response = "{\"accepted\":true}";
        }
    }
    finally { await pipe.DisposeAsync(); }
}
catch (Exception ex) when (ex is IOException or InvalidDataException or TimeoutException or JsonException or ArgumentException or InvalidOperationException or KeyNotFoundException or OperationCanceledException or System.ComponentModel.Win32Exception)
{
    response = "{\"accepted\":false,\"ok\":false}";
}
var bytes = Encoding.UTF8.GetBytes(response);
var resultHeader = new byte[4];
BinaryPrimitives.WriteInt32LittleEndian(resultHeader, bytes.Length);
await output.WriteAsync(resultHeader);
await output.WriteAsync(bytes);
await output.FlushAsync();
