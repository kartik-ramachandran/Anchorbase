using System.Net;
using System.Net.Sockets;
using Anchorbase.Api.Infrastructure;

namespace Anchorbase.Api.A2a;

/// <summary>
/// Checks an address the server is asked to call (a webhook, a remote agent). Unless the deployment
/// allows it, private and loopback addresses are refused, so a key holder cannot use Anchorbase to
/// reach services inside its own network.
/// </summary>
public static class NetworkGuard
{
    public static async Task<Uri> CheckAsync(string url, AnchorOptions options, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new ApiError(422, "invalid", "The address must be an absolute http or https URL.");

        if (options.AllowPrivateNetworkTargets) return uri;

        if (uri.Scheme != "https")
            throw new ApiError(422, "invalid", "Use an https address.");

        IPAddress[] addresses;
        try
        {
            addresses = IPAddress.TryParse(uri.Host, out var literal)
                ? [literal]
                : await Dns.GetHostAddressesAsync(uri.Host, ct);
        }
        catch (SocketException)
        {
            throw new ApiError(422, "invalid", $"Cannot resolve '{uri.Host}'.");
        }

        if (addresses.Length == 0 || addresses.Any(IsPrivate))
            throw new ApiError(422, "invalid", $"'{uri.Host}' points at a private or local network address, which this deployment does not call.");

        return uri;
    }

    public static bool IsPrivate(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return true;

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 10
                   || b[0] == 0
                   || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                   || (b[0] == 192 && b[1] == 168)
                   || (b[0] == 169 && b[1] == 254)
                   || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);
        }

        return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal || ip.Equals(IPAddress.IPv6None);
    }
}
