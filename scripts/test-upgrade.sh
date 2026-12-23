#!/usr/bin/env bash
# Creates data with v1.0.0, follows docs/upgrading.md to the last commit, checks the data there,
# and rolls back to v1.0.0 from the backup. Keep the commands in step with that guide.
# Uses a disposable Compose project and removes it afterwards.
#
# Usage: scripts/test-upgrade.sh [--fault corrupt|missing|orphan]
#   --fault  damages the migrated storage before the new version starts; the test must then fail.
#
# v1.0.0 runs its API on the host, so this needs the .NET SDK that its global.json pins.

source "$(dirname "${BASH_SOURCE[0]}")/lib/stack-test.sh"

old_version=v1.0.0
fault=""
case "$#:$*" in
  0:) ;;
  '2:--fault corrupt' | '2:--fault missing' | '2:--fault orphan') fault="$2" ;;
  *) fail "Usage: $0 [--fault corrupt|missing|orphan]" ;;
esac

# v1.0.0 has fixed container names. Port 0 lets Docker pick free host ports.
use_v1_compose() {
  cat > "$work_dir/v1.override.yml" << YAML
services:
  postgresql:
    container_name: $project-v1-postgresql
  clamav:
    container_name: $project-v1-clamav
YAML
  compose=(docker compose --project-name "$project" --env-file "$checkout/deploy/.env"
    --file "$checkout/deploy/docker-compose.yml" --file "$work_dir/v1.override.yml")
}

start_v1_dependencies() {
  use_v1_compose
  "${compose[@]}" up --detach --wait --quiet-pull > "$work_dir/up.log" 2>&1 \
    || { tail --lines=40 "$work_dir/up.log" >&2; fail "The $old_version dependencies did not start."; }
  local postgres clamav
  postgres="$("${compose[@]}" port postgresql 5432)"
  clamav="$("${compose[@]}" port clamav 3310)"

  # A clean environment in Production mode keeps the user's exported settings and .NET User
  # Secrets, which may point to a real v1.0.0 deployment, away from this test.
  v1_environment=(env --ignore-environment "PATH=$PATH" "HOME=$HOME"
    ${DOTNET_ROOT:+"DOTNET_ROOT=$DOTNET_ROOT"}
    DOTNET_CLI_TELEMETRY_OPTOUT=true DOTNET_NOLOGO=true
    MSBUILDDISABLENODEREUSE=1 UseSharedCompilation=false
    ASPNETCORE_ENVIRONMENT=Production
    "ConnectionStrings__PostgreSql=Host=127.0.0.1;Port=${postgres##*:};Database=$database;Username=$database;Password=$database_password"
    "Jwt__SigningKey=$jwt_signing_key"
    "ClamAV__Port=${clamav##*:}")
}

# Usage: start_v1_api [environment settings]. The files go to the default ../../data.
start_v1_api() {
  : > "$work_dir/v1-api.log"
  (
    cd "$checkout/src/FileSentry.Api"
    exec "${v1_environment[@]}" "$@" dotnet bin/Release/net10.0/FileSentry.Api.dll --urls http://127.0.0.1:0
  ) > "$work_dir/v1-api.log" 2>&1 &
  background_pid=$!

  local deadline=$((SECONDS + 60))
  until base_url="$(grep --only-matching --max-count=1 'http://127\.0\.0\.1:[0-9]*' "$work_dir/v1-api.log")"; do
    kill -0 "$background_pid" 2> /dev/null || fail "The $old_version API stopped."
    ((SECONDS < deadline)) || fail "The $old_version API did not start."
    sleep 1
  done
  wait_until_ready
}

stop_v1_api() {
  kill "$background_pid"
  wait "$background_pid" || fail "The $old_version API did not stop cleanly."
  background_pid=""
}

sql() { "${compose[@]}" exec -T postgresql psql --username "$database" --no-align --tuples-only --command "$1"; }

