#!/usr/bin/env bash
# Backs up an installation of the last commit and restores it into empty volumes with new passwords
# and keys, as docs/backup-restore.md describes. Keep the commands in step with that guide.
# Uses a disposable Compose project and removes it afterwards.
#
# Usage: scripts/test-backup-restore.sh [--fault corrupt|missing|orphan]
#   --fault  damages the restored files before the checks; the test must then fail.

source "$(dirname "${BASH_SOURCE[0]}")/lib/stack-test.sh"

fault=""
case "$#:$*" in
  0:) ;;
  '2:--fault corrupt' | '2:--fault missing' | '2:--fault orphan') fault="$2" ;;
  *) fail "Usage: $0 [--fault corrupt|missing|orphan]" ;;
esac

# A backup does not contain these. A restored installation works with new ones.
set_new_secrets() {
  local service_api_key
  service_api_key="$(random_hex 32)"
  set_env POSTGRES_PASSWORD "$(random_hex 24)"
  set_env FILESENTRY_JWT_SIGNING_KEY "$(random_hex 48)"
  set_env FILESENTRY_SERVICE_API_KEY "$service_api_key"
  printf 'X-Api-Key: %s\n' "$service_api_key" > "$work_dir/service.header"
}

require_commands docker git curl jq
start_test restore
clone_repository
git -C "$checkout" checkout --quiet --detach "$(git -C "$repository_root" rev-parse HEAD)"

cp "$checkout/deploy/.env.example" "$checkout/deploy/.env"
# The second call replaces the generated service key with one that the test knows.
set_new_secrets
configure_current_settings
set_new_secrets
use_current_compose

log "Building and starting the stack. The first ClamAV start takes several minutes."
start_current_stack

log "Creating data."
create_samples
register_user alice
login alice
upload alice report.pdf
upload alice image.png
upload alice photo.jpg
upload alice infected.pdf
upload service other-user.pdf
wait_for_status alice report.pdf Clean
wait_for_status alice image.png Clean
wait_for_status alice photo.jpg Clean
wait_for_status alice infected.pdf Infected
wait_for_status service other-user.pdf Clean
as alice 204 DELETE "/api/v1/files/${file_ids[photo.jpg]}"

# One upload is still waiting for its scan during the backup.
cat > "$work_dir/no-scans.override.yml" << 'YAML'
services:
  api:
    environment:
      ScannerWorker__Enabled: "false"
YAML
"${compose[@]}" --file "$work_dir/no-scans.override.yml" up --detach api > /dev/null 2>&1
find_api_port
wait_until_ready
upload alice pending.pdf
wait_for_status alice pending.pdf PendingScan

# --- docs/backup-restore.md: back up ----------------------------------------------------------

log "Backing up."
backup="$work_dir/backup"
(umask 077 && mkdir "$backup")
"${compose[@]}" stop api > /dev/null 2>&1
# shellcheck disable=SC2016
"${compose[@]}" exec -T postgresql \
  sh -c 'pg_dump --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" --format custom' \
  > "$backup/database.dump"
"${compose[@]}" run --rm --no-deps -T --entrypoint tar api \
  --create --directory /var/lib/filesentry quarantine clean \
  > "$backup/files.tar" 2> "$work_dir/run.log" || { cat "$work_dir/run.log" >&2; fail "The files could not be saved."; }
"${compose[@]}" exec -T postgresql pg_restore --list < "$backup/database.dump" > /dev/null
tar --list --file "$backup/files.tar" > /dev/null

# --- docs/backup-restore.md: restore ----------------------------------------------------------

# The signatures are not part of a backup. Keeping them only saves the download.
log "Restoring into empty volumes with new passwords and keys."
"${compose[@]}" down > /dev/null 2>&1
for volume in postgres-data filesentry-temp filesentry-quarantine filesentry-clean; do
  docker volume rm "${project}_$volume" > /dev/null
done
mv "$work_dir/service.header" "$work_dir/old-service.header"
set_new_secrets

"${compose[@]}" up --detach --wait postgresql > /dev/null 2>&1
restore_database() {
  # shellcheck disable=SC2016
  "${compose[@]}" exec -T postgresql \
    sh -c 'pg_restore --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" --no-owner --single-transaction' \
    < "$backup/database.dump"
}
restore_files() {
  "${compose[@]}" run --rm --no-deps -T --entrypoint tar api \
    --extract --preserve-permissions --keep-old-files --directory /var/lib/filesentry \
    < "$backup/files.tar"
}
restore_database > "$work_dir/run.log" 2>&1 || { cat "$work_dir/run.log" >&2; fail "The database could not be restored."; }
restore_files > "$work_dir/run.log" 2>&1 || { cat "$work_dir/run.log" >&2; fail "The files could not be restored."; }
! restore_database > /dev/null 2>&1 || fail "The database was restored a second time over existing data."
! restore_files > /dev/null 2>&1 || fail "The files were restored a second time over existing files."
if [[ -n "$fault" ]]; then inject_fault "$fault" report.pdf; fi

log "Comparing the restored files with the database."
# shellcheck disable=SC2016
"${compose[@]}" exec -T postgresql \
  sh -c 'psql --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" --no-align --tuples-only' \
  > "$backup/expected.sha256" << 'SQL'
SELECT "Sha256" || '  ' || lower("StorageState") || '/' || "StorageName"
FROM "FileRecords"
WHERE "StorageState" IN ('Quarantine', 'Clean');
SQL
[[ "$(wc --lines < "$backup/expected.sha256")" == 4 ]] || fail "The restored database does not have 4 stored files."
"${compose[@]}" run --rm --no-deps -T --workdir /var/lib/filesentry --entrypoint sha256sum api \
  --check --quiet - < "$backup/expected.sha256" 2> "$work_dir/run.log" \
  || { cat "$work_dir/run.log" >&2; fail "The restored files do not match the database."; }

log "Checking the restored installation."
start_current_stack
request 401 GET /api/v1/files --header "@$work_dir/alice.header"
request 401 GET /api/v1/files --header "@$work_dir/old-service.header"
login alice
wait_for_status alice pending.pdf Clean
check_download alice pending.pdf
as alice 200 GET /api/v1/files
[[ "$(body_value length)" == 5 ]] || fail "The API does not list all 5 files of the first user."
check_download alice report.pdf
check_download alice image.png
check_unavailable alice infected.pdf Infected
check_unavailable alice photo.jpg Deleted
check_download service other-user.pdf
as service 404 GET "/api/v1/files/${file_ids[report.pdf]}/download"
check_storage_maintenance

log "Uploading a file after the restore."
create_pdf "$samples/new.pdf" "$(random_hex 2048)"
upload alice new.pdf
wait_for_status alice new.pdf Clean
check_download alice new.pdf
