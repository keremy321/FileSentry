# FileSentry Project Context

## Purpose

FileSentry is a secure file-upload and malware-scanning API. It authenticates users,
validates and streams uploads into non-public quarantine, calculates SHA-256, scans
bytes with ClamAV, and exposes only conclusively clean content through owner-scoped
endpoints.

The primary design rule is:

> Every uploaded file is untrusted until validation and malware scanning complete
> successfully.

## Implemented technology

| Area | Decision |
|---|---|
| Runtime | .NET 10, exact SDK 10.0.405 pinned in `global.json`; ASP.NET Core 10.0.16 runtime image |
| API | ASP.NET Core controllers with development OpenAPI |
| C# client | .NET 10 `FileSentry.Client` library using service API-key authentication |
| Architecture | Modular monolith |
| Database | PostgreSQL 17 |
| Persistence | Entity Framework Core with Npgsql migrations |
| Authentication | ASP.NET Core Identity/JWT plus owner-scoped `X-Api-Key` service identity |
| Scanner | Official ClamAV container; clamd TCP protocol |
| Scan transport | ClamAV `INSTREAM` over bounded streams |
| Storage | Local temp, quarantine, and clean directories outside the web root |
| Background processing | ASP.NET Core `BackgroundService` with durable database state |
| Testing | xUnit, WebApplicationFactory, and Testcontainers |
| Local deployment | Docker Compose for API/worker, migration, PostgreSQL, ClamAV, and persistent storage |
| CI | GitHub Actions on Ubuntu: build/test, clean installation, upgrade and restore tests, limits for services and image size, alert rules, fail-closed NuGet audit, CodeQL, Gitleaks, Trivy; weekly benchmark, monitoring test, and failure tests of the complete stack, and weekly CI tests with the current ClamAV signatures; Dependabot |
| Metrics | OpenTelemetry SDK, OTLP only, off by default; optional Prometheus example with alert rules |
| Distribution | API image on GHCR and client preview on nuget.org, published by workflows behind the owner's approval |

## Repository layout

```text
FileSentry/
|-- .github/
|   |-- dependabot.yml
|   |-- scripts/          (audit and scan gates, container and client release checks)
|   `-- workflows/        (CI, scans, upgrade and storage tests, monitoring test, failure tests, benchmark, container and client release)
|-- deploy/
|   |-- .env.example
|   |-- docker-compose.yml
|   |-- docker-compose.published.yml
|   |-- docker-compose.low-resource.yml  (optional, for servers with less memory)
|   |-- docker-compose.monitoring.yml    (optional, needs Docker 28 or newer)
|   |-- nginx/            (example for TLS, and the read-only proxy of the monitoring)
|   `-- prometheus/       (configuration and alert rules)
|-- docs/
|   |-- ai/
|   |-- architecture.md
|   |-- backup-restore.md
|   |-- demo.md
|   |-- deployment.md
|   |-- metrics.md
|   |-- monitoring.md
|   |-- performance.md
|   |-- PROJECT_PLAN.md
|   |-- release-notes/
|   |-- releasing.md
|   |-- releasing-client.md
|   |-- threat-model.md
|   `-- upgrading.md
|-- examples/
|   |-- FileSentry.AspNetExample/
|   `-- FileSentry.ConsoleExample/
|-- scripts/              (tests with a complete stack, such as upgrade, restore, storage identity, monitoring, and real failures; benchmarks)
|-- src/FileSentry.Api/
|-- src/FileSentry.Client/
|-- tests/
|   |-- FileSentry.UnitTests/
|   `-- FileSentry.IntegrationTests/
|-- AGENTS.md
|-- FileSentry.slnx
|-- global.json
|-- LICENSE
`-- README.md
```

## Component responsibilities

### API

The API registers/authenticates JWT users and authenticates a configured service
identity, accepts bounded upload streams under generated storage names, performs
format validation, enforces the owner's storage quota and the server-wide capacity
limit, and returns safe metadata. It lists owner records in full or in pages, reports the
owner's quota usage, retrieves owner metadata, streams only owner-controlled clean
content, and coordinates durable deletion. Service callers have file-owner scope only; they cannot use
registration, login, `/auth/me`, foreign-file, or administrative behavior.

### C# client

`FileSentry.Client` wraps the existing file routes with streaming async methods for
upload, metadata/list, paging, quota usage, bounded status polling, clean download, and
delete. It adds
the service key to individual requests rather than shared default headers. It
returns typed file/status models and bounded, credential-redacted ProblemDetails
exceptions. The server remains authoritative for format validation, hashing,
ownership, scanning, and download permission.