# A run starts right after the API starts, because the override removes the delay. The start and
# the end must have the same id, because the log can also show the end of the run before the restart.
check_storage_maintenance() {
  local since deadline=$((SECONDS + 60)) log_lines="" run
  run='run ([0-9a-f]+) started in ReportOnly mode\..*run \1 completed in [0-9]+ ms: [^=]* Findings=([a-zA-Z0-9=,]+)'
  since="$(date --utc +%Y-%m-%dT%H:%M:%S.%NZ)"
  "${compose[@]}" restart api > /dev/null 2>&1
  until [[ "$log_lines" =~ $run ]]; do
    ((SECONDS < deadline)) || fail "Storage maintenance did not complete a run in ReportOnly mode: $log_lines"
    sleep 1
    log_lines="$("${compose[@]}" logs --no-color --no-log-prefix --since "$since" api | grep 'Storage maintenance run' || true)"
  done
  [[ "${BASH_REMATCH[2]}" == none ]] || fail "Storage maintenance reported findings: ${BASH_REMATCH[2]}"
  find_api_port
  wait_until_ready
}

require_commands docker git curl jq dotnet
git -C "$repository_root" rev-parse --quiet --verify "$old_version^{commit}" > /dev/null \
  || fail "The tag $old_version is missing. Run 'git fetch --tags' first."
start_test upgrade
clone_repository
new_commit="$(git -C "$repository_root" rev-parse HEAD)"

# --- The old installation -------------------------------------------------------------------

log "Building and starting $old_version. The first ClamAV start takes several minutes."
git -C "$checkout" checkout --quiet --detach "$old_version"
(cd "$checkout" && dotnet --version > /dev/null 2>&1) \
  || fail "$old_version needs the .NET SDK $(jq --raw-output .sdk.version "$checkout/global.json")."
database=filesentry
database_password="$(random_hex 24)"
jwt_signing_key="$(random_hex 48)"
cp "$checkout/deploy/.env.example" "$checkout/deploy/.env"
set_env POSTGRES_PASSWORD "$database_password"
set_env POSTGRES_PORT 0
set_env CLAMAV_PORT 0
start_v1_dependencies
(
  cd "$checkout"
  "${v1_environment[@]}" dotnet build src/FileSentry.Api --configuration Release
  "${v1_environment[@]}" dotnet tool restore
  "${v1_environment[@]}" dotnet ef database update --project src/FileSentry.Api --configuration Release --no-build
) > "$work_dir/v1-build.log" 2>&1 || { tail --lines=40 "$work_dir/v1-build.log" >&2; fail "$old_version did not build or migrate."; }

log "Creating data with $old_version."
create_samples
start_v1_api
register_user alice
register_user bob
login alice
login bob
upload alice report.pdf
upload alice image.png
upload alice photo.jpg
upload alice infected.pdf
upload bob other-user.pdf
wait_for_status alice report.pdf Clean
wait_for_status alice image.png Clean
wait_for_status alice photo.jpg Clean
wait_for_status alice infected.pdf Infected
wait_for_status bob other-user.pdf Clean
as alice 204 DELETE "/api/v1/files/${file_ids[photo.jpg]}"
stop_v1_api

# One upload is still waiting for its scan during the upgrade.
start_v1_api ScannerWorker__Enabled=false
login alice
upload alice pending.pdf
wait_for_status alice pending.pdf PendingScan
stop_v1_api

# --- docs/upgrading.md: back up and stop v1.0.0 ---------------------------------------------

log "Backing up and stopping $old_version."
backup="$work_dir/backup"
mkdir "$backup"
"${compose[@]}" exec -T postgresql pg_dump --username "$database" --format custom --file /tmp/filesentry.dump "$database"
"${compose[@]}" cp postgresql:/tmp/filesentry.dump "$backup/filesentry.dump" > /dev/null 2>&1
tar --create --gzip --file "$backup/filesentry-data.tar.gz" --directory "$checkout" data
"${compose[@]}" down > /dev/null 2>&1

# --- docs/upgrading.md: configure, copy the files, and start ---------------------------------

