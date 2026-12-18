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

- **Lock order.** The owner quota lock is taken first, then the per-file lock.
  Maintenance never waits for either: it uses `pg_try_advisory_xact_lock` and
  `FOR UPDATE SKIP LOCKED` and reports `RecordBusy`.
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
