# FileSentry

FileSentry is a backend-only ASP.NET Core API that accepts authenticated file
uploads, validates their real format, quarantines them, scans their bytes with
ClamAV, and exposes only conclusively clean files to their owner.

> Every uploaded file is untrusted until validation and malware scanning complete
> successfully.

The implemented MVP uses .NET 10, PostgreSQL 17, Entity Framework Core, ASP.NET
Core Identity, JWT bearer and service API-key authentication, protected persistent
storage, a durable background scanner, Docker Compose, and GitHub Actions.

## Security model

- Filenames, extensions, client MIME types, identifiers, and bytes are untrusted.
- Uploads stream to a generated temporary path; the full file is never buffered in
  memory.
- The actual streamed size is limited to 10 MiB and SHA-256 is calculated during
  ingestion.
- Only `.pdf`, `.png`, `.jpg`, `.jpeg`, and `.docx` are accepted. Server-side
  signatures must match the extension, and DOCX must be a valid Word Open XML
  package rather than an arbitrary ZIP, and pass a check of its structure, see
  [Architecture](docs/architecture.md#clamav).
- Internal storage names are generated. Client filenames are sanitized display
  metadata and never become filesystem paths.
- Files remain outside the web root in temporary, quarantine, or clean storage.
- ClamAV receives bytes through `INSTREAM`, never a client-controlled path.
- Scanner errors, timeouts, malformed replies, and unknown results fail closed.
- Every metadata, download, and delete query includes the authenticated owner ID.
  Cross-owner identifiers return the same `404` behavior as missing files.
- Only a file in `Clean` state with matching clean storage can be downloaded.
- Each owner has a configurable storage quota, enforced under a per-owner PostgreSQL
  advisory lock so concurrent uploads cannot exceed it.

See [architecture](docs/architecture.md) and the [threat model](docs/threat-model.md)
for the trust boundaries and residual risks.
To run FileSentry in production, follow the [deployment guide](docs/deployment.md) and
the [backup and restore guide](docs/backup-restore.md). The optional
[monitoring guide](docs/monitoring.md) adds Prometheus with alerts and needs Docker 28 or newer.

## Implemented architecture

FileSentry is a modular monolith. The API and scanner worker run in the same ASP.NET
Core process; PostgreSQL is the durable workflow source of truth.

```text
JWT user or API-key service
             |
             v
ASP.NET Core API + scanner BackgroundService
    |           |                 |
    v           v                 v
PostgreSQL   persistent storage  ClamAV INSTREAM
             temp/quarantine/
                  clean
```

Docker Compose runs the API/worker, a one-shot migration service, PostgreSQL, and
ClamAV on one private network. Only the API is published, on `127.0.0.1:8080` by
default. PostgreSQL and ClamAV are addressed by service name and have no host port
mapping. ClamAV port 3310 is unencrypted and unauthenticated and must remain
internal.

## Prerequisites

- Git
- .NET SDK 10.0.405 (pinned exactly by `global.json`; roll-forward is disabled)
- Docker Engine with Docker Compose v2
- PowerShell 7 for the examples below, or equivalent shell commands

The test suite also uses Docker because Testcontainers starts disposable PostgreSQL
and ClamAV instances.

## Clean-clone setup

To upgrade an existing installation instead, follow [the upgrade guide](docs/upgrading.md).

### 1. Create local configuration

Copy the placeholder file:

```powershell
Copy-Item deploy/.env.example deploy/.env
```

`deploy/.env` is ignored by Git. Replace every `replace-with-...` value. The JWT
signing key and service API key must each contain at least 32 random bytes; use
different values. Generate suitable values and a stable service identity, for
example:

```powershell
$randomBytes = [byte[]]::new(48)
[Security.Cryptography.RandomNumberGenerator]::Fill($randomBytes)
[Convert]::ToBase64String($randomBytes)
New-Guid
```

Put the generated GUID in `FILESENTRY_SERVICE_ID`. Keep it stable across restarts
and API-key rotations because it is the service's persisted file-owner ID. Never
commit `deploy/.env` or use the example placeholders as real credentials.

### 2. Build and start the complete stack

```powershell
docker compose --env-file deploy/.env -f deploy/docker-compose.yml up --detach --build
docker compose --env-file deploy/.env -f deploy/docker-compose.yml ps --all
```

This builds the API image from the source code. To run the published image of a release instead, check out
its version and see [Use the published image](docs/releasing.md#use-the-published-image).
The [release notes](docs/release-notes/) list the changes of each version.

The `migrate` service applies all checked-in EF migrations and provisions the
configured passwordless service identity before the API starts. It should show
`Exited (0)` while `api`, `postgresql`, and `clamav` become healthy. The first
ClamAV start may take several minutes while signatures initialize. Follow logs if
needed:

```powershell
docker compose --env-file deploy/.env -f deploy/docker-compose.yml logs -f clamav
```

The API is available at `http://127.0.0.1:8080`. Change
`FILESENTRY_API_BIND_ADDRESS` only when deliberate network exposure is protected by
appropriate TLS and network controls. PostgreSQL and ClamAV remain unexposed.

### 3. Migration and storage behavior

The normal `up` command runs migrations once through the `migrate` service. To
apply new checked-in migrations explicitly after an update:

```powershell
docker compose --env-file deploy/.env -f deploy/docker-compose.yml run --rm migrate
```

The API process does not migrate opportunistically. Temp, quarantine, clean,
PostgreSQL, ClamAV signature data, and the temporary files of ClamAV use separate named volumes.
Upload storage is mounted only into the API/migration containers, never into ClamAV.

### 4. Stop the stack

Stop containers without deleting persisted data:

```powershell
docker compose --env-file deploy/.env -f deploy/docker-compose.yml down
```

Deleting named volumes is intentionally separate and destroys database and stored
file state. Production deployments should inject secrets from a managed secret
store rather than treating a local `.env` file as secret management.

Other validated defaults are in `src/FileSentry.Api/appsettings.json`, including:

- ClamAV host, ports, timeouts, and stream limit;
- a log warning if the virus signatures are older than 7 days;
- three bounded scan attempts with exponential backoff and stale-job recovery; a file that waits for
  ClamAV uses up none;
- authentication and upload fixed-window limits;
- the storage root, resolved outside the API web root;
- the per-owner storage quota (1 GiB by default).

Invalid database, JWT, service-authentication, scanner, storage, quota, or rate-limit
configuration causes startup to fail clearly. Service authentication is disabled
by default outside Compose and requires a non-empty GUID, a controlled service
name, and a key of at least 32 bytes when enabled.

### Mode

Everything in this README describes the mode Full. It is the default, so an installation needs no setting for it.

> **The second mode, Lite, is planned for v1.3.0 and cannot be used yet.** It starts, but it has no route that scans a file. See the
> [architecture](docs/architecture.md#lite-mode-planned).

The environment variable is `FileSentry__Mode`, with two underscores. A variable with another name, such as `FileSentry_Mode`, has no
effect. The value must be exactly `Full` or `Lite`. Anything else, such as `lite` or an empty value, stops the start. If the mode is set
more than once, for example in a file and in the environment, all values must agree.

A setting that belongs only to the other mode stops the start too, also if it is empty. The message names the setting, but not its value.

- Only Full has `ConnectionStrings`, `Jwt`, `Storage`, `StorageQuota`, `StorageCapacity`, `StorageMaintenance`, `ScanBacklog`,
  `ScannerWorker`, `AuthenticationRateLimit`, `UploadRateLimit`, and `UploadLimits`, and the commands `--migrate`, `--accept-storage`,
  and `--check-documents`.
  The Compose file in this repository sets many of them, so it starts only Full.
- Only Lite has the section `FileSentry:Lite`. It has no settings yet.
- Both modes accept the other settings, such as `ClamAV` and `ServiceAuthentication`. Lite does not use or check most of them yet, so it
  also starts with wrong values.

The defaults in the `appsettings.json` of the image do not count. Set single values with environment variables or in an
`appsettings.Production.json`, and do not replace `appsettings.json`. In a replaced file, every value that differs from the defaults of
the running version counts, so an older copy can stop Lite after an upgrade.

## Health checks

```powershell
Invoke-WebRequest http://127.0.0.1:8080/health/live
Invoke-WebRequest http://127.0.0.1:8080/health/ready
```

- `GET /health/live` checks that the process is running.
- `GET /health/ready` checks the process, PostgreSQL, and ClamAV, including its last self-test.

Readiness returns a failure status while either dependency is unavailable. That
failure never makes quarantined content downloadable.

## Authentication and API examples

The following PowerShell session registers a user, logs in, and builds an
authorization header. The password policy requires at least 12 characters with
uppercase, lowercase, numeric, and non-alphanumeric characters.

```powershell
$baseUrl = 'http://127.0.0.1:8080'
$credentials = @{
    email = 'user@example.test'
    password = '<choose-a-valid-local-password>'
} | ConvertTo-Json

Invoke-RestMethod -Method Post -Uri "$baseUrl/api/v1/auth/register" `
    -ContentType 'application/json' -Body $credentials

$login = Invoke-RestMethod -Method Post -Uri "$baseUrl/api/v1/auth/login" `
    -ContentType 'application/json' -Body $credentials
$headers = @{ Authorization = "Bearer $($login.accessToken)" }

Invoke-RestMethod -Headers $headers -Uri "$baseUrl/api/v1/auth/me"
```

Registration returns `201 Created`; login returns a short-lived bearer token.
Authentication endpoints are rate-limited per client IP address (IPv6: per /64). Do
not log or persist the token outside a suitable secret store.

### Service authentication

Trusted backend clients can use the configured service credential on existing file
routes without registering or storing a username/password:

```powershell
$serviceHeaders = @{ 'X-Api-Key' = '<value-from-FILESENTRY_SERVICE_API_KEY>' }
Invoke-RestMethod -Headers $serviceHeaders -Uri "$baseUrl/api/v1/files"
```

The service may upload, list, read metadata, download clean owned files, and delete
owned files. It has the same owner predicates and upload rate limit as a JWT user;
it cannot access another user's files, authentication management routes, or
administrative capabilities. `/api/v1/auth/me` remains JWT-only. If a request
contains both a Bearer header and `X-Api-Key`, the Bearer credential is authoritative
and an invalid JWT cannot fall back to the service key.

The key is checked together with the service ID in PostgreSQL. While that is not possible, every request that needs
the key gets `503` with `DATABASE_UNAVAILABLE`, whether the key is right or wrong. All requests with a wrong key share
one check of the database, and its result is used for one second. So they can notice the start and the end of an outage
a little later. See [File access endpoints](#file-access-endpoints).

The migration service creates a reserved passwordless Identity row for the stable
service ID. Rotating `FILESENTRY_SERVICE_API_KEY` and recreating the API preserves
ownership as long as `FILESENTRY_SERVICE_ID` is unchanged. The key is external
configuration: it is not persisted, returned, or intentionally logged.

### Upload and scan workflow

Upload exactly one multipart file:

```powershell
$upload = Invoke-RestMethod -Method Post -Headers $headers `
    -Uri "$baseUrl/api/v1/files" `
    -Form @{ file = Get-Item 'C:\path\to\document.pdf' }
$upload
```

Successful ingestion returns `202 Accepted` with safe metadata: file ID, sanitized
original filename, actual byte size, SHA-256, detected media type, creation time,
and initial `PendingScan` status. Client `Content-Type` does not determine the
detected format.

The durable workflow is:

```text
PendingScan -> Scanning -> Clean
                        -> Infected
                        -> ScanFailed -> PendingScan (bounded retry)
                        -> PendingScan (ClamAV was not reachable or failed its self-test; no attempt is counted)

PendingScan / Scanning / Clean / Infected / ScanFailed -> Deleted
```

Clean bytes move from quarantine to clean storage. If the API stops during that move, it
finishes it after the restart, without a new scan. Infected bytes are deleted while
safe database metadata remains. Retryable failures remain quarantined; exhausted or
non-retryable failures remain unavailable. Stale `Scanning` claims are recovered
after a restart.

The worker takes a file only if ClamAV has just answered. While it does not, for example during a restart
or while it loads new signatures, files wait in quarantine without using up an attempt, and nothing is
downloadable. After an outage of any length they get their real result without a new upload. As soon as
content may have been sent, everything counts as an attempt: a lost connection, a timeout, or an unknown
answer. So a file that crashes ClamAV ends as `ScanFailed` after three attempts, and the others are
scanned. Files that already ended as `ScanFailed` are not scanned again. See
[During a ClamAV outage](docs/deployment.md#during-a-clamav-outage).

FileSentry also tests with a few samples whether ClamAV finds and reports what it should: before a file is scanned, if the
last test is not recent, and every 5 minutes without files. Without a passed [self-test](docs/architecture.md#self-test-of-clamav),
files wait in the same way, and none becomes `Clean`.

With too little disk space for its temporary files, ClamAV can answer `OK` without a complete scan. So the API
measures this space: with too little, files wait in the same way, and an answer counts only if there was enough
during the whole scan. See
[Space for the temporary files of ClamAV](docs/deployment.md#space-for-the-temporary-files-of-clamav).

### Storage quotas

Every owner, including the service API-key identity, has a storage quota. Charged
usage is the sum of `sizeBytes` for the owner's files whose bytes are still retained:
`PendingScan`, `Scanning`, `Clean`, and `ScanFailed` files, plus `Infected` files
whose bytes could not yet be removed. Deleted files and removed infected bytes stop
counting. An upload that would exceed the quota returns `409` ProblemDetails with
`STORAGE_QUOTA_EXCEEDED`; nothing is written to the database or quarantine. Owners
that are already full are rejected before the request body is streamed.

| Setting | Default | Notes |
|---|---|---|
| `StorageQuota:DefaultOwnerQuotaBytes` | `1073741824` (1 GiB) | Must be at least the 10 MiB maximum file size |
| `StorageQuota:OwnerOverrides:<owner-guid>` | none | Positive byte limit for one user or the service identity |

Compose forwards only `FILESENTRY_DEFAULT_OWNER_QUOTA_BYTES`. Per-owner overrides
are environment variables such as `StorageQuota__OwnerOverrides__<owner-guid>`, so
add them to the API service with a Compose override file and confirm the running
configuration with `docker compose ... config`. Malformed, empty, overflowing, or
misspelled quota settings fail startup instead of falling back to the default.
Lowering a quota keeps existing files; new uploads are rejected until usage falls.
`GET /api/v1/files/usage` reports the caller's current usage; see
[Storage usage](#storage-usage).

### Storage capacity

Quotas limit each owner. Two deployment-wide limits protect the disk itself, so it stays
usable for PostgreSQL and maintenance however many owners or concurrent uploads there are.

| Setting (`StorageCapacity:`) | Default | Range and meaning |
|---|---|---|
| `MinimumFreeBytes` | `1073741824` (1 GiB) | At least 10 MiB; free space FileSentry leaves on every filesystem it writes to |
| `MaximumTotalBytes` | `0` (off) | `0` disables; otherwise at least 20 MiB; limit on everything FileSentry stores, across all owners |

Compose forwards `FILESENTRY_MINIMUM_FREE_BYTES` and `FILESENTRY_MAXIMUM_TOTAL_BYTES`.
Unknown or malformed keys fail startup.

An upload that does not fit returns `507` ProblemDetails with `STORAGE_CAPACITY_EXCEEDED`,
normally before its body is read. It can also come after the body was received: the total
limit is checked again before the file is stored, and another program can fill the disk
meanwhile. In every case the upload leaves no record, and the response does not say which limit
was reached. Its files are removed. If that fails, they stay as uncharged bytes, which are counted,
until storage maintenance removes them. Downloads, deletes, and maintenance keep working.

**Minimum free space.** Before reading a body, the API reserves the most that upload can
write: 10 MiB in temp storage and 10 MiB in quarantine. An accepted file is always copied to
quarantine, and for a moment both files exist. Reservations for areas on the same filesystem
add up; separate filesystems are checked separately. On the filesystem that holds clean
storage, uploads also leave 10 MiB for finishing files that were already scanned. With
everything on one disk, an upload therefore needs 30 MiB above the minimum. If free space
cannot be read, the upload is rejected.

Moving a clean-scanned file from quarantine to clean storage reserves space in the same way.
If there is too little, the file keeps the status `Scanning`, stays in quarantine, and stays
charged. The API retries when space is available, also after a restart, without scanning
again or using up a scan attempt.

**Upgrading from v1.0.** The minimum applies as soon as the new version starts. On a host with
less than about 1 GiB free, uploads return `507` and scanned files stay in `Scanning`, while
`/health/ready` still reports healthy. The API logs a warning at startup in that case, and
repeats warnings about a lasting shortage at most every 10 minutes. Before upgrading, check the
free space, and free some or lower `MinimumFreeBytes`. The upload limits below are new
too: a backend that sends more than five files at once with one service key must raise
`MaximumConcurrentPerOwner`.

**Limits per upload and owner.** An upload holds its reservation until it ends, so uploads in
progress are limited, for JWT users and the service identity alike:

| Setting (`UploadLimits:`) | Default | Range and meaning |
|---|---|---|
| `MaximumConcurrentPerOwner` | `5` | 1..1000; further uploads get `429` with `UPLOAD_CONCURRENCY_LIMITED` before their body is read |
| `MaximumReceiveSeconds` | `300` | 10..3600; total time to receive one request body, however steadily it arrives. A slower upload gets `408` with `UPLOAD_TIMEOUT` |

With the defaults, a 10 MiB file needs a connection of at least 0.3 Mbit/s. The time limit does
not cover validation or storing the file. A client that stops sending completely is cut off
after a few seconds and gets `400` with `INVALID_MULTIPART` instead. A service that uploads for
many end users may need a higher concurrency limit. Compose forwards
`FILESENTRY_MAXIMUM_CONCURRENT_UPLOADS_PER_OWNER` and
`FILESENTRY_MAXIMUM_UPLOAD_RECEIVE_SECONDS`.

After an upload was rejected early, the server accepts the rest of its body for about 5 seconds
and then closes the connection. A client that reads the response only after sending everything,
as .NET's `HttpClient` does, then reports a connection error (`HttpRequestException`) instead of
the `408`, `429`, or `503`.

**Total limit.** `MaximumTotalBytes` counts:

- the files of all owners that count toward their quotas;
- stored bytes that belong to no record, such as leftovers of a crash. They are measured on
  the first upload after startup and then at most every 10 minutes, not on every upload. The upload
  that starts the measurement waits for it, which takes minutes with very many files. If its client
  stops waiting, the measurement still continues, and the next upload can use the result;
- 20 MiB for every upload whose body is being received, and twice the file size from then until
  it is stored. An upload is therefore rejected once less than 20 MiB of the limit is left, even
  if the file itself is smaller;
- the size of a file that is being moved to clean storage, for its second copy.

The measured leftovers can be too high for up to 10 minutes, for example when a file was being
stored during the measurement or maintenance has removed a leftover since. Uploads may then be
rejected slightly too early.

Moving a file to clean storage is not refused because of this limit, since it stores nothing
additional. Its second copy can exceed the limit by one file (at most 10 MiB) until the move
completes, or for a moment by two if an earlier move left a copy that is replaced. Lowering the
limit keeps existing files; new uploads are rejected until usage falls.

What these limits do not cover:

- Other programs, and PostgreSQL itself, can still fill the same disk. FileSentry then
  rejects uploads but cannot free the space.
- A deleted file whose download is still running keeps its disk space until the download ends.
  The total limit no longer counts it; the minimum free space still does.
- Sizes are file sizes. Filesystem metadata and block rounding are not counted; the free
  reserve absorbs them.
- Shared space is recognized by device number, and all Btrfs, ZFS, or bcachefs areas are
  treated as sharing one pool. Separate filesystems whose storage is overcommitted
  underneath, such as thin-provisioned volumes, look independent. So do an area in the
  container's own overlay filesystem and one on a volume, even on the same disk. Put all three
  areas on volumes, as Compose does.
- Reservations are held in the API process. Run one API process per storage root. The total
  limit for committed files is also enforced in PostgreSQL, but the free-space reserve and
  uploads in progress are not coordinated between processes. The limits per owner are held in
  the process, too.

### Scan backlog

If scanning stops or cannot keep up, uploads are accepted only until too many files wait for a
result:

| Setting (`ScanBacklog:`) | Default | Range and meaning |
|---|---|---|
| `MaximumWaitingFiles` | `1000` | 1..100000 files of all owners together; `0` disables the limit; empty means the default |

Waiting files are those in `PendingScan` or `Scanning`, and `ScanFailed` files for which another
attempt is planned. A clean file that waits for its move to clean storage is still `Scanning`, so it
counts too. Compose forwards `FILESENTRY_MAXIMUM_WAITING_FILES`. Unknown or malformed keys fail
startup.

Above the limit an upload returns `503` ProblemDetails with `SCAN_BACKLOG_FULL` and
`Retry-After: 30`, normally before its body is read. Uploads in progress count as well, because each
of them can add a file. The limit is checked again directly before the file is stored, so the
rejection can also come after the body was received. The upload then leaves no record and no charge.
Uploads are accepted again as soon as files are finished or deleted. Downloads, lists, and deletes
keep working.

The check asks PostgreSQL, so it works after a restart. If the number cannot be read, the upload is
rejected with `500`. An installation that already has more waiting files starts normally, works them
off, and accepts uploads once it is below the limit. The API logs a warning at most every 10 minutes
while it rejects uploads for this reason.

If several API processes use one database, give all of them the same limit. Otherwise the highest one
applies. All owners share the limit, so one busy owner can use it up for the others. See the
[threat model](docs/threat-model.md). Without the limit, uploads continue until a quota or the disk is
full, and every new file waits longer.

### Storage identity

A wrong or empty volume must not look like the storage of this installation. The database holds a random ID, and
`temp`, `quarantine`, and `clean` each hold a small file `.filesentry-storage` with the same ID. The first start
creates them. After that:

- the API does not start if a marker is missing, belongs to another installation or area, or cannot be read;
- while it runs, it checks the markers before each use of storage. If one is wrong, uploads, downloads, and
  deletions return `503` with `STORAGE_NOT_VERIFIED`, an upload with `Retry-After`. Scans and maintenance stop, and
  nothing is deleted or changed. Work continues when the right volume is back.

No setting turns this off. The one-time command `--accept-storage` accepts other storage on purpose, for example after
a volume was lost. The [backup and restore guide](docs/backup-restore.md#a-volume-is-lost) explains when to use it, and
how to move a volume. The markers do not notice a database and files from different backups of the same installation;
storage maintenance reports those differences.

### Storage maintenance

An in-process background service reconciles PostgreSQL records with the stored bytes
and applies retention. It starts `StartupDelaySeconds` after startup and repeats every
`IntervalMinutes`. Only one run executes at a time across all API processes, because
each run holds a PostgreSQL session advisory lock.

Each run takes these steps in order:

1. verify the temp, quarantine, and clean roots (each must be an existing, non-link,
   readable directory);
2. remove expired temp files;
3. check retained records against their bytes (records being scanned and infected
   records are skipped);
4. check quarantine and clean for unreferenced bytes;
5. apply failed-scan retention;
6. purge deleted records.

A run ends after `MaximumRunMinutes`, so it cannot read from the disk for hours. If it is not finished,
the next run continues there, and all runs together form one check. The default of 30 minutes is half of
the default pause between two runs. Small and medium installations finish within one run. A run
can take longer than the limit by one step, such as hashing one file, checking 500 records, or listing one
part of a directory. A directory with up to 100,000 files is one part, one with up to 1,600,000 has 16
parts, and a larger one 256. The position is kept in memory, so after a restart, an error, or
a storage area that cannot be read, the check starts again. With many files, use a limit with which a check
needs only a few runs.

| Setting (`StorageMaintenance:`) | Default | Range and meaning |
|---|---|---|
| `Enabled` | `true` | Runs the background service |
| `Mode` | `ReportOnly` | Exactly `ReportOnly` or `Enforce` (case-insensitive); numbers and combinations fail startup |
| `StartupDelaySeconds` | `300` | 0..86400 |
| `IntervalMinutes` | `60` | 5..10080 |
| `MaximumRunMinutes` | `30` | 1..1440; empty means the default |
| `MinimumAgeMinutes` | `60` | 15..10080; grace period before an unreferenced or temp file can be acted on |
| `MaximumActionsPerPass` | `100` | 1..10000; circuit breaker for orphan passes and throttle for retention. All runs of one check share it |
| `ScanFailedRetentionDays` | `0` | `0` disables; otherwise 1..3650 days after a terminal scan failure |
| `DeletedRecordRetentionDays` | `0` | `0` disables; otherwise 1..3650 days after deletion |

Compose forwards `FILESENTRY_STORAGE_MAINTENANCE_MODE`,
`FILESENTRY_STORAGE_MAINTENANCE_MAXIMUM_RUN_MINUTES`,
`FILESENTRY_SCAN_FAILED_RETENTION_DAYS`, and `FILESENTRY_DELETED_RECORD_RETENTION_DAYS`.
Unknown or malformed keys fail startup.

`ReportOnly` detects and logs findings without changing files, records, or audit
events. Review its run summaries before switching to `Enforce`. In `Enforce`,
maintenance removes uncharged bytes, plus the bytes of failed scans whose
retention period you enabled:

- **Temp files.** A temp file older than the grace period is removed only if no live
  upload in this process has registered it and an exclusive non-blocking open
  succeeds. Every upload holds a shared lock on its temp file for its whole
  lifetime, so modification time alone never makes a live upload eligible.
- **Orphaned bytes.** Quarantine or clean bytes with no record, or whose record is
  `Deleted`, are removed after the grace period and the record re-check. Each
  removal is audited as `OrphanedStorageRemoved`. If a pass finds more candidates
  than `MaximumActionsPerPass`, it deletes nothing in that area. Such a count
  suggests a database restore or a wrong volume rather than a normal crash leftover.
  The count always covers the complete area, also if several runs were needed to list it.
- **Interrupted promotions.** A clean file is copied to clean storage under a temporary
  name (`.promoting`). Normally the API removes a leftover copy itself when it resumes. One
  that remains is reported as `InterruptedPromotion` after the grace period. It is removed
  only if no process is writing it, the record's own copy has the recorded SHA-256, and the
  leftover holds nothing but parts of that file. Otherwise it is kept.
  It is not charged, so quota does not change. The removal is audited as
  `OrphanedStorageRemoved`, and the copies count toward the same per-pass limit.
- **Failed-scan retention.** A terminal `ScanFailed` record older than its retention
  period is marked `Deleted`, and its charge is released, only under three
  conditions:
  - maintenance observed the bytes in the record's own storage area as a
    single-link regular file with the recorded size and SHA-256;
  - any copy in the other area is absent or has the same size and SHA-256; such a
    duplicate is removed first;
  - maintenance removed the bytes itself, under roots re-verified immediately
    before and after the removal.

  The removal is audited as `FailedScanRetentionDeleted`. Bytes that are missing
  from their own area stay charged and are reported, even when a duplicate exists
  elsewhere, so an unmounted or empty replacement volume cannot release quota.
  A replacement volume is also noticed by its [marker](#storage-identity). The owner can still delete
  such a record. Retention passes over records that are missing, mismatched,
  unverifiable, or locked, so they never block newer ones. `MaximumActionsPerPass`
  limits removal attempts, not inspections; a removal that fails part way still
  counts. A verified record whose unlink keeps failing therefore uses part of that
  budget on every run and can delay newer records until an operator fixes it; each
  failure is logged.
- **Deleted-record purge.** `Deleted` records older than their retention period are
  removed along with their scan attempts, audited as `DeletedRecordPurged`. Records
  with an infected scan attempt are kept as evidence. Audit events are never
  deleted.

Missing bytes, size or content mismatches, misplaced copies, links, hard-linked
files, special files (FIFOs, sockets, device nodes), and unreadable entries are
reported but never repaired or removed, and missing bytes stay charged. The only
copies maintenance removes are those described above. On Linux each entry's type and
link count are read without following links (`statx`), and only single-link regular
files are acted on. Entries are classified by their metadata, so an orphan whose
metadata is readable can be removed even if its contents are not. Maintenance reads
file contents only to verify a SHA-256, in `ReportOnly` as well as `Enforce`: of an
eligible failed scan, and of the file whose interrupted promotion left a copy. It opens
the failed scan's copies for read and write to keep writers out, so a copy maintenance
cannot open that way is reported as unverifiable and stays charged. Content mismatches are
reported for failed scans and for such leftover copies. A complete check logs
`Storage maintenance run <id> completed` with the finding counts of all its runs. A run that
reached the time limit, or that could not check a part, logs `ended incomplete` instead. Only a
complete check can report `Findings=none`.

Requirements and operating guidance:

- Keep storage on a local Linux filesystem with hard links, such as ext4, XFS, Btrfs, or
  ZFS. FAT and exFAT have none, and clean files then end as `ScanFailed` or keep waiting; the API logs an
  error at startup. Quarantine and clean storage must be different directories, or the API
  does not start. The filesystem must also be able to flush files and directories (`fsync`), as
  these are; otherwise every upload is rejected with `500`. Live-upload
  protection uses advisory file locks. .NET ignores some lock failures on network filesystems, and on
  Windows expired temp files are not reclaimed. Moving a file to clean storage needs a file lock too
  (`flock`). If the filesystem cannot give it, the file stays `Scanning` and the API logs an error.
- The API refuses to start when .NET file locking is disabled
  (`DOTNET_SYSTEM_IO_DISABLEFILELOCKING` or `System.IO.DisableFileLocking`). Every
  process sharing a storage root must be this application.
- After restoring the database or the storage volume, keep `ReportOnly` and
  retention disabled until the reports show the two agree. Restored storage that
  is newer than the database looks like orphans.
- An upload can fail with `500` after its database commit succeeded but before the
  acknowledgement arrived. The file is then listed and charged. List files before
  retrying a failed upload, because a retry creates a second charged file.
  Unresolved rolled-back uploads leave uncharged quarantine bytes (at most one
  upload each) until an `Enforce` run removes them. They accumulate while
  maintenance is `ReportOnly`, failing, or held by the circuit breaker, so monitor
  the `OrphanedFile` count.

Poll the metadata endpoint with the returned ID:

```powershell
$fileId = $upload.fileId
Invoke-RestMethod -Headers $headers -Uri "$baseUrl/api/v1/files/$fileId"
```

### File access endpoints

| Method | Route | Behavior |
|---|---|---|
| `GET` | `/api/v1/files` | Lists the caller's file metadata, newest first; optionally [in pages](#paging) |
| `GET` | `/api/v1/files/usage` | Returns the caller's [storage usage](#storage-usage) |
| `GET` | `/api/v1/files/{fileId}` | Returns caller-owned metadata and current state |
| `GET` | `/api/v1/files/{fileId}/download` | Streams caller-owned `Clean` content only |
| `DELETE` | `/api/v1/files/{fileId}` | Removes stored bytes and marks metadata `Deleted` |

```powershell
Invoke-RestMethod -Headers $headers -Uri "$baseUrl/api/v1/files"

Invoke-WebRequest -Headers $headers `
    -Uri "$baseUrl/api/v1/files/$fileId/download" `
    -OutFile '.\downloaded-file.pdf'

Invoke-RestMethod -Method Delete -Headers $headers `
    -Uri "$baseUrl/api/v1/files/$fileId"
```

A non-clean download returns `409` with code `FILE_NOT_CLEAN`. Missing and
cross-owner IDs return the same `404 FILE_NOT_FOUND` response. Errors use
`application/problem+json` with a stable `code` extension.

While PostgreSQL does not answer, all these requests, registration, and login return `503` with
`DATABASE_UNAVAILABLE` and `Retry-After: 30`, and nothing can be downloaded. Uploads with the service key return the same.
Uploads with a user login return `500` with `UPLOAD_FAILED`, or `503` with `STORAGE_NOT_VERIFIED`.

#### Paging

`GET /api/v1/files` returns every file unless the request has a `limit` or `cursor`
query parameter. The body is a plain JSON array in both cases, ordered by creation
time and then by ID, newest first.

| Request | Result |
|---|---|
| neither parameter | The full list, without a cursor header |
| `limit` only | The first page, with up to `limit` files (1 to 100) |
| `cursor` only | The page after the cursor, with up to 50 files |
| both | The page after the cursor, with up to `limit` files |

When more files follow, the response has an `X-Next-Cursor` header. Send its value back
unchanged as `cursor` to get the next page. The last page has no such header.

```powershell
$cursor = $null
do {
    $uri = "$baseUrl/api/v1/files?limit=100"
    if ($cursor) { $uri += "&cursor=$([uri]::EscapeDataString($cursor))" }
    $page = Invoke-WebRequest -UseBasicParsing -Headers $headers -Uri $uri
    $page.Content | ConvertFrom-Json
    $cursor = $page.Headers['X-Next-Cursor'] | Select-Object -First 1
} while ($cursor)
```

An empty, repeated, non-numeric, or out-of-range `limit` returns `400 INVALID_LIMIT`. An
empty, repeated, or malformed `cursor` returns `400 INVALID_CURSOR`. Treat cursors as
opaque.
A cursor only marks a position in the caller's own list. It grants no access, so another
owner's cursor never exposes that owner's files.

Paging is not a snapshot. While the data does not change, every file is returned exactly
once. If it changes between pages:

- no file is returned twice, and files already in the list are not skipped;
- files accepted after the first page are normally newer than the cursor, so they are
  missing until you list again from the start;
- each file shows its state at the time of its own page. Deleted files stay in the list
  with status `Deleted` until storage maintenance removes their records.

#### Storage usage

`GET /api/v1/files/usage` returns the caller's quota numbers in bytes:

```json
{ "usedBytes": 734003200, "limitBytes": 1073741824, "availableBytes": 339738624 }
```

`usedBytes` uses the same calculation as [quota enforcement](#storage-quotas).
`availableBytes` is `0`, never negative, when an operator lowered the quota below current
usage. The response is a snapshot and reserves nothing: a concurrent upload can still use
the space first.

## C# client SDK

The [.NET client](src/FileSentry.Client/README.md) wraps the existing
service-authenticated `/api/v1/files` contract. It is available
[on nuget.org](https://www.nuget.org/packages/FileSentry.Client) as a preview, so its
interface can still change:

```powershell
dotnet add package FileSentry.Client --version 1.1.0-preview.1
```

```csharp
using FileSentry.Client;

using var client = new FileSentryClient(new FileSentryClientOptions
{
    BaseAddress = new Uri("https://filesentry.example/"),
    ApiKey = configuration["FileSentry:ApiKey"]!,
    PollingInterval = TimeSpan.FromSeconds(1),
    ScanTimeout = TimeSpan.FromMinutes(5)
});

await using Stream uploadContent = File.OpenRead("cv.pdf");
FileUpload upload = await client.UploadAsync(uploadContent, "cv.pdf", cancellationToken);
FileMetadata result = await client.WaitForScanAsync(upload.FileId, cancellationToken);

if (result.Status == FileStatus.Clean)
{
    await using Stream clean = await client.DownloadAsync(
        upload.FileId,
        cancellationToken);
    // Consume the stream while still treating its content as potentially risky.
}
```

Use the sequence `Upload -> Wait for terminal scan status -> continue only if Clean
-> Download`. `Infected`, `ScanFailed`, and `Deleted` stop polling without becoming
successful. Unknown or malformed states fail safely. Uploads are not retried
automatically, and API ProblemDetails are available through typed, credential-
redacted SDK exceptions.

`FileSentryClient` also implements `IFileSentryStorageClient`, which adds
`ListFilesPageAsync` for [paging](#paging) and `GetStorageUsageAsync` for
[storage usage](#storage-usage). `ListFilesAsync` still returns the full list, and
`IFileSentryClient` is unchanged.

Runnable project-reference examples for a console consumer and a streaming ASP.NET
Core backend are documented in [examples/README.md](examples/README.md).

## Audit, correlation, and rate limiting

- Every request receives an `X-Correlation-ID`. A valid caller value is reused;
  otherwise the API generates one and returns it in the response.
- Upload correlation is persisted so background scan events remain connected after
  restarts.
- PostgreSQL audit events cover accepted uploads, scan start/outcomes, malware
  detection, failed scans, downloads, deletes, removals by storage maintenance, and storage
  that an operator accepted.
- Audit fields are strictly controlled and contain no bytes, passwords, JWTs,
  arbitrary client objects, or raw malware.
- Authentication defaults to 10 attempts per 60-second fixed window per client
  IP address (IPv6: per /64).
- Upload defaults to 10 attempts per 60-second fixed window per authenticated user.
- A rejected request returns `429` ProblemDetails with `AUTH_RATE_LIMITED` or
  `UPLOAD_RATE_LIMITED`. Concurrent uploads are limited separately; see
  [Storage capacity](#storage-capacity).

These are in-process rate limiters suitable for this single-instance MVP, not a
distributed quota system.

## Tests and local verification

```powershell
dotnet restore FileSentry.slnx
dotnet build FileSentry.slnx --configuration Release
dotnet test FileSentry.slnx --configuration Release
dotnet format FileSentry.slnx --verify-no-changes
docker compose --env-file deploy/.env -f deploy/docker-compose.yml config --quiet
docker compose --env-file deploy/.env -f deploy/docker-compose.yml run --rm migrate
dotnet package list --project FileSentry.slnx --vulnerable --include-transitive `
    --source https://api.nuget.org/v3/index.json --format json > nuget-audit.json
python3 -I .github/scripts/check-nuget-vulnerabilities.py nuget-audit.json FileSentry.slnx
```

`dotnet package list --vulnerable` exits successfully even when it reports
advisories; the script is the fail-closed gate CI uses.

Unit tests cover deterministic validation and protocol behavior. Integration tests
use Testcontainers with real PostgreSQL and, for real scanner paths, ClamAV. The
EICAR test value is assembled inside tests rather than committed as a standalone
sample.

`scripts/test-stack-failures.sh` breaks a complete stack in a disposable Compose project while files are uploaded,
scanned, and released: a full disk, for the storage and for the temporary files of ClamAV,
PostgreSQL and ClamAV stopped for longer than all retries, a reload of the
signatures, a full scan backlog, an API that is killed, read-only clean storage, and a collector that is stopped, slow,
or answers garbage. After each failure it downloads every accepted file and compares the SHA-256, checks that nothing
else can be downloaded, and requires that storage maintenance reports nothing unexplained and that the metrics showed
the failure and its end. It starts with a proof that these checks notice a problem. The script needs Bash, Docker,
curl, jq, and Python 3, and takes about 25 minutes. It accepts the names of single scenarios.

## Continuous integration

All workflows start from `permissions: {}` and grant each job only what it needs.
Every action is pinned to a full commit SHA, scanner and test images are pinned by
digest, checkouts do not persist credentials, and every job has a timeout. The
PostgreSQL and ClamAV versions are set only in `deploy/docker-compose.yml`; CI reads
them from there, so it tests the exact images that Compose deploys. No
workflow uses `pull_request_target` or repository secrets.

| Workflow | What it enforces |
|---|---|
| `ci.yml` | Exact SDK from `global.json` (also checked against the Dockerfile), restore, Compose validation, Release build, API image build, the complete Testcontainers suite on the pre-pulled Compose images (an image without an exact tag and digest fails), client pack, and formatting. The job `Clean install` follows the documented installation on an empty Compose project, with a real scan. All of this also runs every week, because the tests check the current signatures of ClamAV. A new type rule of ClamAV can make them fail without a change in this repository. Pull requests then wait until the Compose file is updated. A separate job fails on any vulnerable direct or transitive NuGet package, any audit problem, a non-nuget.org audit source, or a missing solution project. |
| `security.yml` | Gitleaks over full history including merge diffs (any finding fails, and a scan that covers no commits fails); Trivy configuration scan (any misconfiguration fails, and the Dockerfile must be covered); Trivy API-image scan (fixable HIGH/CRITICAL vulnerabilities or any embedded secret fails, and OS and application dependency coverage is required). Runs weekly as well. |
| `codeql.yml` | CodeQL C# `security-extended` analysis built with the pinned SDK, on pushes, pull requests, and weekly. |
| `release-candidate.yml` | A dry run of the container release for pull requests that change the release files: tests of the release scripts, one image build, scan, SBOM, and a publication to a local registry. The owner can also start it by hand to publish a release candidate. |
| `release.yml` | Runs only for `v*` tags. Promotes the verified candidate of the tagged commit and creates a draft release. See [Releasing](docs/releasing.md). |
| `upgrade.yml` | Installs v1.0.0 and, in a second job, v1.1.0, follows `docs/upgrading.md`, checks the data, and rolls back. A third job restores a backup of the current version, following `docs/backup-restore.md`, and a fourth one starts it with wrong, moved, and lost volumes. Runs weekly, on demand, and when related files change. |
| `monitoring.yml` | Starts the optional monitoring example with a real stack, and checks that the metrics arrive, that the alerts fire, and that Prometheus cannot be changed from the host. Runs weekly, on demand, and when related files change. |
| `benchmark.yml` | Compares the resource use with v1.1.0 in a short run, tests the low-resource profile, and checks that the script for large installations still works. Runs weekly and on demand, and blocks nothing. See [docs/performance.md](docs/performance.md). |
| `stack-failures.yml` | Breaks a complete stack with `scripts/test-stack-failures.sh`, once with the default deployment and once with the low-resource profile. Runs weekly and on demand, never for pull requests. A release needs it. |
| `nuget-preview.yml` | Tests the client package and publishes a preview after the owner approves. See [docs/releasing-client.md](docs/releasing-client.md). |

Dependabot (`.github/dependabot.yml`) proposes weekly updates for NuGet, the .NET SDK,
GitHub Actions, the Dockerfile base images, and the Compose images. PostgreSQL major
upgrades are excluded because they need a data migration. For ClamAV, Dependabot only
refreshes the digest of the pinned tag, because it cannot order `_base` tags; new ClamAV
versions, and the scanner images in `security.yml`, are updated manually.

CodeQL alerts are reported to code scanning but do not fail the workflow. A `main`
ruleset requires pull requests, six checks on an up-to-date branch (all jobs of the first
three workflows except `Clean install`), resolved conversations, and code-scanning results
without high or higher security alerts, and blocks force pushes and deletion.

## Limitations and residual risk

A ClamAV `Clean` response means the configured signatures and heuristics did not
identify the content at scan time. It is not proof that a file is harmless. Zero-day
malware, parser vulnerabilities, malicious document behavior, and social-engineering
content can remain undetected.

Additional MVP limitations:

- local named-volume storage and the in-process worker target one Compose host;
- ClamAV TCP has no transport security and is safe here only because it has no host
  port mapping and remains on the private Compose network;
- there is no content disarm, sandbox execution, document preview,
  automatic repair of missing or misplaced bytes, public sharing, admin UI/API, or
  multi-engine scanning;
- storage maintenance bounds its memory and the time of a run, but not the time of a complete check: a
  very large table or directory needs several runs, and a restart begins the check again;
- there is no distributed rate limiter, message broker, cloud storage, or
  horizontally scaled worker coordination;
- production deployment must provide TLS, strong external secrets, backups,
  restricted operating-system permissions, monitoring, and chosen retention periods. See
  the [deployment guide](docs/deployment.md) and the
  [backup and restore guide](docs/backup-restore.md).

Future enhancements are tracked in [the project plan](docs/PROJECT_PLAN.md). A
repeatable manual walkthrough is in [the demo guide](docs/demo.md).

## License

FileSentry is available under the [MIT License](LICENSE).
