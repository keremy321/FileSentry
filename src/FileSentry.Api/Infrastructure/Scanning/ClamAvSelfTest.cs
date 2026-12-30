using System.Globalization;
using FileSentry.Api.Infrastructure.Storage;

namespace FileSentry.Api.Infrastructure.Scanning;

// Checks that ClamAV still finds a test text, reports what it did not scan completely, and has the signatures of
// FileSentry. Nothing becomes Clean without a valid pass. The API cannot see the settings of ClamAV, so this is
// the only way to notice wrong ones. docs/architecture.md ("Self-test of ClamAV") describes the states.
//
// ClamAV can give wrong answers if it has too little space for its temporary files. So a test counts only with enough space,
// like a scan, and otherwise says nothing about ClamAV. The application always has a ScanSpaceGuard.
//
// Any number of callers share one running test.
public sealed class ClamAvSelfTest(
    ClamAvClient client,
    TimeProvider timeProvider,
    RepeatedWarningFilter warningFilter,
    ILogger<ClamAvSelfTest> logger,
    ScanSpaceGuard? spaceGuard = null)
{
    // A Clean result needs a pass that is not older than this.
    public static readonly TimeSpan MaximumAge = TimeSpan.FromMinutes(10);

    // Much earlier than necessary, while files are scanned one after the other.
    public static readonly TimeSpan RenewAfter = TimeSpan.FromMinutes(1);

    // While no file waits, a test only shows wrong settings early in the log, in readiness, and in the metric. A little less
    // than five minutes, because the worker checks every 50 seconds. MaximumAge leaves time to repeat a missed test.
    public static readonly TimeSpan RenewWhileIdleAfter = TimeSpan.FromSeconds(290);

    // ClamAV needs longer than this to start, because it loads its signatures first. So if it answered a moment ago, it is
    // still the one that passed. After a longer silence it can have been restarted with other settings.
    // RealClamAvSelfTestTests measures the start.
    public static readonly TimeSpan MaximumSilence = TimeSpan.FromSeconds(2);

    // Without a pass, each caller would otherwise start the next test.
    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

    // Normally less than a second. Without a limit for all checks together, a slow ClamAV could hold a file for minutes.
    public static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(30);

    private readonly Lock _lock = new();
    private Task<ClamAvSelfTestPass?>? _run;
    private ClamAvSelfTestPass? _pass;
    private long _runs;

    // When the last request was sent that ClamAV answered.
    private long _answeredTimestamp;

    // Grows whenever earlier passes stop counting: after a test without a pass and after a lost connection.
    private long _period;
    private long? _missedTimestamp;
    private bool _lastRunMissed;
    private bool _lacksSpace;

    // The last pass for readiness and the metric. It outlasts one test without an answer, but never decides about a file.
    private ClamAvSelfTestPass? _shownPass;
    private ClamAvSelfTestCheck? _failedCheck;
    private DateTimeOffset? _lastPassedAtUtc;
    private long? _failedTimestamp;
    private long _failures;

    // The largest difference between the clock and the timestamps so far. It falls only if the clock is set back.
    private TimeSpan? _largestClockOffset;

    // True if a Clean result could be stored now.
    public bool HasValidPass
    {
        get
        {
            lock (_lock)
            {
                return IsValid(_pass, MaximumAge);
            }
        }
    }

    // For the metric: like HasValidPass, but one test without an answer changes nothing.
    public bool IsShownAsPassed
    {
        get
        {
            lock (_lock)
            {
                return IsValid(_shownPass, MaximumAge);
            }
        }
    }

    // For readiness: true after a wrong answer, or after two tests in a row without an answer, until one passes. One is
    // enough without an earlier pass. False before the first test, and after a connection was lost, because that alone says
    // nothing about ClamAV.
    public bool IsMissed
    {
        get
        {
            lock (_lock)
            {
                return _lastRunMissed && !IsValid(_shownPass, MaximumAge);
            }
        }
    }

    // True if ClamAV gave a wrong answer, until a test passes. An answer that is missing, as while ClamAV loads its
    // signatures, does not count here.
    public bool HasFailed
    {
        get
        {
            lock (_lock)
            {
                return _failedCheck is not null;
            }
        }
    }

    // True if the last test did not count because of the space for the temporary files of ClamAV, and nothing else is known
    // to be wrong. Files wait then, but the state for readiness and the metric stays as it was.
    public bool LacksSpace
    {
        get
        {
            lock (_lock)
            {
                return _lacksSpace && _failedCheck is null;
            }
        }
    }

    // How many tests had a wrong answer.
    public long Failures
    {
        get
        {
            lock (_lock)
            {
                return _failures;
            }
        }
    }

    // Before a scan or a promotion. Null if ClamAV must not decide about a file now. Tests first if the last pass or the
    // last answer is not recent.
    public Task<ClamAvSelfTestPass?> GetPassAsync(CancellationToken cancellationToken) =>
        GetPassAsync(isIdle: false, cancellationToken);

    // For the regular check while no file waits. The pass must not decide about a file.
    public Task<ClamAvSelfTestPass?> GetPassWhileIdleAsync(CancellationToken cancellationToken) =>
        GetPassAsync(isIdle: true, cancellationToken);

    private async Task<ClamAvSelfTestPass?> GetPassAsync(bool isIdle, CancellationToken cancellationToken)
    {
        Task<ClamAvSelfTestPass?> run;
        lock (_lock)
        {
            ObserveClock();
            if (isIdle ? IsValid(_pass, RenewWhileIdleAfter) : IsValid(_pass, RenewAfter) && HasAnsweredRecently)
            {
                return _pass;
            }

            if (_run is not { IsCompleted: false }
                && _missedTimestamp is long missed
                && timeProvider.GetElapsedTime(missed) < RetryDelay)
            {
                return null;
            }

            run = StartOrJoin();
        }

        return await run.WaitAsync(cancellationToken);
    }

    // After a scan with the result Clean. True if the pass from before the scan still counts, or if ClamAV passes again
    // and no test failed and no connection was lost in between. The version changes with a reload of the signatures
    // and can show that another ClamAV answers. A missing one shows nothing, so the pass before the scan counts.
    public async Task<bool> ConfirmAsync(
        ClamAvSelfTestPass before,
        string? scannerVersion,
        CancellationToken cancellationToken)
    {
        long? lastRunBefore = null;
        while (true)
        {
            Task<ClamAvSelfTestPass?> run;
            lock (_lock)
            {
                lastRunBefore ??= _runs;
                if (before.Period != _period)
                {
                    return false;
                }

                if (IsValid(_pass, MaximumAge)
                    && (_pass!.Run > lastRunBefore
                        || scannerVersion is null
                        || string.Equals(_pass.ScannerVersion, scannerVersion, StringComparison.Ordinal)))
                {
                    return true;
                }

                run = StartOrJoin();
            }

            await run.WaitAsync(cancellationToken);
        }
    }

    // For the connection of a scan, before any content is sent. False if the pass can be from before a restart.
    public bool IsStillCurrent(ClamAvSelfTestPass pass)
    {
        lock (_lock)
        {
            return pass.Period == _period && HasAnsweredRecently;
        }
    }

    public long GetTimestamp() => timeProvider.GetTimestamp();

    // Only for an answer of the ClamAV that passed. The time is from before the request, because nobody knows when exactly
    // ClamAV answered.
    public void ReportAnswered(ClamAvSelfTestPass pass, long requestedTimestamp)
    {
        lock (_lock)
        {
            if (pass.Period == _period && requestedTimestamp > _answeredTimestamp)
            {
                _answeredTimestamp = requestedTimestamp;
            }
        }
    }

    // ClamAV can be another one, or have other settings, when it is back.
    public void ReportConnectionLost()
    {
        lock (_lock)
        {
            _period++;
            _pass = null;
            _shownPass = null;
            _missedTimestamp = null;
        }
    }

    // ClamAV answers, but says that it has no daily signatures. Counts like a missed test, but shows at once.
    public void ReportMissingSignatures()
    {
        lock (_lock)
        {
            _period++;
            _pass = null;
            _shownPass = null;
            _lastRunMissed = true;
            _missedTimestamp = timeProvider.GetTimestamp();
        }
    }

    // Whether ClamAV was found to give wrong answers at this time or later, as far as this process knows. After the clock
    // was set back, this is also true if it is not certain.
    public bool HasFailedSince(DateTimeOffset time)
    {
        lock (_lock)
        {
            ObserveClock();
            return _failedTimestamp is long failed
                && (time > timeProvider.GetUtcNow()
                    || DateTimeOffset.UnixEpoch + timeProvider.GetElapsedTime(0, failed) + _largestClockOffset >= time);
        }
    }

    private bool HasAnsweredRecently => timeProvider.GetElapsedTime(_answeredTimestamp) <= MaximumSilence;

    private void ObserveClock()
    {
        TimeSpan offset = timeProvider.GetUtcNow() - DateTimeOffset.UnixEpoch
            - timeProvider.GetElapsedTime(0, timeProvider.GetTimestamp());
        _largestClockOffset = _largestClockOffset > offset ? _largestClockOffset : offset;
    }

    private bool IsValid(ClamAvSelfTestPass? pass, TimeSpan maximumAge) =>
        pass is not null && timeProvider.GetElapsedTime(pass.StartedTimestamp) <= maximumAge;

    // Belongs to all callers, so none of them can cancel it.
    private Task<ClamAvSelfTestPass?> StartOrJoin()
    {
        if (_run is not { IsCompleted: false })
        {
            long number = ++_runs;
            long period = _period;
            _run = Task.Run(() => RunAsync(number, period), CancellationToken.None);
        }

        return _run;
    }

    private async Task<ClamAvSelfTestPass?> RunAsync(long number, long period)
    {
        // The same rule as before a scan. Nothing was sent, so the next caller can try again at once.
        if (spaceGuard?.HasSpaceToStart() == false)
        {
            return EndWithoutSpace(missedTimestamp: null);
        }

        long started = timeProvider.GetTimestamp();
        string? version = null;
        ClamAvSelfTestCheck? missedCheck = null;
        string? answer = null;
        bool isTooSlow = false;
        long lastRequested = started;
        using var timeLimit = new CancellationTokenSource(TimeLimit, timeProvider);
        // One for all checks. It takes a measurement at the start and every 50 ms.
        using ScanSpaceWatch? spaceWatch = spaceGuard?.Watch();
        try
        {
            version = await client.GetVersionAsync(timeLimit.Token);
            lastRequested = timeProvider.GetTimestamp();
            foreach (ClamAvSelfTestCheck check in ClamAvSelfTestCheck.All)
            {
                missedCheck = check;
                if (ClamAvClient.ReportsMissingSignatures(version))
                {
                    break;
                }

                long previous = lastRequested;
                lastRequested = timeProvider.GetTimestamp();
                answer = await client.ScanSmallContentAsync(check.Content, timeLimit.Token);
                if (!check.IsExpected(answer))
                {
                    break;
                }

                if (timeProvider.GetElapsedTime(previous) > MaximumSilence)
                {
                    // The checks before this one can be from before a restart. A ClamAV that is always so slow never passes.
                    isTooSlow = true;
                    answer = null;
                    break;
                }

                missedCheck = null;
            }
        }
        catch (OperationCanceledException)
        {
            missedCheck ??= ClamAvSelfTestCheck.All[0];
            answer = null;
        }
        catch (Exception exception)
        {
            missedCheck ??= ClamAvSelfTestCheck.All[0];
            answer = null;
            logger.LogError(
                "The self-test of ClamAV could not run ({ExceptionType}, error {ErrorCode}).",
                exception.GetType().Name,
                exception.HResult);
        }

        // Also after a wrong or a missing answer, because the space can be the only reason for it.
        if (spaceWatch?.HadEnoughSpace() == false)
        {
            return EndWithoutSpace(timeProvider.GetTimestamp());
        }

        // Only a result can be wrong. Everything else is like no answer.
        bool isWrong = missedCheck is not null && ClamAvClient.IsVerdict(answer);
        DateTimeOffset now = timeProvider.GetUtcNow();
        DateTimeOffset? lastPassedAtUtc;
        bool hadFailed;
        ClamAvSelfTestPass? pass = null;
        lock (_lock)
        {
            _lacksSpace = false;
            lastPassedAtUtc = _lastPassedAtUtc;
            hadFailed = _failedCheck is not null;
            if (missedCheck is null)
            {
                _answeredTimestamp = lastRequested;
                _lastRunMissed = false;
                _failedCheck = null;
                _missedTimestamp = null;
                _lastPassedAtUtc = now;
                // After a connection was lost during the test, its parts can come from different ClamAVs.
                pass = period == _period ? new ClamAvSelfTestPass(number, period, started, version) : null;
                _pass = pass;
                _shownPass = pass;
            }
            else
            {
                _period++;
                _pass = null;
                if (isWrong || _lastRunMissed)
                {
                    _shownPass = null;
                }

                _lastRunMissed = true;
                _missedTimestamp = timeProvider.GetTimestamp();
                if (isWrong)
                {
                    _failedCheck = missedCheck;
                    _failedTimestamp = _missedTimestamp;
                    _failures++;
                }
            }
        }

        Log(missedCheck, isWrong, isTooSlow, hadFailed, lastPassedAtUtc, now);
        return pass;
    }

    // Earlier passes stop counting for files. A failure from before stays, and nothing else changes.
    private ClamAvSelfTestPass? EndWithoutSpace(long? missedTimestamp)
    {
        lock (_lock)
        {
            _period++;
            _pass = null;
            _lacksSpace = true;
            _missedTimestamp = missedTimestamp;
        }

        logger.Log(
            warningFilter.GetLevel("clamav-self-test-space", LogLevel.Warning, LogLevel.Debug),
            "The self-test of ClamAV does not count, because the disk space for the temporary files of ClamAV was too low, or could not be measured often enough. This says nothing about the settings and signatures of ClamAV. Files wait in quarantine until there is enough space.");
        return null;
    }

    private void Log(
        ClamAvSelfTestCheck? missedCheck,
        bool isWrong,
        bool isTooSlow,
        bool hadFailed,
        DateTimeOffset? lastPassedAtUtc,
        DateTimeOffset now)
    {
        // The start of the period in which files can have become Clean without a complete scan.
        string period = lastPassedAtUtc is DateTimeOffset passed
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"since {passed:yyyy-MM-dd HH:mm:ss} UTC ({(long)(now - passed).TotalSeconds} seconds)")
            : "since before this process started";
        if (missedCheck is null)
        {
            if (hadFailed)
            {
                logger.LogInformation(
                    "ClamAV passed its self-test again. It had not passed {Period}. Waiting files are scanned now.",
                    period);
            }
        }
        else if (isWrong)
        {
            logger.Log(
                warningFilter.GetLevel($"clamav-self-test-{missedCheck.Name}", LogLevel.Error, LogLevel.Debug),
                "ClamAV failed its self-test at the check {Check}: {Problem} Files wait in quarantine, and none becomes Clean until ClamAV passes. It has not passed {Period}. Check the files again that became Clean in that time.",
                missedCheck.Name,
                missedCheck.Problem,
                period);
        }
        else if (isTooSlow)
        {
            logger.Log(
                warningFilter.GetLevel("clamav-self-test-slow", LogLevel.Warning, LogLevel.Debug),
                "ClamAV answers too slowly for the self-test at the check {Check}. Two checks in a row may take at most {Seconds} seconds. Files wait in quarantine until ClamAV is faster. Give it more processor time.",
                missedCheck.Name,
                MaximumSilence.TotalSeconds);
        }
        else
        {
            // Normal while ClamAV starts or loads its signatures.
            logger.Log(
                warningFilter.GetLevel("clamav-self-test-unanswered", LogLevel.Warning, LogLevel.Debug),
                "ClamAV did not answer its self-test with a result at the check {Check}. Files wait in quarantine until it does.",
                missedCheck.Name);
        }
    }
}

// A successful self-test. The time is from its start.
public sealed record ClamAvSelfTestPass(long Run, long Period, long StartedTimestamp, string? ScannerVersion);
