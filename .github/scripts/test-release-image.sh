#!/usr/bin/env bash
# Tests release-image.sh, above all the cases in which it must refuse. Uses a disposable local
# registry, small images made here, temporary Git repositories, and a fake "gh". Nothing outside
# this host is changed.
#
# Usage: .github/scripts/test-release-image.sh   (needs docker, git, jq, oras, and curl)

set -Eeuo pipefail
shopt -s inherit_errexit

repository_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
workflows="$repository_root/.github/workflows"
work_dir="$(mktemp --directory)"

# The tests also run inside a workflow. Its event and settings must not change the results.
for variable in "${!GITHUB_@}" "${!FILESENTRY_@}" "${!COMPOSE_@}"; do unset "$variable"; done
registry="filesentry-release-test-$$"
trap 'docker rm --force "$registry" > /dev/null 2>&1; rm --recursive --force "$work_dir"' EXIT

passed=0

fail() {
  printf 'FAILED: %s\n' "$*" >&2
  if [[ -f "$work_dir/log" ]]; then cat "$work_dir/log" >&2; fi
  exit 1
}

# Usage: succeeds <description> <command> [arguments]. The output is left in $output.
succeeds() {
  local description="$1"
  shift
  output="$("$@" 2> "$work_dir/log")" || fail "$description"
  passed=$((passed + 1))
  printf 'ok  %s\n' "$description"
}

# Usage: refuses <description> <expected message> <command> [arguments]. The message is checked,
# so that a test cannot pass because of an unrelated error.
refuses() {
  local description="$1" message="$2"
  shift 2
  if "$@" > /dev/null 2> "$work_dir/log"; then fail "$description: the command did not fail"; fi
  grep --quiet --fixed-strings -e "$message" "$work_dir/log" || fail "$description: expected the message '$message'"
  passed=$((passed + 1))
  printf 'ok  %s\n' "$description"
}

equals() { [[ "$1" == "$2" ]] || fail "expected '$2' but got '$1'"; }

# --- Fakes and fixtures ---------------------------------------------------------------------------

git_as_test() { git -c user.name=test -c user.email=test@example.test -c commit.gpgSign=false -c tag.gpgSign=false "$@"; }

# The script runs from a small repository of its own, so the tests do not depend on the state of
# the real one.
fixture="$work_dir/fixture"
mkdir -p "$fixture/.github/workflows"
cp --recursive "$repository_root/.github/scripts" "$fixture/.github/scripts"
cp "$workflows/security.yml" "$fixture/.github/workflows"
git init --quiet "$fixture"
git -C "$fixture" add .
git_as_test -C "$fixture" commit --quiet --message fixture
head="$(git -C "$fixture" rev-parse HEAD)"
release="$fixture/.github/scripts/release-image.sh"

# Usage: create_layout <directory> <content> [architecture]. Prints the digest.
create_layout() {
  local directory="$1" blobs="$1/blobs/sha256" layer config manifest
  mkdir -p "$blobs"
  add_blob() {
    local digest
    digest="$(sha256sum "$work_dir/blob" | cut --delimiter=' ' --fields=1)"
    mv "$work_dir/blob" "$blobs/$digest"
    jq --null-input --compact-output --arg type "$1" --arg digest "sha256:$digest" \
      --argjson size "$(stat --format=%s "$blobs/$digest")" '{mediaType: $type, digest: $digest, size: $size}'
  }
  printf '%s' "$2" > "$work_dir/blob"
  layer="$(add_blob application/vnd.oci.image.layer.v1.tar)"
  jq --null-input --arg architecture "${3:-amd64}" --argjson layer "$layer" \
    '{os: "linux", architecture: $architecture, rootfs: {type: "layers", diff_ids: [$layer.digest]}}' > "$work_dir/blob"
  config="$(add_blob application/vnd.oci.image.config.v1+json)"
  # The spaces are deliberate: the digest survives only if nothing rewrites the manifest.
  jq --null-input --indent 5 --argjson config "$config" --argjson layer "$layer" '{schemaVersion: 2,
    mediaType: "application/vnd.oci.image.manifest.v1+json", config: $config, layers: [$layer]}' > "$work_dir/blob"
  manifest="$(add_blob application/vnd.oci.image.manifest.v1+json)"
  jq --null-input --argjson manifest "$manifest" '{schemaVersion: 2, manifests: [$manifest]}' > "$directory/index.json"
  echo '{"imageLayoutVersion":"1.0.0"}' > "$directory/oci-layout"
  jq --raw-output .digest <<< "$manifest"
}

