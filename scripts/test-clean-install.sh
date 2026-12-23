#!/usr/bin/env bash
# Installs the last commit from a clean clone, as the README describes, and tests upload, scan,
# download, delete, and restart. Uses a disposable Compose project and removes it afterwards.
#
# Usage: scripts/test-clean-install.sh [--fault corrupt|missing]
#   --fault  damages a stored file before the restart; the test must then fail.

source "$(dirname "${BASH_SOURCE[0]}")/lib/stack-test.sh"

fault=""
case "$#:$*" in
  0:) ;;
  '2:--fault corrupt' | '2:--fault missing') fault="$2" ;;
  *) fail "Usage: $0 [--fault corrupt|missing]" ;;
esac

require_commands docker git curl jq
start_test install
clone_repository
git -C "$checkout" checkout --quiet --detach "$(git -C "$repository_root" rev-parse HEAD)"

cp "$checkout/deploy/.env.example" "$checkout/deploy/.env"
set_env POSTGRES_PASSWORD "$(random_hex 24)"
set_env FILESENTRY_JWT_SIGNING_KEY "$(random_hex 48)"
configure_current_settings
use_current_compose

log "Building and starting the stack. The first ClamAV start takes several minutes."
start_current_stack
request 401 GET /api/v1/files

log "Uploading files and waiting for the scans."
create_samples
register_user alice
login alice
upload alice report.pdf
upload alice image.png
upload alice photo.jpg
upload alice infected.pdf
wait_for_status alice report.pdf Clean
wait_for_status alice image.png Clean
wait_for_status alice photo.jpg Clean
check_download alice report.pdf
check_download alice image.png
check_unavailable alice infected.pdf Infected

log "Deleting a file."
as alice 204 DELETE "/api/v1/files/${file_ids[photo.jpg]}"
check_unavailable alice photo.jpg Deleted

log "Removing the containers and starting them again on the same volumes."
"${compose[@]}" down > /dev/null 2>&1
if [[ -n "$fault" ]]; then inject_fault "$fault" report.pdf; fi
start_current_stack
login alice
as alice 200 GET /api/v1/files
[[ "$(body_value length)" == 4 ]] || fail "The restarted stack does not list 4 files."
check_download alice report.pdf
check_download alice image.png
check_unavailable alice infected.pdf Infected
check_unavailable alice photo.jpg Deleted

log "Uploading a file after the restart."
upload alice other-user.pdf
wait_for_status alice other-user.pdf Clean
check_download alice other-user.pdf
