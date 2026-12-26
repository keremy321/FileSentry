# Current Task: none, v1.2.0 is released

## Status

v1.2.0 was released on 2026-12-26 from commit `22f5710`. All its issues, #71 to #90, #121, and #128, are closed. Issue #90 records the
final checks with the published image. v1.1.0 was released from `241d19a`; issue #34 records its checks.

**No implementation work is approved at the moment.** The next milestone is v1.3.0, with the issues #91, #118, and #122 to #125. The owner
has not started it. Do not work on these issues before the owner says so.

The permission to merge v1.2.0 pull requests without asking again ended with the release. The rules in `AGENTS.md` apply: only the
owner approves merges, tags, releases, and package publishing.

## Where the work is defined

Each task is a GitHub issue in
[keremy321/FileSentry](https://github.com/keremy321/FileSentry/issues). The issue
description holds the scope, acceptance criteria, allowed areas, and dependencies. This
file does not repeat them.

- Work only on the issue you were assigned. If you were given neither an issue nor a
  direct request, ask instead of choosing one.
- Follow the parallel-work rules in `AGENTS.md`.

## Decisions from v1.2.0 that still apply

- Metrics are sent only over OTLP and only if the operator sets an endpoint. There is no `/metrics`
  endpoint and no new mandatory service. Grafana is never required.
- `/health/ready` keeps its meaning when a worker is stuck. Metrics, alerts, and a log warning report it.
- The scan backlog is limited to 1,000 waiting files by default. The benchmark of #74 supports this number.
  Uploads may be slower in the last 100 places before the limit, because the limit is exact.
- Files wait while ClamAV is unavailable. Everything that a file itself can cause still counts as an
  attempt. `docs/architecture.md` ("Waiting for ClamAV") lists each case.
- With a wrong or uncertain storage volume, the API does not start. If this is found while it runs, all
  file operations and maintenance stop until a check succeeds. Nothing is served or deleted.
- The default deployment must stay within the resource budgets in `docs/performance.md`, which are compared
  with v1.1.0. A change that can use more memory, CPU time, or time per file needs a measurement.
  With metrics on, the separate budget in the same document applies, compared with metrics off.
- The budget for 4 large uploads at once is +30%, as the owner confirmed on 2026-12-26. Every run is reported. The published image had +29.2,
  +6.4, and -0.8%. Earlier runs reached +31%, because scans now run during the uploads.
- Single benchmark runs vary by several percent, also on GitHub machines. A value close to its budget needs at
  least three complete runs. The median of all runs counts, including the ones that broke a budget.
- `docs/metrics.md` is the contract for all metrics. A new metric needs an entry there and in
  `MetricAllowList`.
- `AddStorageIdentity` of #82 is the only EF Core migration of v1.2.0.
- A release needs the jobs of `upgrade.yml`, `monitoring.yml`, and `stack-failures.yml` on its commit. They must not become required checks
  of pull requests, because they run there only for certain files or never.
- An idle scanner worker looks for work only every 10 seconds. A signal in the same process wakes it at once.
- The benchmark uses 800 small files. With 200, the worker of v1.1.0 slept during most of the uploads, so the two
  versions did not do the same work.
- The low-resource profile is optional and sets no memory limits. It is not for servers with 2 GB.
- The monitoring example is optional too and needs Docker 28 or newer. Nothing else does.

## Decisions from v1.1.0 that still apply

- Pagination is opt-in. Requests without paging parameters behave as before, and existing
  SDK members and `IFileSentryClient` implementations keep working.
- One owner can have 5 unfinished uploads by default, and a body must arrive within 5
  minutes.
- The storage limit keeps 1 GiB of disk free by default and accounts for real disk use.
  The cap on total stored bytes is optional and off by default.
- The API and the C# client use separate tags, such as `v1.1.0` and
  `client-v1.1.0-preview.1`.
- The release image is `linux/amd64` only and is built once. The scanned, attested, and
  published digests must be identical.
- PostgreSQL and ClamAV versions are set only in `deploy/docker-compose.yml`, and CI tests
  those exact images.
- Install, upgrade, and restore tests are repeated on the exact final release commit and
  with the published image digest.
- Published versions are never replaced. A fix gets a new version number.

## Local environment notes

- If Ryuk cannot reach the Docker socket, run the integration tests with
  `TESTCONTAINERS_RYUK_DISABLED=true` and remove leftover test containers yourself.
- CI runs the tests on pre-pulled, digest-pinned images. Local runs pull the test tags if
  they are missing.
