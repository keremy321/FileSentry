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

// The real client talks to a fake clamd over TCP, with a clock that only the tests move. ClamAvSelfTestIntegrationTests
// has the same with a real ClamAV.
public sealed class ClamAvSelfTestTests : IAsyncLifetime
{
    private readonly TimerClock _time = new();
    private readonly FakeClamd _clamd = new();
    private readonly CollectingLogger _logger = new();
    private readonly ClamAvSelfTest _selfTest;
    private readonly SelfTestedClamAvClient _scanner;

    public ClamAvSelfTestTests()
    {
        var client = new ClamAvClient(Options.Create(new ClamAvOptions
        {
            Port = _clamd.Port,
            TimeoutSeconds = 5,
            ScanTimeoutSeconds = 5
        }));
        _selfTest = new ClamAvSelfTest(client, _time, new RepeatedWarningFilter(_time), _logger);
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

    [Fact]
    public async Task Pass_IsRenewedEachMinute_AndAMissedTestIsNotRepeatedAtOnce()
    {
        await _selfTest.GetPassAsync(default);
        _time.Advance(ClamAvSelfTest.RenewAfter);
        await _selfTest.GetPassAsync(default);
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
    public async Task HasFailedSince_DoesNotDependOnAChangedClock()
    {
        DateTimeOffset before = _time.GetUtcNow();
        Assert.False(_selfTest.HasFailedSince(before));
        _clamd.SelfTestAnswer = _ => "stream: OK";
        _time.Advance(TimeSpan.FromMinutes(1));
        await _selfTest.GetPassAsync(default);
        Assert.True(_selfTest.HasFailedSince(before));
        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.False(_selfTest.HasFailedSince(_time.GetUtcNow()));

        _time.SetClock(before.AddHours(-1));
        Assert.False(_selfTest.HasFailedSince(_time.GetUtcNow()));
    }

    // docs/architecture.md promises this. A real ClamAV shows the time in ClamAvSelfTestIntegrationTests.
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

    private async Task<ClamAvScanResult> ScanAsync(string content) =>
        await _scanner.ScanAsync(new MemoryStream(System.Text.Encoding.ASCII.GetBytes(content)), default);

    private async Task<HealthStatus> CheckHealthAsync() =>
        (await new ClamAvSelfTestHealthCheck(_selfTest).CheckHealthAsync(new HealthCheckContext())).Status;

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
