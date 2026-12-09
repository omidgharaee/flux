using System.Globalization;
using DownloadManager.Core;

namespace DownloadManager.App.Components.Shared;

public static class Display
{
    public static string Bytes(double? value)
    {
        if (value == null) return Localization.UiText.Get("Unknown");
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        var size = Math.Max(0, value.Value);
        var unit = 0;
        while (size >= 1024 && unit < units.Length - 1) { size /= 1024; unit++; }
        return size.ToString(unit == 0 ? "0" : "0.0", CultureInfo.InvariantCulture) + " " + units[unit];
    }
    public static string Time(TimeSpan? time) => time is not { } t ? "—" :
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes:00}:{t.Seconds:00}";
    public static string Status(DownloadStatus status) => status switch
    {
        DownloadStatus.Queued => Localization.UiText.Get("Queued"), DownloadStatus.Connecting => Localization.UiText.Get("Connecting"),
        DownloadStatus.Downloading => Localization.UiText.Get("Downloading"), DownloadStatus.Pausing => Localization.UiText.Get("Pausing"),
        DownloadStatus.Paused => Localization.UiText.Get("Paused"), DownloadStatus.Completed => Localization.UiText.Get("Completed"),
        DownloadStatus.Scheduled => Localization.UiText.Get("Scheduled"), DownloadStatus.Retrying => DownloadManager.Core.Localization.Messages.Get("Retrying"), DownloadStatus.ScheduleCancelled => DownloadManager.Core.Localization.Messages.Get("ScheduleCancelled"), _ => Localization.UiText.Get("NeedsAttention")
    };
    public static string FileCategory(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".zip" or ".rar" or ".7z" or ".gz" or ".tar" or ".bz2" or ".xz" or ".tgz" or ".iso" => "box",
        ".pdf" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".txt" or ".rtf" or ".odt" or ".ods" or ".odp" or ".csv" or ".epub" => "document",
        ".mp4" or ".mkv" or ".mov" or ".webm" or ".avi" or ".wmv" or ".m4v" or ".mpeg" or ".mpg" => "video",
        ".mp3" or ".flac" or ".wav" or ".ogg" or ".m4a" or ".aac" or ".opus" or ".wma" => "music",
        ".exe" or ".msi" or ".msix" or ".appx" or ".apk" or ".dmg" or ".deb" or ".rpm" => "program",
        ".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".svg" or ".webp" or ".tif" or ".tiff" => "image", _ => "other"
    };
    public static string FileIcon(string fileName) => FileCategory(fileName) switch { "document" or "program" or "other" => "file", var category => category };
    public static string Percent(double value) => value.ToString("0.0", CultureInfo.InvariantCulture);
}
