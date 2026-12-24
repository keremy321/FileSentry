# Release the FileSentry.Client preview

Only a **new client tag** such as `client-v1.1.0-preview.1` can request publication.
Pull requests, manual runs, merges and container tags such as `v1.1.0` cannot publish.
The package is unrelated to [FileSentry on NuGet](https://www.nuget.org/packages/FileSentry).
The first preview was published on 2026-12-24, so the ID belongs to the owner's NuGet account.

## One-time setup by the owner

1. [Register on nuget.org](https://learn.microsoft.com/en-us/nuget/nuget-org/individual-accounts)
   using Microsoft sign-in with two-factor authentication. Confirm the account and
   record the exact public NuGet profile name.
2. In GitHub **Settings → Secrets and variables → Actions → Variables**, add the
   repository variable `NUGET_USER` with that profile name. Use the individual account
   that will own the package. Keep email addresses and API keys out of this variable.
3. In **Settings → Environments**, create `nuget-preview` and save these
   [deployment protections](https://docs.github.com/en/actions/reference/workflows-and-actions/deployments-and-environments).
   - Enable **Required reviewers** and select only `keremy321`.
   - Leave **Prevent self-review** off so the owner can approve their own run.
   - Disable **Allow administrators to bypass configured protection rules**.
   - Under **Deployment branches and tags**, choose **Selected branches and tags**.
     Add one **Tag** rule, `client-v*-preview.*`. Leave branch rules empty.
4. In nuget.org **Trusted Publishing**, create a
   [GitHub Actions policy](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing)
   for that account. Use the following values, including the environment.

   | Field | Value |
   | --- | --- |
   | Policy name | `filesentry-client-preview` |
   | Package Owner | The individual NuGet profile set in `NUGET_USER` |
   | CI/CD Provider | GitHub Actions |
   | Repository owner | `keremy321` |
   | Repository | `FileSentry` |
   | Workflow file | `nuget-preview.yml` |
   | Environment | `nuget-preview` |
   | Select Scopes | Push → Push new packages and package versions |
   | Glob Patterns and Packages | `FileSentry.Client` on its own line, without wildcards |

   Leave unlisting and staging unchecked. After the first successful upload, narrow
   the push scope to **Push only new package versions** for the same ID.

   If the policy shows a pending activation window, check that it is active before
   tagging. Restart the window if necessary. Do not create a stored NuGet API key.
   Only the approved publish job requests a temporary key through OIDC.

## Dry run

In **Actions → NuGet preview → Run workflow**, select `main`. Relevant pull requests
also test the package automatically. The workflow checks the exact package ID and
version on nuget.org (in a pull request, a published version is only a notice), packs once, inspects the manifest, README, assembly, XML docs
and Source Link, and records the SHA-256 of both the package and symbols. It downloads
the artifact, restores from only that folder into an empty cache and verifies the
restored package hash. A new .NET 10 project outside the repository compiles against
both client interfaces.

A manual run on `main` also verifies the exact commit against the main push workflows
and code scans. Pull requests cannot satisfy this release check and skip it.
To exercise the package steps locally from the repository root with Bash, Python 3.11+
and the pinned SDK, set `NUGET_USER` to the NuGet profile that owns the package, and run
the following in a subshell. If the version of the client project is already published,
this and a manual run stop with `already exists`. Raise the version first.

```bash
(
  set -eu
  work="$(mktemp -d)"
  trap 'rm -rf "$work"' EXIT
  python3 -I -m unittest discover -s .github/scripts -p 'test_client_*.py'
  GITHUB_OUTPUT="$work/output" python3 -I .github/scripts/client_package.py pack "$work/feed"
  PACKAGE_SHA256="$(sed -n 's/^package=//p' "$work/output")" \
    SYMBOLS_SHA256="$(sed -n 's/^symbols=//p' "$work/output")" \
    python3 -I .github/scripts/client_package.py consume "$work/feed"
)
```

## Publish only after final release approval

1. Raise `<Version>` in the client project and in the install commands of the READMEs through
   review. Complete the final verification in the issue of this release, as
   [#34](https://github.com/keremy321/FileSentry/issues/34) did for v1.1.0.
   Use the same full commit SHA for the container and client. Check the client project
   version, README and release notes before choosing it. Wait for successful CI, CodeQL
   and security runs on that exact `main` push and a green manual dry run. The workflow
   requires all six mandatory jobs and zero reported results in the CodeQL and both
   Trivy analyses. Merge nothing between choosing the commit and the publication. If
   `main` advances before the tag exists, choose a new commit and repeat verification.
2. With the owner's explicit tag approval, create and push only the client tag.
   Substitute the recorded 40-character SHA for `FINAL_SHA`.

   ```bash
   version=1.1.0-preview.2   # the version in the client project
   git fetch origin main
   git tag -a "client-v$version" FINAL_SHA -m "FileSentry.Client $version"
   git push origin "refs/tags/client-v$version"
   ```

3. In the **NuGet preview** tag run, check the exact SHA, tag, workflow revision,
   package metadata, ownership result and logged hashes. Compare both hashes with
   `sha256sum` on the extracted run artifact. Reject any discrepancy. Under **Review
   deployments**, select `nuget-preview` and approve only when ready to publish.
   The job confirms the owner's approval, checks the tag and main again, rechecks
   NuGet ownership, version and both hashes, then pushes the tested files.
4. Wait for [NuGet validation and indexing](https://learn.microsoft.com/en-us/nuget/nuget-org/publish-a-package).
   Verify the owner, version, README, repository commit and symbols. Install the exact
   preview from nuget.org in a fresh project with an empty package cache and build
   the client example. Record the result in the release issue.

## Recovery

- **Foreign or uncertain ownership** — stop and consult the owner. Never rename the
  package automatically. Search can lag behind indexing or omit unlisted versions.
  Resolve any discrepancy with the version index before retrying.
- **Failure before upload** — fix the account, policy, environment or transient
  service failure. If the commit, tag and version are still valid, rerun the failed
  jobs and review again. Artifacts expire after seven days. Rerun all jobs if needed
  and review the new artifact. Never move a tag to different code.
- **`main` advanced after the tag was pushed** — that tag can no longer be published.
  Leave it, raise the preview number through review and create a new tag.
- **Timeout, duplicate or symbol failure** — check **Manage packages** and wait for
  indexing before retrying. The package may already have been accepted even if
  symbols failed. Do not push an accepted version again or skip duplicate errors.
  Consult NuGet support for unresolved validation or symbol issues.
- **Bad published version** — deprecate it in **Manage packages** with guidance for
  consumers and notify affected users. Fix the issue through review, bump the preview
  number and repeat verification and approval with a new tag. Published versions cannot
  be replaced. Unlist the bad version only when the new one is indexed: while every
  version is unlisted, search shows no owner and the workflow stops. If that already
  happened, list the bad version again until the new one is published. Unlisting leaves
  exact-version restores possible.
