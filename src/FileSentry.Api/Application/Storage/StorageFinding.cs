namespace FileSentry.Api.Application.Storage;

public enum StorageArea
{
    Temp = 0,
    Quarantine = 1,
    Clean = 2,
    Records = 3
}

// Report vocabulary for storage maintenance. Only ExpiredTempFile, OrphanedFile,
// DeletedRecordFile, ExpiredFailedScan, ExpiredDeletedRecord, and InterruptedPromotion can be
// resolved by an action; every other finding is report-only.
public enum StorageFinding
{
    // Never counted.
    Consistent = 0,
    UnverifiableRoot = 1,
    UnexpectedEntry = 2,
    UnverifiableEntry = 3,
    FutureTimestamp = 4,
    RecentEntry = 5,
    InFlightEntry = 6,
    RecordBusy = 7,
    CircuitOpen = 8,
    ExpiredTempFile = 9,
    OrphanedFile = 10,
    DeletedRecordFile = 11,
    MissingBytes = 12,
    SizeMismatch = 13,
    DuplicateCopy = 14,
    MisplacedCopy = 15,
    UnpromotedCopy = 16,
    ExpiredFailedScan = 17,
    ExpiredDeletedRecord = 18,

    // A retained copy has the recorded size but not the recorded SHA-256.
    ContentMismatch = 19,

    // A retained record's promotion left its temporary copy in clean storage.
    InterruptedPromotion = 20
}
