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

    /// <summary>
    /// The handler for every outbound client that calls addresses people supply (webhooks, remote agents, functions'
    /// fetch, sign-in providers). Checking a name before the call is not enough: it can resolve to a public address for the
    /// check and a private one a moment later, or redirect there. So the address is checked again as the connection is
    /// made, on the very IP connected to, and redirects are never followed.
    /// </summary>
    public static SocketsHttpHandler Handler(AnchorOptions options) => new()
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectCallback = async (context, ct) =>
        {
            var host = context.DnsEndPoint.Host;
            var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, ct);
            var allowed = options.AllowPrivateNetworkTargets ? addresses : addresses.Where(a => !IsPrivate(a)).ToArray();
            if (allowed.Length == 0)
                throw new HttpRequestException($"'{host}' points at a private or local network address, which this deployment does not call.");

            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(allowed, context.DnsEndPoint.Port, ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        },
    };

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
                   || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)
                   || b[0] >= 224; // Multicast, reserved and broadcast.

        }

        return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal || ip.IsIPv6Multicast
               || ip.Equals(IPAddress.IPv6None) || ip.Equals(IPAddress.IPv6Any);
    }
}
