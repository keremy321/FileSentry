#!/usr/bin/env bash
# Creates files of two owners in every state with the published image of v1.1.0, follows
# docs/upgrading.md to the last commit, checks all files there, and rolls back to v1.1.0 from the
# backup. Keep the steps in step with that guide.
# Uses a disposable Compose project and removes it afterwards.
#
# Usage: scripts/test-upgrade-from-v1.1.sh [--fault corrupt|missing|orphan]
#   --fault  damages the stored files before the new version starts; the test must then fail.

source "$(dirname "${BASH_SOURCE[0]}")/lib/stack-test.sh"

old_version=v1.1.0
fault=""
case "$#:$*" in
  0:) ;;
  '2:--fault corrupt' | '2:--fault missing' | '2:--fault orphan') fault="$2" ;;
  *) fail "Usage: $0 [--fault corrupt|missing|orphan]" ;;
esac

# The files are named <owner>-<state in v1.1.0>.
owners=(alice service)
declare -A expected=()

# Usage: create_file <sample> [content]
create_file() {
  create_pdf "$samples/$1" "${2:-$(random_hex 2048)}"
  upload "${1%%-*}" "$1"
}

# Waits until no scan is running, waiting, or going to be repeated. A failed scan looks the same in
# the API, whether it will be repeated or not.
wait_for_all_scans() {
  local deadline=$((SECONDS + 300))
  until [[ "$(sql "SELECT count(*) FROM \"FileRecords\"
    WHERE \"Status\" IN ('PendingScan', 'Scanning') OR \"NextScanAttemptAtUtc\" IS NOT NULL")" == 0 ]]; do
    ((SECONDS < deadline)) || fail "The scans did not finish."
    sleep 1
  done
}

# Checks the state and the SHA-256 of every file, the downloads, the owners, and the storage.
check_all_files() {
  local owner file stored=0 used
  for owner in "${owners[@]}"; do
    used=0
    for file in "${!expected[@]}"; do
      if [[ "${file_owners[$file]}" != "$owner" ]]; then continue; fi
      if [[ "${expected[$file]}" == Clean ]]; then
        check_download "$owner" "$file"
      else
        check_unavailable "$owner" "$file" "${expected[$file]}"
      fi
      if [[ "${expected[$file]}" =~ ^(Clean|ScanFailed)$ ]]; then
        stored=$((stored + 1))
        used=$((used + $(stat --format=%s "$samples/$file")))
      fi
    done
    as "$owner" 200 GET /api/v1/files/usage
    [[ "$(body_value .usedBytes)" == "$used" ]] || fail "The storage usage of '$owner' does not match the files."
  done
  check_ownership "${owners[@]}"
  check_stored_files "$stored"
  check_storage_maintenance
}

require_commands docker git curl jq
git -C "$repository_root" rev-parse --quiet --verify "$old_version^{commit}" > /dev/null \
  || fail "The tag $old_version is missing. Run 'git fetch --tags' first."
start_test upgrade-v1-1
clone_repository
new_commit="$(git -C "$repository_root" rev-parse HEAD)"

# --- The old installation -------------------------------------------------------------------

log "Starting $old_version. The first ClamAV start takes several minutes."
git -C "$checkout" checkout --quiet --detach "$old_version"
cp "$checkout/deploy/.env.example" "$checkout/deploy/.env"
service_api_key="$(random_hex 32)"
set_env POSTGRES_PASSWORD "$(random_hex 24)"
set_env FILESENTRY_JWT_SIGNING_KEY "$(random_hex 48)"
configure_current_settings
set_env FILESENTRY_SERVICE_API_KEY "$service_api_key"
use_published_compose "$release_image"
start_current_stack
check_migrations

log "Creating files in every state with $old_version."
samples="$work_dir/samples"
mkdir "$samples"
printf 'X-Api-Key: %s\n' "$service_api_key" > "$work_dir/service.header"
register_user alice
login alice
for owner in "${owners[@]}"; do
  create_file "$owner-clean.pdf"
  create_file "$owner-deleted.pdf"
  create_infected_pdf "$samples/$owner-infected.pdf"
  upload "$owner" "$owner-infected.pdf"
done
{ printf '\x89PNG\r\n\x1a\n'; head --bytes=$((8 * 1024 * 1024)) /dev/urandom; } > "$samples/alice-clean.png"
upload alice alice-clean.png
wait_for_all_scans
for owner in "${owners[@]}"; do
  as "$owner" 204 DELETE "/api/v1/files/${file_ids[$owner-deleted.pdf]}"
done

"${compose[@]}" stop clamav > /dev/null 2>&1
for owner in "${owners[@]}"; do create_file "$owner-failed.pdf"; done
wait_for_all_scans
"${compose[@]}" up --detach --wait clamav > /dev/null 2>&1

# A scanner that does not answer keeps the worker busy with the first file for 30 seconds. In this
# time the other files wait, and the API is killed.
"${compose[@]}" exec -T clamav pkill -STOP -x clamd
create_file alice-interrupted.pdf
wait_for_status alice alice-interrupted.pdf Scanning
for owner in "${owners[@]}"; do create_file "$owner-waiting.pdf"; done
"${compose[@]}" kill api > /dev/null 2>&1
"${compose[@]}" exec -T clamav pkill -CONT -x clamd

states="$(sql 'SELECT "OriginalFileName" || '"' '"' || "Status" FROM "FileRecords"' | LC_ALL=C sort)"
[[ "$states" == "\
alice-clean.pdf Clean
alice-clean.png Clean
alice-deleted.pdf Deleted
alice-failed.pdf ScanFailed
alice-infected.pdf Infected
alice-interrupted.pdf Scanning
alice-waiting.pdf PendingScan
service-clean.pdf Clean
service-deleted.pdf Deleted
service-failed.pdf ScanFailed
service-infected.pdf Infected
service-waiting.pdf PendingScan" ]] || fail "$old_version has other states than the test needs: ${states//$'\n'/, }."

# After a restart, every version scans the files that were waiting or interrupted.
for file in "${!file_ids[@]}"; do
  case "$file" in
    *-deleted.*) expected[$file]=Deleted ;;
    *-failed.*) expected[$file]=ScanFailed ;;
    *-infected.*) expected[$file]=Infected ;;
    *) expected[$file]=Clean ;;
  esac
