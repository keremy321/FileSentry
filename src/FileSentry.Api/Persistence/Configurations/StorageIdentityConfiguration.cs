using FileSentry.Api.Domain.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace FileSentry.Api.Persistence.Configurations;

public sealed class StorageIdentityConfiguration : IEntityTypeConfiguration<StorageIdentity>
{
    public void Configure(EntityTypeBuilder<StorageIdentity> builder)
    {
        builder.ToTable("StorageIdentities", table => table.HasCheckConstraint(
            "CK_StorageIdentities_SingleRow",
            $"\"Id\" = {StorageIdentity.SingletonId}"));
        builder.HasKey(identity => identity.Id);
        builder.Property(identity => identity.Id).ValueGeneratedNever();
    }
}
