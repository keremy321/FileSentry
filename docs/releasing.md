# Releasing

This guide covers the container image. The C# client has its own guide,
[Release the FileSentry.Client preview](releasing-client.md).

## Container image

The API image is published as `ghcr.io/keremy321/filesentry-api`, for `linux/amd64` only. A release
has two parts:

1. **Candidate.** [`release-candidate.yml`](../.github/workflows/release-candidate.yml) builds the
   image once for one commit of `main`, scans it, and copies the scanned bytes to GHCR. It signs the
   provenance and the SBOM, and adds the tag `candidate-<commit>`.
2. **Promotion.** [`release.yml`](../.github/workflows/release.yml) starts when you push a version tag
   such as `v1.2.0`. It verifies the candidate of that commit, adds the version tag to the same
   digest, and creates a draft release. It builds nothing.

The run fails unless the scanned digest, the digest in the signed attestations, and the digest read
back from GHCR are identical. A version tag is never moved to another digest.

There is **no `latest` tag**. An update can contain database migrations and needs a backup, so users
should choose each version themselves.

Only `v*` tags start a container release. Tags of the C# client start with `client-v` and do not.

### One-time setup

Do this before the first candidate:

1. Open **Settings > Environments > New environment** and create `container-release`:
   - Select **Required reviewers** and add only `keremy321`. Leave **Prevent self-review** off, or you
     cannot approve your own runs.
   - Clear **Allow administrators to bypass configured protection rules**.
   - Under **Deployment branches and tags**, choose **Selected branches and tags**. Add the branch
     `main` and the tag `v*`.

   GitHub silently creates a missing environment without protection. The workflows therefore check
   these settings, and stop if one is missing. Right before publishing they also check that
   `keremy321` approved the run.
2. Recommended: under **Settings > Rules > Rulesets**, create a tag ruleset for `v*` with **Restrict
   updates** and **Restrict deletions**, so that a version tag cannot move.
3. In the ruleset of `main`, **never make a job of `upgrade.yml` or `monitoring.yml` a required check**, for example
   `Upgrade from v1.1.0`. On pull requests these workflows run only for certain files. GitHub would wait forever for the check on
   all others, so they could not be merged. `stack-failures.yml` never runs for pull requests. The release requires the jobs of all
   three workflows instead, as described below.

No secrets are needed. The workflows use only the `GITHUB_TOKEN` of the run.

### 1. Publish the candidate

Choose the release commit. It must be the current commit of `main`, and `<Version>` in
`src/FileSentry.Api/FileSentry.Api.csproj` must be the version you release, because the metrics
contain it. If the C# client is released from the same commit, **merge nothing until both are
published**: the client workflow refuses a commit that is no longer the current one. If anything is
merged before that, start again with the new commit.

```bash
git fetch origin
commit="$(git rev-parse origin/main)"
```

CI, the security scans, and CodeQL run on `main` by themselves. Start the upgrade, restore, and storage tests, the
monitoring test, and the failure tests yourself and wait for them, because a candidate needs them too. The CodeQL and Trivy results of the
commit in code scanning must also be empty:

```bash
gh workflow run upgrade.yml --ref main
gh workflow run monitoring.yml --ref main
gh workflow run stack-failures.yml --ref main
```

This command shows what is still missing. It changes nothing:

```bash
.github/scripts/release-image.sh check-required-jobs keremy321/FileSentry "$commit"
```

`benchmark.yml` is not in that list, because single runs vary too much. Its measurements and the test of the low-resource profile run
with the published digest in step 3.

Start with a dry run. It builds, scans, and publishes to a registry inside the runner only, and warns
about everything that would stop a publication:

```bash
gh workflow run release-candidate.yml --ref main --field commit="$commit" --field mode=dry-run
```

Then publish. The run waits for your approval, for at most 30 days:

```bash
gh workflow run release-candidate.yml --ref main --field commit="$commit" --field mode=publish
```

The summary of the run shows the digest. Write down the commit and the digest.

### 2. Make the package public (first release only)

Open the package from your GitHub profile under **Packages > filesentry-api > Package settings**.

- The repository must be linked, and its workflows must have write access. This should already be so,
  because the workflow creates the package with `GITHUB_TOKEN` and the image names its repository.
- Look at the visibility. New packages are normally private. Choose **Change visibility > Public** so
  that users can pull without logging in. **A public package cannot be made private again.**

### 3. Verify the candidate

Log in once with `gh auth login`, and check the origin of the image:

```bash
digest=<digest from the summary, with "sha256:">
image="ghcr.io/keremy321/filesentry-api@$digest"
gh attestation verify "oci://$image" \
  --repo keremy321/FileSentry \
  --signer-workflow keremy321/FileSentry/.github/workflows/release-candidate.yml \
  --source-ref refs/heads/main \
  --source-digest "$commit" \
  --deny-self-hosted-runners
```

Add `--predicate-type https://cyclonedx.org/bom` to verify the SBOM. With `--format json` the output
also contains the SBOM itself.

Check that the image can be pulled without a login, then run the install, upgrade, and restore
tests with exactly this image, on the release commit. The empty configuration has no login, but also no
Docker context, so the first line keeps the endpoint, for example of rootless Docker:

