using System.Security.Cryptography;
using System.Text;
using FileSentry.Api.Infrastructure.Options;
using Microsoft.Extensions.Primitives;

namespace FileSentry.Api.Security;

// Compares the service key of a request, for both modes. The time does not show how much of a wrong key is right.
public static class ServiceApiKey
{
    // Takes every value of the header, because only one is allowed. The mode checks the configured key when it
    // starts. Here an empty one would accept an empty header.
    public static bool IsValid(StringValues suppliedValues, string configuredKey)
    {
        string? suppliedKey = suppliedValues.Count == 1 ? suppliedValues[0] : null;
        if (suppliedKey is null
            || suppliedKey.Length > ServiceAuthenticationOptions.MaximumApiKeyLength)
        {
            return false;
        }

        byte[] suppliedHash = SHA256.HashData(Encoding.UTF8.GetBytes(suppliedKey));
        byte[] configuredHash = SHA256.HashData(Encoding.UTF8.GetBytes(configuredKey));
        try
        {
            return CryptographicOperations.FixedTimeEquals(suppliedHash, configuredHash);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(suppliedHash);
            CryptographicOperations.ZeroMemory(configuredHash);
        }
    }
}
