using System.Text.RegularExpressions;
using DownloadManager.Core.Localization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace DownloadManager.Core;

/// <summary>Normalizes and matches the extension allowlist used for browser handoff.</summary>
public static class BrowserFileTypes
{
    public const string Default = "zip, rar, 7z, tar, gz, bz2, xz, iso, exe, msi, msix, appx, apk, dmg, deb, rpm, pdf, doc, docx, xls, xlsx, ppt, pptx, epub, txt, csv, jpg, jpeg, png, gif, webp, mp3, m4a, aac, wav, flac, ogg, opus, mp4, mkv, mov, avi, webm, m4v";
    private static readonly Regex Valid = new(@"\A[a-z0-9]+(?:\.[a-z0-9]+)*\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static string Normalize(string? input)
    {
        var values = (input ?? "").Split([',', ';', '\u060C', '\u061B', '\n', '\r', '\t', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => s.TrimStart('.').ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToArray();
        if (values.Length > 128 || values.Any(s => s.Length > 32 || !Valid.IsMatch(s)))
            throw new ArgumentException(Messages.Get("InvalidBrowserFileTypes"));
        return string.Join(", ", values);
    }

    public static bool Matches(string? configured, string? fileName, string? url)
    {
        var name = string.IsNullOrWhiteSpace(fileName) ? "" : fileName.Replace('\\', '/').Split('/').Last();
        if (!name.Contains('.') && Uri.TryCreate(url, UriKind.Absolute, out var uri))
            name = Uri.UnescapeDataString(uri.AbsolutePath.Split('/').Last());
        if (string.IsNullOrEmpty(name)) return false;
        return (configured ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(extension => name.EndsWith("." + extension, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Reads the last committed allowlist without starting or migrating the engine.</summary>
    public static async Task<string?> ReadSavedAsync(string stateDirectory)
    {
        try
        {
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(stateDirectory, "downloads.db"), Mode = SqliteOpenMode.ReadOnly,
                Cache = SqliteCacheMode.Private, DefaultTimeout = 2, Pooling = false
            }.ToString();
            await using var db = new DownloadDbContext(new DbContextOptionsBuilder<DownloadDbContext>().UseSqlite(connectionString).Options);
            return await db.Settings.AsNoTracking().Where(s => s.Id == 1).Select(s => s.BrowserFileTypes).SingleOrDefaultAsync();
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }
}
