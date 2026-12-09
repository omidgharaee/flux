namespace DownloadManager.App.Localization;
public sealed class UiText
{
    private static readonly System.Resources.ResourceManager Resources = new(typeof(UiText));
    public static string Get(string key) => Resources.GetString(key,
        DownloadManager.Core.Localization.Messages.Culture) ?? key;
    public string this[string key] => Get(key);
}
