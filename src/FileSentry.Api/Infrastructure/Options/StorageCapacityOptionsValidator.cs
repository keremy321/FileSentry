using FileSentry.Api.Application.Files;
using FileSentry.Api.Application.Quotas;
using Microsoft.Extensions.Options;

namespace FileSentry.Api.Infrastructure.Options;

public sealed class StorageCapacityOptionsValidator : IValidateOptions<StorageCapacityOptions>
{
    public ValidateOptionsResult Validate(string? name, StorageCapacityOptions options)
    {
        var failures = new List<string>();

        // The floor catches values entered in the wrong unit, which would silently turn the
        // protection off.
        if (options.MinimumFreeBytes < FileIngestionService.MaximumFileSizeBytes)
        {
            failures.Add(
                $"{StorageCapacityOptions.SectionName}:MinimumFreeBytes must be at least the "
                + $"{FileIngestionService.MaximumFileSizeBytes}-byte maximum file size.");
        }

        // Below one upload's reservation the limit would reject every upload.
        if (options.MaximumTotalBytes != 0
            && options.MaximumTotalBytes < StorageCapacityGuard.UploadReservationBytes)
        {
            failures.Add(
                $"{StorageCapacityOptions.SectionName}:MaximumTotalBytes must be 0 (disabled) or at "
                + $"least {StorageCapacityGuard.UploadReservationBytes} bytes, the space one upload reserves.");
        }

        return failures.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);
    }
}
