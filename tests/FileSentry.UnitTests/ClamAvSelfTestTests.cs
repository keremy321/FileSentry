using FileSentry.Api.Domain.Scanning;
using FileSentry.Api.Infrastructure.Health;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Scanning;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.IntegrationTests;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FileSentry.UnitTests;

// The real client talks to a fake clamd over TCP, with a clock that only the tests move. RealClamAvSelfTestTests
// has the same with a real ClamAV.
public sealed class ClamAvSelfTestTests : IAsyncLifetime
{
    private readonly TimerClock _time = new();
    private readonly FakeClamd _clamd = new();
    private readonly CollectingLogger _logger = new();
    private readonly FakeDisk _disk = new();
    private readonly ClamAvSelfTest _selfTest;
    private readonly SelfTestedClamAvClient _scanner;

    public ClamAvSelfTestTests()
    {
        IOptions<ClamAvOptions> options = Options.Create(new ClamAvOptions
        {
            Port = _clamd.Port,
            TimeoutSeconds = 5,
            ScanTimeoutSeconds = 5,
            TemporaryDirectory = "/not-used"
        });
        // The directory is set, so the guard needs no storage.
        var spaceGuard = new ScanSpaceGuard(
            _disk,
            storagePaths: null!,
            options,
            new RepeatedWarningFilter(_time),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ScanSpaceGuard>.Instance);
        var client = new ClamAvClient(options, spaceGuard);
        _selfTest = new ClamAvSelfTest(client, _time, new RepeatedWarningFilter(_time), _logger, spaceGuard);
        _scanner = new SelfTestedClamAvClient(client, _selfTest);
    }

    public static TheoryData<string> Checks => [.. ClamAvSelfTestCheck.All.Select(check => check.Name)];

