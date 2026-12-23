using System.Net;
using System.Net.Sockets;

namespace FileSentry.Api.Infrastructure.Options;

internal sealed class TrustedProxyOptions
{
    private readonly HashSet<IPNetwork> _networks = [];

    public TrustedProxyOptions(IConfiguration configuration)
    {
        // The framework startup filter would run before our pipeline and trust all senders.
        if (string.Equals(configuration["ForwardedHeaders_Enabled"], "true", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Remove ASPNETCORE_FORWARDEDHEADERS_ENABLED=true and configure TrustedProxies instead.");
        }

        IConfigurationSection setting = configuration.GetSection("TrustedProxies");
        if (setting.GetChildren().Any())
        {
            throw new InvalidOperationException("TrustedProxies must be a comma-separated string.");
        }

        if (string.IsNullOrEmpty(setting.Value))
        {
            return;
        }

        foreach (string entry in setting.Value.Split(',', StringSplitOptions.TrimEntries))
        {
            int slash = entry.IndexOf('/');
            string addressPart = slash < 0 ? entry : entry[..slash];
            if (IPAddress.TryParse(addressPart, out IPAddress? parsed) && IsUnspecified(parsed))
            {
                throw new InvalidOperationException(
                    "TrustedProxies cannot contain 0.0.0.0 or ::, which would trust every sender. List the addresses of your proxies.");
            }

            IPAddress? address = ParseAddress(addressPart);
            if (address is null || address.IsIPv4MappedToIPv6)
            {
                throw new InvalidOperationException(
                    "TrustedProxies requires IPv4 or IPv6 addresses. Use dotted decimal for IPv4.");
            }

            bool ipv4 = address.AddressFamily == AddressFamily.InterNetwork;
            IPNetwork network;
            if (slash < 0)
            {
                network = new IPNetwork(address, ipv4 ? 32 : 128);
            }
            else if (!IPNetwork.TryParse(entry, out network)
                || network.PrefixLength < (ipv4 ? 24 : 64)
                || !network.BaseAddress.Equals(address))
            {
                throw new InvalidOperationException(
                    "TrustedProxies requires CIDR networks with no host bits and at least /24 (IPv4) or /64 (IPv6).");
            }

            if (!_networks.Add(network))
            {
                throw new InvalidOperationException("TrustedProxies contains a duplicate entry.");
            }
        }
    }

    public bool IsTrusted(IPAddress? peer)
    {
        if (peer is null || _networks.Count == 0)
        {
            return false;
        }

        IPAddress address = peer.IsIPv4MappedToIPv6 ? peer.MapToIPv4() : peer;
        return _networks.Any(network => network.Contains(address));
    }

    internal static IPAddress? ParseAddress(string value)
    {
        // IPAddress also accepts shorthand IPv4, bracketed endpoints and scope IDs.
        if (value.AsSpan().IndexOfAnyExcept("0123456789abcdefABCDEF.:") >= 0
            || !IPAddress.TryParse(value, out IPAddress? address)
            || (address.AddressFamily == AddressFamily.InterNetwork && address.ToString() != value)
            || IsUnspecified(address))
        {
            return null;
        }

        return address;
    }

    private static bool IsUnspecified(IPAddress address) =>
        address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)
        || (address.IsIPv4MappedToIPv6 && address.MapToIPv4().Equals(IPAddress.Any));
}