### Integration examples

The console example streams a local file through upload, terminal-state polling,
and clean-only download without displaying content. The minimal ASP.NET Core
example uses `HttpClientFactory`, forwards an inbound multipart file section
without form buffering or local persistence, and returns content only after exact
`Clean`. Both load base URL and service key from external configuration and return
controlled failures for non-clean or upstream-error paths.

### PostgreSQL

PostgreSQL stores users, file records, scan attempts, security audit events, retry
timing, and active workflow claims. Database state, not directory contents, is
authoritative.

### Scanner worker

The in-process background worker claims eligible rows with PostgreSQL locking,
streams quarantine bytes to ClamAV, records attempts, promotes clean files, deletes
infected bytes, retries bounded transient failures, and recovers stale scanning jobs
after a crash. A clean-scanned file waits without using an attempt after a storage error that may
concern all of storage, even if only this file is affected. Missing hard links still fail. This is
deliberate; the table in `docs/architecture.md` ("Storage that cannot be used") decides. While ClamAV
does not answer a `PING`, no file is claimed. If the connection for a scan fails before any content was sent,
the attempt is given back. With too little free space for the temporary files of ClamAV, no file is claimed either. Every
other failed scan uses an attempt. See "Waiting for ClamAV" and "Disk space for ClamAV" there.
Uploads, planned retries, and recovery times wake the worker. Otherwise it looks for work every 10 seconds. See "When the
worker looks for work" there. `WorkerWatchdog` logs a warning if a worker makes no progress, also without telemetry.
It never restarts a worker and does not change the health endpoints.

### Metrics export

`MetricExportService` sends metrics to an OTLP collector on a background thread of the SDK. It is registered
only if `Telemetry:Endpoint` is set. `MetricAllowList` is the only place that decides which metrics and
attributes leave the API, and `FileSentryMeter` holds the meter for own metrics. Each area adds its instruments in a
class of its own. `docs/metrics.md` is the contract. No metric influences a decision about a file.

`deploy/docker-compose.monitoring.yml` is an optional example. Prometheus receives the metrics over OTLP on a private network and
publishes no port. A small nginx shows its interface on loopback and refuses everything that writes. `deploy/prometheus/alerts.yml` has
the alert rules, and `docs/monitoring.md` an instruction for each. A unit test compares their names with `docs/metrics.md`.

### Storage maintenance

A second in-process background service reconciles records with temp, quarantine,
and clean bytes. It removes uncharged state (expired temp files, orphaned bytes, copies
left by interrupted promotions, and old deleted records) and, only when retention is enabled, the charged bytes of
expired failed scans after verifying them. It runs
`ReportOnly` unless `StorageMaintenance:Mode` is exactly `Enforce`, and only one run
executes at a time across processes. A run has a time limit, 30 minutes by default, and the next run continues where it
stopped, unless the API restarted or an error occurred. See the README "Storage maintenance" section
and `docs/architecture.md`.

### ClamAV

Health checks use `PING`; scans use `INSTREAM`. No client-controlled storage path is
sent to the scanner, and its container does not receive an application-storage
mount. ClamAV has no host port mapping and is reachable only on the private Compose
network because clamd TCP has no transport security.

### Storage

The configured root resolves outside the web root and contains fixed directories:

```text
<configured-root>/
|-- temp/
|-- quarantine/
`-- clean/
```

Compose uses `/var/lib/filesentry` as the configured root and mounts each child as
a persistent named volume with private application ownership.

Files use generated internal names. Original names are sanitized display metadata.
No upload directory is static web content.

**Storage identity.** The database holds one random installation ID, and each child holds a marker file `.filesentry-storage` with
the same ID and the name of its area. `StorageIdentityStartup` creates both at the first start, and refuses a later start
if they do not match or cannot be read.

- `StorageInstallation` is what the database says: the ID, and when the markers were created or accepted last.
- `StorageIdentityGate` reads the markers again before every use of storage. If they do not match, file operations get
  `503 STORAGE_NOT_VERIFIED`, and the worker and maintenance stop. Whatever removes files or gives a file its final result also compares the ID in
  the database, in its own transaction and after it read the record.
- `StorageUseLock` holds a shared advisory lock on a connection of its own while the API runs, and checks it every 10 seconds. Without it the gate is
  closed. The connection comes from the pool, but not from Entity Framework, which would build its model and delay the start. An API that lost its connection notices this after up to about 20 seconds.
- `--accept-storage` is the only way to accept other storage. It needs the same lock exclusively, a code for exactly this situation, and
  `ReportOnly`, and it writes one audit event.

`/health/ready` does not show this. `docs/architecture.md` ("Storage identity") has all cases, and `docs/backup-restore.md` the
instructions for operators.

## File policy and state

- Allowed: PDF, PNG, JPEG (`.jpg`/`.jpeg`), and DOCX.
- Maximum actual streamed file size: 10 MiB.
- Client MIME type is untrusted metadata.
- Extension and detected format must agree.
- DOCX must be a valid Word Open XML package, not merely ZIP content.

```text
PendingScan -> Scanning -> Clean
                        -> Infected
                        -> ScanFailed -> PendingScan (bounded retry)
                        -> PendingScan (connection failed before any content was sent)

