using System.Net;
using System.Net.Sockets;

namespace RadioPit.Core.Security;

/// <summary>
/// docs ch. 5 "Security: the URL is untrusted": allow only http/https, refuse loopback,
/// RFC 1918, link-local, CGNAT, IPv6 ULA — for the URL and every redirect it follows.
/// </summary>
public static class UrlGuard
{
    public static bool IsAllowedScheme(Uri uri) =>
        uri.IsAbsoluteUri && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    public static bool TryParse(string? url, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u)) return false;
        if (!IsAllowedScheme(u) || string.IsNullOrEmpty(u.Host)) return false;
        uri = u;
        return true;
    }

    public static bool IsPublic(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return !(b[0] == 0                                   // 0.0.0.0/8
                  || b[0] == 10                                  // 10/8
                  || b[0] == 127                                 // loopback
                  || (b[0] == 169 && b[1] == 254)                // link-local
                  || (b[0] == 172 && (b[1] & 0xF0) == 16)        // 172.16/12
                  || (b[0] == 192 && b[1] == 168)                // 192.168/16
                  || (b[0] == 100 && (b[1] & 0xC0) == 64)        // CGNAT 100.64/10
                  || (b[0] == 192 && b[1] == 0 && b[2] == 0)     // 192.0.0/24 IETF
                  || (b[0] == 198 && (b[1] & 0xFE) == 18)        // 198.18/15 benchmarking
                  || b[0] >= 224);                               // multicast + reserved + broadcast
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.IPv6None) || ip.Equals(IPAddress.IPv6Any)) return false;
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast) return false;
            var b = ip.GetAddressBytes();
            if ((b[0] & 0xFE) == 0xFC) return false;              // ULA fc00::/7
            // NAT64 64:ff9b::/96 and 6to4 2002::/16 embed IPv4 — check the embedded address
            if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b)
                return IsPublic(new IPAddress(b[12..16]));
            if (b[0] == 0x20 && b[1] == 0x02)
                return IsPublic(new IPAddress(b[2..6]));
            return true;
        }
        return false;
    }


    /// <summary>Scheme and literal-address check only — no DNS, no network. For proxy mode, where the proxy does the rest.</summary>
    public static string? CheckLiteral(Uri uri)
    {
        if (!IsAllowedScheme(uri)) return "Only http and https addresses can be played.";
        if (uri.IsLoopback) return "Local addresses are not allowed.";
        if (IPAddress.TryParse(uri.IdnHost.Trim('[', ']'), out var literal) && !IsPublic(literal))
            return "This address points into a local or private network and was blocked.";
        return null;
    }
    /// <summary>Scheme check plus DNS resolution: every address the host resolves to must be public.</summary>
    public static async Task<string?> CheckAsync(Uri uri, CancellationToken ct = default)
    {
        if (!IsAllowedScheme(uri)) return "Only http and https addresses can be played.";
        if (uri.IsLoopback) return "Local addresses are not allowed.";
        IPAddress[] addrs;
        if (IPAddress.TryParse(uri.IdnHost.Trim('[', ']'), out var literal)) addrs = [literal];
        else
        {
            try { addrs = await Dns.GetHostAddressesAsync(uri.IdnHost, ct).ConfigureAwait(false); }
            catch (SocketException) { return "The station's server name could not be found."; }
        }
        if (addrs.Length == 0) return "The station's server name could not be found.";
        return addrs.All(IsPublic) ? null : "This address points into a local or private network and was blocked.";
    }
}

public sealed class BlockedUrlException(string message) : Exception(message);
