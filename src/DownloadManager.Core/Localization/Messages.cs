using System.Globalization;
using System.Resources;

namespace DownloadManager.Core.Localization;

/// <summary>Shared resource catalogue for the engine, Razor UI and native Windows menus.</summary>
public static class Messages
{
    private static readonly ResourceManager Resources = new(typeof(Messages));
    private static CultureInfo _culture = CultureInfo.GetCultureInfo("en");
    public static CultureInfo Culture => Volatile.Read(ref _culture);
    public static event Action? LanguageChanged;
    public static void SetLanguage(string language)
    {
        var culture = CultureInfo.GetCultureInfo(language == "en" ? "en" : "fa");
        if (Culture.Name == culture.Name) return;
        Volatile.Write(ref _culture, culture);
        LanguageChanged?.Invoke();
    }
    public static string Get(string key) => Resources.GetString(key, Culture) ?? key;
    public static string Format(string key, params object[] args) => string.Format(Culture, Get(key), args);

    // Existing history can contain messages saved before the user changed language.
    public static string TranslateSaved(string value)
    {
        foreach (var language in new[] { "fa", "en" })
        {
            var set = Resources.GetResourceSet(CultureInfo.GetCultureInfo(language), true, true);
            if (set == null) continue;
            foreach (System.Collections.DictionaryEntry item in set)
            {
                if (item.Value is not string text || text.Contains('{') || text.Length == 0) continue;
                if (value == text) return Get((string)item.Key);
                if (text.EndsWith(": ", StringComparison.Ordinal) && value.StartsWith(text, StringComparison.Ordinal))
                    return Get((string)item.Key) + TranslateSaved(value[text.Length..]);
            }
            var http = Resources.GetString("HttpError", CultureInfo.GetCultureInfo(language))!;
            var pattern = "^" + System.Text.RegularExpressions.Regex.Escape(http).Replace("\\{0}", "(?<code>[0-9]+)") + "$";
            var match = System.Text.RegularExpressions.Regex.Match(value, pattern);
            if (match.Success) return Format("HttpError", match.Groups["code"].Value);
        }
        return value;
    }
}