log "Upgrading to commit ${new_commit::12}."
git -C "$checkout" checkout --quiet --detach "$new_commit"
{ echo; grep '^FILESENTRY_' "$checkout/deploy/.env.example"; } >> "$checkout/deploy/.env"
set_env FILESENTRY_JWT_SIGNING_KEY "$jwt_signing_key"
configure_current_settings
use_current_compose
"${compose[@]}" build > "$work_dir/build.log" 2>&1 \
  || { tail --lines=40 "$work_dir/build.log" >&2; fail "The new version did not build."; }

# shellcheck disable=SC2016
copy_files='set -eu
cd /var/lib/filesentry
for area in quarantine clean; do
  if [ -n "$(ls -A $area)" ]; then echo "The $area volume is not empty." >&2; exit 1; fi
  cp -r --preserve=timestamps /old-data/$area/. $area/
  diff -r /old-data/$area $area
  find $area -type f -exec chmod 600 {} +
  chown -R "$APP_UID:$APP_UID" $area
done'
run_in_storage "$copy_files" --volume "$checkout/data:/old-data:ro" 2> "$work_dir/copy.log" \
  || { cat "$work_dir/copy.log" >&2; fail "The files could not be copied."; }
! run_in_storage "$copy_files" --volume "$checkout/data:/old-data:ro" > /dev/null 2>&1 \
  || fail "The copy command did not refuse volumes that already contain files."
if [[ -n "$fault" ]]; then inject_fault "$fault" report.pdf; fi
start_current_stack

# --- Checks on the new version ----------------------------------------------------------------

log "Checking the upgraded data."
expected_migrations="$(find "$checkout/src/FileSentry.Api/Persistence/Migrations" -name '*.Designer.cs' | wc --lines)"
[[ "$(sql 'SELECT count(*) FROM "__EFMigrationsHistory"')" == "$expected_migrations" ]] \
  || fail "The database does not have all $expected_migrations migrations."
login alice
login bob
as alice 200 GET /api/v1/files
[[ "$(body_value length)" == 5 ]] || fail "The new version does not list all 5 files of the first user."
check_download alice report.pdf
check_download alice image.png
check_download bob other-user.pdf
wait_for_status alice pending.pdf Clean
check_download alice pending.pdf
check_unavailable alice infected.pdf Infected
check_unavailable alice photo.jpg Deleted
as bob 404 GET "/api/v1/files/${file_ids[report.pdf]}/download"
retained_bytes="$(cat "$samples"/{report,pending}.pdf "$samples/image.png" | wc --bytes)"
as alice 200 GET /api/v1/files/usage
[[ "$(body_value .usedBytes)" == "$retained_bytes" ]] || fail "The storage usage does not match the upgraded files."
check_storage_maintenance

log "Uploading and deleting on the new version."
login alice
create_pdf "$samples/new.pdf" "$(random_hex 2048)"
upload alice new.pdf
wait_for_status alice new.pdf Clean
check_download alice new.pdf
as alice 204 DELETE "/api/v1/files/${file_ids[image.png]}"
check_unavailable alice image.png Deleted
check_storage_maintenance

# --- docs/upgrading.md: roll back --------------------------------------------------------------

log "Rolling back to $old_version from the backup."
"${compose[@]}" down > /dev/null 2>&1
git -C "$checkout" checkout --quiet --detach "$old_version"
rm --recursive "$checkout/data"
tar --extract --gzip --file "$backup/filesentry-data.tar.gz" --directory "$checkout"
start_v1_dependencies
"${compose[@]}" cp "$backup/filesentry.dump" postgresql:/tmp/filesentry.dump > /dev/null 2>&1
"${compose[@]}" exec -T postgresql dropdb --username "$database" "$database"
"${compose[@]}" exec -T postgresql createdb --username "$database" "$database"
"${compose[@]}" exec -T postgresql pg_restore --username "$database" --dbname "$database" --exit-on-error /tmp/filesentry.dump
start_v1_api
login alice
login bob
as alice 200 GET /api/v1/files
[[ "$(body_value length)" == 5 ]] || fail "The restored $old_version does not list the 5 files of the first user."
check_download alice report.pdf
check_download alice image.png
check_download bob other-user.pdf
wait_for_status alice pending.pdf Clean
check_download alice pending.pdf
stop_v1_api
