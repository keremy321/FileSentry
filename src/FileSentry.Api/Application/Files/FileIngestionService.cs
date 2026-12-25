using System.Buffers;
using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Threading.RateLimiting;
using FileSentry.Api.Application.Auditing;
using FileSentry.Api.Application.Quotas;
using FileSentry.Api.Application.Scanning;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Contracts.Files;
using FileSentry.Api.Domain.Auditing;
using FileSentry.Api.Domain.Files;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Persistence;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace FileSentry.Api.Application.Files;

public sealed class FileIngestionService(
    FileSentryDbContext dbContext,
    StoragePathProvider storagePaths,
    StorageIdentityGate storageIdentity,
    FileFormatValidator formatValidator,
    AuditEventWriter auditWriter,
    StorageQuotaService quotaService,
    StorageCapacityService capacityService,
    ScanBacklogService backlogService,
    ActiveUploadRegistry activeUploads,
    OwnerUploadLimiter ownerUploads,
    IngestionCommitResolver commitResolver,
    ScanWakeUpSignal scanWakeUp,
    IOptions<UploadLimitOptions> uploadLimits,
    TimeProvider timeProvider,
    ILogger<FileIngestionService> logger,
    StorageDisk? storageDisk = null,
    UploadMeasurement? measurement = null)
{
    public const long MaximumFileSizeBytes = 10 * 1024 * 1024;
    public const string ConcurrencyLimitedCode = "UPLOAD_CONCURRENCY_LIMITED";
    public const string ReceiveTimeoutCode = "UPLOAD_TIMEOUT";

    private const int StreamBufferSize = 64 * 1024;
    private const int MaximumBoundaryLength = 128;
    private const int MaximumMultipartSectionCount = 8;
    private const int MaximumNonFileSectionBytes = 16 * 1024;
    private const int MaximumClientMediaTypeLength = 256;

    public async Task<FileUploadResponse> IngestAsync(
        Stream requestBody,
        string? requestContentType,
        Guid ownerId,
        string correlationId,
        CancellationToken cancellationToken)
    {
        // Held longer than everything below, so an owner's reservations never exceed the limit.
        using RateLimitLease uploadSlot = ownerUploads.TryAcquire(ownerId)
            ?? throw TooManyConcurrentUploads(ownerId, correlationId);

        // Before the body is read and before anything is written.
        EnsureStorageIsVerified();

        // The temp name is registered before its file exists and released only after the file
        // has been deleted, so temp retention never treats this upload as abandoned.
        var tempUpload = new TempUpload(storagePaths.CreateTempPath());
        using ActiveUploadRegistry.Lease activeUpload =
            activeUploads.Register(Path.GetFileName(tempUpload.Path));
        StoredUpload? storedUpload = null;
        Guid fileId = Guid.Empty;
        long retainedBytes = 0;
        IngestionCommitOutcome commitOutcome = IngestionCommitOutcome.NotCommitted;

        await quotaService.RejectIfNoCapacityAsync(ownerId, correlationId, cancellationToken);
        // Taken before the body is read and released on every exit, after the cleanup below has
        // deleted or deliberately kept this upload's bytes.
        using StorageCapacityGuard.Reservation reservation =
            await capacityService.ReserveUploadAsync(correlationId, cancellationToken);
        using ScanBacklogGuard.Reservation backlogPlace =
            await backlogService.ReserveUploadAsync(correlationId, cancellationToken);

        try
        {
            measurement?.Enter(UploadStep.Receive);
            UploadedTempFile uploadedFile = await ReceiveBodyAsync(
                requestBody,
                requestContentType,
                tempUpload,
                correlationId,
                cancellationToken);
            reservation.ShrinkToFileSize(uploadedFile.SizeBytes);

            measurement?.Enter(UploadStep.Validate);
            FileFormatValidationResult validation = await formatValidator.ValidateAsync(
                tempUpload.Content,
                cancellationToken);
            ValidateDetectedFormat(uploadedFile.ExpectedFormat, validation);

            SupportedFileFormat detectedFormat = validation.DetectedFormat!.Value;
            fileId = Guid.NewGuid();
            DateTimeOffset now = timeProvider.GetUtcNow();
            string storageName = storagePaths.CreateStorageName(fileId);
            var record = new FileRecord
            {
                Id = fileId,
                OwnerId = ownerId,
                OriginalFileName = uploadedFile.OriginalFileName,
                StorageName = storageName,
                StorageState = FileStorageState.Quarantine,
                SizeBytes = uploadedFile.SizeBytes,
                Sha256 = uploadedFile.Sha256,
                DetectedMediaType = GetMediaType(detectedFormat),
                ClientMediaType = uploadedFile.ClientMediaType,
                CorrelationId = correlationId,
                Status = FileRecordStatus.PendingScan,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };

            // Writing and flushing the bytes can take long, so it happens before any database lock
            // is taken. No file has the generated name yet.
            measurement?.Enter(UploadStep.Store);
            retainedBytes = record.SizeBytes;
            storedUpload = new StoredUpload(
                storagePaths.GetQuarantinePath(storageName),
                tempUpload.Content,
                record.SizeBytes,
                record.Sha256,
                storageDisk ?? StorageDisk.Default);
            await storedUpload.PrepareAsync(cancellationToken);

            measurement?.Enter(UploadStep.Commit);
            await using IDbContextTransaction transaction =
                await dbContext.Database.BeginTransactionAsync(
                    IsolationLevel.ReadCommitted,
                    cancellationToken);
            await quotaService.EnforceWithinTransactionAsync(
                ownerId,
                record.SizeBytes,
                correlationId,
                cancellationToken);
            await capacityService.EnforceTotalCapWithinTransactionAsync(
                record.SizeBytes,
                correlationId,
                cancellationToken);
            // Held until commit, rollback, or disconnect; it is the authoritative "upload in
            // flight" signal for storage maintenance. Lock order is always owner, then total
            // capacity (only when the cap is enabled), then file, then scan backlog (below).
            await dbContext.Database.ExecuteSqlAsync(
                $"SELECT pg_advisory_xact_lock({StorageLockKeys.GetFileKey(fileId)})",
                cancellationToken);
            dbContext.FileRecords.Add(record);
            await dbContext.SaveChangesAsync(cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            // The bytes and their name must be on disk before the record can be committed. Only the
            // flush of the directory has to happen under the locks, because the name may exist
            // only while the file lock is held.
            measurement?.Enter(UploadStep.Store);
            await storedUpload.PublishAsync(cancellationToken);
            // Receiving the body can take minutes. The upload is accepted only if the storage that now has
            // its bytes is the storage of this installation.
            EnsureStorageIsVerified();
            measurement?.Enter(UploadStep.Commit);
            TryReleaseTempFile(tempUpload);
            auditWriter.Add(
                AuditEventType.UploadAccepted,
                correlationId,
                ownerId,
                record.Id,
                newStatus: FileRecordStatus.PendingScan);
            await dbContext.SaveChangesAsync(cancellationToken);
            // Last, so that other owners never wait here for the flush of the directory above. Close to
            // the limit they do wait for the commit, which flushes the log of the database.
            await backlogService.EnforceWithinTransactionAsync(correlationId, cancellationToken);

            // From here on COMMIT may reach the server, so until an outcome is proven the
            // quarantined bytes must be treated as possibly committed and never removed.
            commitOutcome = IngestionCommitOutcome.Unknown;
            try
            {
                await transaction.CommitAsync(CancellationToken.None);
                commitOutcome = IngestionCommitOutcome.Committed;
            }
            catch (Exception commitException)
            {
                await TryRollbackAsync(transaction);
                commitOutcome = await commitResolver.ResolveAsync(fileId);
                if (commitOutcome != IngestionCommitOutcome.Committed)
                {
                    LogUnresolvedCommit(
                        commitOutcome,
                        fileId,
                        correlationId,
                        commitException.GetType().Name);
                    throw;
                }

                logger.LogWarning(
                    "Upload {FileRecordId} was committed although its commit acknowledgement failed ({ExceptionType}). CorrelationId={CorrelationId}",
                    fileId,
                    commitException.GetType().Name,
                    correlationId);
            }

            measurement?.Enter(null);
            scanWakeUp.Set();
            logger.LogInformation(
                "File {FileRecordId} was accepted for owner {ActorUserId} in state {NewStatus}. CorrelationId={CorrelationId}",
                record.Id,
                ownerId,
                FileRecordStatus.PendingScan,
                correlationId);

            return new FileUploadResponse(
                record.Id,
                record.OriginalFileName,
                record.SizeBytes,
                record.Sha256,
                record.DetectedMediaType,
                record.Status.ToString(),
                record.CreatedAtUtc);
        }
        catch (IOException exception) when (StorageErrors.IsOutOfSpace(exception))
        {
            // Something outside FileSentry used the space this upload had reserved.
            logger.LogError(
                "Upload failed because storage ran out of space ({ExceptionType}). CorrelationId={CorrelationId}",
                exception.GetType().Name,
                correlationId);
            throw StorageCapacityService.CapacityExceeded();
        }
        finally
        {
            // A temp path this request never created (CreateNew failed or was never reached)
            // may belong to someone else.
            if (tempUpload.Created)
            {
                TryDeleteTempFile(tempUpload, correlationId);
            }

            // Cleanup must never touch bytes this request did not create, and only a definite
            // NotCommitted outcome allows removing the ones it did. Committed bytes belong to a
            // charged record; Unknown bytes are left for reconciliation, which removes them only
            // once the file lock proves no committed row exists.
            if (storedUpload is { CreatedEntry: true }
                && commitOutcome == IngestionCommitOutcome.NotCommitted
                && !TryRemoveUncommittedQuarantineBytes(fileId, storedUpload, correlationId))
            {
                capacityService.RecordUnchargedBytes(retainedBytes);
            }

            if (commitOutcome == IngestionCommitOutcome.Unknown)
            {
                // If the row did commit, the bytes count twice until the next measurement.
                capacityService.RecordUnchargedBytes(retainedBytes);
                measurement?.End(UploadOutcome.CommitUnknown);
            }

            // Released after the removals, which compare the entries with these open files. Before
            // the reservation ends, because an unfinished copy uses space until it is closed.
            storedUpload?.Dispose();
            tempUpload.Dispose();
        }
    }

    private void EnsureStorageIsVerified()
    {
        if (!storageIdentity.IsVerified())
        {
            throw new FileIngestionException(
                StatusCodes.Status503ServiceUnavailable,
                StorageIdentityGate.ErrorCode,
                StorageIdentityGate.ErrorTitle,
                StorageIdentityGate.ErrorDetail,
                StorageIdentityGate.RetryAfterSeconds);
        }
    }

    // Bounds the total time a body may take, because a client that keeps sending slowly would
    // otherwise hold its reserved space for as long as it likes. The timeout exists only while
    // the body is read, so it can never cancel the database transaction or a commit.
    private async Task<UploadedTempFile> ReceiveBodyAsync(
        Stream requestBody,
        string? requestContentType,
        TempUpload tempUpload,
        string correlationId,
        CancellationToken cancellationToken)
    {
        int maximumSeconds = uploadLimits.Value.MaximumReceiveSeconds;
        using var timeout = new CancellationTokenSource(
            TimeSpan.FromSeconds(maximumSeconds),
            timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeout.Token);
        try
        {
            return await ReadMultipartFileAsync(
                requestBody,
                requestContentType,
                tempUpload,
                linked.Token);
        }
        catch (OperationCanceledException) when (
            timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation(
                "Upload was rejected because its body was not received within {MaximumReceiveSeconds} seconds. CorrelationId={CorrelationId}",
                maximumSeconds,
                correlationId);
            throw new FileIngestionException(
                StatusCodes.Status408RequestTimeout,
                ReceiveTimeoutCode,
                "Upload timed out",
                "The upload was not received within the allowed time.");
        }
    }

    private async Task<UploadedTempFile> ReadMultipartFileAsync(
        Stream requestBody,
        string? requestContentType,
        TempUpload tempUpload,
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
            BodyLengthLimit = MaximumFileSizeBytes + StreamBufferSize
        };
        UploadedTempFile? uploadedFile = null;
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

                if (uploadedFile is not null)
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
                uploadedFile = await StreamToTempAsync(
                    section.Body,
                    tempUpload,
                    originalFileName,
                    expectedFormat,
                    NormalizeClientMediaType(section.ContentType),
                    cancellationToken);
            }
        }
        catch (InvalidDataException)
        {
            // A temp file streamed before the failure is removed once, by the caller's cleanup,
            // which owns it until the bytes are in quarantine.
            throw InvalidMultipart();
        }

        return uploadedFile ?? throw new FileIngestionException(
            StatusCodes.Status400BadRequest,
            "FILE_REQUIRED",
            "File required",
            "The multipart request must contain exactly one file.");
    }

    private async Task<UploadedTempFile> StreamToTempAsync(
        Stream source,
        TempUpload tempUpload,
        string originalFileName,
        SupportedFileFormat expectedFormat,
        string? clientMediaType,
        CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(StreamBufferSize);

        try
        {
            // Exclusive creation as before; FileShare.Read lets this process keep a shared
            // lease handle that maintenance's exclusive probe cannot acquire.
            await using var destination = new FileStream(
                tempUpload.Path,
                new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.Read,
                    BufferSize = StreamBufferSize,
                    Options = FileOptions.Asynchronous | FileOptions.SequentialScan
                });
            tempUpload.MarkCreated();
            tempUpload.OpenLease();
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
            return new UploadedTempFile(
                originalFileName,
                expectedFormat,
                clientMediaType,
                totalBytes,
                Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant());
        }
        catch
        {
            // A failed CreateNew means the path is not ours to delete.
            if (tempUpload.Created)
            {
                TryReleaseTempFile(tempUpload);
            }

            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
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

    private static void ValidateDetectedFormat(
        SupportedFileFormat expectedFormat,
        FileFormatValidationResult validation)
    {
        if (!validation.IsStructurallyValid)
        {
            if (expectedFormat == SupportedFileFormat.Docx && validation.IsZipContainer)
            {
                throw new FileIngestionException(
                    StatusCodes.Status400BadRequest,
                    "INVALID_DOCX",
                    "Invalid DOCX package",
                    "The uploaded ZIP content is not a valid Word Open XML document.");
            }

            throw new FileIngestionException(
                StatusCodes.Status400BadRequest,
                "INVALID_FILE_SIGNATURE",
                "Invalid file signature",
                "The uploaded bytes do not form a supported valid file.");
        }

        if (validation.DetectedFormat != expectedFormat)
        {
            throw new FileIngestionException(
                StatusCodes.Status400BadRequest,
                "FILE_TYPE_MISMATCH",
                "File type mismatch",
                "The filename extension does not match the server-detected file type.");
        }
    }

    private static string GetMediaType(SupportedFileFormat format) => format switch
    {
        SupportedFileFormat.Pdf => "application/pdf",
        SupportedFileFormat.Png => "image/png",
        SupportedFileFormat.Jpeg => "image/jpeg",
        SupportedFileFormat.Docx =>
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        _ => throw new ArgumentOutOfRangeException(nameof(format))
    };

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

    private FileIngestionException TooManyConcurrentUploads(Guid ownerId, string correlationId)
    {
        logger.LogInformation(
            "Upload for owner {ActorUserId} was rejected because {MaximumConcurrentPerOwner} uploads are already in progress. CorrelationId={CorrelationId}",
            ownerId,
            uploadLimits.Value.MaximumConcurrentPerOwner,
            correlationId);
        return new FileIngestionException(
            StatusCodes.Status429TooManyRequests,
            ConcurrencyLimitedCode,
            "Too many concurrent uploads",
            "Wait until an upload in progress has finished.");
    }

    private static FileIngestionException InvalidMultipart() => new(
        StatusCodes.Status400BadRequest,
        "INVALID_MULTIPART",
        "Invalid multipart request",
        "The request must be valid multipart/form-data.");

    // Removes a temp file that is not needed anymore. A failure does not change the result of the
    // upload: the cleanup tries again, logs it, and counts the bytes.
    private static void TryReleaseTempFile(TempUpload tempUpload)
    {
        try
        {
            _ = tempUpload.TryRemove();
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void TryDeleteTempFile(TempUpload tempUpload, string correlationId)
    {
        try
        {
            if (tempUpload.TryRemove())
            {
                return;
            }

            // The upload's own file may still exist under another name.
            capacityService.RecordUnchargedBytes(MaximumFileSizeBytes);
            logger.LogError(
                "The name of a temporary upload file belongs to another file, which was kept. CorrelationId={CorrelationId}",
                correlationId);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            // Expired temp files are removed by storage maintenance once unregistered and old.
            // The size on disk is not known here, so the largest possible one is counted.
            capacityService.RecordUnchargedBytes(MaximumFileSizeBytes);
            logger.LogError(
                "A temporary upload file could not be removed ({ExceptionType}). CorrelationId={CorrelationId}",
                exception.GetType().Name,
                correlationId);
        }
    }

    private bool TryRemoveUncommittedQuarantineBytes(
        Guid storageObjectId,
        StoredUpload storedUpload,
        string correlationId)
    {
        try
        {
            if (storedUpload.TryRemoveEntry())
            {
                return true;
            }

            // The upload's own bytes may still exist under another name, so they are counted.
            logger.LogError(
                "The name of uncommitted upload {StorageObjectId} in quarantine belongs to another file, which was kept. CorrelationId={CorrelationId}",
                storageObjectId,
                correlationId);
            return false;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            logger.LogError(
                "Quarantined bytes of uncommitted upload {StorageObjectId} could not be removed ({ExceptionType}); storage reconciliation will remove them. CorrelationId={CorrelationId}",
                storageObjectId,
                exception.GetType().Name,
                correlationId);
            return false;
        }
    }

    private async Task TryRollbackAsync(IDbContextTransaction transaction)
    {
        try
        {
            await transaction.RollbackAsync(CancellationToken.None);
        }
        catch (Exception exception) when (
            exception is DbException or InvalidOperationException or IOException
                or TimeoutException or OperationCanceledException)
        {
            // The transaction may already be completed or its connection broken.
            logger.LogDebug(
                "Rollback after a failed upload commit did not complete ({ExceptionType}).",
                exception.GetType().Name);
        }
    }

    private void LogUnresolvedCommit(
        IngestionCommitOutcome outcome,
        Guid fileId,
        string correlationId,
        string exceptionType)
    {
        if (outcome == IngestionCommitOutcome.NotCommitted)
        {
            logger.LogWarning(
                "Upload {FileRecordId} was not committed after its commit failed ({ExceptionType}). CorrelationId={CorrelationId}",
                fileId,
                exceptionType,
                correlationId);
        }
        else
        {
            logger.LogError(
                "Commit outcome of upload {FileRecordId} is unknown after its commit failed ({ExceptionType}); its bytes were retained for storage reconciliation. CorrelationId={CorrelationId}",
                fileId,
                exceptionType,
                correlationId);
        }
    }

    // Owns a generated temp path for one upload and the shared lease handle that proves to
    // other processes that the upload is still alive. A crash releases the lease with the
    // process.
    private sealed class TempUpload(string path) : IDisposable
    {
        private FileStream? _lease;

        public string Path { get; } = path;

        // True once this request created the file with CreateNew; only then may it delete it.
        public bool Created { get; private set; }

        // The file this request created, whatever has its name by now.
        public FileStream Content => _lease
            ?? throw new InvalidOperationException("The temp file was not created.");

        public void MarkCreated() => Created = true;

        // Returns false, and changes nothing, if the name now belongs to another file. Throws if
        // the removal cannot be confirmed: a directory that is missing or cannot be searched may
        // still hold the bytes. Without the lease nothing shows whose file it is, so it is kept.
        public bool TryRemove()
        {
            if (_lease is null)
            {
                throw new IOException("A temporary file could not be compared with its open handle.");
            }

            if (!StoredFilePromotion.TryRemove(Path, _lease.SafeFileHandle, _lease.Length))
            {
                return false;
            }

            Created = false;
            return true;
        }

        // Read-only with shared access: on Unix .NET takes a shared flock that blocks an
        // exclusive probe, and the sharing flags keep validation and the removal working.
        public void OpenLease()
        {
            _lease ??= new FileStream(
                Path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 0);
        }

        public void Dispose()
        {
            _lease?.Dispose();
            _lease = null;
        }
    }

    private sealed record UploadedTempFile(
        string OriginalFileName,
        SupportedFileFormat ExpectedFormat,
        string? ClientMediaType,
        long SizeBytes,
        string Sha256);
}
