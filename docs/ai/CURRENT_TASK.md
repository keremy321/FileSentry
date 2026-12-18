# Current Task: Storage Reconciliation and Retention

## Milestone

`feat/storage-reconciliation-retention` reconciles PostgreSQL records with stored
bytes and adds opt-in retention, without a schema migration and without changing the
`/api/v1` wire contract or the `FileSentry.Client` public API.

## Scope

- Detect inconsistencies between records and temp, quarantine, and clean bytes:
  orphans, missing bytes, size mismatches, duplicate, misplaced, or unpromoted
  copies, links, special files, and unreadable entries.
- Close ingestion crash windows and coordinate with live uploads, scans, deletions,
  and ambiguous commits so maintenance never removes legitimate or committed bytes
  and never releases quota for bytes that may still exist.
- Opt-in retention for terminal failed scans and deleted records, preserving
  infected evidence and every audit event; idempotent across restarts.

## Decisions

- No migration and no new `FileRecordStatus` or `FileStorageState` values. The only
  enum additions are the audit types `OrphanedStorageRemoved` (7),
  `FailedScanRetentionDeleted` (8), and `DeletedRecordPurged` (9).
- Ingestion takes `pg_advisory_xact_lock(StorageLockKeys.GetFileKey(id))` after the
  owner quota lock and before any bytes for `id` exist. Maintenance takes the same
  lock non-blockingly and re-checks the row before any unlink.
- Ingestion sets the commit outcome to `Unknown` before `COMMIT`. If the commit
  throws, `IngestionCommitResolver` waits on a fresh connection for the per-file lock
  (5 s, 15 s overall) and then checks whether the row exists. Bytes are removed
  during ingestion only on a definite `NotCommitted`.
- Live temp uploads are protected by the in-process `ActiveUploadRegistry`, held for
  the whole upload, and by a shared lease handle kept open from `CreateNew` through
  commit resolution. Temp retention deletes only while holding a non-blocking
  exclusive open, which is read-write so a FIFO cannot block it. The API refuses to
  start with .NET file locking disabled.
- Maintenance writes only uncharged state. Missing bytes stay charged. Failed-scan
  retention releases a charge only for bytes it observed with the recorded size and
  removed itself, under roots re-verified before and after the removal.
- `Mode` defaults to `ReportOnly` and must be exactly `ReportOnly` or `Enforce`.
  Retention periods default to 0 (disabled). A per-area circuit breaker deletes no
  orphans when candidates exceed `MaximumActionsPerPass`. One run executes at a time
  across processes, enforced by the session lock `StorageLockKeys.MaintenanceRunKey`.
- Memory is bounded by streaming enumeration, batches of at most 500, capped
  candidate lists, and fixed counters. Run time is not bounded.

## Delivery

- Architecture agent: design plus addendum A1-A3 covering the full live-upload
  lifetime, both ambiguous-commit outcomes, and memory bounds.
- Implementation agent: core maintenance, ingestion hardening, unit tests.
- Integration-test agent: 62 PostgreSQL-backed tests. They cover uploads paused at
  six lifetime stages, both `Unknown` commit outcomes, a terminated backend, a large
  dataset, crash recovery, concurrency, cancellation, permissions, and links.
- Independent Codex security review: no Critical/High findings. The confirmed
  Medium and Low findings were fixed with regression tests:
  - M1, quota release on a missing or replaced root;
  - M2, mixed file-locking configuration;
  - M3, composite or numeric `Mode`;
  - L2, FIFO stalls;
  - L3, unvalidated retention paths;
  - L4, path-bearing exception logs;
  - I1, cleanup of files the request did not create.

  L1 (Windows temp reclamation) and L5 (unbounded run time) are documented.

## Verified state

- SDK 10.0.405 restore and Release build: 0 warnings, 0 errors.
- 230 unit tests and 189 integration tests pass against real PostgreSQL 17 and
  ClamAV Testcontainers with pre-pulled images.
- Mutation checks:
  - Removing the temp lease, the per-file lock, the resolver's timeout handling, or
    the registry, circuit breaker, and locking checks makes tests fail.
  - Undoing each of the M1, M2, M3, and L2 fixes makes its new tests fail.
- Formatting, `git diff --check`, Compose validation, and EF
  `has-pending-model-changes` pass.
- Local integration runs need `TESTCONTAINERS_RYUK_DISABLED=true`, because Ryuk
  cannot reach the Docker socket on this host. Neither that nor pre-pulled-image
  setup is in the repository.

## Unverified and open risks

- Not exercised: network filesystems, Windows, real PostgreSQL failover, and
  million-entry run times.
- No aggregate bound exists on uncharged orphans from unresolved rolled-back
  uploads. They accumulate while maintenance is `ReportOnly`, failing, or held by the
  circuit breaker.
- An `Unknown` committed upload returns `500` while listed and charged.
- A crash after failed-scan byte removal and before commit leaves the record
  charged as `MissingBytes` until the owner deletes it.

## Follow-ups

- Scanner promotion across volumes; `File.Exists` hardening in the clean-finalize
  and stored-bytes checks.
- Optional, operator-approved repair of misplaced or unpromoted copies.
- Maintenance metrics (`Meter`), a work or duration budget, and a volume-identity
  check.

Recommended next step: review the branch, then push it for hosted CI after approval.
