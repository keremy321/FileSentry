# Architecture

## System shape

FileSentry is a .NET 10 modular monolith. One ASP.NET Core process hosts the HTTP
API and the durable scanner `BackgroundService`. PostgreSQL is the workflow source
of truth; local storage holds bytes under generated names; ClamAV scans streamed
content over TCP.

```mermaid
flowchart LR
    Client[JWT user or API-key service] --> API
    subgraph Compose[Private Compose network]
        API[ASP.NET Core API + scanner BackgroundService]
        Migrate[One-shot migration service]
        DB[(PostgreSQL 17)]
        Storage[(Persistent temp / quarantine / clean volumes)]
        ClamAV[ClamAV clamd]
        API --> DB
        API --> Storage
        API -->|INSTREAM bytes| ClamAV
        Migrate --> DB
    end
```

The worker runs in the same non-root deployable image and process as the API. The
migration service uses that image with a finite `--migrate` command before API
startup. Only the API port is published; PostgreSQL and ClamAV stay internal.

## Component responsibilities

### HTTP API

- registers users and issues short-lived JWT access tokens;
- authenticates one externally configured service identity for owner-scoped file
  operations without granting authentication-management or administrative access;
- streams a single authenticated multipart upload while enforcing the actual
  10 MiB limit and calculating SHA-256;
- verifies allowed extensions against server-detected PDF, PNG, JPEG, or valid Word
  Open XML DOCX content;
- enforces the owner's storage quota inside the ingestion transaction: a
  transaction-scoped advisory lock keyed by owner serializes that owner's quota
  decisions, then retained usage is summed before the record is inserted;
