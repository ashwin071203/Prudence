using System.Net;
using System.Net.Sockets;

namespace Prudence.Connectors.Sdk;

public sealed class OutboundBlockedException(string message) : Exception(message);

/// <summary>
/// Network policy for connector traffic. Organizations can point the MCP and custom REST connectors at any URL,
/// so the server must not become a proxy into its own network (SSRF). The check runs at connect time, after DNS
/// resolution, which also defeats DNS-rebinding tricks.
/// </summary>
public sealed record OutboundPolicy
{
    /// <summary>Allow loopback, private (RFC 1918/4193), link-local and similar ranges. Development only by default.</summary>
    public bool AllowPrivateNetworks { get; init; }
    /// <summary>Allow plain http:// for user-supplied URLs. Development only by default.</summary>
    public bool AllowInsecureHttp { get; init; }

    /// <summary>Validates a user-supplied base URL and returns a normalized URI, or a reason it is not allowed.</summary>
    public (Uri? Uri, string? Error) ValidateUserUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return (null, "A URL is required.");
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)) return (null, "Enter an absolute URL, e.g. https://api.example.com.");
        if (uri.Scheme != Uri.UriSchemeHttps && !(AllowInsecureHttp && uri.Scheme == Uri.UriSchemeHttp))
            return (null, AllowInsecureHttp ? "Only http and https URLs are supported." : "Only https URLs are allowed.");
        if (!string.IsNullOrEmpty(uri.UserInfo)) return (null, "Put credentials in the credential fields, not in the URL.");
        if (!AllowPrivateNetworks && IPAddress.TryParse(uri.IdnHost.Trim('[', ']'), out var ip) && !IsPublic(ip))
            return (null, "Private, loopback and link-local addresses are not allowed on this deployment.");
        if (!AllowPrivateNetworks && uri.IdnHost.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return (null, "Private, loopback and link-local addresses are not allowed on this deployment.");
        return (uri, null);
    }

    public SocketsHttpHandler CreateHandler()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(10),
            AutomaticDecompression = DecompressionMethods.All,
        };
        if (AllowPrivateNetworks) return handler;

        handler.ConnectCallback = async (context, ct) =>
        {
            var host = context.DnsEndPoint.Host;
            var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, ct);
            var allowed = addresses.Where(IsPublic).ToArray();
            if (allowed.Length == 0)
                throw new OutboundBlockedException($"{host} resolves to a private or reserved address, which this deployment does not allow.");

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
        };
        return handler;
    }

    public static bool IsPublic(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.None)) return false;

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return !(b[0] == 10
                || b[0] == 0
                || b[0] == 127
                || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)   // carrier-grade NAT
                || (b[0] == 169 && b[1] == 254)                // link-local, cloud metadata
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 192 && b[1] == 0 && b[2] == 0)
                || (b[0] == 198 && (b[1] == 18 || b[1] == 19)) // benchmarking
                || b[0] >= 224);                               // multicast, reserved, broadcast
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || ip.IsIPv6UniqueLocal) return false;
            var b = ip.GetAddressBytes();
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8) return false; // documentation
            if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b) return false; // NAT64 may embed private v4
            return true;
        }
        return false;
    }
}
