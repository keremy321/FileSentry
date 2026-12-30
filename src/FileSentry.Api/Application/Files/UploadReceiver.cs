using System.Buffers;
using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace FileSentry.Api.Application.Files;

public sealed record ReceivedContent(long SizeBytes, string Sha256);

public sealed record ReceivedFile(
    string OriginalFileName,
    SupportedFileFormat ExpectedFormat,
    string? ClientMediaType,
    ReceivedContent Content);

// Receives the one file of a multipart request, for both modes. The limits for size and time and the hash apply
// while the bytes arrive, and a file is never completely in memory. The mode decides where the bytes go, and
// removes them, also after an error.
public static class UploadReceiver
{
    public const long MaximumFileSizeBytes = 10 * 1024 * 1024;
    public const string TimeoutCode = "UPLOAD_TIMEOUT";
    public const int BufferSize = 64 * 1024;

    private const int MaximumBoundaryLength = 128;
    private const int MaximumMultipartSectionCount = 8;
    private const int MaximumNonFileSectionBytes = 16 * 1024;
    private const int MaximumClientMediaTypeLength = 256;

    // Bounds the total time a body may take, because a client that keeps sending slowly would
    // otherwise hold its reserved space for as long as it likes. The timeout exists only while
    // the body is read, so it can never cancel what follows, such as a database transaction.
    // Pass new CancelableBodyStream(Request.BodyReader) and not Request.Body, otherwise the client may not get the 408.
    //
    // storeContent is called at most once, and only for a file with an allowed name. It opens the destination
    // and fills it with CopyContentAsync, which has the size limit and the hash.
    public static async Task<ReceivedFile> ReceiveAsync(
        Stream requestBody,
        string? requestContentType,
        Func<Stream, CancellationToken, Task<ReceivedContent>> storeContent,
        TimeSpan maximumDuration,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(maximumDuration, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeout.Token);
        try
        {
            return await ReadMultipartFileAsync(
                requestBody,
                requestContentType,
                storeContent,
                linked.Token);
        }
        catch (OperationCanceledException) when (
            timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new FileIngestionException(
                StatusCodes.Status408RequestTimeout,
                TimeoutCode,
                "Upload timed out",
                "The upload was not received within the allowed time.");
        }
    }

    // Leaves the destination open.
    public static async Task<ReceivedContent> CopyContentAsync(
        Stream source,
        Stream destination,
        CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);

