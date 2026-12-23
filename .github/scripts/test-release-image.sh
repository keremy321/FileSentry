#!/usr/bin/env bash
# Tests release-image.sh, above all the cases in which it must refuse. Uses a disposable local
# registry, small images made here, temporary Git repositories, and a fake "gh". Nothing outside
# this host is changed.
#
# Usage: .github/scripts/test-release-image.sh   (needs docker, git, jq, oras, and curl)

set -Eeuo pipefail
shopt -s inherit_errexit

repository_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
release="$repository_root/.github/scripts/release-image.sh"
work_dir="$(mktemp --directory)"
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

git_as_test() { git -c user.name=test -c user.email=test@example.test -c commit.gpgSign=false -c tag.gpgSign=false "$@"; }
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

required="$(sed --quiet "s/^  '\([a-z]*\.yml|.*\)'$/\1/p" "$release")"
[[ "$(wc --lines <<< "$required")" -ge 8 ]] || fail "The required jobs could not be read from release-image.sh."
while IFS='|' read -r file job; do
  grep --quiet --line-regexp --fixed-strings -e "    name: $job" "$repository_root/.github/workflows/$file" \
    || fail "$file has no job named '$job'."
done <<< "$required"

# Usage: create_runs [jq change of the runs] [jq change of the jobs]. Both apply to security.yml only.
create_runs() {
  local file run_id=100
  rm --force "$GH_FAKE"/repos_*
  for file in ci.yml security.yml codeql.yml upgrade.yml; do
    local runs='.' jobs='.'
    if [[ "$file" == security.yml ]]; then runs="${1:-.}" jobs="${2:-.}"; fi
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
create_runs '.' '.[0].conclusion = "failure"'
refuses "a required job failed" "1 required job(s) did not pass" "${check_jobs[@]}"
create_runs '.' '.[0].conclusion = "skipped"'
refuses "a required job was skipped" "1 required job(s) did not pass" "${check_jobs[@]}"
create_runs '.' '.[0] |= (.conclusion = null | .status = "in_progress")'
refuses "a required job is still running" "1 required job(s) did not pass" "${check_jobs[@]}"
create_runs '.' 'del(.[0])'
refuses "a required job is missing" "1 required job(s) did not pass" "${check_jobs[@]}"
create_runs '[]'
refuses "a workflow never ran for the commit" "3 required job(s) did not pass" "${check_jobs[@]}"
create_runs '.[0].event = "pull_request"'
refuses "only a pull request run exists" "3 required job(s) did not pass" "${check_jobs[@]}"
create_runs '.[0].head_branch = "side"'
refuses "only a run on another branch exists" "3 required job(s) did not pass" "${check_jobs[@]}"
create_runs '.[0].head_sha = "0000000000000000000000000000000000000000"'
refuses "only a run for another commit exists" "3 required job(s) did not pass" "${check_jobs[@]}"
create_runs '. + [.[0] | .id = 999 | .run_started_at = "2026-01-03T00:00:00Z"]'
echo '{"jobs":[]}' > "$GH_FAKE/repos_example_project_actions_runs_999_jobs.json"
refuses "a newer run hides an older success" "3 required job(s) did not pass" "${check_jobs[@]}"
rm "$GH_FAKE/repos_example_project_actions_workflows_ci.yml_runs.json"
refuses "the runs cannot be read" "could not be read" "${check_jobs[@]}"

environment_file="$GH_FAKE/repos_example_project_environments_container-release.json"
check_environment=("$release" check-environment "$repository" container-release)
refuses "the environment does not exist" "does not exist or cannot be read" "${check_environment[@]}"
echo '{"protection_rules":[{"type":"branch_policy"}]}' > "$environment_file"
refuses "the environment has no reviewer" "has no required reviewer" "${check_environment[@]}"
echo '{"protection_rules":[{"type":"required_reviewers","reviewers":[{"type":"User"}]}]}' > "$environment_file"
succeeds "the environment has a reviewer" "${check_environment[@]}"

# --- Candidate --------------------------------------------------------------------------------------------

address="$("$release" start-registry "$registry")"
image="$address/example/api"
head="$(git -C "$repository_root" rev-parse HEAD)" # push-candidate looks for a candidate of HEAD.

refuses "a candidate that is not the scanned image" "The candidate is not the scanned image" \
  "$release" push-candidate "$work_dir/layout" "$image" "$other"
cp --recursive "$work_dir/layout" "$work_dir/tampered"
for blob in "$work_dir"/tampered/blobs/sha256/*; do
  if [[ "$(< "$blob")" == "release content" ]]; then echo changed > "$blob"; fi
done
refuses "a candidate with a changed layer" "does not match its digest" \
  "$release" push-candidate "$work_dir/tampered" "$image" "$digest"
arm="$(create_layout "$work_dir/arm" "arm content" arm64)"
refuses "a candidate for another platform" "not for linux/amd64" \
  "$release" push-candidate "$work_dir/arm" "$image" "$arm"
refuses "nothing was published by the refused runs" "error: 404" \
  curl --silent --show-error --fail --noproxy '*' "http://$address/v2/example/api/tags/list"

succeeds "the pushed candidate is read back with the same digest" \
  "$release" push-candidate "$work_dir/layout" "$image" "$digest"
equals "$output" "$digest"
succeeds "the candidate tag is added" "$release" tag-candidate "$image" "$head" "$digest"
succeeds "a repeated push of the same candidate" "$release" push-candidate "$work_dir/layout" "$image" "$digest"
refuses "a second build of the same commit" "already has the candidate" \
  "$release" push-candidate "$work_dir/other" "$image" "$other"
refuses "a second candidate tag for the same commit" "It is never overwritten" \
  "$release" tag-candidate "$image" "$head" "$other"
refuses "a registry that cannot be reached" "could not be copied" \
  "$release" push-candidate "$work_dir/layout" 127.0.0.1:1/example/api "$digest"

# --- Attestations and promotion ---------------------------------------------------------------------------

find_candidate=("$release" find-candidate "$repository" "$commit" "$image")
attest "$digest" "$commit"
refuses "no candidate for the commit" "has no candidate" "${find_candidate[@]}"
refuses "a registry error is not a missing candidate" "did not say whether" \
  "$release" find-candidate "$repository" "$commit" 127.0.0.1:1/example/api
"$release" tag-candidate "$image" "$commit" "$digest" 2> /dev/null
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
for expected in "$image@$digest" "--source-digest $commit" "--signer-workflow $workflow"; do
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
