using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using FileSentry.Api.Domain.Scanning;
using FileSentry.Api.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace FileSentry.Api.Infrastructure.Scanning;

// The application always has a ScanSpaceGuard. Without one, an answer of ClamAV does not depend on the free space.
public sealed class ClamAvClient(
    IOptions<ClamAvOptions> options,
    ScanSpaceGuard? spaceGuard = null) : IClamAvClient
{
    private const int MaximumResponseLength = 1024;
    private const int MaximumVersionLength = 256;
    private const int MaximumPingLength = 64;

    // ClamAV reports a file that exceeds one of its limits, such as the unpacked size, like a detection
    // with this name. It found nothing, but it did not scan everything either.
    private const string LimitReportPrefix = "Heuristics.Limits.Exceeded";

    private static readonly byte[] InStreamCommand = Encoding.ASCII.GetBytes("zINSTREAM\0");
    private static readonly byte[] VersionCommand = Encoding.ASCII.GetBytes("zVERSION\0");
    private static readonly byte[] PingCommand = Encoding.ASCII.GetBytes("zPING\0");

    // True if ClamAV answers and does not say that it has no signatures.
    public async Task<bool> PingAsync(CancellationToken cancellationToken) =>
        await CheckAsync(cancellationToken) is { Answers: true, ReportsMissingSignatures: false };

    // The version is only requested if ClamAV answers.
    public async Task<(bool Answers, bool ReportsMissingSignatures)> CheckAsync(CancellationToken cancellationToken)
    {
        string? response = await TrySendCommandAsync(
            PingCommand,
            MaximumPingLength,
            cancellationToken);
        bool answers = string.Equals(response, "PONG", StringComparison.Ordinal);
        return (answers, answers && ReportsMissingSignatures(await GetVersionAsync(cancellationToken)));
    }

    // The answer to VERSION as ClamAV sent it, or null if no complete one arrives in time. It is not
    // checked any further.
    public Task<string?> GetVersionAsync(CancellationToken cancellationToken) =>
        TrySendCommandAsync(VersionCommand, MaximumVersionLength, cancellationToken);

    // For the self-test: the answer as ClamAV sent it, or null if no complete one arrives in time. The content must
    // fit into one chunk.
    public Task<string?> ScanSmallContentAsync(byte[] content, CancellationToken cancellationToken)
    {
        byte[] length = new byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)content.Length);
        return TrySendCommandAsync(
            [.. InStreamCommand, .. length, .. content, .. new byte[sizeof(uint)]],
            MaximumResponseLength,
            cancellationToken);
    }

    // True if ClamAV scanned the content and gave a verdict, and false for an error.
    public static bool IsVerdict(string? answer) =>
        ParseResponse(answer) is { Result: not ScanAttemptResult.Failed }
            or { FailureCode: ScanFailureCode.ScannerSizeLimit };

    public Task<ClamAvScanResult> ScanAsync(Stream content, CancellationToken cancellationToken) =>
        ScanAsync(content, () => true, cancellationToken);

    // Asks once after the connection was made. If the answer is false, ClamAV gets no content and was not reached.
    public async Task<ClamAvScanResult> ScanAsync(
        Stream content,
        Func<bool> mayUseConnection,
        CancellationToken cancellationToken)
    {
        using ScanSpaceWatch? spaceWatch = spaceGuard?.Watch();
        ClamAvScanResult result = await ScanCoreAsync(content, mayUseConnection, cancellationToken);
        if (cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        // Infected stays infected: what ClamAV found is there, also if it did not see everything. Other failures stay as
        // they are, because too little space can have many effects, such as a lost connection.
        bool isClean = result.Result == ScanAttemptResult.Clean;
        if (spaceWatch is not null
            && (isClean || result is { Result: ScanAttemptResult.Failed, IsRetryable: true, CountsAsAttempt: true })
            && !spaceWatch.HadEnoughSpace())
        {
            // The file itself can be the cause, so this counts as an attempt. Otherwise it could block the others forever.
            ClamAvScanResult failure = isClean
                ? ClamAvScanResult.Failed(ScanFailureCode.ScannerError, isRetryable: true)
                : result;
            result = failure with { LackedSpace = true };
        }

        if (result.Result == ScanAttemptResult.Failed)
        {
            return result;
        }

        string? version = await TrySendCommandAsync(
            VersionCommand,
            MaximumVersionLength,
            cancellationToken);
        if (result.Result == ScanAttemptResult.Clean && ReportsMissingSignatures(version))
        {
            // The scan proves nothing, and the file is not the cause. So it waits, like during an outage.
            return ClamAvScanResult.NotReached(ScanFailureCode.ScannerUnavailable);
        }

        return result with
        {
            ScannerVersion = string.IsNullOrWhiteSpace(version)
                ? null
                : SanitizeMetadata(version, MaximumVersionLength)
        };
    }

    // Without its daily signatures ClamAV answers only "ClamAV 1.4.7", and also calls malware harmless.
    public static bool ReportsMissingSignatures(string? version)
    {
        string[] parts = version?.Split('/') ?? [];
        return parts.Length != 0
            && parts[0].StartsWith("ClamAV ", StringComparison.Ordinal)
            && !(parts.Length > 1
                && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int signatures)
                && signatures > 0);
    }

    private async Task<ClamAvScanResult> ScanCoreAsync(
        Stream content,
        Func<bool> mayUseConnection,
        CancellationToken cancellationToken)
    {
        ClamAvOptions configuredOptions = options.Value;
        using var timeoutSource = new CancellationTokenSource(
            TimeSpan.FromSeconds(configuredOptions.ScanTimeoutSeconds));
        using var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeoutSource.Token);
        byte[] contentBuffer = ArrayPool<byte>.Shared.Rent(
            configuredOptions.StreamChunkSizeBytes);
        // Set before the first content byte could leave, so a failed write counts as well.
        bool contentSent = false;

        try
        {
            // Before the connection, so that a slow or broken file cannot look like a failed connection.
            (int bytesRead, ClamAvScanResult? readFailure) = await ReadChunkAsync();
            if (readFailure is not null)
            {
                return readFailure;
            }

            using var tcpClient = new TcpClient();
            await tcpClient.ConnectAsync(
                configuredOptions.Host,
                configuredOptions.Port,
                linkedSource.Token);
            if (!mayUseConnection())
            {
                return ClamAvScanResult.NotReached(ScanFailureCode.ScannerUnavailable);
            }

            await using NetworkStream networkStream = tcpClient.GetStream();
            await networkStream.WriteAsync(InStreamCommand, linkedSource.Token);

            long totalBytes = 0;
            while (bytesRead > 0)
            {
                if (totalBytes > configuredOptions.MaximumStreamSizeBytes - bytesRead)
                {
                    return ClamAvScanResult.Failed(
                        ScanFailureCode.ScannerSizeLimit,
                        isRetryable: false);
                }

                byte[] lengthPrefix = new byte[sizeof(uint)];
                BinaryPrimitives.WriteUInt32BigEndian(lengthPrefix, (uint)bytesRead);
                await networkStream.WriteAsync(lengthPrefix, linkedSource.Token);
                contentSent = true;
                await networkStream.WriteAsync(
                    contentBuffer.AsMemory(0, bytesRead),
                    linkedSource.Token);
                totalBytes += bytesRead;

                (bytesRead, readFailure) = await ReadChunkAsync();
                if (readFailure is not null)
                {
                    return readFailure;
                }
            }

            contentSent = true;
            await networkStream.WriteAsync(new byte[sizeof(uint)], linkedSource.Token);
            await networkStream.FlushAsync(linkedSource.Token);
            string? response = await ReadTerminatedAsciiResponseAsync(
                networkStream,
                MaximumResponseLength,
                linkedSource.Token);
            return ParseResponse(response);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return ConnectionFailure(ScanFailureCode.Timeout, contentSent);
        }
        catch (Exception exception) when (exception is SocketException or IOException)
        {
            return ConnectionFailure(ScanFailureCode.ScannerUnavailable, contentSent);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(contentBuffer, clearArray: true);
        }

        async Task<(int BytesRead, ClamAvScanResult? Failure)> ReadChunkAsync()
        {
            try
            {
                int count = await content.ReadAsync(
                    contentBuffer.AsMemory(0, configuredOptions.StreamChunkSizeBytes),
                    linkedSource.Token);
                // A slow read can end after the timeout without an error.
                linkedSource.Token.ThrowIfCancellationRequested();
                return (count, null);
            }
            catch (IOException)
            {
                return (0, ClamAvScanResult.Failed(ScanFailureCode.StorageError, isRetryable: true));
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return (0, ClamAvScanResult.Failed(ScanFailureCode.Timeout, isRetryable: true));
            }
        }
    }

    private static ClamAvScanResult ConnectionFailure(ScanFailureCode failureCode, bool contentSent) =>
        contentSent
            ? ClamAvScanResult.Failed(failureCode, isRetryable: true)
            : ClamAvScanResult.NotReached(failureCode);

    private async Task<string?> TrySendCommandAsync(
        byte[] command,
        int maximumResponseLength,
        CancellationToken cancellationToken)
    {
        ClamAvOptions configuredOptions = options.Value;
        using var timeoutSource = new CancellationTokenSource(
            TimeSpan.FromSeconds(configuredOptions.TimeoutSeconds));
        using var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeoutSource.Token);

        try
        {
            using var tcpClient = new TcpClient();
            await tcpClient.ConnectAsync(
                configuredOptions.Host,
                configuredOptions.Port,
                linkedSource.Token);
            await using NetworkStream stream = tcpClient.GetStream();
            await stream.WriteAsync(command, linkedSource.Token);
            await stream.FlushAsync(linkedSource.Token);
            return await ReadTerminatedAsciiResponseAsync(
                stream,
                maximumResponseLength,
                linkedSource.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is OperationCanceledException or SocketException or IOException)
        {
            return null;
        }
    }

    private static ClamAvScanResult ParseResponse(string? response)
    {
        if (string.Equals(response, "stream: OK", StringComparison.Ordinal))
        {
            return ClamAvScanResult.Clean();
        }

        const string prefix = "stream: ";
        const string foundSuffix = " FOUND";
        if (response is not null
            && response.StartsWith(prefix, StringComparison.Ordinal)
            && response.EndsWith(foundSuffix, StringComparison.Ordinal))
        {
            string detectionName = response[
                prefix.Length..^foundSuffix.Length];
            if (detectionName.StartsWith(LimitReportPrefix, StringComparison.Ordinal))
            {
                return ClamAvScanResult.Failed(
                    ScanFailureCode.ScannerSizeLimit,
                    isRetryable: false);
            }

            if (!string.IsNullOrWhiteSpace(detectionName))
            {
                return ClamAvScanResult.Infected(
                    SanitizeMetadata(detectionName, MaximumVersionLength));
            }
        }

        if (response?.EndsWith(" ERROR", StringComparison.Ordinal) == true)
        {
            bool sizeLimit = response.Contains(
                "size limit exceeded",
                StringComparison.OrdinalIgnoreCase);
            return ClamAvScanResult.Failed(
                sizeLimit ? ScanFailureCode.ScannerSizeLimit : ScanFailureCode.ScannerError,
                isRetryable: !sizeLimit);
        }

        return ClamAvScanResult.Failed(
            ScanFailureCode.MalformedResponse,
            isRetryable: true);
    }

    private static async Task<string?> ReadTerminatedAsciiResponseAsync(
        NetworkStream stream,
        int maximumLength,
        CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[maximumLength];
        int length = 0;

        while (length < buffer.Length)
        {
            int bytesRead = await stream.ReadAsync(
                buffer.AsMemory(length),
                cancellationToken);
            if (bytesRead == 0)
            {
                return null;
            }

            int terminatorOffset = buffer
                .AsSpan(length, bytesRead)
                .IndexOfAny((byte)0, (byte)'\n');
            if (terminatorOffset >= 0)
            {
                int responseLength = length + terminatorOffset;
                ReadOnlySpan<byte> responseBytes = buffer.AsSpan(0, responseLength);
                if (responseBytes.ContainsAnyExceptInRange((byte)0x20, (byte)0x7E))
                {
                    return null;
                }

                return Encoding.ASCII.GetString(responseBytes).TrimEnd('\r');
            }

            length += bytesRead;
        }

        return null;
    }

    private static string SanitizeMetadata(string value, int maximumLength)
    {
        return new string(value
            .Select(character => char.IsControl(character) ? '_' : character)
            .Take(maximumLength)
            .ToArray());
    }
}
