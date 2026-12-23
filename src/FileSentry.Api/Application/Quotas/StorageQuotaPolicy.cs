using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Security.Cryptography;
using FileSentry.Api.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace FileSentry.Api.Application.Quotas;

public sealed class StorageQuotaPolicy
{
    private static readonly byte[] LockKeyDomain = "FileSentry.StorageQuota.v1"u8.ToArray();

    private readonly long _defaultQuotaBytes;
    private readonly FrozenDictionary<Guid, long> _overrides;

    public StorageQuotaPolicy(IOptions<StorageQuotaOptions> options)
    {
        StorageQuotaOptions configured = options.Value;
        _defaultQuotaBytes = configured.DefaultOwnerQuotaBytes;
        _overrides = (configured.OwnerOverrides ?? [])
            .ToFrozenDictionary(entry => Guid.Parse(entry.Key), entry => entry.Value);
    }

    public long GetQuotaBytes(Guid ownerId) =>
        _overrides.TryGetValue(ownerId, out long quotaBytes) ? quotaBytes : _defaultQuotaBytes;

    // Usage and the new size are both non-negative, so the subtraction cannot overflow.
    public static bool Allows(long chargedBytes, long additionalBytes, long quotaBytes) =>
        chargedBytes >= 0
        && additionalBytes >= 0
        && chargedBytes <= quotaBytes
        && additionalBytes <= quotaBytes - chargedBytes;

    // Usage can exceed the quota after an operator lowers it.
    public static long GetAvailableBytes(long chargedBytes, long quotaBytes) =>
        chargedBytes >= quotaBytes ? 0 : quotaBytes - chargedBytes;

    // Derives a stable, domain-separated 64-bit PostgreSQL advisory-lock key for an owner.
    // A key collision only serializes the uploads of two owners; it never weakens enforcement
    // because each upload still sums its own owner's records while holding the lock.
    public static long GetOwnerLockKey(Guid ownerId)
    {
        Span<byte> input = stackalloc byte[LockKeyDomain.Length + 16];
        LockKeyDomain.CopyTo(input);
        if (!ownerId.TryWriteBytes(input[LockKeyDomain.Length..], bigEndian: true, out _))
        {
            throw new InvalidOperationException("The owner identifier could not be encoded.");
        }

        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(input, digest);
        return BinaryPrimitives.ReadInt64BigEndian(digest);
    }
}
