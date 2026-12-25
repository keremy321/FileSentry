using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using FileSentry.Api.Application.Quotas;
using FileSentry.Api.Application.Storage;

namespace FileSentry.UnitTests;

public sealed class StorageLockKeysTests
{
    private static readonly Guid KnownFileId = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");

    [Fact]
    public void GetFileKey_IsDeterministicAndMatchesIndependentDerivation()
    {
        byte[] domain = Encoding.ASCII.GetBytes("FileSentry.FileStorage.v1");
        byte[] identifier = Convert.FromHexString("0f8fad5bd9cb469fa16570867728950e");
        long expected = BinaryPrimitives.ReadInt64BigEndian(
            SHA256.HashData([.. domain, .. identifier]));

        Assert.Equal(expected, StorageLockKeys.GetFileKey(KnownFileId));
        Assert.Equal(
            StorageLockKeys.GetFileKey(KnownFileId),
            StorageLockKeys.GetFileKey(Guid.ParseExact("0f8fad5bd9cb469fa16570867728950e", "N")));
    }

    [Fact]
    public void MaintenanceRunKey_IsConstantAndMatchesIndependentDerivation()
    {
        long expected = BinaryPrimitives.ReadInt64BigEndian(
            SHA256.HashData(Encoding.ASCII.GetBytes("FileSentry.StorageMaintenance.v1")));

        Assert.Equal(expected, StorageLockKeys.MaintenanceRunKey);
        Assert.Equal(StorageLockKeys.MaintenanceRunKey, StorageLockKeys.MaintenanceRunKey);
    }

    [Fact]
    public void TotalCapacityKey_IsConstantAndMatchesIndependentDerivation()
    {
        long expected = BinaryPrimitives.ReadInt64BigEndian(
            SHA256.HashData(Encoding.ASCII.GetBytes("FileSentry.TotalCapacity.v1")));

        Assert.Equal(expected, StorageLockKeys.TotalCapacityKey);
        Assert.NotEqual(StorageLockKeys.MaintenanceRunKey, StorageLockKeys.TotalCapacityKey);
    }

    [Fact]
    public void ScanBacklogKey_IsConstantAndMatchesIndependentDerivation()
    {
        long expected = BinaryPrimitives.ReadInt64BigEndian(
            SHA256.HashData(Encoding.ASCII.GetBytes("FileSentry.ScanBacklog.v1")));

        Assert.Equal(expected, StorageLockKeys.ScanBacklogKey);
        Assert.NotEqual(StorageLockKeys.TotalCapacityKey, StorageLockKeys.ScanBacklogKey);
        Assert.NotEqual(StorageLockKeys.MaintenanceRunKey, StorageLockKeys.ScanBacklogKey);
    }

    [Fact]
    public void GetFileKey_IsDomainSeparatedFromOwnerQuotaKey()
    {
        for (int iteration = 0; iteration < 100; iteration++)
        {
            Guid identifier = Guid.NewGuid();
            Assert.NotEqual(
                StorageQuotaPolicy.GetOwnerLockKey(identifier),
                StorageLockKeys.GetFileKey(identifier));
        }

        Assert.NotEqual(
            StorageQuotaPolicy.GetOwnerLockKey(KnownFileId),
            StorageLockKeys.GetFileKey(KnownFileId));
    }

    [Fact]
    public void GetFileKey_DiffersAcrossIdentifiers()
    {
        HashSet<long> keys = Enumerable.Range(0, 1000)
            .Select(_ => StorageLockKeys.GetFileKey(Guid.NewGuid()))
            .ToHashSet();

        Assert.Equal(1000, keys.Count);
        Assert.DoesNotContain(StorageLockKeys.MaintenanceRunKey, keys);
    }
}
