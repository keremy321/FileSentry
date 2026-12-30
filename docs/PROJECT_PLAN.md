# FileSentry Project Plan

FileSentry is a secure file-ingestion and malware-scanning API built with ASP.NET
Core, PostgreSQL, ClamAV, and Docker.

**Status:** v1.2.4 was released on 2026-12-30, with a container image on GHCR; see its
[release notes](release-notes/v1.2.4.md). The C# client on nuget.org is still the preview from v1.1.0. Work on v1.3.0 has
started.

**Architecture:** .NET 10 modular monolith with a database-backed scanner worker.

**License:** MIT.

## Product principle

> Every uploaded file is untrusted until validation and malware scanning complete
> successfully.

The API authenticates a caller, streams supported content into protected quarantine,
calculates SHA-256, verifies the actual file format, persists a durable scan job,
scans bytes through ClamAV `INSTREAM`, and releases only conclusively clean content
through owner-protected endpoints.

## Implemented MVP

### Foundation and authentication

- ASP.NET Core API targeting the SDK pinned in `global.json`;
- PostgreSQL 17 with EF Core migrations and Identity-backed GUID users;
- registration, login, short-lived JWT bearer tokens, password policy, lockout, and
  authentication rate limiting per client address;
- liveness and PostgreSQL/ClamAV readiness checks;
- full Docker Compose stack for the non-root API/worker, migrations, private
  PostgreSQL/ClamAV dependencies, and persistent upload storage.

### Secure ingestion

- authenticated `POST /api/v1/files` with a per-user upload rate limit;
- streaming multipart processing with an actual 10 MiB byte limit;
- SHA-256 calculation during streaming;
- generated internal storage names under fixed temp/quarantine/clean roots outside
  the web root;
- PDF, PNG, JPEG, and DOCX allowlist;
- server-side signature and extension consistency validation;
- Word Open XML package validation for DOCX;
- cleanup and rollback on validation, persistence, storage, cancellation, and other
  failed ingestion paths;
- initial durable `PendingScan` state and safe upload audit event.

### Durable scanning

- ClamAV `INSTREAM` client with bounded streaming and cancellation;
- PostgreSQL-backed claims and persisted `ScanAttempt` records;
- `PendingScan -> Scanning -> Clean/Infected/ScanFailed` transitions;
- fail-closed classification for timeout, connection, protocol, size, malformed,
  and unknown scanner results;
- bounded exponential retries and stale-claim recovery;
- clean-file promotion and infected-byte deletion;
- safe scanner result, detection, duration, and version metadata where available.

### Authorized file lifecycle

- owner-scoped list, metadata, clean download, and delete endpoints;
- ownership included directly in database predicates to prevent IDOR;
- identical not-found behavior for foreign and unknown identifiers;
- downloads restricted to matching `Clean` database and storage state;
- `nosniff` download response and sanitized display filename;
- scanner-coordinated deletion, stored-byte removal, and durable `Deleted` metadata.

### Security hardening and CI

- durable controlled-field audit events for upload, scanning, malware detection,
  failures, download, and delete;
- validated/generated request correlation IDs persisted into worker activity;
- structured workflow logs without file bytes, raw malware, credentials, or tokens;
- startup validation for security-critical configuration;
- least-privilege GitHub Actions CI covering exact SDK setup, restore, Compose
  validation, Release build, the complete Testcontainers test suite, formatting,
  and direct/transitive NuGet vulnerability audit;
- no CI dependency on repository secrets or developer User Secrets.

### Storage quotas and supply-chain hardening

- per-owner storage quotas over retained bytes with a startup-validated default and
  per-owner overrides, applying equally to JWT users and the service identity;
- concurrency-safe enforcement through a per-owner transaction-scoped PostgreSQL
  advisory lock and a post-lock usage sum, with `409 STORAGE_QUOTA_EXCEEDED`;
- covering `(OwnerId, StorageState) INCLUDE (SizeBytes)` index migration;
- confirmed stored-byte removal before deletion or infected cleanup releases quota;
- patched ASP.NET Core Identity and `Microsoft.Bcl.Cryptography` advisories, SDK
  10.0.405, and digest-pinned 10.0.16 runtime images;
