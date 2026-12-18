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
  owner quota lock and before any bytes for `id` exist. The orphan passes take the
  same lock non-blockingly and re-check the row before any unlink; failed-scan
  retention uses `FOR UPDATE SKIP LOCKED` row locks.
- Ingestion sets the commit outcome to `Unknown` before `COMMIT`. If the commit
  throws, `IngestionCommitResolver` waits on a fresh connection for the per-file lock
  (5 s, 15 s overall) and then checks whether the row exists. Bytes are removed
  during ingestion only on a definite `NotCommitted`.
- Live temp uploads are protected by the in-process `ActiveUploadRegistry`, held for
  the whole upload, and by a shared lease handle kept open from `CreateNew` through
  commit resolution. Temp retention deletes only while holding a non-blocking
  exclusive open, which is read-write so a FIFO cannot block it. The API refuses to
  start with .NET file locking disabled.
- Apart from opted-in failed-scan retention, maintenance writes only uncharged state.
  Missing bytes stay charged.
- Failed-scan retention releases a charge only for bytes it observed with the
  recorded size in the record's own area and removed itself, under roots re-verified
  before and after the removal. A copy in the other area must be absent or an exact
  duplicate. It pages by `(ScanCompletedAtUtc, Id)` and counts only removal attempts
  against `MaximumActionsPerPass`, so missing, mismatched, unverifiable, or locked
  records cannot starve newer ones. A verified record whose unlink keeps failing
  still uses part of the budget on every run.
- A missing or link parent never confirms absence.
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
- Independent Codex security review: no Critical/High findings. Confirmed findings
  were fixed with regression tests:
  - M1, quota release on a missing or replaced root;
  - M2, mixed file-locking configuration;
  - M3, composite or numeric `Mode`;
  - L2, FIFO stalls;
  - L3, unvalidated retention paths;
  - L4, path-bearing exception logs at the upload controller.

  I1 (cleanup of files the request did not create) was fixed without a direct
  test. L1 (Windows temp reclamation) and L5 (unbounded run time) are documented.
- Independent Codex re-review: no Critical/High findings, and M2 and M3 confirmed
  fixed. Its follow-up findings were then fixed:
  - M1, a matching duplicate in the other area standing in for missing bytes
    (regression-tested);
  - M4 (new), retention starvation by unprocessable oldest records
    (regression-tested);
  - link parents confirming absence (unit-tested);
  - path-bearing exception logs at promotion, infected cleanup, download, and
    deletion;
  - an unguarded inner temp cleanup, and move failures that prove the destination
    is not ingestion's;
  - the uncapped temp failure log;
  - overstated docs.

- Final pre-push changes:
  - Special files (FIFOs, sockets, device nodes) are classified with a
    non-following `statx` and are reported, never opened or removed.
  - A temp-name collision is regression-tested through an injectable
    `TempIdentifierSource`; production uses `Guid.NewGuid`.
- Final independent Codex review: no Critical/High findings. It rated active temp
  uploads and Unknown commit outcomes SAFE, and memory bounds SAFE WITH CAVEATS.
  Its confirmed Medium findings were fixed with regression tests:
  - M5, parents were checked only after the unlink;
  - M6, partial removals did not count against the action limit;
  - M7, hard-linked or same-size foreign files were accepted as a record's bytes.

  Failed-scan retention now verifies the recorded SHA-256 and removes any duplicate
  before the record's own copy. Low findings L6 (the keyset cursor could stall on
  0001-01-01 timestamps) and I3 (temp ownership was kept after the move) were also
  fixed. L7 (scanner, download, and promotion still open stored files directly) is
  documented.
- Review of those fixes at `8d351c0`: no Critical/High findings; the three
  mandated properties kept the same verdicts. Fixed with mutation-verified tests:
  - M6 (Medium): the duplicate-first order used the already-updated storage state,
    so a `Clean` record's own copy went first; the original state is now captured;
  - L6: mixed `-infinity` and `0001-01-01` timestamps could alternate pages; the
    cursor must now strictly advance in PostgreSQL order;
  - I3: multipart failure paths deleted the temp file a second time; the request's
    outer cleanup now owns it alone.

  Documented residual risks: persistent unlink failures can delay newer records;
  ancestor links above the area directories and same-size, same-mtime replacement
  after hashing require local write access to private storage; `ReportOnly` also
  hashes eligible failed scans, so run time and I/O grow with the dataset.

## Verified state

- SDK 10.0.405 restore and Release build: 0 warnings, 0 errors.
- 237 unit tests and 200 integration tests pass against real PostgreSQL 17 and
  ClamAV Testcontainers with pre-pulled images.
- Mutation checks:
  - Removing the temp lease, the per-file lock, the resolver's timeout handling, or
    the registry, circuit breaker, and locking checks makes tests fail.
  - Undoing each of the M1, M1 duplicate-copy, M2, M3, M4, and L2 fixes, the
    collision guard, the special-file classification, the parent pre-check, the
    duplicate-first order, attempt counting, the link-count check, the SHA-256 check,
    or the cursor guard makes its new tests fail.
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
- Maintenance metrics (`Meter`), a work or duration budget, a volume-identity check,
  and directory-handle-relative deletion.
- Keyset paging for temp retention, so persistently locked old temp files cannot
  delay newer ones.
- Apply non-following, single-link, regular-file checks to the scanner, download, and
  promotion paths, and validate opened file descriptors (L7).

Recommended next step: merge after hosted CI and review; keep `ReportOnly` in
deployments until reports have been reviewed.