    public Task InitializeAsync()
    {
        _clamd.Start();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _clamd.DisposeAsync();

    [Fact]
    public async Task PassedTest_AllowsCleanFiles()
    {
        Assert.False(_selfTest.HasValidPass);

        ClamAvScanResult result = await ScanAsync("clean");

        Assert.Equal(ScanAttemptResult.Clean, result.Result);
        Assert.Equal(_clamd.Version, result.ScannerVersion);
        Assert.True(_selfTest.HasValidPass);
        Assert.Equal(1, _clamd.SelfTests);
        Assert.Equal(["clean"], _clamd.Scans);
        Assert.Empty(_logger.Entries);
    }

    [Theory]
    [MemberData(nameof(Checks))]
    public async Task WrongAnswer_StopsAllFiles_UntilATestPasses(string failingCheck)
    {
        Assert.True(await _scanner.PingAsync(default));
        // The opposite of the right answer: a finding is missing, or harmless content is reported.
        string wrong = failingCheck == "harmless" ? "stream: Heuristics.Limits.Exceeded.MaxRecursion FOUND" : "stream: OK";
        _clamd.SelfTestAnswer = check => check == failingCheck ? wrong : FakeClamd.PassSelfTest(check);
        _time.Advance(TimeSpan.FromSeconds(90));

        Assert.False(await _scanner.PingAsync(default));
        ClamAvScanResult result = await ScanAsync("clean");

        AssertUncounted(result);
        Assert.Empty(_clamd.Scans);
        Assert.True(_selfTest.HasFailed);
        Assert.False(_selfTest.HasValidPass);
        Assert.Equal(HealthStatus.Unhealthy, await CheckHealthAsync());
        (LogLevel level, string message) = Assert.Single(_logger.Entries);
        Assert.Equal(LogLevel.Error, level);
        Assert.Contains($"at the check {failingCheck}: ", message, StringComparison.Ordinal);
        Assert.Contains("(90 seconds)", message, StringComparison.Ordinal);

        _clamd.SelfTestAnswer = FakeClamd.PassSelfTest;
        _time.Advance(ClamAvSelfTest.RetryDelay);
        Assert.Equal(ScanAttemptResult.Clean, (await ScanAsync("clean")).Result);
        Assert.False(_selfTest.HasFailed);
        Assert.Equal(HealthStatus.Healthy, await CheckHealthAsync());
        Assert.Equal(LogLevel.Information, _logger.Entries[^1].Level);
    }

    // As while ClamAV loads its signatures. That is no wrong setting, so there is no error in the log.
    [Theory]
    [InlineData(null)]
    [InlineData("stream: Can't allocate memory ERROR")]
    [InlineData("something else")]
    public async Task MissingAnswer_StopsAllFiles_ButIsNoFailure(string? answer)
    {
        _clamd.SelfTestAnswer = check => check == "harmless" ? answer : FakeClamd.PassSelfTest(check);

        AssertUncounted(await ScanAsync("clean"));

        Assert.Empty(_clamd.Scans);
        Assert.False(_selfTest.HasFailed);
        Assert.True(_selfTest.IsMissed);
        Assert.Equal(LogLevel.Warning, Assert.Single(_logger.Entries).Level);
    }

    // The signatures that are left can still find the test text.
    [Fact]
    public async Task MissingDailySignatures_AreNoPass()
    {
        _clamd.Version = "ClamAV 1.4.7";

        Assert.Null(await _selfTest.GetPassAsync(default));
        Assert.Equal(0, _clamd.SelfTests);
    }

    // ClamAV answers every PING, so nothing else would show in readiness that files wait.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingDailySignatures_AreNotReady_AsLongAsTheyAreMissing(bool hadPassed)
    {
        ClamAvAvailability worker = CreateAvailability();
        string version = _clamd.Version;
        if (hadPassed)
        {
            Assert.True(await worker.CheckWhileIdleAsync(default));
            Assert.Equal(HealthStatus.Healthy, await CheckHealthAsync());
            _time.Advance(worker.NextCheckIn);
        }

        int testsBefore = _clamd.SelfTests;
        _clamd.Version = "ClamAV 1.4.7";
        DateTimeOffset end = _time.GetUtcNow().AddMinutes(20);
        while (_time.GetUtcNow() < end)
        {
            Assert.False(await worker.CheckWhileIdleAsync(default));
            Assert.False(await _scanner.PingAsync(default));
            Assert.Equal(HealthStatus.Unhealthy, await CheckHealthAsync());
            Assert.False(_selfTest.IsShownAsPassed);
            Assert.False(_selfTest.HasFailed);
            AssertUncounted(await ScanAsync("clean"));
            _time.Advance(worker.NextCheckIn);
        }

        Assert.Empty(_clamd.Scans);
        Assert.Equal(testsBefore, _clamd.SelfTests);
        _clamd.Version = version;
        Assert.True(await worker.CheckWhileIdleAsync(default));
        Assert.Equal(HealthStatus.Healthy, await CheckHealthAsync());
    }

    [Theory]
    [InlineData("clean", ScanAttemptResult.Failed)]
    [InlineData("infected", ScanAttemptResult.Infected)]
    public async Task FailureDuringAScan_NeverEndsWithClean_AndKeepsDetectedMalware(
        string content,
        ScanAttemptResult expected)
    {
        _clamd.Answer = scanned =>
        {
            _clamd.SelfTestAnswer = _ => "stream: OK";
            _time.Advance(TimeSpan.FromMinutes(2));
            Assert.Null(_selfTest.GetPassAsync(default).GetAwaiter().GetResult());
            // ClamAV is right again before the scan ends. The scan began before that.
            _clamd.SelfTestAnswer = FakeClamd.PassSelfTest;
            _time.Advance(TimeSpan.FromMinutes(2));
            Assert.NotNull(_selfTest.GetPassAsync(default).GetAwaiter().GetResult());
            return scanned == "infected" ? "stream: Test-Signature FOUND" : "stream: OK";
        };

        ClamAvScanResult result = await ScanAsync(content);

        Assert.Equal(expected, result.Result);
        Assert.Equal(expected == ScanAttemptResult.Failed ? ScanFailureCode.ScannerUnavailable : null, result.FailureCode);
        Assert.Equal(3, _clamd.SelfTests);
    }

    [Fact]
    public async Task ExpiredPass_NeedsANewTestBeforeClean()
    {
        _clamd.Answer = _ =>
        {
            _time.Advance(ClamAvSelfTest.MaximumAge + TimeSpan.FromSeconds(1));
            return "stream: OK";
        };
        Assert.Equal(ScanAttemptResult.Clean, (await ScanAsync("clean")).Result);
        Assert.Equal(2, _clamd.SelfTests);

        _clamd.Answer = _ =>
        {
            _time.Advance(ClamAvSelfTest.MaximumAge + TimeSpan.FromSeconds(1));
            _clamd.SelfTestAnswer = _ => "stream: OK";
            return "stream: OK";
        };
        AssertUncounted(await ScanAsync("clean"));
    }

    // Another version can be a reload of the signatures, but also another ClamAV.
    [Fact]
    public async Task OtherVersionAfterTheScan_NeedsANewTestBeforeClean()
    {
        Assert.Equal(ScanAttemptResult.Clean, (await ScanAsync("clean")).Result);
        Assert.Equal(ScanAttemptResult.Clean, (await ScanAsync("clean")).Result);
        Assert.Equal(1, _clamd.SelfTests);

        _clamd.Version = _clamd.Version.Replace("28221", "28222", StringComparison.Ordinal);
        Assert.Equal(ScanAttemptResult.Clean, (await ScanAsync("clean")).Result);
        Assert.Equal(2, _clamd.SelfTests);

        _clamd.Version = "ClamAV other/1/Thu Dec 24 06:26:25 2026";
        _clamd.SelfTestAnswer = _ => "stream: OK";
        AssertUncounted(await ScanAsync("clean"));
    }

    // The result is complete, so a ClamAV that stops answering right after it changes nothing about it.
    [Fact]
    public async Task NoVersionAfterTheScan_NeedsNoNewTest_WhileThePassCounts()
    {
        ClamAvSelfTestPass pass = (await _selfTest.GetPassAsync(default))!;

        Assert.True(await _selfTest.ConfirmAsync(pass, scannerVersion: null, default));
        Assert.Equal(1, _clamd.SelfTests);

        _time.Advance(ClamAvSelfTest.MaximumAge + TimeSpan.FromSeconds(1));
        _clamd.SelfTestAnswer = _ => null;
        Assert.False(await _selfTest.ConfirmAsync(pass, scannerVersion: null, default));
    }

    [Fact]
    public async Task LostConnection_NeedsANewTest()
    {
        Assert.True(await _scanner.PingAsync(default));
        await _clamd.StopAsync();
        Assert.False(await _scanner.PingAsync(default));
        Assert.False(_selfTest.HasValidPass);
        _clamd.SelfTestAnswer = _ => "stream: OK";
        _clamd.Start();

        Assert.False(await _scanner.PingAsync(default));
        Assert.True(_selfTest.HasFailed);
    }

    // The file can be the cause, so it must not be repeated without a limit.
    [Fact]
    public async Task LostConnectionAfterACleanAnswer_IsAFailedScanThatCounts()
    {
        _clamd.Answer = _ =>
        {
            _selfTest.ReportConnectionLost();
            return "stream: OK";
        };

        ClamAvScanResult result = await ScanAsync("clean");

        Assert.Equal(ScanAttemptResult.Failed, result.Result);
        Assert.True(result.CountsAsAttempt);
        Assert.True(result.IsRetryable);
    }

    [Fact]
    public async Task ScanWithoutAnAnswer_NeedsANewTest()
    {
        _clamd.Answer = _ => null;
        Assert.Equal(ScanAttemptResult.Failed, (await ScanAsync("breaks ClamAV")).Result);

        Assert.False(_selfTest.HasValidPass);
    }

    // Nothing noticed the restart, because no connection failed.
    [Theory]
    [InlineData(3)]
    [InlineData(40)]
    public async Task RestartWhileIdle_NeedsANewTestBeforeTheNextFile(int idleSeconds)
    {
        Assert.Equal(ScanAttemptResult.Clean, (await ScanAsync("clean")).Result);
        _clamd.SelfTestAnswer = _ => "stream: OK";
        _time.Advance(TimeSpan.FromSeconds(idleSeconds));

        AssertUncounted(await ScanAsync("clean"));

        Assert.False(await _scanner.PingAsync(default));
        Assert.Single(_clamd.Scans);
    }

    // ClamAV crashes right after the result. The next file must not become Clean with the test from before that.
    [Fact]
    public async Task RestartAfterAScanWithoutAVersion_NeedsANewTestBeforeTheNextFile()
    {
        string version = _clamd.Version;
        _clamd.Answer = _ =>
        {
            _time.Advance(ClamAvSelfTest.MaximumSilence / 2);
            _clamd.Version = null!;
            return "stream: OK";
        };
        ClamAvScanResult first = await ScanAsync("clean");
        Assert.Equal(ScanAttemptResult.Clean, first.Result);
        Assert.Null(first.ScannerVersion);
        _clamd.Version = version;
        _clamd.Answer = _ => "stream: OK";
        _clamd.SelfTestAnswer = _ => "stream: OK";
        _time.Advance(ClamAvSelfTest.MaximumSilence / 2 + TimeSpan.FromMilliseconds(1));

        AssertUncounted(await ScanAsync("clean"));
        Assert.Single(_clamd.Scans);
    }

    // The test was recent when the scan was requested, but ClamAV could be restarted before the connection was made.
    [Fact]
    public async Task SlowStartOfAScan_SendsNothing_AndTheNextTryTestsAgain()
    {
        var slow = new SlowStream(() => _time.Advance(ClamAvSelfTest.MaximumSilence + TimeSpan.FromSeconds(1)));

        AssertUncounted(await _scanner.ScanAsync(slow, default));

        Assert.Empty(_clamd.Scans);
        Assert.Equal(ScanAttemptResult.Clean, (await ScanAsync("clean")).Result);
        Assert.Equal(2, _clamd.SelfTests);
    }

    // The checks could otherwise come from a ClamAV before and one after a restart.
    [Fact]
    public async Task LongPauseWithinATest_IsNoPass()
    {
        _clamd.SelfTestAnswer = check =>
        {
            _time.Advance(check == "cab" ? ClamAvSelfTest.MaximumSilence + TimeSpan.FromSeconds(1) : TimeSpan.Zero);
            return FakeClamd.PassSelfTest(check);
        };

        Assert.Null(await _selfTest.GetPassAsync(default));
        Assert.True(_selfTest.IsMissed);
        Assert.False(_selfTest.HasFailed);
        // Not the text for a ClamAV that does not answer.
        Assert.Equal(
            (LogLevel.Warning,
                "ClamAV answers too slowly for the self-test at the check cab. Two checks in a row may take at most 2 seconds. "
                + "Files wait in quarantine until ClamAV is faster. Give it more processor time."),
            Assert.Single(_logger.Entries));
    }

    // The time counts from the start of the scan, because ClamAV can have answered at any moment after it.
    [Fact]
    public async Task SlowScan_IsClean_AndTheNextFileNeedsANewTest()
    {
        _clamd.Answer = _ =>
        {
            _time.Advance(ClamAvSelfTest.MaximumSilence + TimeSpan.FromSeconds(1));
            return "stream: OK";
        };

        Assert.Equal(ScanAttemptResult.Clean, (await ScanAsync("clean")).Result);
        Assert.Equal(1, _clamd.SelfTests);
        Assert.Equal(ScanAttemptResult.Clean, (await ScanAsync("clean")).Result);
        Assert.Equal(2, _clamd.SelfTests);
    }

    [Fact]
    public async Task Pass_IsRenewedEachMinute_WhileClamAvAnswers_AndAMissedTestIsNotRepeatedAtOnce()
    {
        await _selfTest.GetPassAsync(default);
        for (int seconds = 0; seconds < 60; seconds += 2)
        {
            _time.Advance(ClamAvSelfTest.MaximumSilence);
            Assert.True(seconds % 4 == 0 ? await _scanner.PingAsync(default) : (await ScanAsync("clean")).ScannerVersion is not null);
        }

        Assert.Equal(1, _clamd.SelfTests);
        _clamd.SelfTestAnswer = _ => "stream: OK";
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(await _selfTest.GetPassAsync(default));
        Assert.Null(await _selfTest.GetPassAsync(default));
        Assert.Equal(2, _clamd.SelfTests);
        _time.Advance(ClamAvSelfTest.RetryDelay);
        Assert.Null(await _selfTest.GetPassAsync(default));
        Assert.Equal(3, _clamd.SelfTests);
    }

    // One test every five minutes, and readiness and the metric do not change in between.
    [Fact]
    public async Task IdleFor20Minutes_TestsFourTimes_AndStaysReady()
    {
        ClamAvAvailability worker = CreateAvailability();
        Assert.True(await worker.CheckWhileIdleAsync(default));
        Assert.Equal(1, _clamd.SelfTests);

        await StayIdleAsync(worker, TimeSpan.FromMinutes(20), async () =>
        {
            Assert.True(_selfTest.IsShownAsPassed);
            Assert.Equal(HealthStatus.Healthy, await CheckHealthAsync());
        });

        Assert.Equal(1 + 4, _clamd.SelfTests);
        Assert.Equal(1 + 24, _clamd.Pings);
    }

    [Theory]
    [InlineData(180)]
    // The last test is less than a minute old then. But the answer to the regular check must not count for the file.
    [InlineData(50)]
    public async Task FileAfterAnIdleTime_NeedsItsOwnTest(int idleSeconds)
    {
        ClamAvAvailability worker = CreateAvailability();
        Assert.True(await worker.CheckWhileIdleAsync(default));
        await StayIdleAsync(worker, TimeSpan.FromSeconds(idleSeconds));
        Assert.Equal(1, _clamd.SelfTests);

        Assert.Equal(ScanAttemptResult.Clean, (await ScanAsync("clean")).Result);
        Assert.Equal(2, _clamd.SelfTests);

        // The same with a ClamAV that has wrong settings since then.
        await StayIdleAsync(worker, TimeSpan.FromSeconds(idleSeconds));
        _clamd.SelfTestAnswer = _ => "stream: OK";
        AssertUncounted(await ScanAsync("clean"));
        Assert.Single(_clamd.Scans);
        Assert.False(await worker.CheckWhileIdleAsync(default));
    }

    // The worker makes this check when a file waits, so that nothing is claimed if ClamAV fails.
    [Fact]
    public async Task CheckBeforeAClaimAfterIdleMinutes_TestsAtOnce()
    {
        ClamAvAvailability worker = CreateAvailability();
        Assert.True(await worker.CheckWhileIdleAsync(default));
        await StayIdleAsync(worker, TimeSpan.FromMinutes(3));
        _clamd.SelfTestAnswer = _ => "stream: OK";

        Assert.False(await worker.CheckAsync(default));
        Assert.Equal(2, _clamd.SelfTests);
    }

    [Fact]
    public async Task ReconnectWhileIdle_TestsAtOnce_AndAFailedTestIsRepeatedQuickly()
    {
        ClamAvAvailability worker = CreateAvailability();
        Assert.True(await worker.CheckWhileIdleAsync(default));
        await _clamd.StopAsync();
        _time.Advance(worker.NextCheckIn);
        Assert.False(await worker.CheckWhileIdleAsync(default));
        Assert.False(_selfTest.IsShownAsPassed);
        _clamd.SelfTestAnswer = _ => "stream: OK";
        _clamd.Start();

        for (int test = 2; test < 10; test++)
        {
            Assert.InRange(worker.NextCheckIn, TimeSpan.FromSeconds(1), ClamAvAvailability.MaximumRetryDelay);
            _time.Advance(worker.NextCheckIn);
            Assert.False(await worker.CheckWhileIdleAsync(default));
            Assert.Equal(test, _clamd.SelfTests);
            Assert.True(_selfTest.HasFailed);
            Assert.Equal(HealthStatus.Unhealthy, await CheckHealthAsync());
        }

        _clamd.SelfTestAnswer = FakeClamd.PassSelfTest;
        _time.Advance(worker.NextCheckIn);
        Assert.True(await worker.CheckWhileIdleAsync(default));
        Assert.Equal(HealthStatus.Healthy, await CheckHealthAsync());
        Assert.True(_selfTest.IsShownAsPassed);
    }

    // The pass before it is five minutes old and still valid. But no file may use it.
    [Fact]
    public async Task OneMissedTestWhileIdle_ChangesNeitherReadinessNorTheMetric_ButASecondOneDoes()
    {
        ClamAvAvailability worker = CreateAvailability();
        Assert.True(await worker.CheckWhileIdleAsync(default));
        foreach (int missedTests in new[] { 1, 2 })
        {
            await StayIdleAsync(worker, TimeSpan.FromSeconds(250));
            _clamd.SelfTestAnswer = _ => null;
            for (int missed = 1; missed <= missedTests; missed++)
            {
                _time.Advance(worker.NextCheckIn);
                Assert.False(await worker.CheckWhileIdleAsync(default));
                Assert.False(_selfTest.HasValidPass);
                Assert.Equal(missed == 1, _selfTest.IsShownAsPassed);
                Assert.Equal(missed == 1 ? HealthStatus.Healthy : HealthStatus.Unhealthy, await CheckHealthAsync());
                Assert.InRange(worker.NextCheckIn, TimeSpan.Zero, TimeSpan.FromSeconds(2));
            }

            AssertUncounted(await ScanAsync("clean"));
            _clamd.SelfTestAnswer = FakeClamd.PassSelfTest;
            _time.Advance(worker.NextCheckIn);
            Assert.True(await worker.CheckWhileIdleAsync(default));
            Assert.True(_selfTest.IsShownAsPassed);
            Assert.Equal(HealthStatus.Healthy, await CheckHealthAsync());
        }

        Assert.Empty(_clamd.Scans);
    }

    // ClamAV works, and only the disk is full. So nothing may look like a wrong setting.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithoutSpace_NoTestRuns_AndOnlyTheFilesWait(bool hadPassed)
    {
        ClamAvAvailability worker = CreateAvailability();
        if (hadPassed)
        {
            Assert.True(await worker.CheckWhileIdleAsync(default));
            _time.Advance(ClamAvSelfTest.RenewWhileIdleAfter + TimeSpan.FromSeconds(1));
        }

        int testsBefore = _clamd.SelfTests;
        _disk.IsFull = true;
        for (int look = 0; look < 30; look++)
        {
            Assert.True(await worker.CheckWhileIdleAsync(default));
            Assert.True(await worker.CheckAsync(default));
            Assert.True(_selfTest.LacksSpace);
            Assert.False(_selfTest.HasValidPass);
            AssertLackedSpace(await ScanAsync("clean"));
            Assert.Equal(HealthStatus.Healthy, await CheckHealthAsync());
            Assert.False(_selfTest.HasFailed);
            _time.Advance(TimeSpan.FromSeconds(10));
        }

        Assert.Equal(testsBefore, _clamd.SelfTests);
        Assert.Empty(_clamd.Scans);
        Assert.All(_logger.Entries, entry =>
        {
            Assert.Equal(LogLevel.Warning, entry.Level);
            Assert.StartsWith(
                "The self-test of ClamAV does not count, because the disk space", entry.Message, StringComparison.Ordinal);
        });
        Assert.Single(_logger.Entries);

        // Without a delay.
        _disk.IsFull = false;
        Assert.Equal(ScanAttemptResult.Clean, (await ScanAsync("clean")).Result);
        Assert.False(_selfTest.LacksSpace);
        Assert.Equal(testsBefore + 1, _clamd.SelfTests);
    }

    // The space can be back when the test ends. An answer that is wrong or missing can come from the full disk.
    [Theory]
    [InlineData("right")]
    [InlineData("stream: OK")]
    [InlineData(null)]
    public async Task SpaceThatWasMissingDuringATest_IsNoPassAndNoFailure(string? answer)
    {
        _clamd.SelfTestAnswer = check =>
        {
            if (check != "limits")
            {
                return FakeClamd.PassSelfTest(check);
            }

            int reads = _disk.FullReads;
            _disk.IsFull = true;
            Assert.True(SpinWait.SpinUntil(() => _disk.FullReads > reads, TimeSpan.FromSeconds(30)));
            _disk.IsFull = false;
            return answer == "right" ? FakeClamd.PassSelfTest(check) : answer;
        };

        AssertLackedSpace(await ScanAsync("clean"));

        Assert.Empty(_clamd.Scans);
        Assert.False(_selfTest.HasFailed);
        Assert.False(_selfTest.IsMissed);
        Assert.False(_selfTest.HasValidPass);
        Assert.StartsWith(
            "The self-test of ClamAV does not count", Assert.Single(_logger.Entries).Message, StringComparison.Ordinal);
        // This test sent something, so the next one waits a moment.
        Assert.Null(await _selfTest.GetPassAsync(default));
        Assert.Equal(1, _clamd.SelfTests);

        _clamd.SelfTestAnswer = FakeClamd.PassSelfTest;
        _time.Advance(ClamAvSelfTest.RetryDelay);
        Assert.Equal(ScanAttemptResult.Clean, (await ScanAsync("clean")).Result);
    }

    // The scan had enough space, but the new signatures need a test, which has none. The file is not the cause.
    [Fact]
    public async Task MissingSpaceAfterAScan_IsNotClean_AndNoAttempt()
    {
        Assert.True(await _scanner.PingAsync(default));
        _clamd.Answer = _ =>
        {
            _clamd.Version = _clamd.Version.Replace("28221", "28222", StringComparison.Ordinal);
            return "stream: OK";
        };
        // Enough for the end of a scan, but not for the start of the next one.
        _disk.AvailableBytes = ScanSpaceGuard.MinimumBytesToStart - 1;

        AssertLackedSpace(await ScanAsync("clean"));

        Assert.Single(_clamd.Scans);
        Assert.Equal(1, _clamd.SelfTests);
    }

    [Fact]
    public async Task MissingSpaceAfterAFailedTest_DoesNotHideTheFailure()
    {
        _clamd.SelfTestAnswer = _ => "stream: OK";
        Assert.False(await _scanner.PingAsync(default));
        _disk.IsFull = true;
        _time.Advance(TimeSpan.FromMinutes(1));

        Assert.False(await _scanner.PingAsync(default));
        AssertUncounted(await ScanAsync("clean"));

        Assert.True(_selfTest.HasFailed);
        Assert.False(_selfTest.LacksSpace);
        Assert.Equal(HealthStatus.Unhealthy, await CheckHealthAsync());
    }

    [Fact]
    public async Task ParallelCallers_ShareOneTest_AndNoneCanCancelIt()
    {
        using var canceled = new CancellationTokenSource();
        var reached = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        _clamd.SelfTestAnswer = check =>
        {
            reached.TrySetResult();
            release.Task.Wait();
            return FakeClamd.PassSelfTest(check);
        };
        Task<ClamAvSelfTestPass?> gone = _selfTest.GetPassAsync(canceled.Token);
        Task<ClamAvSelfTestPass?>[] callers =
            [.. Enumerable.Range(0, 50).Select(_ => _selfTest.GetPassAsync(default))];
        await reached.Task;
        await canceled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gone);
        release.SetResult();

        Assert.All(await Task.WhenAll(callers), Assert.NotNull);
        Assert.Equal(1, _clamd.SelfTests);
    }

