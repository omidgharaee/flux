using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace DownloadManager.Core;

public sealed record NetworkAdapterInfo(
    string Id,
    string Name,
    string Description,
    string Kind,
    string? IPv4Address,
    string? IPv6Address,
    int? IPv4Index,
    int? IPv6Index,
    bool IsPrimary,
    long SpeedBitsPerSecond)
{
    public string DisplayAddress => IPv4Address ?? IPv6Address ?? "";
}

internal sealed record NetworkBinding(
    IPAddress? IPv4,
    IPAddress? IPv6,
    int? IPv4Index,
    int? IPv6Index,
    bool AllowLoopback = false);

/// <summary>Discovers active internet-capable network interfaces and resolves socket bindings.</summary>
public static class NetworkAdapters
{
    private const uint PublicProbeV4 = 0x01010101; // 1.1.1.1 in network/little-endian symmetric byte order

    public static IReadOnlyList<NetworkAdapterInfo> GetAvailableAdapters()
    {
        var primaryIndex = GetPrimaryIPv4InterfaceIndex();
        var list = new List<NetworkAdapterInfo>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up ||
                ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;

            IPInterfaceProperties props;
            try { props = ni.GetIPProperties(); }
            catch (NetworkInformationException) { continue; }

            // Require a configured gateway (including 0.0.0.0 on TUN/VPN adapters) or cellular/PPP
            // so local-only virtual switches (Hyper-V vEthernet, WSL, Docker) are excluded.
            var hasGateway = props.GatewayAddresses.Count > 0 ||
                ni.NetworkInterfaceType is NetworkInterfaceType.Ppp or NetworkInterfaceType.Wwanpp or NetworkInterfaceType.Wwanpp2;
            if (!hasGateway) continue;

            var (ipv4, ipv6) = ExtractUnicastAddresses(props);
            if (ipv4 == null && ipv6 == null) continue;

            var ipv4Index = TryGetIPv4Index(props);
            var ipv6Index = TryGetIPv6Index(props);
            var isPrimary = primaryIndex is > 0 && ipv4Index == primaryIndex;

            list.Add(new NetworkAdapterInfo(
                ni.Id,
                ni.Name,
                ni.Description,
                ClassifyKind(ni),
                ipv4?.ToString(),
                ipv6?.ToString(),
                ipv4Index,
                ipv6Index,
                isPrimary,
                ni.Speed));
        }

        if (list.Count > 0 && !list.Any(a => a.IsPrimary))
        {
            var fallback = list
                .Select((a, idx) => (Adapter: a, Index: idx))
                .OrderByDescending(x => x.Adapter.IPv4Address != null)
                .ThenByDescending(x => x.Adapter.SpeedBitsPerSecond)
                .First();
            list[fallback.Index] = fallback.Adapter with { IsPrimary = true };
        }

        return list
            .OrderByDescending(a => a.IsPrimary)
            .ThenByDescending(a => a.IPv4Address != null)
            .ThenByDescending(a => a.SpeedBitsPerSecond)
            .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    internal static NetworkBinding? ResolveBinding(string interfaceId)
    {
        if (string.IsNullOrWhiteSpace(interfaceId)) return null;
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (!ni.Id.Equals(interfaceId, StringComparison.OrdinalIgnoreCase)) continue;
            if (ni.OperationalStatus != OperationalStatus.Up) return null;
            IPInterfaceProperties props;
            try { props = ni.GetIPProperties(); }
            catch (NetworkInformationException) { return null; }
            var (ipv4, ipv6) = ExtractUnicastAddresses(props);
            if (ipv4 == null && ipv6 == null) return null;
            return new NetworkBinding(ipv4, ipv6, TryGetIPv4Index(props), TryGetIPv6Index(props));
        }
        return null;
    }

    internal static bool IsAdapterUp(string interfaceId) => ResolveBinding(interfaceId) != null;

    internal static IReadOnlyList<string> NormalizeSelection(IEnumerable<string>? ids)
    {
        if (ids == null) return [];
        var normalized = ids
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(16)
            .ToArray();
        return normalized;
    }

    private static (IPAddress? IPv4, IPAddress? IPv6) ExtractUnicastAddresses(IPInterfaceProperties props)
    {
        IPAddress? ipv4 = null;
        IPAddress? ipv6 = null;
        foreach (var unicast in props.UnicastAddresses)
        {
            var addr = unicast.Address;
            if (addr.AddressFamily == AddressFamily.InterNetwork)
            {
                if (IPAddress.IsLoopback(addr) || IsApiPaV4(addr)) continue;
                ipv4 ??= addr;
            }
            else if (addr.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (IPAddress.IsLoopback(addr) || addr.IsIPv6LinkLocal || addr.IsIPv6SiteLocal || addr.IsIPv6Teredo) continue;
                ipv6 ??= addr;
            }
        }
        return (ipv4, ipv6);
    }

    private static bool IsApiPaV4(IPAddress addr)
    {
        var bytes = addr.GetAddressBytes();
        return bytes.Length == 4 && bytes[0] == 169 && bytes[1] == 254;
    }

    private static int? TryGetIPv4Index(IPInterfaceProperties props)
    {
        try { return props.GetIPv4Properties()?.Index; }
        catch (NetworkInformationException) { return null; }
    }

    private static int? TryGetIPv6Index(IPInterfaceProperties props)
    {
        try { return props.GetIPv6Properties()?.Index; }
        catch (NetworkInformationException) { return null; }
    }

    private static string ClassifyKind(NetworkInterface ni) => ni.NetworkInterfaceType switch
    {
        NetworkInterfaceType.Wireless80211 => "wifi",
        NetworkInterfaceType.Wwanpp or NetworkInterfaceType.Wwanpp2 => "cellular",
        NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp => "vpn",
        _ when ni.NetworkInterfaceType == (NetworkInterfaceType)53 => "vpn",
        _ => "ethernet"
    };

    private static int? GetPrimaryIPv4InterfaceIndex()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            return GetBestInterface(PublicProbeV4, out var index) == 0 && index > 0
                ? unchecked((int)index)
                : null;
        }
        catch { return null; }
    }

    [DllImport("iphlpapi.dll")]
    private static extern int GetBestInterface(uint destAddr, out uint bestIfIndex);
}
