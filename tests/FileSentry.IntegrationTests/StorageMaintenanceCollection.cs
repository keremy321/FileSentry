namespace FileSentry.IntegrationTests;

// A dedicated PostgreSQL container and storage root for storage maintenance tests, so their
// directory resets and Enforce runs never touch the files of other suites. Parallelization
// is disabled because some tests change process-wide state (the System.IO.DisableFileLocking
// AppContext switch) and others depend on lock timing that would be distorted by CPU
// contention with the parallel suites.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class StorageMaintenanceCollection : ICollectionFixture<AuthenticationApiFactory>
{
    public const string Name = "Storage Maintenance";
}
