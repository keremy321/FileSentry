# Metrics

This document is the contract for all metrics of the API. It says which metrics exist, what they mean, and what must never
be exported.

> **Status:** planned for v1.2.0. A metric exists once the issue in its table is done. Until v1.2.0 is released, names can
> still change.

- Metrics are **off by default**. They are sent only if the operator sets an OTLP endpoint. There is no `/metrics` endpoint.
- Metrics are for people and alerts. FileSentry never makes a decision about a file from a metric.
- Logs and traces are not exported.

## Rules

**Never exported, neither as a value, nor an attribute, nor a resource attribute:** file names, media types from clients,
file, owner, user, or service IDs, email addresses, IP addresses, host names, storage paths, correlation IDs, hashes, virus
names, tokens, keys, connection strings, SQL text, and exception messages.

**Allow-list.** One place in the code names every exported instrument and its allowed attributes. Everything else is
dropped, also when a library adds a new metric or attribute later. A test receiver checks the bytes that are really sent.

**Attributes** have only values from fixed lists in our code. A value that is not in the list becomes `other`. So the number
of time series has the fixed limits in the tables below. Histograms count as one series here; each has a fixed set of
buckets.

**Resource attributes** are only `service.name` (`filesentry-api`), `service.version`, and the three `telemetry.sdk.*`
values. There is no host name and no instance ID, because only one API process runs per installation.

**Missing is not zero.** A value that could not be measured is not reported. The last good value is never repeated as if it
were new.

**Reading a metric never waits.** It runs no query, reads no disk, and calls no other service. Slow values are measured in
the background and kept in memory.

## Names

