# Current Task: v1.3.0

## Status

v1.2.4 was released on 2026-12-30 from commit `3ce3463`. It fixes a security problem: ClamAV could answer `OK` if it had no disk space for its
temporary files (#156, advisory `GHSA-jxxh-6r9h-87gr`).

v1.2.3 was released on 2026-12-29 from commit `3950065`. It fixes a security problem: ClamAV did not check some content, and the file became `Clean`
(advisory `GHSA-5qxw-gx4h-x23v`).

v1.2.2 was released on 2026-12-29 from commit `878cefa`. It fixes a security problem: ClamAV remembered clean content by its MD5, so a
different file with the same MD5 became `Clean` without a scan (advisory `GHSA-2m9j-gf7j-qc35`).

v1.2.1 was released on 2026-12-27 from commit `eccc198`. It fixes another security problem: ClamAV scanned some files only
in part, and they became `Clean` (advisory `GHSA-6r9v-h536-8vh9`). v1.2.0 was released from `22f5710`; issue #90 records its checks.

**Work on v1.3.0 has started.** The owner approved its plan on 2026-12-26. The issues #118 and #133 to #144 contain the work. #136 is done.
#118 is done too, and was released with v1.2.3. Issue #144 has the rules for all of them, the security model of the Lite mode, the order, and the points that go to the owner first.

**Merging:** the owner allows merging a v1.3.0 pull request after an independent review, if all acceptance criteria, required checks, and
security guarantees are met. This covers no tag, release, advisory, package, or anything that costs money. Each of these needs the
approval of the owner. An issue can require more, such as a second review or the approval of the owner (#136). The points in #144 and in the
issues go to the owner first.

**Deferred:** #91 and #122 to #125. Do not work on them before the owner says so.

## Where the work is defined

Each task is a GitHub issue in
[keremy321/FileSentry](https://github.com/keremy321/FileSentry/issues). The issue
description holds the scope, acceptance criteria, allowed areas, and dependencies. This
file does not repeat them.

- Work only on the issue you were assigned. If you were given neither an issue nor a
  direct request, ask instead of choosing one.
- Follow the parallel-work rules in `AGENTS.md`.

## Decisions for v1.3.0

- Lite is an optional mode of the same image. Full is the default and keeps its behavior and its security guarantees. The exceptions
  for Lite in `AGENTS.md` apply only to code that runs in Lite.
- Lite answers `200` only for a conclusively clean scan of exactly the bytes that the caller sent, `422` for detected malware, and `503` if a
  reliable scan is not possible. Content that is known to be opaque, such as an encrypted document, never gets `200`.
- In Full, a failed self-test of ClamAV stops new `Clean` results until trust is restored (#134). A log warning alone is not enough.
- 2 GB is a target for a complete server with Lite, not a guarantee (#143).

## Decisions from v1.2.4 that still apply

- An `OK` of ClamAV counts only if there was enough space for its temporary files during the whole scan (`ScanSpaceGuard`). Every new way to scan a
  file must use this check, also in Lite. Without enough space before a scan, files wait in Full and use up no attempt. If the space
  runs out during a scan, the attempt counts, because the file itself can be the reason.
- An installation needs both the new Compose file and the new image.
- The limits belong together: uploads stop at 1 GiB of free space by default, scans start with at least 512 MiB, and 256 MiB must always stay free.
- The check sees missing space, not failed writes. `docs/deployment.md` and the threat model name what remains.
- Two values are often close to their budget: 4 large uploads at once (the published image had +1.9, +23.5, +5.6, +26.7, and +33.3%, median +23.5%,
  budget +30%) and the memory of PostgreSQL with large files (median +4.0 MiB, budget +5 MiB). Single runs can be over it.

## Decisions from v1.2.3 that still apply

- The fix has two parts: rules and settings of ClamAV in the Compose file, and the stricter check of DOCX files in the image. An installation needs both.
- The rules depend on the list of types that ClamAV ignores, which is part of its signatures. `ci.yml` therefore also runs every
  week, and `IncompleteScanTests` checks them.
- Do not move to ClamAV 1.5 without a new test of all scan limits. The setting for web pages in
  `filesentry.cfg` applies only to ClamAV 1.4.
- The API repeats the check of a DOCX directly before the release of the file.
- Compared with v1.1.0, the API of the published image needed +3.2, +5.2, +5.5, +13.7, and +1.7 MiB more memory with small files. The median is
  +5.2 MiB, and the budget is +10 MiB.

## Decisions from v1.2.2 that still apply

- `DisableCache` stays on for ClamAV 1.4. Without it, ClamAV skips content that has the MD5 and size of clean content. The slower scan of DOCX files
  is accepted.
- Since #151, which was merged after the release, the tests wait until `clamdcheck.sh` gets an answer from ClamAV. The port check of
  Testcontainers can report ready too early.

## Decisions from v1.2.1 that still apply

- The Compose file sets the size limits of ClamAV and writes our own signatures. Both report content that may not be scanned completely
  under `Heuristics.Limits.Exceeded`. The API ends such a report as `ScanFailed`, never as `Clean` or `Infected`. If ClamAV reports
  malware instead, the file is `Infected`.
- `MaxScanSize` must not be larger than the other size limits, and it changes with every start of the container.
- ClamAV must never answer scans without its official signatures. Our own signature files alone are enough for it to start, so the start
  script checks that `main` and `daily` exist. The API only notices missing daily signatures, and only if ClamAV answers with its version.
- A new ClamAV setting or start script needs `IncompleteScanTests` with a real ClamAV, and a test that fails without the change.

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
  least three complete runs. The median of all runs counts, including the ones that broke a budget. The image of v1.2.1 had +36.7, -11.7, -4.0,
  +18.0, +31.0, and +23.7% for 4 large uploads at once, median +20.9%. The image of v1.2.2 had +31.0, +18.5, -3.3, +14.4, and +25.4%,
  median +18.5%.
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
