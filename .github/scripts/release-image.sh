#!/usr/bin/env bash
# The steps of the container release that need more than one command. The workflows
# release-candidate.yml and release.yml call them; test-release-image.sh tests them against a
# local registry. docs/releasing.md describes the whole process.
#
# Results go to stdout and messages to stderr. Every unexpected answer fails the step.

set -Eeuo pipefail
shopt -s inherit_errexit

usage() {
  cat >&2 << 'TEXT'
Usage: release-image.sh <command> [arguments]

  install-oras <directory>                       download the pinned ORAS release
  start-registry <container-name>                start a local registry and print its address
  check-commit <commit>                          HEAD is this commit and it is on main
  check-tag <version-tag>                        the tag is a version and still points to HEAD
  check-required-jobs <repository> <commit>      all tests and scans passed for this commit
  check-code-scanning <repository> <commit>      the scans of this commit reported nothing
  check-environment <repository> <environment>   the environment is protected
  check-approval <repository> <environment> <run-id>
                                                 the owner approved this run, and the environment
                                                 is still protected
  build <layout>                                 build HEAD once, as an OCI layout
  scan <layout> <output-directory>               scan, write the SBOM, and print the digest
  push-candidate <layout> <image> <digest>       copy the exact bytes and print the digest read back
  tag-candidate <image> <commit> <digest>        mark the digest as the candidate of the commit
  attested-digest <repository> <commit> <image> <digest>
                                                 verify both attestations and print their digest
  find-candidate <repository> <commit> <image>   print the digest of the verified candidate
  promote <image> <version-tag> <digest>         add the version tag to the digest
  compare-digests <name> <digest> <name> <digest> [...]
                                                 fail unless all digests are identical
  release-notes <repository> <commit> <image> <version-tag> <digest>
  draft-release <repository> <version-tag> <notes-file>
TEXT
  exit 2
}

oras_version=1.3.6
oras_sha256=66fb0ad7206f3f6fa77ed5b552049d364ccf4b50b1684554f731f76302b52ca0
buildkit_image=moby/buildkit:v0.35.2@sha256:806a47f64ca083ba5729962932a9a5221cce2caf09948e20e671161835091f0c
registry_image=registry:3.1.4@sha256:5899cc96578f6bebce9d7cf8a910ced5f15b42ca5914544d2552ba8e89cfb92a

candidate_workflow=.github/workflows/release-candidate.yml
provenance_type=https://slsa.dev/provenance/v1
sbom_type=https://cyclonedx.org/bom

# <workflow file>|<job name>. Every one must have passed for exactly the release commit.
required_jobs=(
  'ci.yml|Build and test'
  'ci.yml|Clean install'
  'ci.yml|Audit NuGet packages'
  'security.yml|Gitleaks (full history)'
  'security.yml|Trivy (configuration)'
  'security.yml|Trivy (API container image)'
  'codeql.yml|Analyze (C#)'
  'upgrade.yml|Upgrade from v1.0.0'
  'upgrade.yml|Upgrade from v1.1.0'
  'upgrade.yml|Backup and restore'
  'upgrade.yml|Wrong, moved, and lost volumes'
  'monitoring.yml|Metrics and alerts'
  'stack-failures.yml|Failures of the stack (default)'
  'stack-failures.yml|Failures of the stack (low-resource)'
)

# <tool>|<category>. A scan job succeeds even when it reports alerts, so the results count too.
required_scans=(
  'CodeQL|/language:csharp'
  'Trivy|trivy-config'
  'Trivy|trivy-image'
)

# The only reviewer. Another one could approve a repeated run while the owner's earlier approval
# of the same run still counts.
release_approver=keremy321

repository_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"

log() { printf '%s\n' "$*" >&2; }

fail() {
  printf '::error title=Container release::%s\n' "$*" >&2
  exit 1
}