- reserves disk space for each upload before reading its body and enforces the optional
  total storage cap (see [Storage capacity](#storage-capacity));
- creates a durable `PendingScan` record only when bytes and metadata can be
  committed safely (see [Ingestion and storage coordination](#ingestion-and-storage-coordination));
- returns only owner-scoped metadata and streams only owner-scoped `Clean` bytes;
- coordinates deletion with current scanner state and audit persistence.

### PostgreSQL

PostgreSQL contains Identity users, `FileRecord`, `ScanAttempt`, and `AuditEvent`
rows. File status, ownership, retry timing, active scan claims, and storage state are
database decisions. A file appearing in a directory never makes it downloadable by
itself.

### Scanner worker

The worker claims eligible jobs with PostgreSQL row locks, persists `Scanning` and
attempt state, sends the quarantine stream through ClamAV `INSTREAM`, and classifies
the complete response. Clean files are promoted, infected bytes are deleted, and
inconclusive results fail closed. Retries are bounded and stale claims are
recoverable after process termination.

### Storage

`Storage:RootPath` resolves to a fixed trusted root outside the web root. At startup
the application creates:

```text
data/
|-- temp/
|-- quarantine/
`-- clean/
```

Paths combine those roots only with generated names. Original filenames are safe
display/download metadata. Storage is not exposed by static-file middleware.

### Storage maintenance

A second `BackgroundService` runs `StorageMaintenanceRunner` on an interval. A run
first takes the session advisory lock `StorageLockKeys.MaintenanceRunKey`, so at
most one run executes across processes. It then performs these passes in order:

1. verify the temp, quarantine, and clean roots;
2. remove expired temp files;
3. check retained records against their bytes;
4. check quarantine entries;
5. check clean entries;
6. apply failed-scan retention;
7. purge deleted records.

`ReportOnly` (the default) only counts and logs. `Enforce` changes only:

- expired temp files;
- bytes with no record or a `Deleted` record;
- opted-in terminal failed scans past their retention. These are charged records:
  maintenance removes their bytes and releases the charge only after observing the
  expected copy in the record's own area;
- `Deleted` records past their retention without infected evidence.

Directories are streamed and checked against the database in batches of at most
500. Candidate lists are capped at `MaximumActionsPerPass` (plus one, to trip the
circuit breaker), and counters are fixed-size, so memory does not grow with
directory or table size. Run time does.

Roots are verified at the start of each run. Failed-scan retention additionally
re-verifies both areas immediately before and after each removal; temp and orphan
removals rely on the start-of-run verification. An area whose enumeration fails is
excluded from the rest of the run. A missing parent directory, or a parent that is a
link, never counts as confirmed absence. This applies to owner deletion and to
infected cleanup as well.

Failed-scan retention walks eligible records in keyset pages ordered by
`(ScanCompletedAtUtc, Id)`. It locks each row with `FOR UPDATE SKIP LOCKED`; it
does not use the per-file advisory lock. `MaximumActionsPerPass` limits removal
attempts, not inspections, so missing, mismatched, unverifiable, or locked records
cannot starve newer ones. A verified record whose unlink keeps failing still uses
part of the budget on every run. The cursor must strictly advance in PostgreSQL's
`(timestamptz, uuid)` order, so anomalous timestamps that do not round-trip stop
the pass instead of repeating pages. Temp retention
still acts only on the oldest `MaximumActionsPerPass` expired files. Persistently
locked or unreadable old temp files can therefore delay newer ones.

### ClamAV

Readiness uses `PING`; scans use `INSTREAM`. The application sends file bytes rather
than filesystem paths, and the scanner has no access to FileSentry storage. Compose
does not publish the unencrypted/unauthenticated ClamAV TCP port to the host.

## Durable state model

```mermaid
stateDiagram-v2
    [*] --> PendingScan
    PendingScan --> Scanning
    Scanning --> Clean
    Scanning --> Infected
    Scanning --> ScanFailed
    ScanFailed --> PendingScan: retryable and attempts remain
    PendingScan --> Deleted
    Scanning --> Deleted
    Clean --> Deleted
    Infected --> Deleted
    ScanFailed --> Deleted
```

Only `Clean` plus a matching clean-storage state permits download. `ScanFailed` is
never treated as clean.

## Ingestion and storage coordination

Invariant: `FileRecords` rows are inserted only by ingestion, only while holding
`pg_advisory_xact_lock(StorageLockKeys.GetFileKey(id))`, before any bytes for `id`
exist under quarantine or clean. The orphan passes therefore act on a quarantine or
clean file only after taking the same per-file lock non-blockingly and re-checking
the row in a fresh READ COMMITTED snapshot. A committed record can never be treated
as an orphan.

- **Lock order.** The owner quota lock is taken first, then the total-capacity lock
  `StorageLockKeys.TotalCapacityKey` (only when the total cap is enabled), then the
  per-file lock. All three are transaction-scoped and are taken only after the request
  body has been read and validated. No cycle is possible:
  - only ingestion waits for these locks, and it always takes them in this order;
  - maintenance never waits for any of them: it uses `pg_try_advisory_xact_lock` and
    `FOR UPDATE SKIP LOCKED` and reports `RecordBusy`. It never uses the total-capacity
    lock;
  - the scanner and owner deletes take only row locks, on rows that ingestion has already
    committed;
  - the commit resolver waits only for the per-file lock, holds no other lock while it
    waits, and gives up after a timeout.

  With the cap enabled, uploads of all owners are serialized from the total-cap check to the
  commit, which includes the move to quarantine. An upload that waits longer than the
  database command timeout for a lock fails and releases its reservation.
- **Live temp uploads.** The generated temp name is registered in the in-process
  `ActiveUploadRegistry` before the file is created, and stays registered until
  cleanup finishes. Right after `CreateNew`, ingestion opens a read-only lease
  handle with shared access, and keeps it through validation, the lock waits, the
  move to quarantine, and commit resolution. Temp retention requires an unregistered
  name, an age past the grace period, and a successful non-blocking `FileShare.None`
  open. It deletes while holding that handle. Only entries that a non-following
  `statx` identifies as regular files are considered. The open is read-write so a FIFO
  cannot block it, and non-seekable handles are rejected. The application refuses to
  start when .NET file locking is disabled.
- **Ambiguous commits.** Ingestion marks the outcome `Unknown` before sending
  `COMMIT`. If the commit throws, `IngestionCommitResolver` uses a fresh connection
  to wait (bounded) for the per-file lock and then checks whether the row exists.
  Quarantine bytes are removed during ingestion only after a definite
  `NotCommitted`. `Committed` returns the normal `202`. `Unknown` keeps the bytes
  for maintenance and returns `500`.
- **Ownership of cleanup.** Ingestion deletes only a temp file it created with
  `CreateNew`. If the move to quarantine fails because the destination already
  exists, or because the source or a directory is missing, ingestion leaves the
  destination alone. After any other move failure (for example a cross-device copy
  that failed part-way), the destination is assumed to be its own partial copy.

## Storage capacity

`StorageCapacityGuard` keeps `StorageCapacity:MinimumFreeBytes` available on every
filesystem FileSentry writes to. Checking free space alone is not enough, because concurrent
uploads could all pass the check before any of them writes.

- **Reservations.** Every writer reserves its worst case first: an upload 10 MiB in temp plus
  10 MiB in quarantine, a promotion the file's size in clean storage. Under one in-process
  lock the guard reads the free space of all three areas, adds up the outstanding and new
  reservations of the areas that share a filesystem, and grants the reservation only if the
  minimum stays free. Bytes already written are counted twice until the reservation is
  released, which is conservative. Unreadable free space grants nothing.
- **Bounds on uploads in progress.** `OwnerUploadLimiter` grants an owner
  `UploadLimits:MaximumConcurrentPerOwner` slots. A slot is taken before the reservation and
  freed after it. Receiving the body is limited to `UploadLimits:MaximumReceiveSeconds`; that
  timeout ends with the body, so it never cancels the transaction or the commit. After the body
  was received, the reservation shrinks to the actual size in both areas. The temp share stays,
  because the total cap sees an upload in progress only through its reservation.
- **Shared filesystem or renamable.** These are separate questions. Compose mounts three
  named volumes that usually share one disk, yet a rename between them fails and becomes a
  copy. Shared free space is detected by device number (Btrfs, ZFS, and bcachefs areas are
  always treated as sharing their pool). Whether a rename would work is not detected: a
  second copy is always reserved.
- **Release.** A reservation is released exactly once, after the upload's cleanup has moved,
  deleted, or deliberately kept its bytes. This covers rejection, cancellation, failures, and
  an `Unknown` commit outcome, whose kept bytes then show up as used space.
- **Promotion.** Without space for the second copy, or if a copy runs out of space, a partial
  clean copy is removed and the promotion is deferred. The record stays `Scanning` with its
  completed clean attempt, its bytes in quarantine, and its charge. `NextScanAttemptAtUtc`
  holds the next promotion time, so the existing recovery of completed attempts resumes it,
  also after a restart. It is not treated as a scan failure, because retries would use up the
  bounded scan attempts and leave a clean file terminally failed. The first deferral ends a
  recovery batch. The deferred file moves behind all files that are already due, so every file
  gets its turn and a large one cannot starve smaller ones.
- **Room for promotions.** On the filesystem of clean storage, an upload is admitted only if
  10 MiB, the largest file, stays available besides all reservations. Uploads that only reserve
  space therefore cannot hold up promotions. Bytes that unfinished uploads have really written
  can still use that room, until those uploads end. Promotions themselves never go below the
  minimum free space.
- **Total cap.** `StorageCapacity:MaximumTotalBytes` counts retained record sizes, uncharged
  bytes, and all reservations. It is checked before the body is read, which bounds uploads in
  progress within this process, and again under the total-capacity lock before the record is
  inserted, which bounds committed bytes across owners and processes. Both checks sum the
  retained records of all owners.
- **Uncharged bytes.** They are measured by listing the storage areas on the first upload and
  then at most every 10 minutes. Bytes that this process knowingly leaves behind are added
  at once. If the areas cannot be listed, uploads are rejected. The result can be too high until
  the next measurement: a file that was being stored or promoted may have been listed, and
  leftovers that maintenance removes stay counted.
- **Warnings.** Too little space is logged at startup, and repeated warnings about the same
  condition are limited to one per 10 minutes. Readiness does not change, because downloads and
  deletes keep working.

Downloads, deletes, and maintenance never ask the guard.

## Request security pipeline

1. Correlation middleware validates one supplied `X-Correlation-ID` or generates
   one.
2. The authentication selector gives an explicit Bearer header precedence. JWT
   validates issuer, audience, lifetime, signature, and subject; otherwise an
   enabled service credential is compared in fixed time and resolved to its
   passwordless persisted owner identity.
3. Authorization requires an authenticated caller for file routes.
4. Focused rate-limit policies partition authentication by IP and uploads by user.
5. Controllers pass identity and correlation to focused application services.
6. Database queries include both file ID and owner ID for object access.
7. ProblemDetails responses expose stable codes without sensitive diagnostics.

## Deployment boundary

Docker Compose builds and runs the API/worker, a one-shot migration process,
PostgreSQL, ClamAV, and persistent application storage on one private network. The
API image runs as the .NET base image's non-root application user. Only its HTTP
port is published, bound to loopback by default; PostgreSQL and ClamAV have no host
port mapping.

Compose receives database, JWT, and service credentials through external
configuration and does not bake them into the image. The checked-in `.env.example`
contains placeholders only; production operators should supply managed secrets,
TLS termination, backups, monitoring, and host controls. See the
[README](../README.md) for exact setup.
