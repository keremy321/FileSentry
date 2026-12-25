using System.Collections.Frozen;

namespace FileSentry.Api.Application.Files;

public enum UploadStep
{
    Receive = 0,
    Validate = 1,
    Store = 2,
    Commit = 3
}

// The values of filesentry.upload.outcome in docs/metrics.md.
public static class UploadOutcome
{
    public const string Accepted = "accepted";
    public const string Canceled = "canceled";
    public const string CommitUnknown = "commit_unknown";
    public const string Other = "other";

    private static readonly FrozenDictionary<string, string> ErrorCodes = new[]
    {
        "INVALID_MULTIPART", "FILE_REQUIRED", "MULTIPLE_FILES", "EMPTY_FILE", "FILE_TOO_LARGE",
        "UNSUPPORTED_EXTENSION", "INVALID_DOCX", "INVALID_FILE_SIGNATURE", "FILE_TYPE_MISMATCH",
        "UPLOAD_TIMEOUT", "UPLOAD_CONCURRENCY_LIMITED", "UPLOAD_RATE_LIMITED", "STORAGE_QUOTA_EXCEEDED",
        "STORAGE_CAPACITY_EXCEEDED", "SCAN_BACKLOG_FULL",
        "STORAGE_NOT_VERIFIED", "UPLOAD_FAILED"
    }.ToFrozenDictionary(code => code, code => code.ToLowerInvariant(), StringComparer.Ordinal);

    public static string FromErrorCode(string code) => ErrorCodes.GetValueOrDefault(code, Other);
}

// What the metrics need to know about one upload request. It only keeps numbers and fixed names, and
// nothing reads it to make a decision. It is registered only if metrics are exported.
public sealed class UploadMeasurement(TimeProvider timeProvider)
{
    private readonly long _startedTimestamp = timeProvider.GetTimestamp();
    private readonly TimeSpan[] _steps = new TimeSpan[Enum.GetValues<UploadStep>().Length];
    private UploadStep? _currentStep;
    private long _currentStepTimestamp;

    public string? Outcome { get; private set; }

    public long AcceptedBytes { get; private set; }

    public TimeSpan Elapsed => timeProvider.GetElapsedTime(_startedTimestamp);

    public TimeSpan GetDuration(UploadStep step) => _steps[(int)step];

    // Ends the current step and starts the given one, so no time counts twice. A step can be entered
    // again. Null means that the time belongs to no step.
    public void Enter(UploadStep? step)
    {
        long now = timeProvider.GetTimestamp();
        if (_currentStep is UploadStep ended)
        {
            _steps[(int)ended] += timeProvider.GetElapsedTime(_currentStepTimestamp, now);
        }

        _currentStep = step;
        _currentStepTimestamp = now;
    }

    public void Accept(long sizeBytes)
    {
        AcceptedBytes = sizeBytes;
        End(UploadOutcome.Accepted);
    }

    // The first outcome counts. An unknown commit also ends in a response with an error code.
    public void End(string outcome) => Outcome ??= outcome;
}