require_commit() { [[ "$1" =~ ^[0-9a-f]{40}$ ]] || fail "The commit must be a full, lowercase 40-character SHA."; }
require_digest() { [[ "$1" =~ ^sha256:[0-9a-f]{64}$ ]] || fail "'$1' is not a sha256 digest."; }

# The Git tag and the image tag are the same. Build metadata ("+") is not allowed in image tags.
require_version_tag() {
  local number='(0|[1-9][0-9]*)'
  local identifier='(0|[1-9][0-9]*|[0-9]*[a-zA-Z-][0-9a-zA-Z-]*)'
  [[ "$1" =~ ^v$number\.$number\.$number(-$identifier(\.$identifier)*)?$ && ${#1} -le 128 ]] \
    || fail "The tag is not a version such as v1.1.0 or v1.1.0-rc.1."
}

# --- Tools ------------------------------------------------------------------------------------

install_oras() {
  local directory="$1" archive
  archive="$(mktemp)"
  curl --proto '=https' --fail --silent --show-error --location --retry 3 --output "$archive" \
    "https://github.com/oras-project/oras/releases/download/v$oras_version/oras_${oras_version}_linux_amd64.tar.gz"
  echo "$oras_sha256  $archive" | sha256sum --check --quiet >&2 || fail "ORAS has an unexpected checksum."
  mkdir -p "$directory"
  tar --extract --gzip --file "$archive" --directory "$directory" oras
  rm "$archive"
}

# The registry is reachable only from this host. Remove it with: docker rm --force <name>
start_registry() {
  local address deadline=$((SECONDS + 60))
  docker run --detach --rm --name "$1" --publish 127.0.0.1::5000 "$registry_image" > /dev/null
  address="$(docker port "$1" 5000/tcp)"
  until curl --silent --fail --noproxy '*' --output /dev/null "http://$address/v2/"; do
    ((SECONDS < deadline)) || fail "The local registry did not start."
    sleep 1
  done
  printf '%s\n' "$address"
}

# --- Checks before anything is built or published -----------------------------------------------

check_commit() {
  require_commit "$1"
  [[ "$(git rev-parse HEAD)" == "$1" ]] || fail "The checked-out commit is not $1."
  git merge-base --is-ancestor "$1" refs/remotes/origin/main || fail "Commit $1 is not on main."
  log "Commit $1 is on main."
}

# The tag can move while a run waits for approval, so it is read from the remote again.
check_tag() {
  require_version_tag "$1"
  local refs commit
  refs="$(git ls-remote origin "refs/tags/$1" "refs/tags/$1^{}")" || fail "The tag $1 could not be read."
  # An annotated tag has a second line with the commit it points to.
  commit="$(tail --lines=1 <<< "$refs" | cut --fields=1)"
  [[ -n "$commit" && "$commit" == "$(git rev-parse HEAD)" ]] \
    || fail "The tag $1 does not point to the checked-out commit (any more)."
  log "The tag $1 points to $commit."
}

# Only runs on main itself count, and only the newest run of each workflow for the commit, so a
# later failure is not hidden by an earlier success. Pull request runs test other content.
check_required_jobs() {
  local repository="$1" commit="$2" workflow job runs run_id jobs entry problems=0
  local -A jobs_of=()
  require_commit "$commit"

  for entry in "${required_jobs[@]}"; do
    workflow="${entry%%|*}"
    job="${entry#*|}"
    if [[ ! -v "jobs_of[$workflow]" ]]; then
      runs="$(gh api --method GET "repos/$repository/actions/workflows/$workflow/runs" \
        --raw-field head_sha="$commit" --raw-field branch=main --field per_page=100)" \
        || fail "The runs of $workflow could not be read."
      run_id="$(jq --raw-output --arg commit "$commit" --arg repository "$repository" '
        [.workflow_runs[]
          | select(.head_sha == $commit and .head_branch == "main")
          | select(.head_repository.full_name == $repository)
          | select(.event | IN("push", "schedule", "workflow_dispatch"))]
        | max_by(.run_started_at) // empty | .id' <<< "$runs")" || fail "The runs of $workflow are unreadable."
      jobs='{"jobs":[]}'
      if [[ -n "$run_id" ]]; then
        jobs="$(gh api --method GET "repos/$repository/actions/runs/$run_id/jobs" \
          --raw-field filter=latest --field per_page=100)" || fail "The jobs of $workflow could not be read."
      fi
      jobs_of[$workflow]="$jobs"
    fi

    local conclusion
    conclusion="$(jq --raw-output --arg job "$job" --arg commit "$commit" '
      [.jobs[] | select(.name == $job and .head_sha == $commit) | .conclusion // .status]
      | if length == 0 then "missing" else unique | join(", ") end' <<< "${jobs_of[$workflow]}")" \
      || fail "The jobs of $workflow are unreadable."
    if [[ "$conclusion" == success ]]; then
      log "passed   $workflow: $job"
    else
      log "$conclusion   $workflow: $job"
      problems=$((problems + 1))
    fi
  done

  ((problems == 0)) || fail "$problems required job(s) did not pass on main for commit $commit."
  log "All ${#required_jobs[@]} required jobs passed for commit $commit."
}

# The newest analysis of every scan of the commit on main must be complete and empty.
check_code_scanning() {
  local repository="$1" commit="$2" analyses entry result problems=0
  require_commit "$commit"
  analyses="$(gh api --method GET "repos/$repository/code-scanning/analyses" \
    --raw-field ref=refs/heads/main --field per_page=100)" || fail "The code scanning results could not be read."

  for entry in "${required_scans[@]}"; do
    result="$(jq --raw-output --arg commit "$commit" --arg tool "${entry%%|*}" --arg category "${entry#*|}" '
      [.[] | select(.commit_sha == $commit and .ref == "refs/heads/main")
        | select(.tool.name == $tool and .category == $category)]
      | max_by(.created_at)
      | if . == null then "missing"
        elif .error != "" then "error"
        elif .results_count != 0 then "\(.results_count) result(s)"
        else "clean" end' <<< "$analyses")" || fail "The code scanning results are unreadable."
    log "$result   ${entry/|/: }"
    if [[ "$result" != clean ]]; then problems=$((problems + 1)); fi
  done

  ((problems == 0)) || fail "$problems code scanning result(s) are not clean for commit $commit."
}

# Prints the id of the environment. GitHub creates a missing environment without any protection
# when a job uses it, so its existence alone proves nothing.
check_environment() {
  local environment
  environment="$(gh api "repos/$1/environments/$2")" \
    || fail "The environment '$2' does not exist or cannot be read. Create it as docs/releasing.md describes."
  jq --exit-status --arg approver "$release_approver" '
    [.protection_rules[] | select(.type == "required_reviewers") | .reviewers[] | [.type, .reviewer.login]]
      == [["User", $approver]]' \
    <<< "$environment" > /dev/null || fail "$release_approver is not the only required reviewer of the environment '$2'."
  jq --exit-status '.can_admins_bypass == false' <<< "$environment" > /dev/null \
    || fail "Administrators can bypass the protection of the environment '$2'."
  jq --exit-status '.deployment_branch_policy.custom_branch_policies == true' <<< "$environment" > /dev/null \
    || fail "The environment '$2' is not limited to selected branches and tags."
  log "The environment '$2' is protected."
  jq --exit-status .id <<< "$environment"
}

# "Re-run failed jobs" skips the earlier checks, so the publishing job calls this itself. GitHub
# does not tell which attempt an approval belongs to. An approval from an earlier attempt is
# therefore not enough alone: the environment must also be protected now, so that GitHub asks
# again in every attempt, and it must be the same environment, not one that was created again.
check_approval() {
  local repository="$1" environment="$2" run_id="$3" environment_id approvals
  environment_id="$(check_environment "$repository" "$environment")"
  approvals="$(gh api "repos/$repository/actions/runs/$run_id/approvals")" \
    || fail "The approvals of this run could not be read."
  jq --exit-status --arg approver "$release_approver" --argjson id "$environment_id" '
    any(.[]; .state == "approved" and .user.login == $approver and any(.environments[]; .id == $id))' \
    <<< "$approvals" > /dev/null || fail "$release_approver has not approved this run for the environment '$environment'."
  log "$release_approver approved this run for the environment '$environment'."
}

# --- Build and scan -------------------------------------------------------------------------------

# Checks every blob against its digest and prints the digest of the only image in the layout.
layout_digest() {
  local layout="$1" digest manifest config blobs blob
  digest="$(jq --exit-status --raw-output '
    select((.manifests | length) == 1) | .manifests[0]
    | select(.mediaType == "application/vnd.oci.image.manifest.v1+json") | .digest' "$layout/index.json")" \
    || fail "The OCI layout must contain exactly one image manifest."
  require_digest "$digest"

  for blob in "$layout"/blobs/sha256/*; do
    [[ "$(sha256sum < "$blob" | cut --delimiter=' ' --fields=1)" == "${blob##*/}" ]] \
      || fail "The content of blob ${blob##*/} does not match its digest."
  done

  manifest="$layout/blobs/sha256/${digest#sha256:}"
  [[ -f "$manifest" ]] || fail "The manifest is missing from the OCI layout."
  # jq checks the digests, because the shell removes an empty last line and spaces around a line.
  blobs="$(jq --exit-status --raw-output '
    select((.layers | type) == "array" and (.layers | length) > 0) | [.config.digest, .layers[].digest]
    | select(all(test("^sha256:[0-9a-f]{64}\\z"))) | .[]' "$manifest")" \
    || fail "The manifest does not name a configuration and layers with exact digests."
  while read -r blob; do
    [[ -f "$layout/blobs/sha256/${blob#sha256:}" ]] || fail "The blob $blob is missing from the OCI layout."
  done <<< "$blobs"

  config="$(jq --raw-output .config.digest "$manifest")"
  [[ "$(jq --raw-output '"\(.os)/\(.architecture)"' "$layout/blobs/sha256/${config#sha256:}")" == linux/amd64 ]] \
    || fail "The image is not for linux/amd64."
  printf '%s\n' "$digest"
}

build() {
  local layout="$1" commit builder digest
  [[ ! -e "$layout" ]] || fail "$layout already exists. A candidate is built only once."
  cd "$repository_root"
  [[ -z "$(git status --porcelain)" ]] || fail "The working tree has changes that are not part of the commit."
  commit="$(git rev-parse HEAD)"

  # Without BuildKit's own attestations, the result is one plain image manifest. The workflow
  # signs its provenance and SBOM separately. The version label would otherwise be the one of
  # the Ubuntu base image; the version is not known yet, so it names the commit.
  builder="filesentry-release-$$"
  docker buildx create --name "$builder" --driver docker-container \
    --driver-opt "image=$buildkit_image" > /dev/null
  # shellcheck disable=SC2064
  trap "docker buildx rm --force '$builder' > /dev/null 2>&1" EXIT
  docker buildx build --builder "$builder" --platform linux/amd64 --provenance=false --sbom=false \
    --file src/FileSentry.Api/Dockerfile \
    --label org.opencontainers.image.source=https://github.com/keremy321/FileSentry \
    --label "org.opencontainers.image.revision=$commit" \
    --label "org.opencontainers.image.version=$commit" \
    --output "type=oci,dest=$layout,tar=false" . >&2
  digest="$(layout_digest "$layout")"
  log "Built commit $commit as $digest."
}

# Uses the scanner, the options, and the policy of security.yml, on the exact bytes that are
# published later. Keep the options in step with that workflow.
scan() {
  local layout output digest trivy_image image_id
  layout="$(realpath "$1")"
  mkdir -p "$2"
  output="$(realpath "$2")"
  digest="$(layout_digest "$layout")"

  trivy_image="$(sed --quiet 's/^  TRIVY_IMAGE: //p' "$repository_root/.github/workflows/security.yml")"
  [[ "$trivy_image" =~ ^ghcr\.io/aquasecurity/trivy:[0-9.]+@sha256:[0-9a-f]{64}$ ]] \
    || fail "security.yml does not name a pinned Trivy image."
  local trivy=(docker run --rm --env TRIVY_CACHE_DIR=/cache --volume trivy-cache:/cache
    --volume "$layout:/filesentry-api:ro" --volume "$repository_root:/src:ro" --workdir /src
    "$trivy_image" image --config "" --input /filesentry-api --no-progress)

  "${trivy[@]}" --scanners vuln,secret --ignore-unfixed \
    --db-repository mirror.gcr.io/aquasec/trivy-db:2,ghcr.io/aquasecurity/trivy-db:2 \
    --format json --exit-code 0 > "$output/trivy-image.json"
  python3 -I "$repository_root/.github/scripts/check-trivy-report.py" image "$output/trivy-image.json" >&2

  "${trivy[@]}" --skip-db-update --format cyclonedx > "$output/sbom.cdx.json"
  jq --exit-status '.bomFormat == "CycloneDX" and (.components | length) > 0' "$output/sbom.cdx.json" > /dev/null \
    || fail "The SBOM is empty."

  # Trivy reports the digest of the image configuration, which the manifest names.
  image_id="$(jq --raw-output .config.digest "$layout/blobs/sha256/${digest#sha256:}")"
  [[ "$(jq --raw-output .Metadata.ImageID "$output/trivy-image.json")" == "$image_id" ]] \
    || fail "The scan report describes another image."
  [[ "$(jq --raw-output '.metadata.component.properties[] | select(.name == "aquasecurity:trivy:ImageID").value' \
    "$output/sbom.cdx.json")" == "$image_id" ]] || fail "The SBOM describes another image."
  printf '%s\n' "$digest"
}

# --- Registry -------------------------------------------------------------------------------------

# Only a registry on this host, as in the tests, is used without TLS.
plain_http() { if [[ "$2" == 127.0.0.1:* ]]; then printf -- '--%splain-http\n' "$1"; fi; }

# Usage: tag_digest <image> <tag>. Prints nothing if the tag does not exist. Every other error,
# such as a denied request, fails and is never taken for a free tag.
tag_digest() {
  local image="$1" tag="$2" digest options errors
  mapfile -t options < <(plain_http '' "$image")
  errors="$(mktemp)"
  if digest="$(oras resolve "${options[@]}" "$image:$tag" 2> "$errors")"; then
    rm "$errors"
    require_digest "$digest"
    printf '%s\n' "$digest"
  elif [[ "$(< "$errors")" == "Error response from registry: failed to resolve digest: $image:$tag: not found" ]]; then
    rm "$errors"
  else
    cat "$errors" >&2
    rm "$errors"
    fail "The registry did not say whether $image:$tag exists."
  fi
}

# Usage: read_back <image reference> <directory>. Downloads the whole image and checks it.
read_back() {
  local options
  mapfile -t options < <(plain_http from- "$1")
  oras cp --no-tty "${options[@]}" --to-oci-layout "$1" "$2" >&2 || fail "$1 could not be read back."
  layout_digest "$2"
}

# Usage: add_tag <image> <tag> <digest>. Never moves an existing tag. A repeated run may find the
# tag on the same digest, and then changes nothing. A registry cannot refuse to move a tag, so
# the workflows also let only one publishing job run at a time.
add_tag() {
  local image="$1" tag="$2" digest="$3" existing options
  require_digest "$digest"
  existing="$(tag_digest "$image" "$tag")"
  if [[ -z "$existing" ]]; then
    mapfile -t options < <(plain_http '' "$image")
    oras tag "${options[@]}" "$image@$digest" "$tag" >&2 || fail "The tag $tag could not be added."
  elif [[ "$existing" == "$digest" ]]; then
    log "$image:$tag already points to $digest. Nothing was changed."
  else
    fail "$image:$tag already exists with the digest $existing. It is never overwritten."
  fi
  [[ "$(tag_digest "$image" "$tag")" == "$digest" ]] || fail "$image:$tag does not point to $digest after tagging."
}

push_candidate() {
  local layout="$1" image="$2" digest="$3" commit existing options work_dir
  require_digest "$digest"
  [[ "$(layout_digest "$layout")" == "$digest" ]] || fail "The candidate is not the scanned image $digest."
  commit="$(git -C "$repository_root" rev-parse HEAD)"

  # Before the first release the package does not exist, and GHCR may refuse to answer. The strict
  # check in add_tag follows after this push, which adds no tag.
  if existing="$(tag_digest "$image" "candidate-$commit")"; then
    [[ -z "$existing" || "$existing" == "$digest" ]] \
      || fail "Commit $commit already has the candidate $existing. Nothing was published."
  else
    log "Continuing; the tag is checked again before it is added."
  fi

  # This copies the manifest and the layers byte by byte, unlike "docker push", which can
  # compress the layers again and so change the digest.
  mapfile -t options < <(plain_http to- "$image")
  oras cp --no-tty "${options[@]}" --from-oci-layout "$layout@$digest" "$image@$digest" >&2 \
    || fail "The candidate could not be copied to the registry."
  work_dir="$(mktemp --directory)"
  read_back "$image@$digest" "$work_dir/read-back"
  rm --recursive --force "$work_dir"
}

tag_candidate() {
  require_commit "$2"
  add_tag "$1" "candidate-$2" "$3"
  log "Published the candidate $1@$3 for commit $2."
}

# Usage: attested_digest <repository> <commit> <image> <digest>. The provenance and the SBOM must
# be signed by the candidate workflow, on main, for this commit. The manifest comes from the
# registry; its SHA-256 is the image digest, so gh can verify it like any other file.
attested_digest() {
  local repository="$1" commit="$2" image="$3" digest="$4" options manifest type results subject attempt
  local attempts="${ATTESTATION_ATTEMPTS:-5}"
  require_commit "$commit"
  require_digest "$digest"
  manifest="$(mktemp)"
  mapfile -t options < <(plain_http '' "$image")
  oras manifest fetch "${options[@]}" --output "$manifest" "$image@$digest" >&2 \
    || fail "The manifest $digest could not be read."

  for type in "$provenance_type" "$sbom_type"; do
    # A new attestation may take a moment to appear in the API.
    for ((attempt = 1; ; attempt++)); do
      if results="$(gh attestation verify "$manifest" --repo "$repository" \
        --signer-workflow "$repository/$candidate_workflow" --source-ref refs/heads/main \
        --source-digest "$commit" --deny-self-hosted-runners --predicate-type "$type" --format json)"; then
        break
      fi
      ((attempt < attempts)) || fail "No valid '$type' attestation for $digest and commit $commit."
      sleep 5
    done
    subject="$(jq --exit-status --raw-output '
      [.[].verificationResult.statement.subject[].digest.sha256] | unique
      | select(length == 1) | "sha256:\(.[0])"' <<< "$results")" || fail "The '$type' attestation has no single subject."
    [[ "$subject" == "$digest" ]] || fail "The '$type' attestation is for $subject instead of $digest."
    log "Verified the '$type' attestation of $digest."
  done
  rm "$manifest"
  printf '%s\n' "$subject"
}

find_candidate() {
  local repository="$1" commit="$2" image="$3" digest attested work_dir published
  require_commit "$commit"
  digest="$(tag_digest "$image" "candidate-$commit")"
  [[ -n "$digest" ]] || fail "Commit $commit has no candidate. Publish one before you create the version tag."
  attested="$(attested_digest "$repository" "$commit" "$image" "$digest")"
  work_dir="$(mktemp --directory)"
  published="$(read_back "$image@$digest" "$work_dir/read-back")"
  rm --recursive --force "$work_dir"
  compare_digests candidate "$digest" attested "$attested" published "$published"
  printf '%s\n' "$digest"
}

promote() {
  require_version_tag "$2"
  add_tag "$1" "$2" "$3"
  log "$1:$2 is $3."
}

compare_digests() {
  (($# >= 4 && $# % 2 == 0)) || usage
  local first="$2" different=false
  while (($# > 0)); do
    log "$(printf '%-10s %s' "$1" "${2:-(empty)}")"
    if [[ ! "$2" =~ ^sha256:[0-9a-f]{64}$ || "$2" != "$first" ]]; then different=true; fi
    shift 2
  done
  [[ "$different" == false ]] || fail "The digests are not identical."
}

# --- GitHub release ---------------------------------------------------------------------------------

release_notes() {
  local repository="$1" commit="$2" image="$3" tag="$4" digest="$5"
  require_commit "$commit"
  require_version_tag "$tag"
  require_digest "$digest"
  cat << MARKDOWN
## Container image

\`\`\`text
$image:$tag
$image@$digest
\`\`\`

The image is for \`linux/amd64\` and was built from commit \`$commit\`. Verify its origin with the
[GitHub CLI](https://cli.github.com/) before you use it:

\`\`\`bash
gh attestation verify oci://$image@$digest \\
  --repo $repository \\
  --signer-workflow $repository/$candidate_workflow \\
  --source-ref refs/heads/main \\
  --source-digest $commit \\
  --deny-self-hosted-runners
\`\`\`

To run it with Docker Compose, see
[Use the published image](https://github.com/$repository/blob/$tag/docs/releasing.md#use-the-published-image).
MARKDOWN
}

draft_release() {
  local repository="$1" tag="$2" notes="$3" releases options=()
  require_version_tag "$tag"
  releases="$(gh api --paginate "repos/$repository/releases" --jq '.[].tag_name')" \
    || fail "The existing releases could not be read."
  ! grep --quiet --line-regexp --fixed-strings -e "$tag" <<< "$releases" \
    || fail "A release for $tag already exists. Nothing was changed."
  if [[ "$tag" == *-* ]]; then options+=(--prerelease); fi
  gh release create "$tag" --repo "$repository" --draft --verify-tag "${options[@]}" \
    --title "FileSentry $tag" --notes-file "$notes"
}

# Usage: run <number of arguments> <function> [arguments]
run() {
  local expected="$1" function="$2"
  shift 2
  (($# == expected)) || usage
  "$function" "$@"
}

command="${1:-}"
(($# == 0)) || shift
case "$command" in
  install-oras) run 1 install_oras "$@" ;;
  start-registry) run 1 start_registry "$@" ;;
  check-commit) run 1 check_commit "$@" ;;
  check-tag) run 1 check_tag "$@" ;;
  check-required-jobs) run 2 check_required_jobs "$@" ;;
  check-code-scanning) run 2 check_code_scanning "$@" ;;
  check-approval) run 3 check_approval "$@" ;;
  check-environment) run 2 check_environment "$@" ;;
  build) run 1 build "$@" ;;
  scan) run 2 scan "$@" ;;
  push-candidate) run 3 push_candidate "$@" ;;
  tag-candidate) run 3 tag_candidate "$@" ;;
  attested-digest) run 4 attested_digest "$@" ;;
  find-candidate) run 3 find_candidate "$@" ;;
  promote) run 3 promote "$@" ;;
  compare-digests) compare_digests "$@" ;;
  release-notes) run 5 release_notes "$@" ;;
  draft-release) run 3 draft_release "$@" ;;
  *) usage ;;
esac
