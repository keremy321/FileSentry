using System.Net;
using System.Net.Sockets;

namespace FileSentry.Api.Infrastructure.Options;

public sealed class AuthenticationRateLimitOptions
{
    public const string SectionName = "AuthenticationRateLimit";
    public const string PolicyName = "authentication";

    public int PermitLimit { get; set; } = 10;

    public int WindowSeconds { get; set; } = 60;

    internal static string PartitionKey(IPAddress? address)
    {
        if (address is null)
        {
            return "unknown";
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return address.ToString();
        }

        byte[] bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes).ToString();
    }
}
