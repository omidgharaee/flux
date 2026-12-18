using System.Text.RegularExpressions;

namespace DownloadManager.Core;

public static class BatchUrls
{
    public static IEnumerable<string> Extract(string text) =>
        Regex.Matches(text, @"https?://[^\s""'<>]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            .Select(match => match.Value)
            .Where(url => Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                uri.Scheme is "http" or "https" && string.IsNullOrEmpty(uri.UserInfo))
            .Distinct(StringComparer.Ordinal);
}