done

# --- docs/upgrading.md: back up, get the new version, and start it ----------------------------------

log "Backing up $old_version."
back_up
if [[ -n "$fault" ]]; then inject_fault "$fault" alice-clean.pdf; fi

# The settings of v1.1.0 stay as they are.
log "Upgrading to commit ${new_commit::12}."
git -C "$checkout" checkout --quiet --detach "$new_commit"
set_env FILESENTRY_IMAGE ""
use_current_compose
start_current_stack

# --- Checks on the new version ----------------------------------------------------------------

log "Checking the upgraded data."
check_migrations
login alice
wait_for_all_scans
check_all_files

log "Uploading and deleting on the new version."
check_new_upload alice alice-new.pdf
expected[alice-new.pdf]=Clean
as alice 204 DELETE "/api/v1/files/${file_ids[alice-clean.pdf]}"
expected[alice-clean.pdf]=Deleted
check_all_files

# --- docs/upgrading.md: roll back --------------------------------------------------------------

# Only the backup makes this possible: v1.1.0 cannot undo the migrations of a newer version.
log "Rolling back to $old_version from the backup."
remove_data
git -C "$checkout" checkout --quiet --detach "$old_version"
use_published_compose "$release_image"
restore_backup
start_current_stack
check_migrations
login alice
wait_for_all_scans
as alice 404 GET "/api/v1/files/${file_ids[alice-new.pdf]}"
unset 'expected[alice-new.pdf]' 'file_ids[alice-new.pdf]' 'file_owners[alice-new.pdf]'
expected[alice-clean.pdf]=Clean
check_all_files
check_new_upload service service-new.pdf

# The marker of a newer version is only an unknown file for v1.1.0. It reports the file and keeps it.
log "Checking that $old_version tolerates a storage marker."
marker=/var/lib/filesentry/clean/.filesentry-storage
run_in_storage "echo unknown > $marker" > /dev/null 2>&1
check_storage_maintenance UnexpectedEntry=1
run_in_storage "test -f $marker" > /dev/null 2>&1 || fail "$old_version removed the storage marker."
