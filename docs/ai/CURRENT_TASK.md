# Current Task: Storage Quotas and CI Supply-Chain Hardening

## Milestone

`feat/storage-quotas-ci-hardening` adds configurable per-owner storage quotas and
hardens the CI and dependency supply chain without changing the `/api/v1` wire
contract or the `FileSentry.Client` public API.

## Scope

- Enforce a startup-validated per-owner storage quota (default 1 GiB, per-owner
  overrides) for JWT users and the service API-key identity alike.
- Make enforcement concurrency-safe with PostgreSQL transactions, and correct across
  quarantine, scanning, failed scans, infected cleanup, deletion, cancellation, and
  rollback.
- Patch the published advisories in ASP.NET Core Identity and
  `Microsoft.Bcl.Cryptography`, and make the NuGet audit actually fail CI.
- Add CodeQL, Gitleaks, Trivy, and Dependabot; SHA-pin actions, digest-pin images,
  and reduce workflow token permissions, while preserving every existing CI check.

## Decisions

- Charged usage is `SUM(SizeBytes)` of the owner's records with
  `StorageState != Deleted`. There is no separate counter, so nothing can drift and
  no backfill is needed. Infected files stop counting only after byte removal is
  confirmed; retry-exhausted `ScanFailed` files keep counting until deleted.
- Ingestion runs in an explicit READ COMMITTED transaction, takes
  `pg_advisory_xact_lock` on a domain-separated SHA-256-derived owner key, sums usage
  after the lock is granted, then inserts and moves to quarantine. A key collision
  only serializes two owners. An unlocked pre-check rejects owners that are already
  full before the body is streamed; it is never authoritative.
- Rejection is `409` ProblemDetails `STORAGE_QUOTA_EXCEEDED` with a generic detail.
  It is logged with owner ID, byte counts, and correlation, but not audited, matching
  other rejected uploads.
- Quota options bind with `ErrorOnUnknownConfiguration` so malformed overrides fail
  startup instead of silently falling back to the default.
- Stored-byte deletion confirms absence instead of trusting `File.Exists`, which
  returns false when access is denied.
- The NuGet audit is a CI JSON gate rather than NU1901-NU1904 as build errors, so a
  newly published advisory does not break local builds confusingly. It pins the
  nuget.org source and requires every solution project in the report.
- `Microsoft.Bcl.Cryptography` 10.0.16 is pinned directly because the newest
  IdentityModel still depends on the vulnerable 10.0.2. The unused `SSH.NET`
  reference was removed from the API (it shipped in the image) and unit tests.

## Out of scope

Quota usage endpoint, retention, orphan/missing-byte reconciliation, branch
protection or other repository-settings changes, Compose image digest pinning, NuGet
publication, tags, and releases.

## Delivery

- Agent 1 implemented quotas, migration `AddOwnerStorageQuotaIndex`, and tests.
- Agent 2 implemented package/SDK patches, workflow hardening, scanners, and
  Dependabot.
- Independent Codex reviews found no Critical/High issues in either part. Confirmed
  Medium findings were fixed: fail-open quota binding, access-denied deletion
  releasing quota, Trivy coverage/configuration bypass, audit source substitution,
  Gitleaks merge-diff gap, and SDK drift; plus Low findings for deterministic
  lock-ordering tests, image pull fallback, sub-HIGH image secrets, and `SSH.NET`.

## Verified state

- SDK 10.0.405 restore and Release build: 0 warnings, 0 errors.
- 86 unit tests and 108 integration tests pass against real PostgreSQL 17 and ClamAV
  Testcontainers, with pre-pulled images required (no pulls during tests).
- A mutation reading usage before the lock fails the deterministic lock test; with
  the lock removed, the concurrency tests fail.
- Formatting, `git diff --check`, Compose validation, and EF
  `has-pending-model-changes` pass.
- NuGet audit gate: clean on this branch; fails on `main`'s vulnerable packages, a
  substituted source, a missing project, and malformed reports.
- Local Trivy (0.77.0) passes the API image and Dockerfile; crafted HIGH, sub-HIGH
  secret, and missing-coverage reports fail. Gitleaks (8.30.1) over full history
  including merge diffs finds nothing. actionlint 1.7.12 and zizmor 1.33.1 report no
  findings.
- Local integration runs needed `TESTCONTAINERS_RYUK_DISABLED=true` because Ryuk
  cannot reach the Docker socket on this host, and Docker Hub images were pulled from
  a registry mirror due to rate limiting. Neither workaround is in the repository.

## Unverified and open risks

- No new or changed workflow has run on a hosted runner, including SARIF uploads,
  digest pulls on the runner, and Dependabot's first run.
- `main` has no branch protection or required checks, so CodeQL alerts and scanner
  jobs do not block merges until configured.
- A crash or lost commit acknowledgement during ingestion can leave an uncharged
  orphan quarantine file or a charged record without bytes; no reconciler exists.
- Compose runtime images still use tags; workflow test/scanner digests need manual
  updates.

Recommended next step: push the branch for hosted CI after review, then decide on
required checks and code-scanning merge protection for `main`.
