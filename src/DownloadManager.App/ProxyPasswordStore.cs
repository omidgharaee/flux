using DownloadManager.Core;

namespace DownloadManager.App;

public sealed class ProxyPasswordStore : IProxyPasswordStore
{
    public Task<string?> GetAsync(string key) => SecureStorage.Default.GetAsync("flux.proxy." + key);
    public Task SetAsync(string key, string password)
    {
        if (!string.IsNullOrEmpty(password)) return SecureStorage.Default.SetAsync("flux.proxy." + key, password);
        SecureStorage.Default.Remove("flux.proxy." + key);
        return Task.CompletedTask;
    }
}