    [Fact]
    public async Task HasFailedSince_IsTrueIfTheClockLeavesItOpen()
    {
        DateTimeOffset before = _time.GetUtcNow();
        Assert.False(_selfTest.HasFailedSince(before));
        _clamd.SelfTestAnswer = _ => "stream: OK";
        _time.Advance(TimeSpan.FromMinutes(1));
        await _selfTest.GetPassAsync(default);
        Assert.True(_selfTest.HasFailedSince(before));
        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.False(_selfTest.HasFailedSince(_time.GetUtcNow()));

        // Now nobody knows whether this time was before the failure.
        _time.SetClock(before.AddHours(-1));
        Assert.True(_selfTest.HasFailedSince(_time.GetUtcNow()));
        _time.Advance(TimeSpan.FromHours(2));
        Assert.False(_selfTest.HasFailedSince(_time.GetUtcNow()));

        // A scan of an earlier process, whose clock was ahead of this one.
        Assert.True(_selfTest.HasFailedSince(_time.GetUtcNow().AddHours(1)));
    }

    // The failure then has an earlier time than the scan before it.
    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    public async Task HasFailedSince_FindsAFailureAfterTheClockWasSetBack(int minutesLater)
    {
        Assert.Equal(ScanAttemptResult.Clean, (await ScanAsync("clean")).Result);
        DateTimeOffset scanStarted = _time.GetUtcNow();
        _time.SetClock(scanStarted.AddMinutes(-5));
        _time.Advance(TimeSpan.FromSeconds(90));
        _clamd.SelfTestAnswer = _ => "stream: OK";
        Assert.Null(await _selfTest.GetPassAsync(default));

        _time.Advance(TimeSpan.FromMinutes(minutesLater));

        Assert.True(_selfTest.HasFailedSince(scanStarted));
    }

