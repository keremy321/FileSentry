# Current Task: None

## Status

v1.1.0 was released on 2026-12-24 from commit `241d19a`, with a container image on GHCR and the
C# client `1.1.0-preview.1` on nuget.org. All its issues and milestones are closed. Issue #34
records the checks of the release.

No work is planned in issues yet. The v1.2 topics in `docs/PROJECT_PLAN.md` are ideas, not tasks.
**Do not start them** until the owner approves issues for them.

## Where the work is defined

Each task is a GitHub issue in
[keremy321/FileSentry](https://github.com/keremy321/FileSentry/issues). The issue
description holds the scope, acceptance criteria, allowed areas, and dependencies. This
file does not repeat them.

- Work only on the issue you were assigned. If you were given neither an issue nor a
  direct request, ask instead of choosing one.
- Follow the parallel-work rules in `AGENTS.md`.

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
