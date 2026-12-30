using System.Security.Cryptography;
using System.Text;
using FileSentry.Api.Infrastructure.Options;
using Microsoft.Extensions.Primitives;

namespace FileSentry.Api.Security;

// Compares the service key of a request, for both modes. The time does not show how much of a wrong key is right.
public static class ServiceApiKey
{
    // Takes every value of the header, because only one is allowed. A configured key that is too short stops the start
    // of Full. It is refused here too, because an empty one would accept an empty header.
    public static bool IsValid(StringValues suppliedValues, string configuredKey)
    {
        string? suppliedKey = suppliedValues.Count == 1 ? suppliedValues[0] : null;
        if (Encoding.UTF8.GetByteCount(configuredKey) < ServiceAuthenticationOptions.MinimumApiKeyBytes
            || suppliedKey is null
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
