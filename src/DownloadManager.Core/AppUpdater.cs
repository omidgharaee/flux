using System.Globalization;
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
    DateTimeOffset CheckedAt);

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
        string? tagName = null;
        string? assetUrl = null;
        string? assetName = null;
        long? assetSize = null;
        string? notes = null;
        string? releasePage = null;

        if (latestStatus == HttpStatusCode.OK && !string.IsNullOrWhiteSpace(latestJson))
            ParseReleaseJson(latestJson, out tagName, out notes, out releasePage, out assetName, out assetUrl, out assetSize);
        else if (latestStatus != HttpStatusCode.NotFound)
            throw new HttpRequestException(L.Get("UpdateCheckFailed"));

        var (tagsStatus, tagsJson) = await FetchGitHubJsonAsync(http, $"{baseUrl}/repos/{repository}/tags?per_page=10", cts.Token);
        if (tagsStatus == HttpStatusCode.OK && !string.IsNullOrWhiteSpace(tagsJson))
        {
            var bestTagName = PickHighestVersionTag(tagsJson, tagName);
            if (bestTagName != null && !string.Equals(bestTagName, tagName, StringComparison.OrdinalIgnoreCase))
            {
                tagName = bestTagName;
                assetUrl = null;
                assetName = null;
                assetSize = null;
                notes = null;
                releasePage = $"https://github.com/{repository}/releases/tag/{Uri.EscapeDataString(tagName)}";

                var (relStatus, relJson) = await FetchGitHubJsonAsync(
                    http,
                    $"{baseUrl}/repos/{repository}/releases/tags/{Uri.EscapeDataString(tagName)}",
                    cts.Token);
                if (relStatus == HttpStatusCode.OK && !string.IsNullOrWhiteSpace(relJson))
                    ParseReleaseJson(relJson, out _, out notes, out releasePage, out assetName, out assetUrl, out assetSize);
            }
        }
        else if (latestStatus == HttpStatusCode.NotFound)
        {
            throw new HttpRequestException(L.Get("UpdateCheckFailed"));
        }

        if (string.IsNullOrWhiteSpace(tagName) || !TryParseVersion(tagName, out var latestVer))
        {
            return new AppUpdateInfo(
                CurrentVersion: currentNorm,
                LatestVersion: currentNorm,
                TagName: "v" + currentNorm,
                HasUpdate: false,
                DownloadUrl: null,
                AssetName: null,
                AssetSize: null,
                ReleaseNotes: null,
                ReleasePageUrl: $"https://github.com/{repository}/releases",
                CheckedAt: DateTimeOffset.UtcNow);
        }

        var latestNorm = $"{latestVer.Major}.{latestVer.Minor}.{Math.Max(0, latestVer.Build)}";
        return new AppUpdateInfo(
            CurrentVersion: currentNorm,
            LatestVersion: latestNorm,
            TagName: tagName.Trim(),
            HasUpdate: latestVer > currentVer,
            DownloadUrl: assetUrl,
            AssetName: assetName,
            AssetSize: assetSize,
            ReleaseNotes: string.IsNullOrWhiteSpace(notes) ? null : notes,
            ReleasePageUrl: releasePage ?? $"https://github.com/{repository}/releases/tag/{Uri.EscapeDataString(tagName.Trim())}",
            CheckedAt: DateTimeOffset.UtcNow);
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
            if (!TryParseVersion(candidateTag, out var ver)) continue;
            if (bestVer == null || ver > bestVer)
            {
                bestVer = ver;
                bestTag = candidateTag;
            }
        }
        return bestTag;
    }

    private static void ParseReleaseJson(
        string json,
        out string? tagName,
        out string? notes,
        out string? releasePage,
        out string? assetName,
        out string? assetUrl,
        out long? assetSize)
    {
        tagName = null;
        notes = null;
        releasePage = null;
        assetName = null;
        assetUrl = null;
        assetSize = null;

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("tag_name", out var t) && t.ValueKind == JsonValueKind.String)
            tagName = t.GetString();
        if (root.TryGetProperty("body", out var b) && b.ValueKind == JsonValueKind.String)
            notes = b.GetString()?.Trim();
        if (root.TryGetProperty("html_url", out var h) && h.ValueKind == JsonValueKind.String)
            releasePage = h.GetString();

        if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            return;

        foreach (var asset in assets.EnumerateArray())
        {
            var name = asset.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            var url = asset.TryGetProperty("browser_download_url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
            long? size = asset.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var sv) ? sv : null;
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url)) continue;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) continue;

            if (name.Equals("Flux-Installer.exe", StringComparison.OrdinalIgnoreCase))
            {
                assetName = name;
                assetUrl = uri.AbsoluteUri;
                assetSize = size;
                return;
            }
            if (assetUrl == null && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                assetName = name;
                assetUrl = uri.AbsoluteUri;
                assetSize = size;
            }
        }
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
