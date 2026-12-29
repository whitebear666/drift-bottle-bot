using System.Net;

namespace Application.Common;

public static class AdminListenerPolicy
{
    public static void ValidateAccessIps(IEnumerable<IPAddress> allowed, IEnumerable<IPAddress> proxies)
    {
        var addresses = allowed.Select(ip => ip.MapToIPv6()).ToArray();
        var trusted = proxies.Select(ip => ip.MapToIPv6()).ToHashSet();
        if (addresses.Length == 0 || addresses.Any(ip => (ip.IsIPv4MappedToIPv6 && IPAddress.IsLoopback(ip.MapToIPv4())) ||
                IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.Any.MapToIPv6()) || trusted.Contains(ip)))
            throw new InvalidOperationException("Production admin allowlist must contain client addresses, not loopback, wildcard or trusted proxy addresses.");
    }

    public static string Validate(string? urls, bool hasKestrelEndpoints, bool hasPortOverrides)
    {
        if (hasKestrelEndpoints || hasPortOverrides)
            throw new InvalidOperationException("Production admin API does not support alternate listener overrides.");

        var address = string.IsNullOrWhiteSpace(urls) ? "http://127.0.0.1:5080" : urls;
        if (address.Contains(';') || !Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttp || uri.UserInfo.Length != 0 || uri.Query.Length != 0 ||
            uri.Fragment.Length != 0 || uri.AbsolutePath != "/" || uri.IsDefaultPort ||
            !IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip) || !IPAddress.IsLoopback(ip))
            throw new InvalidOperationException("Production admin API must listen on a single explicit HTTP loopback address.");
        return address;
    }
}