Own metrics belong to the meter `FileSentry.Api` and follow the
[OpenTelemetry naming rules](https://opentelemetry.io/docs/specs/semconv/general/naming/): lower case, dots between
parts, and base units (`s`, `By`). Own attributes start with `filesentry.`, except `error.type`, which is a standard name.

Prometheus changes names when it receives them. For example, `filesentry.upload.duration` becomes
`filesentry_upload_duration_seconds`.

## Uploads and storage space

Issue [#75](https://github.com/keremy321/FileSentry/issues/75). The backlog limit of
[#85](https://github.com/keremy321/FileSentry/issues/85) appears here as an outcome.

| Metric | Type, unit | Attributes | Series | Question it answers |
|---|---|---|---|---|
| `filesentry.uploads` | Counter, `{upload}` | `filesentry.upload.outcome` | 25 | Are uploads accepted, and if not, why? |
| `filesentry.upload.duration` | Histogram, `s` | - | 1 | How long does an accepted upload take? |
| `filesentry.upload.step.duration` | Histogram, `s` | `filesentry.upload.step` | 4 | Which step is slow? |
| `filesentry.upload.size` | Histogram, `By` | - | 1 | How large are accepted files? |
| `filesentry.upload.active` | UpDownCounter, `{upload}` | - | 1 | How many uploads run now? |
| `filesentry.storage.free` | Gauge, `By` | `filesentry.storage.area` | 3 | How much disk space is left? |
| `filesentry.storage.reserved` | Gauge, `By` | `filesentry.storage.area` | 3 | How much of it is reserved for running work? |
| `filesentry.storage.free.minimum` | Gauge, `By` | - | 1 | At which value are uploads rejected? |
| `filesentry.storage.readable` | Gauge, `1` | `filesentry.storage.area` | 3 | Can the free space be measured (`1`) or not (`0`)? |

- `filesentry.upload.outcome`: `accepted`, `canceled` (the client went away), `commit_unknown` (it is not known whether the
  database stored the upload), `other`, or the stable error code of the response in lower case, for example
  `storage_quota_exceeded`. An unexpected error is `upload_failed`.
- `filesentry.upload.step`: `receive`, `validate`, `store` (write, hash check, and flush), `commit`.
- `filesentry.storage.area`: `temp`, `quarantine`, `clean`.
- Each upload request that passed authentication counts exactly once, also if it is rejected before its body is read.

## Scanning and workers

Issue [#76](https://github.com/keremy321/FileSentry/issues/76), with the waiting state of
[#86](https://github.com/keremy321/FileSentry/issues/86).

| Metric | Type, unit | Attributes | Series | Question it answers |
|---|---|---|---|---|
| `filesentry.scan.attempts` | Counter, `{attempt}` | `filesentry.scan.outcome`, `error.type` | 12 | Do scans work, and why do they fail? |
| `filesentry.scan.files` | Counter, `{file}` | `filesentry.file.status` | 3 | How many files got a final result? |
| `filesentry.scan.step.duration` | Histogram, `s` | `filesentry.scan.step` | 4 | Which step is slow? |
| `filesentry.scan.time_to_result` | Histogram, `s` | - | 1 | How long do users wait for a result? |
| `filesentry.promotion.deferrals` | Counter, `{deferral}` | `filesentry.promotion.reason` | 6 | Why do clean files wait? |
| `filesentry.scanner.available` | Gauge, `1` | - | 1 | Does ClamAV answer the worker (`1`), or do files wait for it (`0`)? |
| `filesentry.worker.stalled` | Gauge, `1` | `filesentry.worker` | 2 | Is a worker stuck (`1`)? |
| `filesentry.worker.progress.age` | Gauge, `s` | `filesentry.worker` | 2 | When did a worker last make progress? |

- `filesentry.scan.outcome`: `clean`, `infected`, `failed`. Only `failed` has an `error.type`, with the scan failure code in
  lower case with underscores, for example `scanner_unavailable`.
- `filesentry.file.status` here: `clean`, `infected`, `scan_failed`. A file counts once, when its result is stored.
- `filesentry.scan.step`: `claim`, `scan`, `copy`, `finalize`.
- `filesentry.promotion.reason`: `low_space`, `not_writable`, `flush_failed`, `unreadable`, `locked`, `other`. One waiting file
  counts again at every try.
- `filesentry.worker`: `scanner`, `maintenance`. A worker that is idle, waits for ClamAV, or waits for its next run makes
  progress. A disabled worker has no series.

## Storage maintenance

Issue [#77](https://github.com/keremy321/FileSentry/issues/77), and
[#81](https://github.com/keremy321/FileSentry/issues/81) for incomplete runs.

| Metric | Type, unit | Attributes | Series | Question it answers |
|---|---|---|---|---|
| `filesentry.maintenance.runs` | Counter, `{run}` | `filesentry.maintenance.mode`, `filesentry.maintenance.outcome` | 8 | Does maintenance run? |
| `filesentry.maintenance.duration` | Histogram, `s` | `filesentry.maintenance.outcome` | 4 | How long does a run take? |
| `filesentry.maintenance.findings` | Gauge, `{finding}` | `filesentry.maintenance.finding` | 20 | What did the last complete check find? |
| `filesentry.maintenance.resolved` | Counter, `{finding}` | `filesentry.maintenance.finding` | 6 | What did maintenance remove? |
| `filesentry.maintenance.last_complete` | Gauge, `s` | - | 1 | When did the last complete check end (Unix time)? |

- `filesentry.maintenance.mode`: `report_only`, `enforce`.
- `filesentry.maintenance.outcome`: `complete`, `incomplete` (stopped at its time limit), `skipped` (another run holds the
  lock, or storage cannot be trusted), `failed`.
- `filesentry.maintenance.finding`: the finding types of the report in lower case with underscores, for example
  `orphaned_file`. After a complete check every type has a value, also `0`. Before the first complete check there is none.

## Backlog, stored bytes, and signatures

Issue [#78](https://github.com/keremy321/FileSentry/issues/78). A background task measures these values.

| Metric | Type, unit | Attributes | Series | Question it answers |
|---|---|---|---|---|
| `filesentry.files` | Gauge, `{file}` | `filesentry.file.status` | 6 | How many files are in each state? |
| `filesentry.backlog.files` | Gauge, `{file}` | - | 1 | How many files wait for a result? |
| `filesentry.backlog.limit` | Gauge, `{file}` | - | 1 | At which backlog are uploads rejected? |
| `filesentry.backlog.oldest.age` | Gauge, `s` | - | 1 | How long has the oldest one waited? `0` if none waits |
| `filesentry.storage.used` | Gauge, `By` | - | 1 | How many bytes are charged to all owners? |
| `filesentry.signatures.age` | Gauge, `s` | - | 1 | How old are the virus signatures? |
| `filesentry.signatures.version` | Gauge, `1` | - | 1 | Which daily signature version is loaded? |
| `filesentry.sample.age` | Gauge, `s` | `filesentry.sample` | 2 | Are the values above still measured? |

- `filesentry.file.status`: `pending_scan`, `scanning`, `clean`, `infected`, `scan_failed`, `deleted`.
- `filesentry.sample`: `database`, `signatures`. The age is the time since the last successful measurement. If one fails, its
  values disappear, and only the age keeps growing. Before the first success, the age counts from the start of the API.
- If counting all states is too slow on a large installation, `filesentry.files` is limited to the waiting states or left
  out. This table then changes.

## Metrics of the platform

Issue [#72](https://github.com/keremy321/FileSentry/issues/72). These come from .NET, ASP.NET Core, and Npgsql. Only the
listed attributes are kept.

| Metric | Kept attributes | Question it answers |
|---|---|---|
| `http.server.request.duration` | `http.request.method`, `http.route`, `http.response.status_code` | Which operations are slow or fail? |
| `http.server.active_requests` | `http.request.method` | How much runs now? |
| `aspnetcore.rate_limiting.requests` | `aspnetcore.rate_limiting.policy`, `aspnetcore.rate_limiting.result` | Do clients hit the rate limits? |
| `kestrel.active_connections` | - | How many clients are connected? |
| `dotnet.process.memory.working_set` | - | How much memory does the API use? |
| `dotnet.process.cpu.time` | `cpu.mode` | How much CPU time does it use? |
| `dotnet.gc.collections` | `gc.heap.generation` | Is the memory under pressure? |
| `dotnet.thread_pool.queue.length` | - | Is the process overloaded? |
| `db.client.operation.duration` | - | Is the database slow? |
| `db.client.operation.failed` | - | Do database commands fail? |
| `db.client.connection.count` | `db.client.connection.state` | Are connections used up? |
| `db.client.connection.max` | - | How many are allowed? |
| `db.client.connection.npgsql.timeouts` | - | Did requests wait too long for a connection? |

- `http.route` is the template from our code, such as `api/v1/files/{fileId:guid}`, never the real path. Requests without a
  known route have no such attribute. ASP.NET Core reports unknown methods as `_OTHER`.
- Npgsql adds the database host, port, and pool name. They are removed, and the pool also gets a fixed name, because its
  default name is the connection string without the password.
- The upper limit is 500 series for `http.server.request.duration` and 60 for all others together. The export drops new
  series above the limit.

## Changes after v1.2.0

- Dashboards and alerts may rely on the names, units, attributes, and values in this document.
- New metrics and new values of an attribute can come with any minor version. Alerts should not depend on a complete list.
- Renaming or removing a metric or attribute, or changing its meaning or unit, is announced in the release notes one minor
  version before. Until then, both exist if that is possible.
- An exception is a metric that turns out to leak data. It is removed at once.
- Platform metrics can change with .NET or Npgsql. The release notes name such changes.
- A change to a metric and to this document belongs in the same pull request.