PendingScan / Scanning / Clean / Infected / ScanFailed -> Deleted
```

Only `Clean` content may be downloaded, and only by its owner. Scanner errors are
non-downloadable. Infected bytes are removed while safe metadata remains.

## Implemented API

Base path: `/api/v1`.

```text
POST   /auth/register
POST   /auth/login
GET    /auth/me
POST   /files
GET    /files                  (optional limit and cursor)
GET    /files/usage
GET    /files/{fileId}
GET    /files/{fileId}/download
DELETE /files/{fileId}
GET    /health/live
GET    /health/ready
```

File routes require authentication. Owner ID is included in read/download/delete
queries so cross-owner identifiers behave like missing records.

Requests receive a validated or generated `X-Correlation-ID`. Authentication and
upload endpoints use separate startup-validated fixed-window rate-limit policies;
uploads are partitioned by authenticated user ID, and authentication by client address
(IPv6 per /64). Forwarded addresses count only from proxies listed in `TrustedProxies`. Each owner may also have only a few
unfinished uploads at once (`429 UPLOAD_CONCURRENCY_LIMITED`), and each upload body has a
total time limit (`408 UPLOAD_TIMEOUT`). Uploads that do not fit the server-wide capacity
limit get `507 STORAGE_CAPACITY_EXCEEDED`. While too many files wait for a scan, uploads get
`503 SCAN_BACKLOG_FULL` with `Retry-After`. While storage is not verified, uploads, downloads, and deletes get
`503 STORAGE_NOT_VERIFIED`. While PostgreSQL cannot be reached, requests get `503 DATABASE_UNAVAILABLE` with `Retry-After`, except for
uploads of users, which keep their own error codes.

Paging is opt-in. A request without `limit` and `cursor` returns the full list as before,
and the next cursor is returned in the `X-Next-Cursor` header.

## Persistent entities and migrations

`ApplicationUser` uses a GUID Identity key. `FileRecord` stores ownership, generated
storage metadata, safe original name, size, SHA-256, detected type, correlation,
workflow/storage state, retry timing, and scanner result metadata. `ScanAttempt`
records each claim and controlled result/failure metadata. `AuditEvent` records a
strictly controlled event type, actor/file IDs where applicable, correlation, UTC
time, state transition, bounded failure code, and duration. `StorageIdentity` has one row with the installation ID.

The checked-in migrations are:

1. `InitialIdentity`;
2. `AddSecureFileIngestion`;
3. `AddDurableClamAvScanning`;
4. `AddFileAuthorizationLifecycle`;
5. `AddSecurityAuditEvents`;
6. `AddOwnerStorageQuotaIndex`;
7. `AddFileListPagingIndex`;
8. `AddStorageIdentity`.

Storage reconciliation, retention, the capacity limit, and the backlog limit added no migration. The audit types
`OrphanedStorageRemoved` (7), `FailedScanRetentionDeleted` (8), `DeletedRecordPurged` (9), and
`StorageAccepted` (10) are stored by name in the existing string column.

The API does not opportunistically auto-migrate. Compose runs the same application
image once with `--migrate`, applies checked-in migrations, and provisions the
configured stable passwordless service owner before starting the API.

## Security decisions

1. Client request data is untrusted.
2. Only generated paths under trusted roots are valid.
3. Quarantine content remains untrusted even after format validation.
4. Only an exact conclusive scanner clean result permits promotion. It counts only if the API
   measured enough free space for the temporary files of ClamAV during the whole scan.
5. Authentication and per-object ownership are separate checks.
6. Dependency failures must leave content unavailable.
7. Audit and structured logging fields exclude bytes, filenames in free-form logs,
   tokens, passwords, keys, database secrets, and raw malware.
8. Security-critical options validate at startup.
9. A supplied Bearer header takes precedence over an API key, and service-key
   comparison uses fixed-time digest comparison with generic failures.
10. Storage quotas are charged from retained-byte records (`StorageState != Deleted`),
    never from a separate counter, and enforced after a per-owner transaction-scoped
    advisory lock under READ COMMITTED. Bytes are released from quota only after
    removal is confirmed; ambiguous storage state keeps the file charged.
11. CI actions are SHA-pinned, images are digest-pinned, workflow tokens default to
    no permissions, and security scanners must prove coverage, not only exit 0.
12. File records are inserted only by ingestion, while it holds the per-file
    advisory lock `StorageLockKeys.GetFileKey(id)` and before any bytes for `id`
    exist. Lock order is owner, then total capacity (only when the total cap is on),
    then file, then scan backlog (unless that limit is off). Maintenance never blocks: it uses
    try-locks and `SKIP LOCKED`.
13. Live temp uploads are protected for their whole lifetime by the in-process
    `ActiveUploadRegistry` and a shared lease handle. Modification time alone never
    makes a temp file deletable. The API refuses to start with .NET file locking
    disabled, and storage must be a local filesystem.
14. After an ambiguous commit, bytes are removed only on a definite `NotCommitted`.
    `Unknown` keeps the bytes for maintenance.
15. Storage maintenance defaults to `ReportOnly`, and retention defaults to
    disabled. Maintenance never repairs, and never releases quota for bytes it did
    not observe and remove itself. A missing parent directory is never confirmed
    absence. Audit events are never purged, and records with infected evidence are
    never purged.
16. Physical space is reserved in process before an upload body is read and before a
    clean file is promoted, atomically with the free-space check and per filesystem.
    Reservations are released only after cleanup. Unreadable free space rejects the
    upload. With the optional total limit, `UnchargedStorageMeasurement` lists stored bytes without a record. The listing belongs to the
    application, there is only one at a time, and an upload that ends early does not stop it. A failed one rejects the uploads that wait. A promotion without enough space stays `Scanning`, charged, and in
    quarantine, and resumes later without a rescan.
17. Pagination cursors only mark a position. The owner always comes from the
    authenticated caller.
18. Scans, promotions, and downloads open stored files only through `StoredFileOpener`, which
    checks the opened file. A file that cannot be read is never treated as missing.
19. A promotion locks the opened original (`flock`), because a worker that lost its database
    lock can still be running. As long as the original exists, every attempt makes and flushes
    its own copy, `<storage name>.promoting`. It gets its final name with a hard link, which
    never replaces anything, or with one rename over an older copy that is complete or an
    unfinished part of the same content. The original is removed only after the file in clean
    storage was verified again. Files with other content are kept.
20. An upload is flushed to disk before its database commit and response. A failed flush
    (`fsync`) of a stored file is always a failure, and storage must support hard links, file
    locks, and flushing.
21. Forwarded headers are ignored unless the sender is a configured proxy, and the API does
    not start with `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`.
22. The scan backlog of all owners is limited, with the authoritative count at the commit. Far below
    the limit, uploads share the advisory lock. In the last `max_connections` places the lock is
    exclusive, so the limit is exact. An upload never waits for the exclusive lock while it holds the
    shared one. A count that fails rejects the upload.
23. Metrics never contain names, IDs, addresses, paths, hashes, or free text. The export ignores proxies,
    redirects, and the `OTEL_*` variables, and never logs the headers.
24. Storage is used only while the markers in all three areas match the installation ID in the database. A mismatch and an
    uncertain identity both stop the operation. Only the first start creates markers, and only `--accept-storage` replaces them.

## Current verified state

The latest release is v1.2.4 of 2026-12-30, built from commit `3ce3463`. It fixes a security problem with a full disk during a scan; see its
[release notes](../release-notes/v1.2.4.md). [v1.2.3](../release-notes/v1.2.3.md) fixed one with content that ClamAV did not check, [v1.2.2](../release-notes/v1.2.2.md) fixed one with different files that have the same MD5, and [v1.2.1](../release-notes/v1.2.1.md) fixed one with files that ClamAV scanned only in part. v1.2.0 was built from `22f5710`, and issue #90 records its checks. New in v1.2.0: metrics over OTLP and the monitoring example, the backlog limit, waiting while ClamAV or storage cannot be used, the
storage identity, a worker that uploads wake, a time limit for maintenance runs, fair cleanup of temp files, the low-resource
profile, the benchmark with its budgets, the test of the upgrade from v1.1.0, the failure tests, and a measurement with 1 million files.
[`docs/release-notes/v1.2.0.md`](../release-notes/v1.2.0.md) describes the differences. The v1.0 MVP, the v1.1 deployment and SDK work, the storage-quota and
supply-chain work, and storage reconciliation and retention implement infrastructure
health, Identity/JWT and service authentication, secure ingestion, durable ClamAV scanning
and recovery, owner-protected file lifecycle, auditing/correlation/rate limiting,
an all-container Compose topology, a .NET client SDK, runnable console and ASP.NET
integration examples, per-owner storage quotas, a server-wide storage capacity limit, file-list paging and
quota usage, storage maintenance with opt-in retention, adversarial tests,
and hardened GitHub Actions CI with CodeQL, Gitleaks, Trivy, a fail-closed NuGet audit,
and Dependabot. The release-readiness work added recoverable promotion, uploads flushed to
disk, checked opening of stored files, trusted proxies, tests of the clean
installation, the upgrade from v1.0.0, and a restore, operating guides, and release
workflows. `main` is protected by a ruleset requiring the six CI and security checks plus
code-scanning results. Another ruleset stops `v*` tags from being moved or deleted. For what
comes next, see `docs/ai/CURRENT_TASK.md`.

`scripts/test-stack-failures.sh` breaks a complete stack in 12 ways while it works, and then checks every accepted file, the
downloads, maintenance, and the metrics. It first proves that its checks notice a problem.

Integration tests use disposable PostgreSQL 17 and real ClamAV Testcontainers. The
final v1.0 local gate passed from an isolated clone with a zero-warning Release
build, the complete test suite, formatting, migrations, Compose validation, and the
NuGet vulnerability audit. Live clean, EICAR-infected,
retry-exhausted scanner-outage, ownership, audit/correlation, and rate-limit flows
also passed. Local development uses an ignored `deploy/.env` for Compose and .NET
User Secrets (or equivalent external configuration) for the database connection
string and JWT signing key.

The container image is multi-stage, Release-published, and runs as non-root. Compose
publishes only the API on loopback by default; PostgreSQL, ClamAV, and named upload
volumes remain private to the stack. Secrets are supplied externally through the
ignored `deploy/.env` for local use or an operational secret provider. GitHub
Actions validates Compose and builds the API image in addition to the existing
solution gates. The hardened CI, security, and CodeQL workflows have passed on
hosted runners on `main` since PR #16.

The SDK is published on nuget.org as the preview `FileSentry.Client` 1.1.0-preview.1. Its
safe consumer workflow is upload, wait for a terminal scan status, continue only on
`Clean`, then stream the download. A clean result reduces risk but is not a safety
guarantee. The release-preparation gate verified the package README and metadata,
XML public API documentation, dependency-free client assembly, portable symbol
package, and GitHub Source Link mapping; inspected artifacts were removed.

The SDK exposes an additive `IFileSentryClient` contract for DI/testability and
public options validation for fail-fast configuration. No existing method or wire
contract changed. Paging and quota usage are in the separate `IFileSentryStorageClient`
interface, so existing `IFileSentryClient` implementations still compile. Caller-owned
upload streams and injected HTTP clients remain
caller-owned, while downloaded streams own and release their HTTP responses.

## Limitations and explicit non-goals

- A clean antivirus result is not proof that a file is harmless.
- Local named-volume storage, one configured service identity, and the in-process
  worker target a single Compose host.
- There is no frontend, public sharing, admin API/UI, cloud storage, message broker,
  multi-engine scanning, sandbox execution, content disarm, OCR, document preview,
  Kubernetes, or distributed rate limiting.
- Production TLS, managed secrets, backup/restore, host permissions, retention periods, and quota sizing
  remain operational responsibilities. So does monitoring: the example sends no messages by itself.
- Quotas cover committed logical file sizes. The capacity limit covers physical disk use of
  one API process: 1 GiB is kept free by default, and the cap on total bytes is off.
- Storage maintenance reports missing or misplaced bytes but never repairs them.
  Its memory and the time of a run are bounded, but not the time of a complete check. Uncharged orphans from unresolved
  rolled-back uploads count toward the optional total cap, but only an `Enforce` run
  removes them.
- The storage markers do not notice a database and files from different backups of the same installation. They do not
  protect against someone who can write to private storage.

## Trustworthy completion criteria

- clean checkout restores, builds, tests, and applies migrations reproducibly;
- secrets and runtime artifacts remain external to source control;
- dependency failures fail closed;
- workflow state survives restarts;
- object ownership is enforced in database queries;
- adversarial and real-dependency tests remain green;
- documentation separates implemented behavior, limitations, and future work.
