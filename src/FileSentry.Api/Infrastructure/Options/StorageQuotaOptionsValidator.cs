using FileSentry.Api.Application.Files;
using Microsoft.Extensions.Options;

namespace FileSentry.Api.Infrastructure.Options;

public sealed class StorageQuotaOptionsValidator : IValidateOptions<StorageQuotaOptions>
{
    public ValidateOptionsResult Validate(string? name, StorageQuotaOptions options)
    {
        var failures = new List<string>();

        if (options.DefaultOwnerQuotaBytes < FileIngestionService.MaximumFileSizeBytes)
        {
            failures.Add(
                $"{StorageQuotaOptions.SectionName}:DefaultOwnerQuotaBytes must be at least the "
                + $"{FileIngestionService.MaximumFileSizeBytes}-byte maximum file size.");
        }

        var seenOwners = new HashSet<Guid>();
        foreach ((string key, long quotaBytes) in options.OwnerOverrides ?? [])
        {
            if (!Guid.TryParse(key, out Guid ownerId) || ownerId == Guid.Empty)
            {
                failures.Add(
                    $"{StorageQuotaOptions.SectionName}:OwnerOverrides keys must be non-empty owner GUIDs.");
                continue;
            }

            if (!seenOwners.Add(ownerId))
            {
                failures.Add(
                    $"{StorageQuotaOptions.SectionName}:OwnerOverrides contains owner {ownerId} more than once.");
            }

            if (quotaBytes <= 0)
            {
                failures.Add(
                    $"{StorageQuotaOptions.SectionName}:OwnerOverrides:{ownerId} must be greater than zero.");
            }
        }

        return failures.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);
    }
}