# The fake gh answers from files in $GH_FAKE. For attestations it applies the same policy as the
# real command: file digest, repository, workflow, ref, commit, runner, and predicate type.
mkdir "$work_dir/bin" "$work_dir/gh"
export GH_FAKE="$work_dir/gh" ATTESTATION_ATTEMPTS=1
cat > "$work_dir/bin/gh" << 'GH'
#!/usr/bin/env bash
set -euo pipefail
printf '%s\n' "$*" >> "$GH_FAKE/calls"
case "$1 $2" in
  'api --method')
    path="$4"
    file="$GH_FAKE/$(tr '/' '_' <<< "$path").json"
    [[ -f "$file" ]] || { echo 'gh: Not Found (HTTP 404)' >&2; exit 1; }
    cat "$file"
    ;;
  'api --paginate') cat "$GH_FAKE/releases" ;;
  'api '*)
    file="$GH_FAKE/$(tr '/' '_' <<< "$2").json"
    [[ -f "$file" ]] || { echo 'gh: Not Found (HTTP 404)' >&2; exit 1; }
    cat "$file"
    ;;
  'attestation verify')
    subject="$(sha256sum "$3" | cut --delimiter=' ' --fields=1)"
    shift 3
    declare -A given=()
    while (($# > 0)); do
      if [[ "$1" == --deny-self-hosted-runners ]]; then given[$1]=yes; shift; else given[$1]="$2"; shift 2; fi
    done
    jq --exit-status --arg subject "$subject" --arg repository "${given[--repo]}" \
      --arg workflow "${given[--signer-workflow]}" --arg ref "${given[--source-ref]}" \
      --arg commit "${given[--source-digest]}" --arg type "${given[--predicate-type]}" \
      --arg hosted "${given[--deny-self-hosted-runners]}" '
      [.[] | select(.lookup == $subject and .repository == $repository and .workflow == $workflow
          and .ref == $ref and .commit == $commit and .type == $type and $hosted == "yes")
        | {verificationResult: {statement: {subject: [{digest: {sha256: .subject}}]}}}]
      | select(length > 0)' "$GH_FAKE/attestations" || { echo 'Error: verification failed' >&2; exit 1; }
    ;;
  'release create') ;;
  *) echo "unexpected gh call: $*" >&2; exit 1 ;;
esac
GH
chmod +x "$work_dir/bin/gh"
real_oras="$(command -v oras)"
export PATH="$work_dir/bin:$PATH"

repository=example/project
workflow="$repository/.github/workflows/release-candidate.yml"