```bash
endpoint="$(docker context inspect --format '{{.Endpoints.docker.Host}}')" &&
  DOCKER_HOST="$endpoint" DOCKER_CONFIG="$(mktemp -d)" docker pull "$image"
git checkout "$commit"
FILESENTRY_TEST_IMAGE="$image" scripts/test-clean-install.sh
FILESENTRY_TEST_IMAGE="$image" scripts/test-upgrade.sh
FILESENTRY_TEST_IMAGE="$image" scripts/test-upgrade-from-v1.1.sh
FILESENTRY_TEST_IMAGE="$image" scripts/test-backup-restore.sh
FILESENTRY_TEST_IMAGE="$image" scripts/test-storage-identity.sh
FILESENTRY_TEST_IMAGE="$image" scripts/test-monitoring.sh
FILESENTRY_TEST_IMAGE="$image" scripts/test-low-resource.sh
for script in clean-install backup-restore; do
  FILESENTRY_TEST_IMAGE="$image" FILESENTRY_TEST_PROFILE=low-resource "scripts/test-$script.sh"
done
FILESENTRY_TEST_IMAGE="$image" scripts/test-stack-failures.sh
FILESENTRY_TEST_IMAGE="$image" FILESENTRY_TEST_PROFILE=low-resource scripts/test-stack-failures.sh
FILESENTRY_TEST_IMAGE="$image" scripts/benchmark-large.sh   # about 2 hours, see "Large installations" in deployment.md
```

Send the metrics of this image to a real collector, for example the OpenTelemetry Collector, and look at everything it received. Nothing from the
list in [docs/metrics.md](metrics.md#rules) may be in it.

Then compare the image with v1.1.0, at least three times with a full run. Nothing else should run on the machine. The median of
the runs must meet the [budgets](performance.md#budgets):

```bash
scripts/benchmark.sh --candidate "$image"
```

The release notes can only contain a benchmark of an earlier commit. This command must then show no change that affects the image or the
default deployment. Otherwise measure again before the release, or correct the sentence about the measured commit in the notes:

```bash
git diff --stat <measured commit> "$commit"
```

Record the commit, the digest, and all results in the issue of the release. Do not add them to the repository now, because every
merge makes a new release commit.

### 4. Create the version tag

The tag must be on the commit of the candidate:

```bash
version=v1.2.0   # "v" and the version in the project of the API
git tag --annotate "$version" --message "FileSentry $version" "$commit"
git push origin "$version"
```

`release.yml` verifies the candidate and then waits for your approval. Compare the digest in its
summary with the one that you tested before you approve.

### 5. Publish the release

The draft release contains the digest and the verification command. Add the
[release notes](release-notes/) of this version above them, check it, and publish it. Pulling the version tag must give the tested digest:

```bash
docker buildx imagetools inspect "ghcr.io/keremy321/filesentry-api:$version"
```

### When a step fails

| Failure | What to do |
|---|---|
| The commit is not the current commit of `main` | Choose the new commit and start again. |
| A required job is missing or failed | Run or fix it on `main`. A fix needs a new commit. For a temporary failure, re-run the failed job. |
| A scan result is missing or not clean | Fix the finding, or check why the scan did not upload its result. Dismissing an alert is not enough. |
| The environment is not protected | Finish the one-time setup, then start the run again. |
| The approval is missing | Someone else approved the run, or the environment was created again. Check the environment, then start a new run. |
| The scan finds a vulnerability | Nothing was published. Fix it on `main` and use the new commit. |
| The publish job fails before the candidate tag | Use **Re-run failed jobs**, which publishes the same bytes. The image in GHCR has no tag and is never promoted. |
| The commit already has another candidate | Use the existing candidate. Do not build a second one for the same commit. |
| The promotion finds no candidate | Publish the candidate for that commit, then use **Re-run all jobs** on the failed release run. |
| The attestation is not valid | Do not release. Find out who pushed the image. |
| The version already exists with another digest | It is never overwritten. Use the next version number. |
| The draft release fails | Use **Re-run failed jobs**. If a release for the tag already exists, the run changes nothing; its summary contains the text to copy. |

Every attempt of a run needs a new approval. GitHub does not tell which attempt an approval belongs to,
so the workflows accept an earlier one only while the same environment is still protected, because
GitHub then asks again by itself.

Run only one publication at a time. If a third one starts while a second one is waiting, GitHub
cancels the second one.

### Use the published image

Set the image in `deploy/.env`, by tag or by digest. `<version>` is the
[release](https://github.com/keremy321/FileSentry/releases) that you have checked out, with the `v`:

```bash
FILESENTRY_IMAGE=ghcr.io/keremy321/filesentry-api:<version>
```

Then add `deploy/docker-compose.published.yml` to every Compose command:

```bash
docker compose --env-file deploy/.env -f deploy/docker-compose.yml -f deploy/docker-compose.published.yml up --detach
```

If you use `COMPOSE_FILE`, put it directly after `deploy/docker-compose.yml`. Use the Compose files of
the same version as the image, and Docker Compose 2.24.4 or newer.

With this file Compose only pulls, also with `--build`, and stops if the image is not available.
Without the file it only builds, and it stops if `FILESENTRY_IMAGE` is set. So it never replaces one
kind of image with the other.

Before you use an image, verify it with the command from its release page. The command needs the
[GitHub CLI](https://cli.github.com/) and `gh auth login`. A valid result proves that the image was
built by this repository from that commit. It does not prove that the image has no vulnerabilities.

### Limits

- Everyone with write access to the repository can push a changed workflow, and so also images. The
  environment protects only these two workflows. The attestation check, which requires the candidate
  workflow on `main`, is what detects other images.
- A registry cannot forbid moving a tag. The workflows check first and publish one at a time, but
  only a digest names the exact image.
- The versions and checksums of ORAS, BuildKit, and the test registry are set in
  [`release-image.sh`](../.github/scripts/release-image.sh) and are updated by hand.

### How this is tested

[`test-release-image.sh`](../.github/scripts/test-release-image.sh) tests the release steps and their
failure cases against a local registry. It runs together with a complete dry run in every pull request
that changes the release files.

A dry run cannot try the push to GHCR, the approval of the environment, the signing in GitHub Actions,
and the creation of the draft release. All of them worked in the first release, v1.1.0. Issue #34 records
its checks.
