# Current Task: Release v1.1.0

## Goal

Release v1.1.0 with a published container image, a NuGet preview of the C# client, and a
tested install, upgrade, and restore path.

## Where the work is defined

Each task is a GitHub issue in
[keremy321/FileSentry](https://github.com/keremy321/FileSentry/issues). The issue
description holds the scope, acceptance criteria, allowed areas, and dependencies. This
file does not repeat them.

- Work only on the issue you were assigned. If you were given neither an issue nor a
  direct request, ask instead of choosing one.
- Follow the parallel-work rules in `AGENTS.md`.
- GitHub shows the live status. The table below shows only the planned order. M1, M2, #32,
  #33, #62, and #67 are done; #34 is left and needs the owner for every tag and publication.

| Milestone | Issues | Can start after |
|---|---|---|
| M1: Core changes | #25 project docs | nothing |
| | #26 pinned Compose images, #27 storage capacity limit, #28 pagination and usage | #25 |
| M2: Release readiness | #29 install and upgrade tests | #26, #27, #28 |
| | #30 deployment and backup guide | #26, #27 |
| | #31 stored-file opening | #27, #28 |
| | #40 interrupted moves of clean files | #31 |
| | #47 default logging, #48 trusted proxies | #30 |
| | #49 flushing uploads, #55 two workers on one file | #40 |
| | #64 test of the lock flag | #49 |
| | #56 and #60 reliable tests | nothing |
| M3: Distribution and release | #32 container release | #29, #31 |
| | #33 NuGet preview | #28 |
| | #62 stricter image check, #67 script for backup and restore | #32 |
| | #34 final verification and release | all of the above |

## Decisions for v1.1.0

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
- Install, upgrade, and restore tests are repeated on the exact final release commit.
- Work after v1.1.0 is listed in `docs/PROJECT_PLAN.md` and must not start early.

## Local environment notes

- If Ryuk cannot reach the Docker socket, run the integration tests with
  `TESTCONTAINERS_RYUK_DISABLED=true` and remove leftover test containers yourself.
- CI runs the tests on pre-pulled, digest-pinned images. Local runs pull the test tags if
  they are missing.
