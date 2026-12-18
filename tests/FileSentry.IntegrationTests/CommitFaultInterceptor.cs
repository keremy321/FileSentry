using System.Data.Common;
using FileSentry.Api.Domain.Auditing;
using FileSentry.Api.Domain.Files;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace FileSentry.IntegrationTests;

public enum CommitFault
{
    // The transaction really commits, then the acknowledgement is lost.
    LostAcknowledgement,

    // The commit call fails before COMMIT is sent; the caller's rollback ends the transaction.
    FailBeforeCommit,

    // The transaction is rolled back on the server, then the commit call fails.
    RollBackThenFail
}

// One-shot commit fault for the upload transaction, identified by its tracked UploadAccepted
// audit event, so maintenance or scanner transactions in the same host are never affected.
// The optional callback runs with the upload's file identifier before the fault is raised.
public sealed class CommitFaultInterceptor(
    CommitFault fault,
    Func<Guid, Task>? beforeFault = null) : DbTransactionInterceptor
{
    private int _fired;

    public Guid? FileId { get; private set; }

    public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default)
    {
        if (fault == CommitFault.LostAcknowledgement || !TryClaim(eventData.Context, out Guid fileId))
        {
            return result;
        }

        if (fault == CommitFault.RollBackThenFail)
        {
            await transaction.RollbackAsync(CancellationToken.None);
        }

        if (beforeFault is not null)
        {
            await beforeFault(fileId);
        }

        throw new TimeoutException("Simulated commit failure.");
    }

    public override async Task TransactionCommittedAsync(
        DbTransaction transaction,
        TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        if (fault != CommitFault.LostAcknowledgement || !TryClaim(eventData.Context, out Guid fileId))
        {
            return;
        }

        if (beforeFault is not null)
        {
            await beforeFault(fileId);
        }

        throw new TimeoutException("Simulated lost commit acknowledgement.");
    }

    // The upload transaction is the only one that tracks an UploadAccepted audit event.
    internal static Guid? FindUploadFileId(DbContext? context) =>
        FindAuditedFileId(context, AuditEventType.UploadAccepted);

    internal static Guid? FindAuditedFileId(DbContext? context, AuditEventType eventType) =>
        context?.ChangeTracker
            .Entries<AuditEvent>()
            .Where(entry => entry.Entity.EventType == eventType)
            .Select(entry => entry.Entity.FileRecordId)
            .FirstOrDefault();

    private bool TryClaim(DbContext? context, out Guid fileId)
    {
        fileId = Guid.Empty;
        if (FindUploadFileId(context) is not Guid uploadId
            || Interlocked.Exchange(ref _fired, 1) != 0)
        {
            return false;
        }

        fileId = uploadId;
        FileId = uploadId;
        return true;
    }
}

// A one-shot pause point. The paused operation waits until the test releases it; a bounded
// wait turns a forgotten release into a test failure instead of a hang.
public sealed class PauseGate
{
    private static readonly TimeSpan MaximumPause = TimeSpan.FromSeconds(60);

    private readonly TaskCompletionSource<Guid?> _reached =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _fired;

    // Completes with the file identifier known at the pause point, if any.
    public Task<Guid?> Reached => _reached.Task;

    public void Release() => _released.TrySetResult();

    public async Task PauseOnceAsync(Guid? fileId)
    {
        if (Interlocked.Exchange(ref _fired, 1) != 0)
        {
            return;
        }

        _reached.TrySetResult(fileId);
        await _released.Task.WaitAsync(MaximumPause);
    }

    public async Task<Guid?> WaitUntilReachedAsync() =>
        await Reached.WaitAsync(TimeSpan.FromSeconds(30));
}

// Pauses the first command matching a predicate, either before it is sent or after its
// results are available (for example after a row lock was granted).
public sealed class CommandPauseInterceptor(
    Func<DbCommand, bool> match,
    bool afterExecution = false) : DbCommandInterceptor
{
    public PauseGate Gate { get; } = new();

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        if (!afterExecution)
        {
            await PauseIfMatchAsync(command, eventData.Context);
        }

        return result;
    }

    public override async ValueTask<DbDataReader> ReaderExecutedAsync(
        DbCommand command,
        CommandExecutedEventData eventData,
        DbDataReader result,
        CancellationToken cancellationToken = default)
    {
        if (afterExecution)
        {
            await PauseIfMatchAsync(command, eventData.Context);
        }

        return result;
    }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        if (!afterExecution)
        {
            await PauseIfMatchAsync(command, eventData.Context);
        }

        return result;
    }

    public override async ValueTask<int> NonQueryExecutedAsync(
        DbCommand command,
        CommandExecutedEventData eventData,
        int result,
        CancellationToken cancellationToken = default)
    {
        if (afterExecution)
        {
            await PauseIfMatchAsync(command, eventData.Context);
        }

        return result;
    }

    public static bool HasParameter(DbCommand command, long value) => command.Parameters
        .Cast<DbParameter>()
        .Any(parameter => parameter.Value is long candidate && candidate == value);

    private async Task PauseIfMatchAsync(DbCommand command, DbContext? context)
    {
        if (!match(command))
        {
            return;
        }

        Guid? fileId = context?.ChangeTracker
            .Entries<FileRecord>()
            .Where(entry => entry.State == EntityState.Added)
            .Select(entry => (Guid?)entry.Entity.Id)
            .FirstOrDefault();
        await Gate.PauseOnceAsync(fileId);
    }
}

// Pauses the commit of the transaction that tracks an audit event of the given type, just
// before COMMIT is sent. For uploads (UploadAccepted) the record is inserted, the bytes are in
// quarantine and the per-file lock is held; for owner deletes (FileDeleted) the bytes are
// already removed while the row is still locked and unchanged in the database.
public sealed class CommitPauseInterceptor(AuditEventType auditedEvent = AuditEventType.UploadAccepted)
    : DbTransactionInterceptor
{
    public PauseGate Gate { get; } = new();

    public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default)
    {
        if (CommitFaultInterceptor.FindAuditedFileId(eventData.Context, auditedEvent) is Guid fileId)
        {
            await Gate.PauseOnceAsync(fileId);
        }

        return result;
    }
}
