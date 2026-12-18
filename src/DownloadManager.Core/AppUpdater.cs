using System.Globalization;
using System.Security.Cryptography;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using L = DownloadManager.Core.Localization.Messages;

namespace DownloadManager.Core;

public sealed record AppUpdateInfo(
    string CurrentVersion,
    string LatestVersion,
    string TagName,
    bool HasUpdate,
    string? DownloadUrl,
    string? AssetName,
    long? AssetSize,
    string? ReleaseNotes,
    string? ReleasePageUrl,
    DateTimeOffset CheckedAt,
    string? Sha256 = null);

public static class AppUpdater
{
    public const string DefaultRepository = "omidgharaee/flux";
    public const string DefaultCheckTime = "10:00";
    private const string DefaultApiBase = "https://api.github.com";

    public static bool TryNormalizeCheckTime(string? value, out string normalized)
    {
        normalized = DefaultCheckTime;
        if (string.IsNullOrWhiteSpace(value)) return false;
        if (!TimeOnly.TryParseExact(value.Trim(), ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            return false;
        normalized = parsed.ToString("HH:mm", CultureInfo.InvariantCulture);
        return true;
    }

    public static bool TryParseVersion(string? raw, out Version version)
    {
        version = new(0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.Trim();
        if (s.StartsWith("refs/tags/", StringComparison.OrdinalIgnoreCase))
            s = s["refs/tags/".Length..];
        s = s.TrimStart('v', 'V');
        var cut = s.IndexOfAny(['-', '+']);
        if (cut >= 0) s = s[..cut];
        if (!Regex.IsMatch(s, @"^\d+\.\d+(?:\.\d+)?(?:\.\d+)?$"))
            return false;
        if (!Version.TryParse(s, out var parsed)) return false;
        version = new Version(parsed.Major, parsed.Minor, Math.Max(0, parsed.Build));
        return true;
    }

    public static string NormalizeVersionLabel(string? raw) =>
        TryParseVersion(raw, out var v) ? $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}" : "1.0.0";

    public static async Task<AppUpdateInfo> CheckForUpdatesAsync(
        string currentVersion,
        HttpClient http,
        CancellationToken token = default,
        string? apiBaseUrl = null,
        string repository = DefaultRepository)
    {
        var currentNorm = NormalizeVersionLabel(currentVersion);
        _ = TryParseVersion(currentNorm, out var currentVer);
        var baseUrl = (string.IsNullOrWhiteSpace(apiBaseUrl) ? DefaultApiBase : apiBaseUrl).TrimEnd('/');

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(TimeSpan.FromSeconds(20));

        var (latestStatus, latestJson) = await FetchGitHubJsonAsync(http, $"{baseUrl}/repos/{repository}/releases/latest", cts.Token);
        var assetOrigin = Uri.TryCreate(baseUrl, UriKind.Absolute, out var api) && api.IsLoopback
            ? api.GetLeftPart(UriPartial.Authority) : "https://github.com";
        Release? release = null;
        if (latestStatus == HttpStatusCode.OK && !string.IsNullOrWhiteSpace(latestJson))
            release = ParseRelease(latestJson, assetOrigin, repository);
        else if (latestStatus != HttpStatusCode.NotFound)
            throw new HttpRequestException(L.Get("UpdateCheckFailed"));

        var (tagsStatus, tagsJson) = await FetchGitHubJsonAsync(http, $"{baseUrl}/repos/{repository}/tags?per_page=10", cts.Token);
        if (tagsStatus == HttpStatusCode.OK && !string.IsNullOrWhiteSpace(tagsJson))
        {
            var best = PickHighestVersionTag(tagsJson, release?.Tag);
            if (best != null && best != release?.Tag)
            {
                var (status, body) = await FetchGitHubJsonAsync(http,
                    $"{baseUrl}/repos/{repository}/releases/tags/{Uri.EscapeDataString(best)}", cts.Token);
                if (status == HttpStatusCode.OK && !string.IsNullOrWhiteSpace(body))
                {
                    var candidate = ParseRelease(body, assetOrigin, repository);
                    if (candidate?.Tag == best && (candidate.Url != null || release?.Url == null))
                        release = candidate;
                }
                else if (status == HttpStatusCode.NotFound && release?.Url == null)
                    release = new(best, null, null, null, null);
            }
        }
        else if (release == null) throw new HttpRequestException(L.Get("UpdateCheckFailed"));

        var tag = release?.Tag ?? "v" + currentNorm;
        _ = TryParseVersion(tag, out var latest);
        return new AppUpdateInfo(currentNorm, NormalizeVersionLabel(tag), tag, latest > currentVer,
            release?.Url, release?.Url == null ? null : Installer, release?.Size, release?.Notes,
            release == null ? $"https://github.com/{repository}/releases" : $"https://github.com/{repository}/releases/tag/{tag}",
            DateTimeOffset.UtcNow, release?.Hash);
    }

    private const string Installer = "Flux-Installer.exe";
    private sealed record Release(string Tag, string? Notes, string? Url, long? Size, string? Hash);

    private static bool Stable(string? tag) =>
        tag != null && Regex.IsMatch(tag, @"\A[vV]?[0-9]+\.[0-9]+(?:\.[0-9]+)?\z") && TryParseVersion(tag, out _);

    private static bool IsHash(string? hash) => hash is { Length: 64 } && hash.All(Uri.IsHexDigit);

    public static bool IsOfficialInstaller(AppUpdateInfo info) =>
        Stable(info.TagName) && IsHash(info.Sha256) && info.AssetName == Installer &&
        info.DownloadUrl == $"https://github.com/{DefaultRepository}/releases/download/{info.TagName}/{Installer}";

    public static async Task VerifyInstallerAsync(Stream file, string? sha256, CancellationToken token = default)
    {
        if (!IsHash(sha256) || !CryptographicOperations.FixedTimeEquals(
            await SHA256.HashDataAsync(file, token), Convert.FromHexString(sha256!)))
            throw new InvalidDataException(L.Get("UpdateIntegrityFailed"));
    }

    private static string? PickHighestVersionTag(string tagsJson, string? currentTag)
    {
        using var doc = JsonDocument.Parse(tagsJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return currentTag;

        Version? bestVer = TryParseVersion(currentTag, out var existingVer) ? existingVer : null;
        string? bestTag = currentTag;
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var candidateTag = item.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            if (!Stable(candidateTag) || !TryParseVersion(candidateTag, out var ver)) continue;
            if (bestVer == null || ver > bestVer)
            {
                bestVer = ver;
                bestTag = candidateTag;
            }
        }
        return bestTag;
    }

    private static Release? ParseRelease(string json, string origin, string repository)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        static string? Read(JsonElement item, string key) =>
            item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        var tag = Read(root, "tag_name");
        if (tag == null || !Stable(tag) ||
            root.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True ||
            root.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True)
            return null;

        var notes = Read(root, "body")?.Trim();
        var expected = $"{origin}/{repository}/releases/download/{tag}/{Installer}";
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                if (Read(asset, "name") != Installer || Read(asset, "browser_download_url") != expected) continue;
                var digest = Read(asset, "digest");
                if (digest == null || !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ||
                    !IsHash(digest[7..])) continue;
                long? size = asset.TryGetProperty("size", out var sz) && sz.ValueKind == JsonValueKind.Number &&
                    sz.TryGetInt64(out var length) ? length : null;
                return new(tag, notes, expected, size, digest[7..]);
            }
        }
        return new(tag, notes, null, null, null);
    }

    private static async Task<(HttpStatusCode Status, string? Body)> FetchGitHubJsonAsync(HttpClient http, string url, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, token);
        if (!response.IsSuccessStatusCode)
            return (response.StatusCode, null);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(token));
    }
}