- SHA-pinned actions, default-deny workflow permissions, and a fail-closed NuGet
  audit gate;
- CodeQL, Gitleaks, Trivy configuration and image scanning, and Dependabot.

### Storage reconciliation and retention

- in-process storage maintenance, one run at a time across processes, `ReportOnly` by
  default with explicit `Enforce`;
- reconciliation of records against temp, quarantine, and clean bytes; removal of
  uncharged orphans and expired temp files after a grace period, behind a per-area
  circuit breaker;
- crash-window hardening of ingestion: per-file advisory lock before any bytes
  exist, live temp-upload registry and lease handle, and ambiguous-commit
  resolution that never removes committed bytes;
- opt-in retention of terminal failed scans (releasing quota only for observed and
  removed bytes) and purge of old deleted records, keeping infected evidence and
  every audit event;
- audit events `OrphanedStorageRemoved`, `FailedScanRetentionDeleted`, and
  `DeletedRecordPurged`; no schema migration.

### v1.1.0 core changes

- PostgreSQL and ClamAV pinned by exact tag and digest in Compose, and tested by CI from
  that file;
- a server-wide capacity limit: 1 GiB kept free by default, an optional cap on total
  bytes, and in-process reservations that cover temp files and copies between volumes;
- per-owner limits on concurrent uploads and on the time to receive a body;
- promotion that waits, instead of failing, when disk space is low;
- opt-in file-list paging with its index migration, a quota usage endpoint, and SDK
  support in a separate interface.

### v1.1.0 release readiness

- repeatable tests of the clean installation, the upgrade from v1.0.0 with rollback, and a restore
  from a backup;
- guides for deployment behind a reverse proxy, backup, restore, and upgrade;
- one function that opens stored files for scanning, promotion, and download, and checks the
  opened file instead of only its path;
- promotion that copies, verifies, and flushes before the original is removed, and that
  continues after an interruption at any point;
- uploads flushed to disk before they are confirmed;
- forwarded client addresses accepted only from configured proxies, and IPv6 rate limits per
  /64 network;
- quieter default logging and a size limit for container logs.

### v1.1.0 distribution

- workflows that build the API image once and publish exactly the scanned bytes to GHCR, and
  that publish the NuGet preview, each only after the owner approves;
- first publications: `ghcr.io/keremy321/filesentry-api:v1.1.0` and `FileSentry.Client`
  1.1.0-preview.1.

### v1.2.0

- metrics over OTLP, off by default, with one allow-list for everything that is sent, and an optional Prometheus example
  with alert rules;
- a limit for the scan backlog, `503 SCAN_BACKLOG_FULL`;
- files that wait, without using up an attempt, while ClamAV or storage cannot be used;
- a random installation ID in the database and a marker in each storage volume, so that a wrong or empty volume is refused, and
  the command `--accept-storage` for a lost one;
- a worker that uploads wake, with fewer queries while idle and per file, and a log warning if a worker hangs;
- a time limit for maintenance runs, which continue later, and fair cleanup of temp files;
- resource budgets compared with v1.1.0 with a repeatable benchmark, and an optional profile for servers with less memory;
- tests that break a complete stack in 11 ways while it works;
- a measurement with 1 million files, which confirmed the defaults;
- a listing for the total limit that continues when the client of an upload stops waiting.

### v1.2.1

- a security fix: files that ClamAV reports as above its limits end as `ScanFailed` instead of `Clean`. The same applies to CAB, CHM, 7z,
  EGG, and ISO content and to PDF files with very many objects, which ClamAV can cut without a report. Some limits that it does not
  report remain, see the [threat model](threat-model.md);
- ClamAV does not start without its official signatures, and the API does not trust one that reports no daily signatures;
- a guide to check files that older versions accepted.

### v1.2.2

- a security fix: ClamAV no longer remembers clean content by its MD5, so a different file with the same MD5 is scanned too. A DOCX can
  therefore need about twice as long.

### v1.2.3