# Usage: attest <digest> <commit> [jq change]. Adds the provenance and the SBOM attestation.
attest() {
  jq --null-input --arg digest "${1#sha256:}" --arg commit "$2" --arg repository "$repository" --arg workflow "$workflow" "
    [\"https://slsa.dev/provenance/v1\", \"https://cyclonedx.org/bom\"]
    | map({type: ., lookup: \$digest, subject: \$digest, repository: \$repository, workflow: \$workflow,
        ref: \"refs/heads/main\", commit: \$commit})
    | ${3:-.}" > "$GH_FAKE/attestations"
}

# --- Digests ----------------------------------------------------------------------------------------

digest="$(create_layout "$work_dir/layout" "release content")"
other="$(create_layout "$work_dir/other" "other content")"
[[ "$digest" != "$other" ]] || fail "The fixtures have the same digest."

succeeds "identical digests are accepted" \
  "$release" compare-digests scanned "$digest" attested "$digest" published "$digest"
for position in 1 2 3; do
  values=("$digest" "$digest" "$digest")
  for wrong in "$other" "" "latest"; do
    values[position - 1]="$wrong"
    refuses "digest $position is '${wrong::14}'" "The digests are not identical." \
      "$release" compare-digests scanned "${values[0]}" attested "${values[1]}" published "${values[2]}"
  done
done
refuses "all digests are empty" "The digests are not identical." \
  "$release" compare-digests scanned "" attested "" published ""

# --- Commit and tag ------------------------------------------------------------------------------------

git init --quiet --bare "$work_dir/origin.git"
git clone --quiet "$work_dir/origin.git" "$work_dir/clone" 2> /dev/null
in_clone() { (cd "$work_dir/clone" && "$@"); }
in_clone git checkout --quiet -B main
in_clone git_as_test commit --quiet --allow-empty --message first
in_clone git_as_test commit --quiet --allow-empty --message second
in_clone git push --quiet origin main
commit="$(in_clone git rev-parse HEAD)"

succeeds "a commit on main" in_clone "$release" check-commit "$commit"
refuses "an earlier commit than the checked-out one" "The checked-out commit is not" \
  in_clone "$release" check-commit "$(in_clone git rev-parse HEAD~1)"
refuses "a short commit" "full, lowercase 40-character SHA" in_clone "$release" check-commit "${commit::12}"
# shellcheck disable=SC2016
refuses "a commit with shell syntax" "full, lowercase 40-character SHA" \
  in_clone "$release" check-commit '$(touch injected)'

in_clone git_as_test tag v1.2.3
in_clone git_as_test tag --annotate --message test v1.2.4
in_clone git push --quiet origin v1.2.3 v1.2.4
succeeds "a tag on the commit" in_clone "$release" check-tag v1.2.3
succeeds "an annotated tag on the commit" in_clone "$release" check-tag v1.2.4
refuses "a tag that does not exist" "does not point to" in_clone "$release" check-tag v1.2.5
# shellcheck disable=SC2016
for tag in 'client-v1.0.0' 'v1.2' 'v01.2.3' 'v1.2.3+build' 'v1.2.3-' 'v1.2.3;id' 'v1.2.3-$(id)' $'v1.2.3\nv1.2.4'; do
  refuses "the tag '${tag//$'\n'/ }'" "The tag is not a version" in_clone "$release" check-tag "$tag"
done

in_clone git checkout --quiet -b side
in_clone git_as_test commit --quiet --allow-empty --message side
refuses "a commit that is not on main" "is not on main" \
  in_clone "$release" check-commit "$(in_clone git rev-parse HEAD)"
refuses "a tag that points to another commit" "does not point to" in_clone "$release" check-tag v1.2.3

# --- Required jobs and environment -----------------------------------------------------------------------

required="$(sed --quiet "s/^  '\([a-z-]*\.yml|.*\)'$/\1/p" "$release")"
[[ "$(wc --lines <<< "$required")" -ge 14 ]] || fail "The required jobs could not be read from release-image.sh."
while IFS='|' read -r file job; do
  if grep --quiet --line-regexp --fixed-strings -e "    name: $job" "$workflows/$file"; then continue; fi
  # The name of a matrix job ends with one of its values, as in "Failures of the stack (default)".
  value="${job##* (}"
  { grep --quiet --fixed-strings -e "    name: ${job% (*} (\${{ matrix." "$workflows/$file" \
    && grep --quiet --extended-regexp -e "(^|[^[:alnum:]-])${value%)}([^[:alnum:]-]|$)" \
      <<< "$(grep --after-context=6 'matrix' "$workflows/$file")"; } \
    || fail "$file has no job named '$job'."
done <<< "$required"
mapfile -t required_workflows < <(cut --delimiter='|' --fields=1 <<< "$required" | sort --unique)

# Usage: create_runs [jq change of the runs] [jq change of the jobs] [workflow]. Both apply only to that
# workflow, by default security.yml.
create_runs() {
  local file run_id=100
  rm --force "$GH_FAKE"/repos_*
  for file in "${required_workflows[@]}"; do
    local runs='.' jobs='.'
    if [[ "$file" == "${3:-security.yml}" ]]; then runs="${1:-.}" jobs="${2:-.}"; fi
    run_id=$((run_id + 10))
    jq --null-input --arg commit "$commit" --arg repository "$repository" --argjson id "$run_id" "
      {workflow_runs: ([{id: \$id, head_sha: \$commit, head_branch: \"main\", event: \"push\",
        head_repository: {full_name: \$repository}, run_started_at: \"2026-01-02T00:00:00Z\"}] | $runs)}" \
      > "$GH_FAKE/repos_example_project_actions_workflows_${file}_runs.json"
    grep "^$file|" <<< "$required" | cut --delimiter='|' --fields=2 \
      | jq --raw-input --null-input --arg commit "$commit" "
        {jobs: ([inputs | {name: ., head_sha: \$commit, status: \"completed\", conclusion: \"success\"}] | $jobs)}" \
        > "$GH_FAKE/repos_example_project_actions_runs_${run_id}_jobs.json"
  done
}
check_jobs=("$release" check-required-jobs "$repository" "$commit")

create_runs
succeeds "all required jobs passed" "${check_jobs[@]}"
# Without this filter, GitHub could also return jobs of earlier attempts.
equals "$(grep --count '/runs/[0-9]*/jobs .*filter=latest' "$GH_FAKE/calls")" "${#required_workflows[@]}"
create_runs '.' '.[0].conclusion = "failure"'
refuses "a required job failed" "1 required job(s) did not pass" "${check_jobs[@]}"
create_runs '.' '.[0].conclusion = "skipped"'
refuses "a required job was skipped" "1 required job(s) did not pass" "${check_jobs[@]}"
create_runs '.' '.[0] |= (.conclusion = null | .status = "in_progress")'
refuses "a required job is still running" "1 required job(s) did not pass" "${check_jobs[@]}"
create_runs '.' 'del(.[0])'
refuses "a required job is missing" "1 required job(s) did not pass" "${check_jobs[@]}"
# These do not run by themselves on main, so they are easily forgotten.
for entry in 'upgrade.yml|Upgrade from v1.0.0' 'upgrade.yml|Upgrade from v1.1.0' 'upgrade.yml|Backup and restore' \
  'upgrade.yml|Wrong, moved, and lost volumes' 'monitoring.yml|Metrics and alerts' \
  'stack-failures.yml|Failures of the stack (default)' 'stack-failures.yml|Failures of the stack (low-resource)'; do
  file="${entry%%|*}" job="${entry#*|}"
  create_runs '.' "map(select(.name == \"$job\").conclusion = \"failure\")" "$file"
  refuses "the job '$job' failed" "1 required job(s) did not pass" "${check_jobs[@]}"
  create_runs '.' "map(select(.name != \"$job\"))" "$file"
  refuses "the job '$job' is missing" "1 required job(s) did not pass" "${check_jobs[@]}"
done
create_runs '[]'
refuses "a workflow never ran for the commit" "3 required job(s) did not pass" "${check_jobs[@]}"
create_runs '.[0].event = "pull_request"'
refuses "only a pull request run exists" "3 required job(s) did not pass" "${check_jobs[@]}"
create_runs '.[0].head_branch = "side"'
refuses "only a run on another branch exists" "3 required job(s) did not pass" "${check_jobs[@]}"
create_runs '.[0].head_sha = "0000000000000000000000000000000000000000"'
refuses "only a run for another commit exists" "3 required job(s) did not pass" "${check_jobs[@]}"
create_runs '.[0].head_repository.full_name = "example/fork"'
refuses "only a run in a fork exists" "3 required job(s) did not pass" "${check_jobs[@]}"
create_runs '.' '.[0].head_sha = "0000000000000000000000000000000000000000"'
refuses "a job ran for another commit" "1 required job(s) did not pass" "${check_jobs[@]}"
create_runs '. + [.[0] | .id = 999 | .run_started_at = "2026-01-03T00:00:00Z"]'
echo '{"jobs":[]}' > "$GH_FAKE/repos_example_project_actions_runs_999_jobs.json"
refuses "a newer run hides an older success" "3 required job(s) did not pass" "${check_jobs[@]}"
rm "$GH_FAKE/repos_example_project_actions_workflows_ci.yml_runs.json"
refuses "the runs cannot be read" "could not be read" "${check_jobs[@]}"

# Usage: create_analyses [jq change]
create_analyses() {
  jq --null-input --arg commit "$commit" "
    [{name: \"CodeQL\", category: \"/language:csharp\"}, {name: \"Trivy\", category: \"trivy-config\"},
      {name: \"Trivy\", category: \"trivy-image\"}]
    | map({tool: {name}, category, commit_sha: \$commit, ref: \"refs/heads/main\", error: \"\",
        results_count: 0, created_at: \"2026-01-02T00:00:00Z\"})
    | ${1:-.}" > "$GH_FAKE/repos_example_project_code-scanning_analyses.json"
}
check_scans=("$release" check-code-scanning "$repository" "$commit")

create_analyses
succeeds "all scans are clean" "${check_scans[@]}"
for index in 0 1 2; do
  create_analyses ".[$index].results_count = 1"
  refuses "scan $index has an alert" "1 code scanning result(s) are not clean" "${check_scans[@]}"
  create_analyses "del(.[$index])"
  refuses "scan $index is missing" "1 code scanning result(s) are not clean" "${check_scans[@]}"
done
create_analyses '.[0].error = "incomplete"'
refuses "a scan has an error" "1 code scanning result(s) are not clean" "${check_scans[@]}"
create_analyses '.[0].commit_sha = "0000000000000000000000000000000000000000"'
refuses "a scan of another commit" "1 code scanning result(s) are not clean" "${check_scans[@]}"
create_analyses '.[0].ref = "refs/pull/1/merge"'
refuses "a scan of a pull request" "1 code scanning result(s) are not clean" "${check_scans[@]}"
create_analyses '[.[0] | .results_count = 2 | .created_at = "2026-01-03T00:00:00Z"] + .'
refuses "a newer scan hides an older clean one" "1 code scanning result(s) are not clean" "${check_scans[@]}"
rm "$GH_FAKE/repos_example_project_code-scanning_analyses.json"
refuses "the scan results cannot be read" "could not be read" "${check_scans[@]}"

# Usage: create_environment [jq change]
create_environment() {
  jq --null-input "{id: 7, can_admins_bypass: false,
      deployment_branch_policy: {protected_branches: false, custom_branch_policies: true},
      protection_rules: [{type: \"branch_policy\"}, {type: \"required_reviewers\",
        reviewers: [{type: \"User\", reviewer: {login: \"keremy321\"}}]}]}
    | ${1:-.}" > "$GH_FAKE/repos_example_project_environments_container-release.json"
}
# Usage: create_approvals [jq change]
create_approvals() {
  jq --null-input "[{state: \"approved\", user: {login: \"keremy321\"},
    environments: [{id: 7, name: \"container-release\"}]}] | ${1:-.}" \
    > "$GH_FAKE/repos_example_project_actions_runs_5_approvals.json"
}
check_environment=("$release" check-environment "$repository" container-release)
check_approval=("$release" check-approval "$repository" container-release 5)

create_approvals
refuses "the environment does not exist" "does not exist or cannot be read" "${check_environment[@]}"
refuses "an approval without an environment" "does not exist or cannot be read" "${check_approval[@]}"
create_environment
succeeds "the environment is protected" "${check_environment[@]}"
succeeds "the owner approved the run" "${check_approval[@]}"

# Usage: refuses_environment <description> <expected message> <jq change>. A deleted environment that
# GitHub created again looks like the first case; an approval must not count for any of them.
refuses_environment() {
  create_environment "$3"
  refuses "$1" "$2" "${check_environment[@]}"
  refuses "an approval, but $1" "$2" "${check_approval[@]}"
}
not_reviewer="is not the only required reviewer"
refuses_environment "the environment has no protection" "$not_reviewer" \
  '.protection_rules = [] | .deployment_branch_policy = null | .can_admins_bypass = true'
refuses_environment "the reviewer rule is empty" "$not_reviewer" '.protection_rules[1].reviewers = []'
refuses_environment "only another user is a reviewer" "$not_reviewer" \
  '.protection_rules[1].reviewers[0].reviewer.login = "someone"'
refuses_environment "only a team is a reviewer" "$not_reviewer" \
  '.protection_rules[1].reviewers[0].type = "Team"'
refuses_environment "another user is a reviewer too" "$not_reviewer" \
  '.protection_rules[1].reviewers += [{type: "User", reviewer: {login: "someone"}}]'
refuses_environment "a team is a reviewer too" "$not_reviewer" \
  '.protection_rules[1].reviewers += [{type: "Team", reviewer: {slug: "team"}}]'
refuses_environment "administrators can bypass the environment" "Administrators can bypass" '.can_admins_bypass = true'
refuses_environment "the bypass setting is unknown" "Administrators can bypass" 'del(.can_admins_bypass)'
refuses_environment "all branches may use the environment" "not limited to selected branches" \
  '.deployment_branch_policy = null'
create_environment '.id = 8'
refuses "an approval of an environment that was created again" "has not approved" "${check_approval[@]}"

create_environment
create_approvals '[]'
refuses "nobody approved the run" "has not approved" "${check_approval[@]}"
create_approvals '.[0].state = "rejected"'
refuses "the owner rejected the run" "has not approved" "${check_approval[@]}"
create_approvals '.[0].user.login = "someone"'
refuses "another user approved the run" "has not approved" "${check_approval[@]}"
create_approvals '.[0].environments[0] = {id: 9, name: "nuget-preview"}'
refuses "the owner approved another environment" "has not approved" "${check_approval[@]}"
rm "$GH_FAKE/repos_example_project_actions_runs_5_approvals.json"
refuses "the approvals cannot be read" "could not be read" "${check_approval[@]}"

# --- Build and scan ------------------------------------------------------------------------------------------

# The fake docker behaves like the real one where it matters: without the right options, the build
# gives another platform or an index with an attestation manifest. A scan prints prepared reports.
mkdir "$work_dir/fake-docker"
cat > "$work_dir/fake-docker/docker" << 'DOCKER'
#!/usr/bin/env bash
set -euo pipefail
printf '%s\n' "$*" >> "$DOCKER_FAKE/calls"
case "$*" in
  'buildx build '*)
    layout="$(sed 's/.*--output type=oci,dest=\([^,]*\),tar=false.*/\1/' <<< "$*")"
    if [[ "$*" == *' --platform linux/amd64 '* ]]; then source="${BUILD_RESULT:-layout}"; else source=arm; fi
    mkdir -p "$(dirname "$layout")"
    cp --recursive "$DOCKER_FAKE/$source" "$layout"
    if [[ "$*" != *' --provenance=false '* || "$*" != *' --sbom=false '* ]]; then
      jq '.manifests += .manifests' "$layout/index.json" > "$DOCKER_FAKE/index"
      mv "$DOCKER_FAKE/index" "$layout/index.json"
    fi
    ;;
  'run '*' --format json '*) cat "$DOCKER_FAKE/report" ;;
  'run '*' --format cyclonedx') cat "$DOCKER_FAKE/sbom" ;;
  'buildx create '* | 'buildx rm '*) ;;
  *) echo "unexpected docker call: $*" >&2; exit 1 ;;
esac
DOCKER
chmod +x "$work_dir/fake-docker/docker"
with_fake_docker() { DOCKER_FAKE="$work_dir" PATH="$work_dir/fake-docker:$PATH" "$@"; }

arm="$(create_layout "$work_dir/arm" "arm content" arm64)"
build=(with_fake_docker "$release" build)
succeeds "a clean commit is built" "${build[@]}" "$work_dir/built/image"
equals "$(grep --count '^buildx build ' "$work_dir/calls")" 1
for label in "revision=$head" "version=$head" source=https://github.com/keremy321/FileSentry; do
  grep --quiet --fixed-strings -e "--label org.opencontainers.image.$label " "$work_dir/calls" \
    || fail "The image has no label $label."
done
BUILD_RESULT=arm refuses "a build with an unusable result" "not for linux/amd64" "${build[@]}" "$work_dir/built/arm"
refuses "a second build of the candidate" "is built only once" "${build[@]}" "$work_dir/built/image"
echo change > "$fixture/untracked"
refuses "a tree with other changes" "not part of the commit" "${build[@]}" "$work_dir/built/other"
rm "$fixture/untracked"

config_digest="$(jq --raw-output .config.digest "$work_dir/layout/blobs/sha256/${digest#sha256:}")"
# Usage: create_reports [jq change of the scan report] [jq change of the SBOM]
create_reports() {
  jq --null-input --arg id "$config_digest" "{Metadata: {OS: {Family: \"ubuntu\"}, ImageID: \$id}, Results: [
      {Class: \"os-pkgs\", Target: \"ubuntu\"},
      {Class: \"lang-pkgs\", Type: \"dotnet-core\", Target: \"app/FileSentry.Api.deps.json\"}]}
    | ${1:-.}" > "$work_dir/report"
  jq --null-input --arg id "$config_digest" "{bomFormat: \"CycloneDX\", components: [{name: \"curl\"}],
      metadata: {component: {properties: [{name: \"aquasecurity:trivy:ImageID\", value: \$id}]}}}
    | ${2:-.}" > "$work_dir/sbom"
}
scan=(with_fake_docker "$release" scan "$work_dir/layout" "$work_dir/scanned")

create_reports
succeeds "a clean image passes the scan" "${scan[@]}"
equals "$output" "$digest"
# "$*" shows the empty value of --config as two spaces.
for option in ' image --config  --input /filesentry-api ' ' --scanners vuln,secret --ignore-unfixed '; do
  grep --quiet --fixed-strings -e "$option" "$work_dir/calls" || fail "The scan does not use '$option'."
done
create_reports '.Results[0].Vulnerabilities = [{Severity: "HIGH", VulnerabilityID: "CVE-0000-0000"}]'
refuses "an image with a fixable vulnerability" "1 fixable HIGH/CRITICAL" "${scan[@]}"
create_reports '.Results = []'
refuses "a scan that covered nothing" "the scan is incomplete" "${scan[@]}"
create_reports '.Metadata.ImageID = "sha256:other"'
refuses "a scan report for another image" "The scan report describes another image" "${scan[@]}"
create_reports '.' '.metadata.component.properties[0].value = "sha256:other"'
refuses "an SBOM of another image" "The SBOM describes another image" "${scan[@]}"
create_reports '.' '.components = []'
refuses "an empty SBOM" "The SBOM is empty" "${scan[@]}"
create_reports
sed --in-place 's|^\(  TRIVY_IMAGE: [^@]*\)@.*|\1|' "$fixture/.github/workflows/security.yml"
refuses "a Trivy image without a digest" "does not name a pinned Trivy image" "${scan[@]}"
git -C "$fixture" checkout --quiet -- .

# Usage: refuses_layout <description> <expected message> <command that changes the copy in $1>
refuses_layout() {
  rm --recursive --force "$work_dir/changed"
  cp --recursive "$work_dir/layout" "$work_dir/changed"
  bash -euo pipefail -c "$3" _ "$work_dir/changed" "${digest#sha256:}"
  refuses "$1" "$2" with_fake_docker "$release" scan "$work_dir/changed" "$work_dir/scanned"
}
# shellcheck disable=SC2016
{
  refuses_layout "a layout with two manifests" "exactly one image manifest" \
    'jq ".manifests += .manifests" "$1/index.json" > "$1/new"; mv "$1/new" "$1/index.json"'
  refuses_layout "a layout with an index" "exactly one image manifest" \
    'jq ".manifests[0].mediaType = \"application/vnd.oci.image.index.v1+json\"" "$1/index.json" > "$1/new"
     mv "$1/new" "$1/index.json"'
  refuses_layout "a layout without its layer" "is missing from the OCI layout" \
    'rm "$1/blobs/sha256/$(jq --raw-output ".layers[0].digest" "$1/blobs/sha256/$2" | cut --characters=8-)"'
  # Gives the changed manifest its right digest, so that only its content is wrong.
  change_manifest='jq "$change" "$1/blobs/sha256/$2" > "$1/new"
     new="$(sha256sum < "$1/new" | cut --delimiter=" " --fields=1)"
     mv "$1/new" "$1/blobs/sha256/$new"
     jq ".manifests[0].digest = \"sha256:$new\"" "$1/index.json" > "$1/new"; mv "$1/new" "$1/index.json"'
  for change in '.layers = null' '.layers = []' '.layers = {"0": .layers[0]}' '.layers[0].digest = ""' \
    '.layers += [{digest: ""}]' '.layers[0] |= del(.digest)' '.layers[0].digest |= " " + .' \
    '.layers[0].digest += "\n"' '.config.digest = ""'; do
    refuses_layout "a manifest changed with '$change'" "does not name a configuration and layers with exact digests" \
      "change='$change'; $change_manifest"
  done
  refuses_layout "a layout without its manifest" "The manifest is missing" 'rm "$1/blobs/sha256/$2"'
}

mkdir "$work_dir/fake-curl"
cat > "$work_dir/fake-curl/curl" << 'CURL'
#!/usr/bin/env bash
printf '%s\n' "$*" > "$0.call"
while [[ "$1" != --output ]]; do shift; done
echo 'another download' > "$2"
CURL
chmod +x "$work_dir/fake-curl/curl"
refuses "an ORAS download with another checksum" "ORAS has an unexpected checksum" \
  env "PATH=$work_dir/fake-curl:$PATH" "$release" install-oras "$work_dir/oras"
[[ ! -e "$work_dir/oras" ]] || fail "The refused ORAS download was installed."
grep --quiet --fixed-strings -e "--proto =https " "$work_dir/fake-curl/curl.call" \
  || fail "A redirect of the ORAS download could leave HTTPS."

# --- Candidate --------------------------------------------------------------------------------------------

address="$("$release" start-registry "$registry")"
image="$address/example/api"

refuses "a candidate that is not the scanned image" "The candidate is not the scanned image" \
  "$release" push-candidate "$work_dir/layout" "$image" "$other"
cp --recursive "$work_dir/layout" "$work_dir/tampered"
for blob in "$work_dir"/tampered/blobs/sha256/*; do
  if [[ "$(< "$blob")" == "release content" ]]; then echo changed > "$blob"; fi
done
refuses "a candidate with a changed layer" "does not match its digest" \
  "$release" push-candidate "$work_dir/tampered" "$image" "$digest"
refuses "a candidate for another platform" "not for linux/amd64" \
  "$release" push-candidate "$work_dir/arm" "$image" "$arm"
refuses "nothing was published by the refused runs" "error: 404" \
  curl --silent --show-error --fail --noproxy '*' "http://$address/v2/example/api/tags/list"

succeeds "the pushed candidate is read back with the same digest" \
  "$release" push-candidate "$work_dir/layout" "$image" "$digest"
equals "$output" "$digest"
succeeds "the candidate tag is added" "$release" tag-candidate "$image" "$head" "$digest"
succeeds "a repeated push of the same candidate" "$release" push-candidate "$work_dir/layout" "$image" "$digest"
# A registry that answers with another image than the one that was pushed.
cat > "$work_dir/bin/oras" << ORAS
#!/usr/bin/env bash
if [[ "\$*" == *--to-oci-layout* ]]; then cp --recursive "$work_dir/other" "\${!#}"; else exec "$real_oras" "\$@"; fi
ORAS
chmod +x "$work_dir/bin/oras"
succeeds "the digest is read back and not assumed" "$release" push-candidate "$work_dir/layout" "$image" "$digest"
equals "$output" "$other"
"$release" tag-candidate "$image" "$commit" "$digest" 2> /dev/null
attest "$digest" "$commit"
refuses "a candidate that is read back with another digest" "The digests are not identical." \
  "$release" find-candidate "$repository" "$commit" "$image"
# A registry whose copy has the right manifest but a changed layer.
cat > "$work_dir/bin/oras" << ORAS
#!/usr/bin/env bash
"$real_oras" "\$@" || exit
if [[ "\$*" == *--to-oci-layout* ]]; then
  blob="\$(grep --files-with-matches --line-regexp "release content" "\${!#}"/blobs/sha256/*)"
  chmod u+w "\$blob"
  echo changed > "\$blob"
fi
ORAS
refuses "a candidate that is read back with a changed layer" "does not match its digest" \
  "$release" push-candidate "$work_dir/layout" "$image" "$digest"
rm "$work_dir/bin/oras"
refuses "a second build of the same commit" "already has the candidate" \
  "$release" push-candidate "$work_dir/other" "$image" "$other"
refuses "a second candidate tag for the same commit" "It is never overwritten" \
  "$release" tag-candidate "$image" "$head" "$other"
refuses "a registry that cannot be reached" "could not be copied" \
  "$release" push-candidate "$work_dir/layout" 127.0.0.1:1/example/api "$digest"

# --- Attestations and promotion ---------------------------------------------------------------------------

find_candidate=("$release" find-candidate "$repository" "$commit" "$image")
attest "$digest" "$commit"
refuses "no candidate for the commit" "has no candidate" \
  "$release" find-candidate "$repository" "$(printf '1%.0s' {1..40})" "$image"
refuses "a registry error is not a missing candidate" "did not say whether" \
  "$release" find-candidate "$repository" "$commit" 127.0.0.1:1/example/api
succeeds "a verified candidate is found" "${find_candidate[@]}"
equals "$output" "$digest"

no_attestation="attestation for $digest"
attest "$digest" 0000000000000000000000000000000000000000
refuses "an attestation for another commit" "$no_attestation" "${find_candidate[@]}"
attest "$digest" "$commit" 'map(.workflow = "example/project/.github/workflows/other.yml")'
refuses "an attestation of another workflow" "$no_attestation" "${find_candidate[@]}"
attest "$digest" "$commit" 'map(.repository = "example/fork")'
refuses "an attestation of another repository" "$no_attestation" "${find_candidate[@]}"
attest "$digest" "$commit" 'map(.ref = "refs/heads/side")'
refuses "an attestation of another branch" "$no_attestation" "${find_candidate[@]}"
attest "$digest" "$commit" '.[:1]'
refuses "a missing SBOM attestation" "No valid 'https://cyclonedx.org/bom'" "${find_candidate[@]}"
attest "$digest" "$commit" '.[1:]'
refuses "a missing provenance attestation" "No valid 'https://slsa.dev/provenance/v1'" "${find_candidate[@]}"
attest "$other" "$commit"
refuses "attestations for another digest" "$no_attestation" "${find_candidate[@]}"
attest "$digest" "$commit" "map(.subject = \"${other#sha256:}\")"
refuses "an attestation that names another digest" "instead of $digest" "${find_candidate[@]}"

succeeds "the candidate is promoted" "$release" promote "$image" v1.2.3 "$digest"
equals "$(oras resolve --plain-http "$image:v1.2.3")" "$digest"
succeeds "a repeated promotion changes nothing" "$release" promote "$image" v1.2.3 "$digest"
grep --quiet "Nothing was changed" "$work_dir/log" || fail "The repeated promotion wrote to the registry."
oras cp --no-tty --to-plain-http --from-oci-layout "$work_dir/other@$other" "$image@$other" > /dev/null
refuses "an existing version" "It is never overwritten" "$release" promote "$image" v1.2.3 "$other"
equals "$(oras resolve --plain-http "$image:v1.2.3")" "$digest"
refuses "a promotion without a digest" "is not a sha256 digest" "$release" promote "$image" v1.2.6 ""
refuses "a digest that was never published" "could not be added" \
  "$release" promote "$image" v1.2.6 "sha256:$(printf '0%.0s' {1..64})"

# Another writer moves the tag between adding it and reading it back.
cat > "$work_dir/bin/oras" << ORAS
#!/usr/bin/env bash
"$real_oras" "\$@" || exit
if [[ "\$1" == tag ]]; then "$real_oras" tag --plain-http "$image@$other" v1.2.7 > /dev/null; fi
ORAS
chmod +x "$work_dir/bin/oras"
refuses "a tag that another writer moved" "does not point to $digest after tagging" \
  "$release" promote "$image" v1.2.7 "$digest"
rm "$work_dir/bin/oras"

# --- GitHub release -----------------------------------------------------------------------------------------

succeeds "the release notes" "$release" release-notes "$repository" "$commit" "$image" v1.2.3 "$digest"
for expected in "$image@$digest" "--source-digest $commit" "--deny-self-hosted-runners" "--signer-workflow $workflow"; do
  grep --quiet --fixed-strings -e "$expected" <<< "$output" || fail "The release notes do not contain '$expected'."
done
printf '%s\n' "$output" > "$work_dir/notes.md"
draft_release=("$release" draft-release "$repository")

echo v1.2.2 > "$GH_FAKE/releases"
succeeds "a draft release" "${draft_release[@]}" v1.2.3 "$work_dir/notes.md"
last_call="$(tail --lines=1 "$GH_FAKE/calls")"
[[ "$last_call" == 'release create v1.2.3 '*' --draft --verify-tag '* && "$last_call" != *--prerelease* ]] \
  || fail "Unexpected release command: $last_call"
succeeds "a draft pre-release" "${draft_release[@]}" v1.2.3-rc.1 "$work_dir/notes.md"
[[ "$(tail --lines=1 "$GH_FAKE/calls")" == *' --prerelease '* ]] || fail "The release is not a pre-release."
echo v1.2.3 >> "$GH_FAKE/releases"
refuses "a release that already exists" "already exists" "${draft_release[@]}" v1.2.3 "$work_dir/notes.md"
rm "$GH_FAKE/releases"
refuses "the releases cannot be read" "could not be read" "${draft_release[@]}" v1.2.3 "$work_dir/notes.md"

# --- Workflows ------------------------------------------------------------------------------------------------

# Prints a job without its comments.
job() { sed --quiet "/^  $2:\$/,/^  [a-z-]*:\$/{/^  $2:\$/p; /^    /p}" "$workflows/$1" | sed 's/ *#.*//'; }

# Usage: wired <workflow> <job> <text> [...]. The job contains all texts, in this order.
wired() {
  local workflow="$1" name="$2" rest expected
  shift 2
  rest="$(job "$workflow" "$name")"
  if grep --quiet 'continue-on-error\||| true' <<< "$rest"; then fail "$workflow: the job $name ignores errors"; fi
  for expected in "$@"; do
    [[ "$rest" == *"$expected"* ]] || fail "$workflow: the job $name does not contain '$expected' in the right place"
    rest="${rest#*"$expected"}"
  done
  passed=$((passed + 1))
  printf 'ok  %s: %s\n' "$workflow" "$name"
}

# The single quotes are deliberate: the workflows contain this text.
# shellcheck disable=SC2016
{
  wired release-candidate.yml preflight \
    'if [ "$GITHUB_REF" != refs/heads/main ] || [ "$COMMIT" != "$GITHUB_SHA" ]; then' 'exit 1' \
    'check-commit "$COMMIT"' 'check-required-jobs "$GITHUB_REPOSITORY" "$GITHUB_SHA"' \
    'check-code-scanning "$GITHUB_REPOSITORY" "$GITHUB_SHA"' \
    'check-environment "$GITHUB_REPOSITORY" container-release' '[ "$MODE" = dry-run ]' 'exit "$status"'
  wired release-candidate.yml build 'release-image.sh build ' 'release-image.sh scan ' \
    'name: candidate-${{ github.run_attempt }}'
  wired release-candidate.yml rehearse 'artifact-ids: ${{ needs.build.outputs.artifact }}' push-candidate \
    'compare-digests scanned "$SCANNED" published "$published"' tag-candidate
  wired release-candidate.yml publish \
    "if: github.event_name == 'workflow_dispatch' && github.ref == 'refs/heads/main' && inputs.mode == 'publish'" \
    'needs: [preflight, build, rehearse]' 'environment: container-release' 'group: container-release-publish' \
    'cancel-in-progress: false' \
    'check-approval "$GITHUB_REPOSITORY" container-release "$GITHUB_RUN_ID"' \
    'check-required-jobs "$GITHUB_REPOSITORY" "$GITHUB_SHA"' 'check-code-scanning "$GITHUB_REPOSITORY" "$GITHUB_SHA"' \
    'artifact-ids: ${{ needs.build.outputs.artifact }}' 'oras login' push-candidate \
    'subject-digest: ${{ steps.push.outputs.digest }}' 'subject-digest: ${{ steps.push.outputs.digest }}' sbom-path \
    attested-digest 'compare-digests scanned "$SCANNED" attested "$attested" published "$PUBLISHED"' tag-candidate
  wired release.yml verify 'check-tag "$GITHUB_REF_NAME"' 'check-commit "$(git rev-parse HEAD)"' \
    'check-environment "$GITHUB_REPOSITORY" container-release' find-candidate
  wired release.yml promote 'needs: verify' 'environment: container-release' 'group: container-release-publish' \
    'cancel-in-progress: false' \
    'check-approval "$GITHUB_REPOSITORY" container-release "$GITHUB_RUN_ID"' 'oras login' \
    'check-tag "$GITHUB_REF_NAME"' find-candidate 'compare-digests verified "$VERIFIED" candidate "$digest"' \
    'release-image.sh promote "$IMAGE" "$GITHUB_REF_NAME" "$digest"'
  wired release.yml draft-release 'needs: [verify, promote]' 'check-tag "$GITHUB_REF_NAME"' \
    'draft-release "$GITHUB_REPOSITORY" "$GITHUB_REF_NAME"'
}
equals "$(sed --quiet '/^on:/,/^permissions/p' "$workflows/release.yml" | grep --count '^ *- ')" 1
grep --quiet --line-regexp '      - "v\*"' "$workflows/release.yml" || fail "release.yml does not run only for v* tags."
# Any other trigger could publish by itself.
equals "$(sed --quiet '/^on:/,/^permissions/s/^  \([^ ]*\):.*/\1/p' "$workflows/release-candidate.yml")" \
  $'pull_request\nworkflow_dispatch'
equals "$(cat "$workflows"/release*.yml | grep --count 'release-image.sh build ')" 1
# Only these jobs can write anything.
writers="$(for file in release-candidate.yml:preflight release-candidate.yml:build release-candidate.yml:rehearse \
  release-candidate.yml:publish release.yml:verify release.yml:promote release.yml:draft-release; do
  job "${file%%:*}" "${file#*:}" | sed --quiet "s/^ *\([a-z-]*\): write\$/${file#*:} \1/p"
done)"
equals "$writers" "$(printf '%s\n' 'publish attestations' 'publish id-token' 'publish packages' \
  'promote packages' 'draft-release contents')"

# --- Compose -------------------------------------------------------------------------------------------------

compose() {
  env --unset=FILESENTRY_IMAGE "${@:2}" docker compose --env-file "$repository_root/deploy/.env.example" \
    --file "$repository_root/deploy/docker-compose.yml" ${1:+--file "$repository_root/deploy/$1"} config --format json
}
service() { jq --compact-output '.services | .api, .migrate | [.image, .build != null, .pull_policy]' <<< "$output"; }
published=docker-compose.published.yml

succeeds "Compose builds locally by default" compose ""
equals "$(service)" $'["filesentry-api:local",true,null]\n["filesentry-api:local",true,null]'
succeeds "Compose uses only the published image" compose "$published" "FILESENTRY_IMAGE=$image@$digest"
equals "$(service)" "[\"$image@$digest\",false,\"missing\"]"$'\n'"[\"$image@$digest\",false,\"missing\"]"
refuses "the published image is not chosen" "Set FILESENTRY_IMAGE" compose "$published"
succeeds "FILESENTRY_IMAGE without $published" compose "" "FILESENTRY_IMAGE=$image@$digest"
equals "$(jq --raw-output '.services.api.image' <<< "$output")" \
  "filesentry-api:local (FILESENTRY_IMAGE also needs --file deploy/$published)"
refuses "that image name is invalid" "invalid reference format" \
  docker image inspect "$(jq --raw-output '.services.api.image' <<< "$output")"

printf 'All %s release tests passed.\n' "$passed"
