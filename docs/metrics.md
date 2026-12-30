# Metrics

This document is the contract for all metrics of the API. It says which metrics exist, what they mean, and what must never
be exported.

> **Status:** new in v1.2.0. All metrics in this document exist. From that release on, the rules in
> [Changes after v1.2.0](#changes-after-v120) apply.

- Metrics are **off by default**. They are sent only if the operator sets an OTLP endpoint. There is no `/metrics` endpoint.
- Metrics are for people and alerts. FileSentry never makes a decision about a file from a metric.
- Logs and traces are not exported.

## Rules

**Never exported, neither as a value, nor an attribute, nor a resource attribute:** file names, media types from clients,
file, owner, user, or service IDs, email addresses, IP addresses, host names, storage paths, correlation IDs, hashes, virus
names, tokens, keys, connection strings, SQL text, and exception messages.

**Allow-list.** One place in the code names every exported instrument and its allowed attributes. Everything else is
dropped, also when a library adds a new metric or attribute later. The name and version of the library and the fixed
description of a metric are sent with it. A test receiver checks the bytes that are really sent.

**Attributes** have only values from fixed lists in our code. A value that is not in the list becomes `other`. The column "Series" is the
number that the lists below allow. Histograms count as one series here; each has a fixed set of buckets.

**No exemplars.** They are always off in code, because they can carry attributes that the allow-list removed. Environment
variables such as `OTEL_METRICS_EXEMPLAR_FILTER` and `OTEL_RESOURCE_ATTRIBUTES` must not turn them on or add attributes.

**Resource attributes** are only `service.name` (`filesentry-api`), `service.version`, and the three `telemetry.sdk.*`
values. There is no host name and no instance ID, because only one API process runs per installation.
The SDK adds a fixed schema URL, such as `https://opentelemetry.io/schemas/1.45.0`.

**Missing is not zero.** A value that could not be measured is not reported. The last good value is never repeated as if it
were new.

**Reading a metric never waits.** It runs no query, reads no disk, and calls no other service. Slow values are measured in
the background and kept in memory.

## Names

Own metrics belong to the meter `FileSentry.Api` and follow the
[OpenTelemetry naming rules](https://opentelemetry.io/docs/specs/semconv/general/naming/): lower case, dots between
parts, and base units (`s`, `By`). Own attributes start with `filesentry.`, except `error.type`, which is a standard name.

Prometheus changes names when it receives them. For example, `filesentry.upload.duration` becomes
`filesentry_upload_duration_seconds`. The optional [monitoring guide](monitoring.md) has alert rules for these metrics.

## Uploads and storage space

Issue [#75](https://github.com/keremy321/FileSentry/issues/75). The backlog limit of
[#85](https://github.com/keremy321/FileSentry/issues/85) appears here as an outcome.

| Metric | Type, unit | Attributes | Series | Question it answers |
|---|---|---|---|---|
| `filesentry.uploads` | Counter, `{upload}` | `filesentry.upload.outcome` | 20 | Are uploads accepted, and if not, why? |
| `filesentry.upload.duration` | Histogram, `s` | - | 1 | How long does an accepted upload take? |
| `filesentry.upload.step.duration` | Histogram, `s` | `filesentry.upload.step` | 4 | Which step is slow? |
| `filesentry.upload.size` | Histogram, `By` | - | 1 | How large are accepted files? |
| `filesentry.upload.active` | UpDownCounter, `{upload}` | - | 1 | How many uploads run now? |
| `filesentry.storage.free` | Gauge, `By` | `filesentry.storage.area` | 3 | How much disk space is left? |
| `filesentry.storage.reserved` | Gauge, `By` | `filesentry.storage.area` | 3 | How much of it is reserved for running work? |
| `filesentry.storage.free.minimum` | Gauge, `By` | - | 1 | How much space must always stay free? |
| `filesentry.storage.readable` | Gauge, `{state}` | `filesentry.storage.area` | 3 | Can the free space be measured (`1`) or not (`0`)? |

- `filesentry.upload.outcome`:
  - `accepted`; `canceled` (the client went away, or the API stopped, before the upload ended); `commit_unknown` (it is not
    known whether the database stored the upload; the client gets `UPLOAD_FAILED`); `other` (for example a response
    without an error code);
  - the error code of the response in lower case: `invalid_multipart`, `file_required`, `multiple_files`, `empty_file`,
    `file_too_large`, `unsupported_extension`, `invalid_docx`, `invalid_file_signature`, `file_type_mismatch`,
    `upload_timeout`, `upload_concurrency_limited`, `upload_rate_limited`, `storage_quota_exceeded`,
    `storage_capacity_exceeded`, `scan_backlog_full`, `storage_not_verified`, and `upload_failed` for unexpected errors.
  - a client that stops sending without closing the connection gets the answer `INVALID_MULTIPART` after a few seconds and
    counts as `invalid_multipart`, not as `canceled`;
- `filesentry.upload.step`:
  - `receive`: reading the body into the temp file;
  - `validate`: checking the file format;
  - `store`: writing, checking, and flushing the file in quarantine, wherever this happens in the code;
  - `commit`: the database transaction without the time of `store`.
- Only accepted uploads have a duration, a size, and steps, so the steps can be compared with
  `filesentry.upload.duration`. That starts after authentication and ends with the response. The rest belongs to no step:
  the checks before the body, which read the database and the free space, the cleanup, and sending the response.
- `filesentry.storage.area`: `temp`, `quarantine`, `clean`. Areas on the same disk report the same free space, so do not add
  them up. The reserved space can be added up.
- The free space is measured in the background every 30 seconds. `filesentry.storage.free` is missing if the last measurement
  failed or is older than two minutes. `filesentry.storage.readable` is `0` in both cases, and missing only before the first
  measurement. Uploads do not use these values. They measure the free space themselves.
  The areas are measured one after the other, so a disk that hangs makes the areas after it unreadable too.
- Uploads are rejected somewhat above `filesentry.storage.free.minimum`, because running work, the new upload, and one
  promotion must fit as well. The outcome `storage_capacity_exceeded` shows the real rejections.
- Each upload request that passed authentication counts exactly once, also if it is rejected before its body is read.
- Uploads with the service key are **not** counted here while PostgreSQL does not answer, because the key cannot be checked. They get
  `503 DATABASE_UNAVAILABLE`. `http.server.request.duration` shows them, with the method `POST`, the route `api/v1/files`, and the status
  code `503`. Uploads that are rejected because of the backlog or the storage identity have the same status code there, but they are
  also counted here.

## Scanning and workers

Issue [#76](https://github.com/keremy321/FileSentry/issues/76), with the waiting state of
[#86](https://github.com/keremy321/FileSentry/issues/86).

| Metric | Type, unit | Attributes | Series | Question it answers |
|---|---|---|---|---|
| `filesentry.scan.attempts` | Counter, `{attempt}` | `filesentry.scan.outcome`, `error.type` | 12 | Do scans work, and why do they fail? |
| `filesentry.scan.retries` | Counter, `{retry}` | - | 1 | How often must a scan be repeated? |
| `filesentry.scan.files` | Counter, `{file}` | `filesentry.file.status` | 3 | How many files got a final result? |
| `filesentry.scan.step.duration` | Histogram, `s` | `filesentry.scan.step` | 4 | Which step is slow? |
| `filesentry.scan.time_to_result` | Histogram, `s` | - | 1 | How long do users wait for a result? |
| `filesentry.promotion.deferrals` | Counter, `{deferral}` | `filesentry.promotion.reason` | 7 | Why do clean files wait? |
| `filesentry.scan.space.shortages` | Counter, `{shortage}` | `filesentry.scan.shortage` | 2 | Does ClamAV have enough space for its temporary files? |
| `filesentry.scanner.available` | Gauge, `{state}` | - | 1 | Does ClamAV work for the worker (`1`), or do files wait for it (`0`)? |
| `filesentry.clamav.self_test` | Gauge, `{state}` | - | 1 | Did ClamAV pass its self-test (`1`), or did it give a wrong answer (`0`)? |
| `filesentry.worker.stalled` | Gauge, `{state}` | `filesentry.worker` | 2 | Is a worker stuck (`1`)? |
| `filesentry.worker.progress.age` | Gauge, `s` | `filesentry.worker` | 2 | When did a worker last make progress? |

- `filesentry.scan.outcome`: `clean`, `infected`, `failed`. Only `failed` has an `error.type`: `timeout`,
  `scanner_unavailable`, `malformed_response`, `scanner_error`, `scanner_size_limit`, `file_missing`, `storage_error`,
  `worker_interrupted`, `unknown`, or `other`.
- An attempt counts once, when it is finalized. If a clean file cannot be promoted and the attempt fails, it counts as
  `failed` with `storage_error` or `file_missing`. A deferred promotion counts only when it ends. A scan that could not reach
  ClamAV and was given back is no attempt, and neither is one whose file was deleted in the meantime.
- All results count directly after the database has stored them. If the worker loses its connection between the scan and that
  moment, nothing counts yet. The recovery finishes the scan if the answer of ClamAV was already stored. Otherwise the attempt
  counts as `worker_interrupted`, and the file is scanned again. If the connection is lost during the last commit, or the
  process stops then, a stored result can be missing here. No result counts twice.
- `filesentry.scan.retries` counts each failed attempt for which another one is planned.
- `filesentry.file.status` here: `clean`, `infected`, `scan_failed`. A file counts once, when its final result is stored. A
  failed scan is final only if no other attempt is planned. `filesentry.scan.time_to_result` follows the same rule. It starts
  when the complete body was received and its format was checked, and includes all waiting and retries. A file whose planned
  attempt is dropped at a start, because `ScannerWorker:MaximumAttempts` was lowered, is missing in both.
- `filesentry.scan.step`:
  - `claim`: the transaction that takes the next file;
  - `scan`: opening the file, sending it to ClamAV, and its answers, also if the scan fails;
  - `copy`: the promotion of a file that became clean: copying, flushing, and checking it, and removing the original;
  - `finalize`: storing the result without the time of `copy`. If the recovery finishes a stored result, only the part of the
    recovery.
- `filesentry.promotion.reason`: why a clean file waits. One waiting file counts again at every try.
  - `low_space`: the free space is too low or unknown, or the disk or its quota is full;
  - `not_writable`: storage is read-only, permission is missing, or the original cannot be removed;
  - `flush_failed`: a flush to disk failed, now or at an earlier try;
  - `unreadable`: a stored file or a storage area cannot be read, or the disk reports an I/O error;
  - `locked`: another worker or process uses the file, or it cannot be locked;
  - `storage_not_verified`: a volume or the database changed while the file was promoted, see
    [Storage identity](architecture.md#storage-identity). Before that, the worker starts no promotion, so
    a lasting problem does not count again and again;
  - `other`: any other reason.
- `filesentry.scan.shortage`, new in v1.2.4: what a shortage of
  [space for the temporary files of ClamAV](deployment.md#space-for-the-temporary-files-of-clamav) caused. Space that cannot be
  measured counts like a shortage.
  - `waiting`: files waited, and no scan started. It counts at every look of the worker, normally every 10 seconds, until there
    is enough space again. Nothing counts if no file waits;
  - `during_scan`: a scan failed, and the space was too low while ClamAV worked, or was not measured often enough. The attempt also
    counts in `filesentry.scan.attempts` as `failed`, normally with `scanner_error`, or for example with `scanner_unavailable` if the
    connection was lost.
- `filesentry.scanner.available` is the result of the last check by the worker. An answer directly after a scan counts as a
  check. The worker also checks while it is idle, at least once a minute. The value is missing before the first check, if
  the last check is older than two minutes, or if the scanner is disabled. It is also missing during a single step of more than
  two minutes, for example a very slow scan: ClamAV has then answered nothing for that time, so neither `1` nor `0` would be
  known. An alert should therefore look for `0` and not for a missing value. A stuck scanner has its own metric. The value is also `0`
  while ClamAV answers but does not pass its [self-test](architecture.md#self-test-of-clamav).
- `filesentry.clamav.self_test` stays `0` after a wrong answer until a test passes. The value is missing before the first test, while ClamAV
  does not answer, or if the last pass is older than 10 minutes. The worker tests every 5 minutes while it is idle, so the value stays `1` in between, also
  if one test gets no answer. Without uploads, it can take up to 5 minutes until wrong settings show. So `0` always means a wrong setting or missing signatures, and never an outage. A test
  without enough disk space for ClamAV does not change the value. `filesentry.scan.space.shortages` shows that.
- `filesentry.worker`: `scanner`, `maintenance`. A disabled worker has no series.

### When a worker is stuck

A worker reports progress before each step and before each planned wait. `filesentry.worker.progress.age` is the time since then.
It is `0` during a planned wait, whatever the worker waits for: the next look for files, a planned retry, ClamAV, the pause after an
error, or the next maintenance run. If the worker does not continue after the wait, the age counts from the planned end. So an
idle worker never looks stuck, and a worker that hangs is visible in the next export, because its age grows.

`filesentry.worker.stalled` is `1` if the age is above the longest time that a healthy worker can need for one step:

| Worker | Steps | Limit | Default |
|---|---|---|---|
| `scanner` | Looking for work, claiming a file, its scan, storing its result, its promotion, and each file of the recovery | `ClamAV:ScanTimeoutSeconds` + `ClamAV:TimeoutSeconds` + 5 minutes | 5 minutes and 35 seconds |
| `maintenance` | A complete run | `StorageMaintenance:MaximumRunMinutes` + 30 minutes | 60 minutes |

- The 5 minutes are for work without a time limit of its own: several database commands, each of which may take 30 seconds, and
  copying and flushing one file of at most 10 MiB on a slow disk. A longer `Command Timeout` in the connection string is not
  taken into account.
- The 30 minutes are for the last step of a run, because a run checks its time limit only between two steps.
- An age above `0` alone is normal, because work takes time. Use `filesentry.worker.stalled` for alerts.
- A worker whose work fails, for example because the database does not answer, is not stuck. The scanner tries again
  every second, and maintenance at its next run. The metrics of the database, readiness, and the logs show such problems.
- Also without metrics, the API checks this once a minute and logs `The background worker ... has made no progress`, at most two
  minutes after the limit and then every 10 minutes for each worker. Nothing is restarted, and `/health/live` and `/health/ready`
  do not change.

## Storage maintenance

Issue [#77](https://github.com/keremy321/FileSentry/issues/77), and
[#81](https://github.com/keremy321/FileSentry/issues/81) for incomplete runs.

| Metric | Type, unit | Attributes | Series | Question it answers |
|---|---|---|---|---|
| `filesentry.maintenance.runs` | Counter, `{run}` | `filesentry.maintenance.mode`, `filesentry.maintenance.outcome` | 8 | Does maintenance run? |
| `filesentry.maintenance.duration` | Histogram, `s` | `filesentry.maintenance.outcome` | 4 | How long does a run take? |
| `filesentry.maintenance.findings` | Gauge, `{finding}` | `filesentry.maintenance.finding` | 20 | What did the last run find? |
| `filesentry.maintenance.resolved` | Counter, `{finding}` | `filesentry.maintenance.finding` | 6 | What did maintenance remove? |
| `filesentry.maintenance.last_complete` | Gauge, `s` | - | 1 | When did the last complete check end (Unix time)? |

- `filesentry.maintenance.mode`: `report_only`, `enforce`.
- `filesentry.maintenance.outcome`:
  - `complete`: every storage area and every retained record was checked, in this run or in several runs that continued
    each other. Then only the last of them is `complete`. This also applies if the circuit breaker
    prevented removals, which the finding `circuit_open` shows, or if a cleanup reached a limit and left expired items for a
    later run;
  - `incomplete`: a part was not checked in this run, because
    - the time limit was reached (`StorageMaintenance:MaximumRunMinutes`). The next run continues;
    - a storage area could not be trusted, or .NET file locking is disabled;
    - the cleanup of failed scans could not continue, because its position did not advance. The log then says so;
    - or the API stopped;
  - `skipped`: another run holds the lock, or the storage could not be verified;
  - `failed`: an unexpected error ended the run.
- `filesentry.maintenance.finding`: `unverifiable_root`, `unexpected_entry`, `unverifiable_entry`, `future_timestamp`,
  `recent_entry`, `in_flight_entry`, `record_busy`, `circuit_open`, `expired_temp_file`, `orphaned_file`,
  `deleted_record_file`, `missing_bytes`, `size_mismatch`, `duplicate_copy`, `misplaced_copy`, `unpromoted_copy`,
  `expired_failed_scan`, `expired_deleted_record`, `content_mismatch`, `interrupted_promotion`.
- `filesentry.maintenance.resolved` can only have `expired_temp_file`, `orphaned_file`, `deleted_record_file`,
  `expired_failed_scan`, `expired_deleted_record`, and `interrupted_promotion`. It also counts what a run removed before it
  failed or was stopped. Each removal counts once, also if a check needs several runs.
- `filesentry.maintenance.findings` has the numbers of the last run that ended as `complete` or `incomplete`, equal to its
  log line. After a complete run every type has a value, also `0`. After an incomplete run only the types above `0` have
  one, because `0` would not be certain. A run that stopped with the API does not change this metric.
- If a check needs several runs, `findings` has the sum of all its runs so far, and the zeros and `last_complete` appear
  with the last one. `duration` is the time of one run. The first run of a new check starts from nothing, so on
  such an installation a finding of the last check can disappear until the new check finds it again. After an error or
  a restart, or if an area could not be trusted, a new check starts.
- Some numbers have limits, also after a complete run:
  - If a cleanup reached a limit, at least one `expired_*` finding is above `0`.
  - `expired_temp_file` counts all expired temp files, because every file is listed. A run looks at up to 10,000 of them
    more closely, so other findings about the rest can be missing.
  - `expired_failed_scan` and `expired_deleted_record` can be lower than the real number, because these cleanups stop at
    `MaximumActionsPerPass`.
  - `content_mismatch` covers only files whose content maintenance read.
  - Records with the status `Scanning` or `Infected` belong to the scanner and are not checked here.

## Backlog, stored bytes, and signatures

Issue [#78](https://github.com/keremy321/FileSentry/issues/78). A background task measures these values.

| Metric | Type, unit | Attributes | Series | Question it answers |
|---|---|---|---|---|
| `filesentry.files` | Gauge, `{file}` | `filesentry.file.status` | 6 | How many files are in each state? |
| `filesentry.backlog.files` | Gauge, `{file}` | - | 1 | How many files wait for a result? |
| `filesentry.backlog.limit` | Gauge, `{file}` | - | 1 | At which backlog are uploads rejected? |
| `filesentry.backlog.oldest.age` | Gauge, `s` | - | 1 | How long has the oldest one waited since its upload? `0` if none waits |
| `filesentry.storage.used` | Gauge, `By` | - | 1 | How many bytes are charged to all owners? |
| `filesentry.signatures.age` | Gauge, `s` | - | 1 | How old are the virus signatures? |
| `filesentry.signatures.version` | Gauge, `{version}` | - | 1 | Which daily signature version is loaded? |
| `filesentry.sample.age` | Gauge, `s` | `filesentry.sample` | 3 | Are the values above still measured? |

- `filesentry.file.status`: `pending_scan`, `scanning`, `clean`, `infected`, `scan_failed`, `deleted`.
- `filesentry.backlog.files` is the number that #85 limits: files that are `pending_scan` or `scanning`, and `scan_failed`
  files for which another attempt is planned. Counting stops at 100,001, which is only possible without a limit. The age of the
  oldest file is then missing.
- `filesentry.backlog.limit` is missing if the limit is off.
- `filesentry.sample` names a measurement:

  | Value | Metrics | Measured |
  |---|---|---|
  | `backlog` | `filesentry.backlog.files`, `filesentry.backlog.oldest.age` | Every minute |
  | `totals` | `filesentry.files`, `filesentry.storage.used` | Every 10 minutes, because it reads an index entry of every file |
  | `signatures` | `filesentry.signatures.*` | Every hour, and every minute while ClamAV does not answer |

- `filesentry.sample.age` is the time since the last successful measurement. If one fails, its values disappear, and only the
  age keeps growing. Before the first success, the age counts from the start of the API. An alert should allow at least twice
  the time in the table.
- PostgreSQL stops a query of these measurements after 5 seconds. On a very large installation or a slow disk, `totals` can
  therefore be missing. Its next try is 10 minutes later.
- **Several API processes** measure the same database and the same ClamAV, so all of them report the same values. Do not add
  them up. Use the highest value, for example `max` in Prometheus, and the lowest one for `filesentry.sample.age`. The
  API exports no instance ID, so the collector must give each process an own label.
- An unknown version or date of the signatures is missing, never `0`. The date has no time zone, and the API reads it as UTC.
  That is right for the official ClamAV image, unless `TZ` is changed there. A date more than 14 hours in the future counts as
  unknown.

## Metrics of the platform

Issue [#72](https://github.com/keremy321/FileSentry/issues/72). These come from .NET, ASP.NET Core, and Npgsql. Only the
listed attributes are kept.

| Metric | Type, unit | Kept attributes | Question it answers |
|---|---|---|---|
| `http.server.request.duration` | Histogram, `s` | `http.request.method`, `http.route`, `http.response.status_code` | Which operations are slow or fail? |
| `http.server.active_requests` | UpDownCounter, `{request}` | `http.request.method` | How much runs now? |
| `aspnetcore.rate_limiting.requests` | Counter, `{request}` | `aspnetcore.rate_limiting.policy`, `aspnetcore.rate_limiting.result` | Do clients hit the rate limits? |
| `kestrel.active_connections` | UpDownCounter, `{connection}` | - | How many clients are connected? |
| `dotnet.process.memory.working_set` | UpDownCounter, `By` | - | How much memory does the API use? |
| `dotnet.process.cpu.time` | Counter, `s` | `cpu.mode` | How much CPU time does it use? |
| `dotnet.gc.collections` | Counter, `{collection}` | `gc.heap.generation` | Is the memory under pressure? |
| `dotnet.thread_pool.queue.length` | UpDownCounter, `{work_item}` | - | Is the process overloaded? |
| `db.client.operation.duration` | Histogram, `s` | - | Is the database slow? |
| `db.client.operation.failed` | Counter, `{command}` | - | Do database commands fail? |
| `db.client.connection.count` | UpDownCounter, `{connection}` | `db.client.connection.state` | Are connections used up? |
| `db.client.connection.max` | UpDownCounter, `{connection}` | - | How many are allowed? |
| `db.client.connection.npgsql.timeouts` | Counter, `{timeout}` | - | Did requests wait too long for a connection? |

- `http.route` is the template from our code, such as `api/v1/files/{fileId:guid}`, never the real path. Requests without a
  known route have no such attribute. ASP.NET Core reports unknown methods as `_OTHER`.
- The other values are fixed too: the names of our rate limit policies, HTTP status codes, and constants of .NET, ASP.NET Core,
  and Npgsql, such as `gen0`, `idle`, or `acquired`.
- Npgsql adds the database host, port, and pool name. They are removed, and the pool also gets a fixed name, because its
  default name is the connection string without the password.
- The limit is 500 series for `http.server.request.duration` and 50 for every other metric. If a metric ever reaches its
  limit, OpenTelemetry adds the rest to one series with the attribute `otel.metric.overflow`, which is allowed. The other
  metrics in this table need fewer than 40 series together.

## Changes after v1.2.0

- Dashboards and alerts may rely on the names, units, attributes, and values in this document.
- New metrics and new values of an attribute can come with any minor version. Alerts should not depend on a complete list.
- Renaming or removing a metric or attribute, or changing its meaning or unit, is announced in the release notes one minor
  version before. Until then, both exist if that is possible.
- An exception is a metric that turns out to leak data. It is removed at once.
- Platform metrics can change with .NET or Npgsql. The release notes name such changes.
- A change to a metric and to this document belongs in the same pull request.