- a security fix: ClamAV scans or reports content that it ignored before, and also searches the original text of web pages. The API checks the
  structure of a DOCX more strictly and rejects one that two programs could read differently. Some gaps remain, see the [threat model](threat-model.md);
- while PostgreSQL cannot be reached, requests with a service key and requests of users get `503 DATABASE_UNAVAILABLE` (#118). Uploads of users
  keep their own error codes.

### v1.2.4

- a security fix: the API measures the disk space for the temporary files of ClamAV during every scan. If it was too low, the file does not become
  `Clean`. Without enough space before a scan, files wait. Some gaps remain, see the [threat model](threat-model.md).

## Architecture and trust boundaries

The API and background worker are one deployable process. PostgreSQL is authoritative
for workflow state; directory contents alone never authorize access. Storage is
local, protected, and outside static web content. ClamAV receives streams rather than
paths.

Trust boundaries and component behavior are documented in
[architecture.md](architecture.md). Attacks, implemented mitigations, and residual
risk are documented in [threat-model.md](threat-model.md).

## Implemented API

Base path: `/api/v1`.

| Method | Route | Authentication | Result |
|---|---|---|---|
| `POST` | `/auth/register` | Anonymous, rate-limited | Creates an Identity user |
| `POST` | `/auth/login` | Anonymous, rate-limited | Issues a short-lived JWT |
| `GET` | `/auth/me` | Required | Returns the current user |
| `POST` | `/files` | Required, rate-limited | Accepts one valid upload with `202` |
| `GET` | `/files` | Required | Lists caller-owned metadata, optionally in pages |
| `GET` | `/files/usage` | Required | Returns the caller's used, limit, and available bytes |
| `GET` | `/files/{fileId}` | Required | Returns caller-owned metadata |
| `GET` | `/files/{fileId}/download` | Required | Streams caller-owned `Clean` bytes |
| `DELETE` | `/files/{fileId}` | Required | Removes bytes and marks metadata deleted |
| `GET` | `/health/live` | Anonymous | Process liveness |
| `GET` | `/health/ready` | Anonymous | Process, database, and scanner readiness |

Existing file routes accept either a JWT user or the configured `X-Api-Key` service
identity. The service remains a normal owner: it cannot use auth-management routes,
see foreign files, or gain administrative permissions. `/auth/me` is JWT-only.

Errors use ProblemDetails with stable machine-readable codes. Cross-owner file IDs
do not reveal that a record exists.

## File and state policy

- Allowed: `.pdf`, `.png`, `.jpg`, `.jpeg`, `.docx`.
- Maximum: 10 MiB of bytes actually read from the file section.
- Client MIME is untrusted metadata.
- Only `Clean` is downloadable.
- `Infected` bytes are removed.
- Retryable `ScanFailed` content stays quarantined; no inconclusive result becomes
  clean.

```text
PendingScan -> Scanning -> Clean
                        -> Infected
                        -> ScanFailed -> PendingScan (bounded retry)
                        -> PendingScan (connection failed before any content was sent)

PendingScan / Scanning / Clean / Infected / ScanFailed -> Deleted
```

## Verification strategy

- Unit tests cover deterministic file validation, filename sanitization, multipart
  limits, ClamAV protocol parsing, health behavior, quota policy, and confirmed
  stored-byte removal.
- PostgreSQL-backed HTTP integration tests cover authentication, ingestion,
  authorization, file lifecycle, auditing, rate limits, retry/recovery, failure
  cleanup, and quota enforcement including concurrent and lock-ordering races.
- Real ClamAV integration classifies clean and safely assembled EICAR test content.
- GitHub Actions runs the complete suite from a clean Ubuntu checkout using the
  existing Testcontainers architecture.

Test counts are intentionally not recorded here because they change as coverage
grows.

## Release plan

### Completed phases

1. Foundation, configuration, health, PostgreSQL, and ClamAV.
2. Identity/JWT authentication and secure streaming ingestion.
3. Durable ClamAV scanner worker, retries, and crash recovery.
4. Owner-authorized metadata, download, and delete operations.
5. Audit, correlation, rate limiting, operational hardening, and CI.
6. v1.1: containerized API and service authentication, C# client SDK, integration
   examples, and preparation of the SDK preview.
7. Storage quotas and CI supply-chain hardening.
8. Storage reconciliation and retention.
9. v1.1.0 core changes, release readiness, and distribution, in the milestones M1 to M3. The
   release was verified and published in issue #34.

### After v1.1.0

- v1.2.0 Observability & Reliability, [described above](#v120), in issues #71 to #90, #121, and #128. It was verified and
  published in issue #90.
- v1.2.1, [described above](#v121), a security fix in pull request #132.
- v1.2.2, [described above](#v122), a security fix in pull request #150.
- v1.2.3, [described above](#v123), a security fix in pull request #154.
- v1.2.4, [described above](#v124), a security fix in pull request #158.
- v1.3.0, in progress: an optional Lite mode that scans one file per request and stores nothing, signature updates with less memory, and a
  self-test of ClamAV, in the issues #133 to #144. Issue #144 has the rules and the order.
- Deferred, without a date: limits of very large installations (#122 to #125), and tracing (#91), if operation shows a need for it.
- Later, if users ask: a Python SDK, webhooks, more integration examples, and YARA or
  other scan engines. Each needs an issue that the owner approves. Webhooks and extra engines
  need a security design first.

## v1.0.0 release acceptance criteria

- [x] Supported uploads are streamed, bounded, validated, hashed, and quarantined.
- [x] Scanner errors fail closed and durable state survives restarts.
- [x] Clean and infected content follows the correct storage lifecycle.
- [x] Metadata, download, and delete enforce owner predicates.
- [x] Audit, correlation, and focused rate limits are implemented.
- [x] The default-branch GitHub Actions run is observed green; the secret-free
  workflow and complete local suite pass.
- [x] Storage, `.env`, User Secrets, build output, and malware samples are excluded
  from source control.
- [x] MIT license is present.
- [x] Clean-clone documentation and local final release verification are complete.
- [x] The v1.0.0 tag and GitHub release were created on 2026-08-14.

## Definition of Done

These requirements were met for v1.0.0, v1.1.0, v1.2.0, v1.2.1, v1.2.2, v1.2.3, and v1.2.4. The issues #34 and #90 record the checks
of v1.1.0 and v1.2.0. The pull requests #132, #150, #154, and #158 and the release pages record those of v1.2.1 to v1.2.4. An item is not complete merely because an implementation or document claims it is.

- [x] Core acceptance criteria pass.
- [x] Release build succeeds without warnings selected as errors.
- [x] Unit and integration test results are recorded.
- [x] GitHub Actions is green on the default branch.
- [x] Docker images run as non-root where feasible.
- [x] ClamAV is internal-only.
- [x] Database migrations are reproducible.
- [x] `.env.example` and configuration documentation are complete.
- [x] Threat model reflects the implemented behavior.
- [x] README includes architecture, setup, API examples, security controls, and
  limitations.
- [x] Repository has a license, description, and relevant GitHub topics.
- [x] Tagged release is created.

A recorded demo video is intentionally outside the release scope. The written
[`demo.md`](demo.md) guide remains the repeatable demonstration artifact.

## Limitations

- A ClamAV clean result is not proof that content is harmless.
- Local storage and the in-process worker target a single application host.
- ClamAV TCP has no TLS/authentication and is internal-only in the Compose topology.
- Rate limits are in-process, not distributed.
- Storage quotas cover committed logical file sizes. The capacity limit works within one
  API process and cannot control other programs that fill the same disk.
  Storage maintenance reports missing or misplaced bytes but never repairs them.
- Storage maintenance requires local storage with working advisory file locks, and
  its run time grows with table and directory size.
- There is no public sharing, admin API/UI,
  sandbox execution, content disarm, preview, cloud storage, or message broker.
- Production operations such as TLS termination, managed secrets, backup/restore,
  monitoring, and host hardening are deployment responsibilities.

## Open risks and follow-ups

These come from the storage maintenance and v1.1.0 core work. See the
[threat model](threat-model.md) for the security context.

Accepted or unverified risks:

- Storage maintenance was not exercised on network filesystems, on Windows, during a real
  PostgreSQL failover, or with more than 2 million files. On Windows, expired temp files are
  not reclaimed.
- Uncharged leftovers from unresolved rolled-back uploads stay until an `Enforce` run
  removes them. They count toward the optional total cap, and the free-space minimum still
  applies.
- Upload limits are per owner and registration is open, so several accounts together can
  hold more reserved space for a few minutes at a time.
- The total cap does not count deleted files that a running download still holds open.
- With a total cap, a volume that is lost and back between two checks of the listing is not noticed. The total can then be too low for up to 10 minutes.
- Shared free space was not verified on real Btrfs, ZFS, or bcachefs, on non-Linux hosts,
  or with a real disk that fills during a copy; the failure tests do that in memory (tmpfs). Areas on overlayfs and on a volume can
  share a disk without being detected.
- .NET clients that are still sending when an upload is rejected early often get
  `HttpRequestException` instead of the `408`, `429`, `503`, or `507` response.
- One owner can use up the scan backlog for all others, because the limit has no share per owner.
- With many uploads at once, the last 100 places before the backlog limit are slower, because uploads commit
  one after the other there.
- With 10,000 or more expired temp files that always fail, only every second maintenance run may remove some.
- An upload whose commit outcome is `Unknown` returns `500` even if it was committed. The
  file is then listed and charged.
- A crash after failed-scan bytes are removed but before the commit leaves the record
  charged as `MissingBytes` until the owner deletes it.
- A verified record whose removal keeps failing uses part of the action limit on every
  run and can delay newer records.
- Storage must support hard links, file locks, and flushing (`fsync`) of files and
  directories. A real power loss, a filesystem without hard links, and filesystems other than
  ext4 and tmpfs were not tested.
- Links above the storage area directories are not checked, and a same-size file with the
  same modification time can replace verified bytes after hashing. Both require local
  write access to private storage.
- The markers do not notice a wrong volume without a marker at the very first start if the database lists no files for it, which is
  always so for `temp`, and not a database and files from different backups of one installation.
- An API that lost its lock in PostgreSQL still answers uploads and downloads for up to about 20 seconds. If storage is accepted with
  `--accept-storage` in that time, an upload that it accepts can be missing afterwards. The guide says to stop the API first.
- A run has a time limit since #81, so a complete check of a large installation can need several runs. `ReportOnly`
  also hashes eligible failed scans, so the total time and I/O grow with the dataset.
- The rule that cleanup never touches files a request did not create has direct test
  coverage only for temp-name collisions.

Follow-ups:

- #122: stream the file list without `limit`, whose memory grows with the number of files.
- #123: faster storage maintenance above 1.6 million files.
- #124: uploads that do not become slower with very many files of an owner, or with a total limit.
- #125: indexes for two queries of the scanner. This needs a migration.
- Check for new ClamAV versions by hand. Dependabot refreshes the pinned digest but cannot
  propose a new `_base` version.
- Open a storage directory before a file gets its name in it, so that its flush also reports an
  error that another process saw first. Not expected on the supported filesystems.
- Show the paging parameters and error responses in the development OpenAPI document.
- Add optional, operator-approved repair of misplaced or unpromoted copies.
- Delete relative to an open directory handle. The check of the storage volume itself is done (#82).
- Reject a clean answer that ClamAV sent before it had received the complete file. Today the answer is read only
  after sending, so an early one is not noticed. The real clamd reports a file as clean only at the end, so this is
  an additional protection.
- Bind the PostgreSQL containers of the integration tests to loopback, like the ClamAV container.
  Testcontainers publishes ports on all interfaces of the test machine by default.

## Future enhancements

Not planned unless an issue says so:

- removal of the `Microsoft.Bcl.Cryptography` pin once IdentityModel requires a
  patched version;
- managed object storage and encryption/key management;
- independent/distributed worker architecture where scale requires it;
- multiple engines, YARA, sandboxing, or content disarm;
- administrative operational views;
- metrics and tracing beyond v1.2.0 and #91.

Setup and usage are in the [README](../README.md); the repeatable presentation flow
is in [demo.md](demo.md).
