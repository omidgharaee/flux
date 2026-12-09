using L = DownloadManager.Core.Localization.Messages;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DownloadManager.Core;

public enum ProxyMode { System, Direct, Manual }
public enum ProxyProtocol { Http, Https, Socks5 }

public sealed record ProxySettings
{
    public ProxyMode Mode { get; init; } = ProxyMode.Direct;
    public ProxyProtocol Protocol { get; init; } = ProxyProtocol.Http;
    public string Host { get; init; } = "";
    public int Port { get; init; } = 8080;
    public string Username { get; init; } = "";
    [JsonIgnore] public string Password { get; init; } = "";

    public void Validate()
    {
        if (!Enum.IsDefined(Mode) || !Enum.IsDefined(Protocol))
            throw new ArgumentException(L.Get("InvalidProxyMode"));
        if (Mode != ProxyMode.Manual) return;
        if (string.IsNullOrWhiteSpace(Host) || Uri.CheckHostName(Host.Trim().Trim('[', ']')) == UriHostNameType.Unknown)
            throw new ArgumentException(L.Get("InvalidProxyHost"));
        if (Port is < 1 or > 65535) throw new ArgumentException(L.Get("InvalidProxyPort"));
        if (string.IsNullOrEmpty(Username) && !string.IsNullOrEmpty(Password))
            throw new ArgumentException(L.Get("ProxyUsernameRequired"));
        if ((Username ?? "").Any(char.IsControl)) throw new ArgumentException(L.Get("InvalidProxyUsername"));
        if (Protocol == ProxyProtocol.Socks5 && (Encoding.UTF8.GetByteCount(Username ?? "") > 255 || Encoding.UTF8.GetByteCount(Password ?? "") > 255))
            throw new ArgumentException(L.Get("SocksCredentialsTooLong"));
    }

    internal ProxySettings Normalize() => this with { Host = (Host ?? "").Trim().Trim('[', ']'), Username = (Username ?? "").Trim(), Password = Password ?? "" };
    internal string PasswordKey => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        JsonSerializer.Serialize(new[] { Protocol.ToString(), Host.ToLowerInvariant(), Port.ToString(System.Globalization.CultureInfo.InvariantCulture), Username }))));

    internal IWebProxy? CreateProxy() => Mode == ProxyMode.Manual
        ? new WebProxy(new UriBuilder(Protocol.ToString().ToLowerInvariant(), Host, Port).Uri)
        {
            BypassProxyOnLocal = false,
            Credentials = string.IsNullOrEmpty(Username) ? null : new NetworkCredential(Username, Password)
        } : null;
}

/// <summary>Separates the password from the database. The MAUI host uses platform SecureStorage.</summary>
public interface IProxyPasswordStore
{
    Task<string?> GetAsync(string key);
    Task SetAsync(string key, string password);
}

internal sealed class MemoryProxyPasswordStore : IProxyPasswordStore
{
    private readonly Dictionary<string, string> _passwords = [];
    public Task<string?> GetAsync(string key) => Task.FromResult(_passwords.GetValueOrDefault(key));
    public Task SetAsync(string key, string password)
    {
        _passwords[key] = password;
        return Task.CompletedTask;
    }
}