    // docs/architecture.md promises this. A real ClamAV shows the time in RealClamAvSelfTestTests.
    [Fact]
    public void Contents_AreSmall()
    {
        Assert.InRange(ClamAvSelfTestCheck.All.Sum(check => check.Content.Length), 1, 100 * 1024);
        Assert.All(ClamAvSelfTestCheck.All, check => Assert.False(check.IsExpected(null)));
    }

    private static void AssertUncounted(ClamAvScanResult result)
    {
        Assert.Equal(ScanAttemptResult.Failed, result.Result);
        Assert.Equal(ScanFailureCode.ScannerUnavailable, result.FailureCode);
        Assert.False(result.CountsAsAttempt);
    }

    private static void AssertLackedSpace(ClamAvScanResult result)
    {
        AssertUncounted(result);
        Assert.True(result.LackedSpace);
    }

    private ClamAvAvailability CreateAvailability() => new(
        _scanner,
        _time,
        new RepeatedWarningFilter(_time),
        Microsoft.Extensions.Logging.Abstractions.NullLogger<ClamAvAvailability>.Instance);

    // Like the worker without files.
    private async Task StayIdleAsync(ClamAvAvailability worker, TimeSpan duration, Func<Task>? afterEachSecond = null)
    {
        for (int second = 0; second < duration.TotalSeconds; second++)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            if (worker.NextCheckIn == TimeSpan.Zero)
            {
                Assert.True(await worker.CheckWhileIdleAsync(default));
            }

            if (afterEachSecond is not null)
            {
                await afterEachSecond();
            }
        }
    }

    private async Task<ClamAvScanResult> ScanAsync(string content) =>
        await _scanner.ScanAsync(new MemoryStream(System.Text.Encoding.ASCII.GetBytes(content)), default);

    private async Task<HealthStatus> CheckHealthAsync() =>
        (await new ClamAvSelfTestHealthCheck(_selfTest).CheckHealthAsync(new HealthCheckContext())).Status;

    private sealed class SlowStream(Action whileReading) : MemoryStream("clean"u8.ToArray())
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int count = await base.ReadAsync(buffer, cancellationToken);
            whileReading();
            return count;
        }
    }

    private sealed class FakeDisk : ITemporarySpaceProbe
    {
        private volatile bool _isFull;
        private int _fullReads;

        public bool IsFull { get => _isFull; set => _isFull = value; }

        public long AvailableBytes { get; set; } = 1L << 50;

        public int FullReads => Volatile.Read(ref _fullReads);

        public TemporarySpace Read(string directoryPath)
        {
            if (IsFull)
            {
                Interlocked.Increment(ref _fullReads);
                return new TemporarySpace(0, 1L << 40);
            }

            return new TemporarySpace(AvailableBytes, 1L << 40);
        }
    }

    private sealed class CollectingLogger : ILogger<ClamAvSelfTest>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Information)
            {
                Entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }
}
