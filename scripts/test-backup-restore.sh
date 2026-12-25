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
back_up

# --- docs/backup-restore.md: restore ----------------------------------------------------------

log "Restoring into empty volumes with new passwords and keys."
remove_data
mv "$work_dir/service.header" "$work_dir/old-service.header"
set_new_secrets

restore_backup
! restore_database > /dev/null 2>&1 || fail "The database was restored a second time over existing data."
! restore_files > /dev/null 2>&1 || fail "The files were restored a second time over existing files."
if [[ -n "$fault" ]]; then inject_fault "$fault" report.pdf; fi

log "Comparing the restored files with the database."
check_stored_files 4

log "Checking the restored installation."
start_current_stack
request 401 GET /api/v1/files --header "@$work_dir/alice.header"
request 401 GET /api/v1/files --header "@$work_dir/old-service.header"
login alice
wait_for_status alice pending.pdf Clean
check_download alice pending.pdf
check_download alice report.pdf
check_download alice image.png
check_unavailable alice infected.pdf Infected
check_unavailable alice photo.jpg Deleted
check_download service other-user.pdf
check_ownership alice service
check_storage_maintenance

log "Uploading a file after the restore."
check_new_upload alice new.pdf
