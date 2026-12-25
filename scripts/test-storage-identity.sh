#!/usr/bin/env bash
# Starts an installation of the last commit with wrong, moved, mixed, and lost storage volumes. The API
# must refuse foreign storage without a change, and accept it only with the command of the operator.
# Keep the commands in step with docs/backup-restore.md.
# Uses a disposable Compose project and removes it afterwards.
#
# Usage: scripts/test-storage-identity.sh

source "$(dirname "${BASH_SOURCE[0]}")/lib/stack-test.sh"

(($# == 0)) || fail "Usage: $0"

storage=/var/lib/filesentry
base_compose=()

# Usage: use_volumes [override]. The override comes from standard input.
use_volumes() {
  compose=("${base_compose[@]}")
  if (($# > 0)); then
    cat > "$work_dir/$1.override.yml"
    compose+=(--file "$work_dir/$1.override.yml")
  fi
}

# The content of all mounted volumes and of the database that storage problems must not change.
snapshot() {
  run_in_storage "cd $storage && find . -type f -exec sha256sum {} + | sort -k 2" 2> /dev/null
  sql 'SELECT "Id", "Status", "StorageState", "UpdatedAtUtc" FROM "FileRecords" ORDER BY "Id"'
  sql 'SELECT * FROM "StorageIdentities"'
}

# Usage: wait_for_messages <message> <since>. Waits until Docker has restarted the API twice and every
# start has logged the message.
wait_for_messages() {
  local container deadline=$((SECONDS + 120)) count=0 restarts=0
  container="$("${compose[@]}" ps --all --quiet api)"
  until ((count >= 3 && restarts >= 2)); do
    ((SECONDS < deadline)) || fail "The API did not stop three times with: $1"
    sleep 1
    count="$("${compose[@]}" logs --no-color --no-log-prefix --since "$2" api | grep --count "$1" || true)"
    restarts="$(docker inspect --format '{{.RestartCount}}' "$container")"
  done
}

# Usage: check_refused <message>. Docker restarts the API, and every start must be refused.
check_refused() {
  local since before
  before="$(snapshot)"
  since="$(date --utc +%Y-%m-%dT%H:%M:%S.%NZ)"
  "${compose[@]}" up --detach api > "$work_dir/run.log" 2>&1 \
    || { cat "$work_dir/run.log" >&2; fail "The containers could not be created."; }
  wait_for_messages "$1" "$since"
  "${compose[@]}" stop api > /dev/null 2>&1
  [[ "$(snapshot)" == "$before" ]] || fail "A refused start changed the storage or the database."
}

start_api() {
  "${compose[@]}" up --detach api > "$work_dir/run.log" 2>&1 \
    || { cat "$work_dir/run.log" >&2; fail "The API could not be started."; }
  find_api_port
  wait_until_ready
}

# Usage: accept_storage <expected exit code> <expected output> [code]
accept_storage() {
  local expected="$1" text="$2" status=0
  shift 2
  "${compose[@]}" run --rm -T migrate --accept-storage "$@" > "$work_dir/accept.log" 2> "$work_dir/run.log" \
    || status=$?
  if ((status != expected)) || ! grep --quiet "$text" "$work_dir/accept.log"; then
    cat "$work_dir/accept.log" "$work_dir/run.log" >&2
    fail "--accept-storage ended with $status instead of $expected, or without '$text'."
  fi
}

require_commands docker git curl jq
start_test identity
clone_repository
git -C "$checkout" checkout --quiet --detach "$(git -C "$repository_root" rev-parse HEAD)"
cp "$checkout/deploy/.env.example" "$checkout/deploy/.env"
set_env POSTGRES_PASSWORD "$(random_hex 24)"
set_env FILESENTRY_JWT_SIGNING_KEY "$(random_hex 48)"
configure_current_settings
use_current_compose
base_compose=("${compose[@]}")

log "Building and starting the stack. The first ClamAV start takes several minutes."
start_current_stack
create_samples
register_user alice
login alice
upload alice report.pdf
upload alice image.png
wait_for_status alice report.pdf Clean
wait_for_status alice image.png Clean
check_storage_maintenance

log "Running the command while the API runs."
accept_storage 1 "Stop the API first"
check_download alice report.pdf
log "Taking away a marker while the API runs."
marker="$storage/clean/.filesentry-storage"
run_in_storage "mv $marker $marker-aside" > /dev/null 2>&1
for request in "GET /api/v1/files/${file_ids[report.pdf]}/download" "DELETE /api/v1/files/${file_ids[report.pdf]}"; do
  as alice 503 "${request% *}" "${request#* }"
  [[ "$(body_value .code)" == STORAGE_NOT_VERIFIED ]] || fail "$request failed with an unexpected code."
done
as alice 503 POST /api/v1/files --form "file=@$samples/report.pdf"
[[ "$(body_value .code)" == STORAGE_NOT_VERIFIED ]] || fail "The upload failed with an unexpected code."
[[ "$("${compose[@]}" logs --no-color api)" == *"Storage is not verified"* ]] || fail "The API did not log the problem."
run_in_storage "mv $marker-aside $marker" > /dev/null 2>&1
check_download alice report.pdf
check_new_upload alice after-repair.pdf
as alice 204 DELETE "/api/v1/files/${file_ids[after-repair.pdf]}"

# --- docs/deployment.md: the API starts before the database ----------------------------------------------

log "Starting the API without the database."
"${compose[@]}" stop api postgresql > /dev/null 2>&1
since="$(date --utc +%Y-%m-%dT%H:%M:%S.%NZ)"
"${compose[@]}" up --detach --no-deps api > /dev/null 2>&1
wait_for_messages "database could not be used to check the storage" "$since"
"${compose[@]}" start postgresql > /dev/null 2>&1
deadline=$((SECONDS + 120))
# Docker gives the API a new port with each start.
until find_api_port 2> /dev/null \
  && curl -q --silent --fail --noproxy '*' --max-time 10 --output /dev/null "$base_url/health/ready"; do
  ((SECONDS < deadline)) || fail "The API did not start by itself after the database came back."
  sleep 1
done
check_download alice report.pdf
"${compose[@]}" stop api > /dev/null 2>&1

# --- A wrong volume is mounted -------------------------------------------------------------------

log "Starting with an empty volume."
use_volumes empty << 'YAML'
services:
  migrate:
    volumes: ["other-clean:/var/lib/filesentry/clean"]
  api:
    volumes: ["other-clean:/var/lib/filesentry/clean"]
volumes:
  other-clean:
YAML
check_refused "storage area Clean does not belong to this installation"

log "Starting with two volumes in each other's place."
use_volumes swapped << 'YAML'
services:
  migrate:
    volumes: ["filesentry-quarantine:/var/lib/filesentry/clean", "filesentry-clean:/var/lib/filesentry/quarantine"]
  api:
    volumes: ["filesentry-quarantine:/var/lib/filesentry/clean", "filesentry-clean:/var/lib/filesentry/quarantine"]
YAML
check_refused "storage area Quarantine does not belong to this installation"

log "Starting with a marker that cannot be read."
use_volumes
run_in_storage "chmod a-r $marker" > /dev/null 2>&1
check_refused "storage area Clean could not be checked, so it is uncertain"
run_in_storage "chmod --reference=$storage/temp/.filesentry-storage $marker" > /dev/null 2>&1

log "Mounting the right volumes again."
start_api
check_download alice report.pdf

# --- docs/upgrading.md: the first start after an upgrade ---------------------------------------------

log "Taking away the ID and all markers, as in an installation from before v1.2.0."
"${compose[@]}" stop api > /dev/null 2>&1
sql 'DELETE FROM "StorageIdentities"'
run_in_storage "rm $storage/*/.filesentry-storage" > /dev/null 2>&1
use_volumes upgrade << 'YAML'
services:
  migrate:
    volumes: ["upgrade-clean:/var/lib/filesentry/clean"]
  api:
    volumes: ["upgrade-clean:/var/lib/filesentry/clean"]
volumes:
  upgrade-clean:
YAML
check_refused "lists files in the storage area Clean, but none of them was found"
[[ -z "$(sql 'SELECT * FROM "StorageIdentities"')" ]] || fail "A refused first start stored an ID."
use_volumes
start_api
check_download alice report.pdf
run_in_storage "test -f $storage/temp/.filesentry-storage -a -f $storage/quarantine/.filesentry-storage -a -f $marker" \
  > /dev/null 2>&1 || fail "The first start after the upgrade did not create all markers."

# --- docs/backup-restore.md: move a volume to another disk --------------------------------------------

log "Moving clean storage to a new volume."
"${compose[@]}" stop api > /dev/null 2>&1
moved="$project-moved-clean"
docker volume create --label "com.docker.compose.project=$project" "$moved" > /dev/null
image="$(docker inspect --format '{{.Config.Image}}' "$("${compose[@]}" ps --all --quiet api)")"
copy() {
  docker run --rm --user root --volume "${project}_filesentry-clean:/from:ro" --volume "$moved:/to" \
    --entrypoint "$1" "$image" "${@:2}"
}
use_volumes moved << YAML
volumes:
  filesentry-clean:
    name: $moved
    external: true
YAML
# Without the hidden marker, the copy is not complete.
copy sh -c 'cp -a /from/*.quarantine /to/ && chown --reference=/from /to && chmod --reference=/from /to'
check_refused "storage area Clean does not belong to this installation"
copy cp -a /from/. /to/
start_api
check_download alice report.pdf
check_download alice image.png
check_stored_files 2
check_storage_maintenance

# --- The database and the files are from different times ---------------------------------------------

log "Combining an older database with the current files."
back_up
start_api
check_new_upload alice later.pdf
"${compose[@]}" down > /dev/null 2>&1
docker volume rm "${project}_postgres-data" > /dev/null
"${compose[@]}" up --detach --wait postgresql > /dev/null 2>&1
restore_database > "$work_dir/run.log" 2>&1 || { cat "$work_dir/run.log" >&2; fail "The database could not be restored."; }
# Older than the grace period of storage maintenance.
run_in_storage "touch --date '2 days ago' $storage/clean/${file_ids[later.pdf]//-/}.quarantine" > /dev/null 2>&1
# Both have the ID of this installation, so only storage maintenance notices it. Nothing is deleted.
start_api
expect_findings OrphanedFile=1
login alice
as alice 404 GET "/api/v1/files/${file_ids[later.pdf]}"
check_download alice report.pdf
unset 'file_ids[later.pdf]' 'file_owners[later.pdf]'

# --- docs/backup-restore.md: a volume is lost for good ------------------------------------------------

log "Losing clean storage."
"${compose[@]}" down > /dev/null 2>&1
docker volume rm "$moved" "${project}_filesentry-clean" > /dev/null
use_volumes
"${compose[@]}" up --detach --wait postgresql > /dev/null 2>&1
check_refused "storage area Clean does not belong to this installation"

before="$(snapshot)"
accepted_at() { sql 'SELECT "MarkersCreatedAtUtc" FROM "StorageIdentities"'; }
old_time="$(accepted_at)"
accept_storage 1 "Clean has no marker. None of the listed files is there"
grep --quiet "lists 2 stored files" "$work_dir/accept.log" || fail "The command does not show the number of stored files."
code="$(grep --only-matching --perl-regexp '(?<=--accept-storage )[0-9a-f]{8}$' "$work_dir/accept.log")"
accept_storage 1 "The code is not the one" 00000000
set_env FILESENTRY_STORAGE_MAINTENANCE_MODE Enforce
accept_storage 1 "Set it to ReportOnly first" "$code"
set_env FILESENTRY_STORAGE_MAINTENANCE_MODE ReportOnly
[[ "$(snapshot)" == "$before" ]] || fail "The command changed something without the right code."
check_refused "storage area Clean does not belong to this installation"

log "Accepting the empty volume."
accept_storage 0 "Accepted: Clean" "$code"
accept_storage 0 "There is nothing to accept" "$code"
[[ "$(sql "SELECT count(*) FROM \"AuditEvents\" WHERE \"EventType\" = 'StorageAccepted'")" == 1 ]] \
  || fail "The command did not leave exactly one audit event."
# Only the new marker was added, and the time of the acceptance changed.
new_time="$(accepted_at)"
[[ -n "$new_time" && "$new_time" != "$old_time" ]] || fail "The command did not store the time of the acceptance."
[[ "$(snapshot | grep --invert-match ' ./clean/.filesentry-storage$')" == "${before//"$old_time"/"$new_time"}" ]] \
  || fail "The command changed more than the marker and its time."

start_api
expect_findings MissingBytes=2
as alice 500 GET "/api/v1/files/${file_ids[report.pdf]}/download"
[[ "$(body_value .code)" == FILE_CONTENT_UNAVAILABLE ]] || fail "A lost file failed with an unexpected code."
as alice 200 GET "/api/v1/files/${file_ids[report.pdf]}"
as alice 204 DELETE "/api/v1/files/${file_ids[report.pdf]}"
check_new_upload alice new.pdf
check_ownership alice
