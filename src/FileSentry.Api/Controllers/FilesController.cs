using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using FileSentry.Api.Application.Files;
using FileSentry.Api.Application.Quotas;
using FileSentry.Api.Contracts.Files;
using FileSentry.Api.Filters;
using FileSentry.Api.Infrastructure.Options;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace FileSentry.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/v1/files")]
public sealed class FilesController(
    FileIngestionService ingestionService,
    FileAccessService accessService,
    StorageQuotaService quotaService,
    ILogger<FilesController> logger,
    UploadMeasurement? measurement = null) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<FileMetadataResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        if (!TryGetOwnerId(out Guid ownerId))
        {
            return Unauthorized();
        }

        try
        {
            FileListPageRequest? pageRequest = FileListPageRequest.Parse(Request.Query);
            if (pageRequest is null)
            {
                return Ok(await accessService.ListAsync(ownerId, cancellationToken));
            }

            FileListPage page = await accessService.ListPageAsync(
                ownerId,
                pageRequest,
                cancellationToken);
            if (page.NextCursor is FileListCursor nextCursor)
            {
                Response.Headers[FileListPageRequest.NextCursorHeader] = nextCursor.Encode();
            }

            return Ok(page.Files);
        }
        catch (FileAccessException exception)
        {
            return FileProblem(exception);
        }
    }

    [HttpGet("usage")]
    [ProducesResponseType<StorageUsageResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetUsage(CancellationToken cancellationToken)
    {
        if (!TryGetOwnerId(out Guid ownerId))
        {
            return Unauthorized();
        }

        return Ok(await quotaService.GetUsageAsync(ownerId, cancellationToken));
    }

    [HttpGet("{fileId:guid}")]
    [ProducesResponseType<FileMetadataResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetMetadata(
        Guid fileId,
        CancellationToken cancellationToken)
    {
        if (!TryGetOwnerId(out Guid ownerId))
        {
            return Unauthorized();
        }

        try
        {
            return Ok(await accessService.GetMetadataAsync(
                ownerId,
                fileId,
                cancellationToken));
        }
        catch (FileAccessException exception)
        {
            return FileProblem(exception);
        }
    }

    [HttpGet("{fileId:guid}/download")]
    public async Task<IActionResult> Download(
        Guid fileId,
        CancellationToken cancellationToken)
    {
        if (!TryGetOwnerId(out Guid ownerId))
        {
            return Unauthorized();
        }

        try
        {
            FileDownload download = await accessService.OpenDownloadAsync(
                ownerId,
                fileId,
                HttpContext.TraceIdentifier,
                cancellationToken);
            Response.Headers.XContentTypeOptions = "nosniff";
            return File(
                download.Content,
                download.MediaType,
                download.DownloadName,
                enableRangeProcessing: false);
        }
        catch (FileAccessException exception)
        {
            return FileProblem(exception);
        }
    }

    [HttpDelete("{fileId:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Delete(
        Guid fileId,
        CancellationToken cancellationToken)
    {
        if (!TryGetOwnerId(out Guid ownerId))
        {
            return Unauthorized();
        }

        try
        {
            await accessService.DeleteAsync(
                ownerId,
                fileId,
                HttpContext.TraceIdentifier,
                cancellationToken);
            return NoContent();
        }
        catch (FileAccessException exception)
        {
            return FileProblem(exception);
        }
    }

    [HttpPost]
    [EnableRateLimiting(UploadRateLimitOptions.PolicyName)]
    [DisableFormValueModelBinding]
    [ProducesResponseType<FileUploadResponse>(StatusCodes.Status202Accepted)]
    public async Task<IActionResult> Upload(CancellationToken cancellationToken)
    {
        if (!TryGetOwnerId(out Guid ownerId))
        {
            return Unauthorized();
        }

        var body = new CancelableBodyStream(Request.BodyReader);
        try
        {
            FileUploadResponse response = await ingestionService.IngestAsync(
                body,
                Request.ContentType,
                ownerId,
                HttpContext.TraceIdentifier,
                cancellationToken);
            measurement?.Accept(response.SizeBytes);
            return Accepted(response);
        }
        catch (FileIngestionException exception)
        {
            return UploadProblem(exception, body);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // Storage and persistence exceptions can carry generated storage paths in their
            // messages, so only the exception type and a controlled code are logged.
            logger.LogError(
                "Secure file ingestion failed ({ExceptionType}). ErrorCode={ErrorCode} CorrelationId={CorrelationId}",
                exception.GetType().Name,
                "UPLOAD_FAILED",
                HttpContext.TraceIdentifier);
            return UploadProblem(new FileIngestionException(
                StatusCodes.Status500InternalServerError,
                "UPLOAD_FAILED",
                "Upload failed",
                "The file could not be accepted safely."), body);
        }
    }

    private bool TryGetOwnerId(out Guid ownerId)
    {
        string? subject = User.FindFirstValue(JwtRegisteredClaimNames.Sub);
        return Guid.TryParse(subject, out ownerId);
    }

    private ObjectResult FileProblem(FileAccessException exception)
    {
        var problemDetails = new ProblemDetails
        {
            Status = exception.StatusCode,
            Title = exception.Title,
            Detail = exception.Message,
            Instance = HttpContext.Request.Path
        };
        problemDetails.Extensions["code"] = exception.Code;

        var result = new ObjectResult(problemDetails)
        {
            StatusCode = exception.StatusCode
        };
        result.ContentTypes.Add("application/problem+json");
        return result;
    }

    private ObjectResult UploadProblem(FileIngestionException exception, CancelableBodyStream body)
    {
        measurement?.End(body.ConnectionLost
            ? UploadOutcome.Canceled
            : UploadOutcome.FromErrorCode(exception.Code));
        if (exception.RetryAfterSeconds is int retryAfterSeconds)
        {
            Response.Headers.RetryAfter = retryAfterSeconds.ToString(CultureInfo.InvariantCulture);
        }

        var problemDetails = new ProblemDetails
        {
            Status = exception.StatusCode,
            Title = exception.Title,
            Detail = exception.Message,
            Instance = HttpContext.Request.Path
        };
        problemDetails.Extensions["code"] = exception.Code;

        var result = new ObjectResult(problemDetails)
        {
            StatusCode = exception.StatusCode
        };
        result.ContentTypes.Add("application/problem+json");
        return result;
    }
}
