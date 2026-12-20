using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Rill.Core;

internal static class PublicNetwork
{
    private static readonly IPNetwork[] Special = new[]
    {
        "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16",
        "172.16.0.0/12", "192.0.0.0/24", "192.0.2.0/24", "192.88.99.0/24", "192.168.0.0/16",
        "198.18.0.0/15", "198.51.100.0/24", "203.0.113.0/24", "224.0.0.0/3", "168.63.129.16/32",
        "2001::/23", "2001:db8::/32", "2002::/16", "3fff::/20"
    }.Select(IPNetwork.Parse).ToArray();
    private static readonly IPNetwork Global6 = IPNetwork.Parse("2000::/3");
    internal static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily == AddressFamily.InterNetworkV6 &&
            (address.ScopeId != 0 || !Global6.Contains(address))) return false;
        return !Special.Any(net => net.Contains(address));
    }

    internal static bool PublicName(string host)
    {
        host = host.TrimEnd('.').ToLowerInvariant();
        return host.Contains('.') && !host.EndsWith(".localhost", StringComparison.Ordinal) &&
            !host.EndsWith(".local", StringComparison.Ordinal) && !host.EndsWith(".internal", StringComparison.Ordinal) &&
            !host.EndsWith(".lan", StringComparison.Ordinal) && !host.EndsWith(".home.arpa", StringComparison.Ordinal);
    }

    public static HttpClient Create() => new(new SocketsHttpHandler
    {
        UseCookies = false, AllowAutoRedirect = false, UseProxy = false, ConnectCallback = Connect,
        ConnectTimeout = TimeSpan.FromSeconds(15), PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        MaxConnectionsPerServer = 64
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private static async ValueTask<Stream> Connect(SocketsHttpConnectionContext context, CancellationToken token)
    {
        var endpoint = context.DnsEndPoint;
        IPAddress[] addresses;
        if (IPAddress.TryParse(endpoint.Host, out var literal)) addresses = [literal];
        else
        {
            if (!PublicName(endpoint.Host)) throw new InvalidDataException("Local hostnames are blocked.");
            addresses = await Dns.GetHostAddressesAsync(endpoint.Host, token);
        }
        var local = NetworkInterface.GetAllNetworkInterfaces()
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address.MapToIPv6()).ToHashSet();
        if (addresses.Length == 0 || addresses.Any(a => !IsPublic(a) || local.Contains(a.MapToIPv6())))
            throw new InvalidDataException("Local, private and reserved network destinations are blocked.");
        // Connect to the exact checked address. The handler still validates TLS for the requested name.
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, endpoint.Port), token);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException) { socket.Dispose(); }
            catch { socket.Dispose(); throw; }
        }
        throw new HttpRequestException("Could not connect to a public server.");
    }

    internal static Uri Redirect(Uri source, Uri? location, int hops)
    {
        if (hops >= 5 || location == null || !Uri.TryCreate(source, location, out var next) ||
            next.Scheme != Uri.UriSchemeHttps && source.Scheme == Uri.UriSchemeHttps ||
            next.Scheme == Uri.UriSchemeHttp && next.Authority != source.Authority)
            throw new InvalidDataException("Blocked an unsafe or excessive redirect.");
        return Files.ParseUrl(next.AbsoluteUri);
    }
}