        try
        {
            using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long totalBytes = 0;

            while (true)
            {
                int bytesRead;
                try
                {
                    bytesRead = await source.ReadAsync(buffer, cancellationToken);
                }
                catch (InvalidDataException)
                {
                    throw FileTooLarge();
                }
                catch (IOException)
                {
                    throw InvalidMultipart();
                }

                if (bytesRead == 0)
                {
                    break;
                }

                if (totalBytes > MaximumFileSizeBytes - bytesRead)
                {
                    throw FileTooLarge();
                }

                await destination.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                hash.AppendData(buffer, 0, bytesRead);
                totalBytes += bytesRead;
            }

            if (totalBytes == 0)
            {
                throw new FileIngestionException(
                    StatusCodes.Status400BadRequest,
                    "EMPTY_FILE",
                    "Empty file",
                    "The uploaded file must contain at least one byte.");
            }

            await destination.FlushAsync(cancellationToken);
            return new ReceivedContent(
                totalBytes,
                Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static async Task<ReceivedFile> ReadMultipartFileAsync(
        Stream requestBody,
        string? requestContentType,
        Func<Stream, CancellationToken, Task<ReceivedContent>> storeContent,
        CancellationToken cancellationToken)
    {
        if (!MediaTypeHeaderValue.TryParse(requestContentType, out MediaTypeHeaderValue? mediaType)
            || !string.Equals(
                mediaType.MediaType.Value,
                "multipart/form-data",
                StringComparison.OrdinalIgnoreCase))
        {
            throw InvalidMultipart();
        }

        string? boundary = HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value;
        if (string.IsNullOrWhiteSpace(boundary) || boundary.Length > MaximumBoundaryLength)
        {
            throw InvalidMultipart();
        }

        var reader = new MultipartReader(boundary, requestBody)
        {
            HeadersCountLimit = 16,
            HeadersLengthLimit = 16 * 1024,
            BodyLengthLimit = MaximumFileSizeBytes + BufferSize
        };
        ReceivedFile? receivedFile = null;
        int sectionCount = 0;

        try
        {
            while (true)
            {
                MultipartSection? section;
                try
                {
                    section = await reader.ReadNextSectionAsync(cancellationToken);
                }
                catch (IOException)
                {
                    throw InvalidMultipart();
                }

                if (section is null)
                {
                    break;
                }

                sectionCount++;
                if (sectionCount > MaximumMultipartSectionCount)
                {
                    throw InvalidMultipart();
                }

                if (!ContentDispositionHeaderValue.TryParse(
                        section.ContentDisposition,
                        out ContentDispositionHeaderValue? contentDisposition)
                    || !string.Equals(
                        contentDisposition.DispositionType.Value,
                        "form-data",
                        StringComparison.OrdinalIgnoreCase))
                {
                    await DrainNonFileSectionAsync(section.Body, cancellationToken);
                    continue;
                }

                bool isFileSection = contentDisposition.FileName.HasValue
                    || contentDisposition.FileNameStar.HasValue;
                if (!isFileSection)
                {
                    await DrainNonFileSectionAsync(section.Body, cancellationToken);
                    continue;
                }

                if (receivedFile is not null)
                {
                    throw new FileIngestionException(
                        StatusCodes.Status400BadRequest,
                        "MULTIPLE_FILES",
                        "Multiple files are not allowed",
                        "Submit exactly one file per upload request.");
                }

                string rawFileName = HeaderUtilities.RemoveQuotes(
                    contentDisposition.FileNameStar.HasValue
                        ? contentDisposition.FileNameStar
                        : contentDisposition.FileName).Value ?? string.Empty;
                string originalFileName = FileNameSanitizer.Sanitize(rawFileName);
                SupportedFileFormat expectedFormat = GetExpectedFormat(originalFileName);
                string? clientMediaType = NormalizeClientMediaType(section.ContentType);
                receivedFile = new ReceivedFile(
                    originalFileName,
                    expectedFormat,
                    clientMediaType,
                    await storeContent(section.Body, cancellationToken));
            }
        }
        catch (InvalidDataException)
        {
            // Bytes stored before the failure are removed once, by the caller's cleanup.
            throw InvalidMultipart();
        }

        return receivedFile ?? throw new FileIngestionException(
            StatusCodes.Status400BadRequest,
            "FILE_REQUIRED",
            "File required",
            "The multipart request must contain exactly one file.");
    }

    private static async Task DrainNonFileSectionAsync(
        Stream source,
        CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(4096);
        int totalBytes = 0;

        try
        {
            while (true)
            {
                int bytesRead;
                try
                {
                    bytesRead = await source.ReadAsync(buffer, cancellationToken);
                }
                catch (IOException)
                {
                    throw InvalidMultipart();
                }
                if (bytesRead == 0)
                {
                    return;
                }

                totalBytes += bytesRead;
                if (totalBytes > MaximumNonFileSectionBytes)
                {
                    throw InvalidMultipart();
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static SupportedFileFormat GetExpectedFormat(string fileName)
    {
        string extension = Path.GetExtension(fileName).ToLowerInvariant();
        return extension switch
        {
            ".pdf" => SupportedFileFormat.Pdf,
            ".png" => SupportedFileFormat.Png,
            ".jpg" or ".jpeg" => SupportedFileFormat.Jpeg,
            ".docx" => SupportedFileFormat.Docx,
            _ => throw new FileIngestionException(
                StatusCodes.Status415UnsupportedMediaType,
                "UNSUPPORTED_EXTENSION",
                "Unsupported file extension",
                "Only PDF, PNG, JPEG, and DOCX files are accepted.")
        };
    }

    private static string? NormalizeClientMediaType(string? mediaType)
    {
        if (string.IsNullOrWhiteSpace(mediaType))
        {
            return null;
        }

        string normalized = new(
            mediaType.Trim()
                .Select(character => char.IsControl(character) ? '_' : character)
                .Take(MaximumClientMediaTypeLength)
                .ToArray());
        return normalized;
    }

    private static FileIngestionException FileTooLarge() => new(
        StatusCodes.Status413PayloadTooLarge,
        "FILE_TOO_LARGE",
        "File too large",
        "The uploaded file exceeds the 10 MiB limit.");

    private static FileIngestionException InvalidMultipart() => new(
        StatusCodes.Status400BadRequest,
        "INVALID_MULTIPART",
        "Invalid multipart request",
        "The request must be valid multipart/form-data.");
}
