# shellcheck shell=bash
# Shared helpers for the scripts/test-*.sh files. Source it; do not run it.
#
# Everything a test creates carries one disposable Compose project name: containers, volumes,
# networks, the API image tag, and a temporary directory. The tests refuse to start when the
# project already exists, and cleanup removes only what carries that name. A test that runs
# several stacks at once has one project per stack, with the same prefix.

set -Eeuo pipefail
shopt -s inherit_errexit

repository_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
# The published image of v1.1.0. Its Git tag has the matching Compose files.
# shellcheck disable=SC2034 # used by the scripts
release_image=ghcr.io/keremy321/filesentry-api@sha256:92f6b7c112674ff324bf86f123b8f84b51efffdb56d41555516788c6c62d9ea6
project=""
projects=()
work_dir=""
checkout=""
compose=()
published_image=""
profile=""
base_url=""
project_claimed=false
background_pid=""
samples=""
backup=""
declare -A file_ids=() file_owners=()

log() { printf '[%(%H:%M:%S)T] %s\n' -1 "$*"; }

fail() {
  printf 'FAILED: %s\n' "$*" >&2
  exit 1
}

require_commands() {
  local command
  for command in "$@"; do
    command -v "$command" > /dev/null || fail "'$command' is required."
  done
  docker compose version > /dev/null || fail "Docker Compose v2 is required."
}

random_hex() { od --address-radix=n --format=x1 --read-bytes="$1" /dev/urandom | tr -d ' \n'; }

# Usage: start_test <name> [stack...]. FILESENTRY_TEST_PROJECT may set the project name, but only
# within the test prefix, so a real deployment such as "filesentry" can never be selected.
start_test() {
  project="${FILESENTRY_TEST_PROJECT:-filesentry-test-$1-$(random_hex 4)}"
  [[ "$project" =~ ^filesentry-test-[a-z0-9-]+$ ]] \
    || fail "FILESENTRY_TEST_PROJECT must match 'filesentry-test-[a-z0-9-]+'."
  shift
  if (($# > 0)); then projects=("${@/#/$project-}"); else projects=("$project"); fi

  # With FILESENTRY_TEST_IMAGE, the current version runs from that published image, for example a
  # release candidate, instead of a local build. The pulled image is not removed.
  published_image="${FILESENTRY_TEST_IMAGE:-}"
  # With FILESENTRY_TEST_PROFILE=low-resource, the current version runs with that optional Compose file.
  profile="${FILESENTRY_TEST_PROFILE:-}"

  # Exported variables would override the generated .env file.
  local variable
  for variable in "${!FILESENTRY_@}" "${!POSTGRES_@}" "${!CLAMAV_@}" "${!COMPOSE_@}"; do
    unset "$variable"
  done

  trap cleanup EXIT
  trap 'exit 130' INT
  trap 'exit 143' TERM

  local existing name
  existing="$(
    for name in "${projects[@]}"; do
      docker ps --all --quiet --filter "label=com.docker.compose.project=$name"
      docker ps --all --format '{{.Names}}' | grep "^${name}[-_]" || true
      docker volume ls --quiet --filter "label=com.docker.compose.project=$name"
      docker volume ls --quiet | grep "^${name}_" || true
      docker network ls --quiet --filter "label=com.docker.compose.project=$name"
      docker network ls --format '{{.Name}}' | grep "^${name}_" || true
    done
    docker image ls --quiet "filesentry-api:$project"
  )"
  [[ -z "$existing" ]] || fail "Project '$project' already exists. Nothing was changed."

  work_dir="$(mktemp --directory --tmpdir "$project.XXXXXXXX")"
  project_claimed=true
  log "Using the disposable project '$project'."
}

cleanup() {
  local exit_code=$?
  trap - EXIT
  trap '' INT TERM
  set +e

  if [[ -n "$background_pid" ]]; then
    kill "$background_pid" 2> /dev/null
    wait "$background_pid" 2> /dev/null
  fi

  if [[ "$project_claimed" == true ]]; then
    if ((exit_code != 0)) && ((${#compose[@]} > 0)); then
      printf '%s\n' '--- State at the failure ---' >&2
      "${compose[@]}" ps --all >&2
      "${compose[@]}" logs --no-color --tail 40 >&2
      if [[ -f "$work_dir/v1-api.log" ]]; then
        tail --lines=40 "$work_dir/v1-api.log" >&2
      fi
    fi

    log "Removing the project '$project'."
    local name label remaining=""
    for name in "${projects[@]}"; do
      label="label=com.docker.compose.project=$name"
      docker ps --all --quiet --filter "$label" | xargs --no-run-if-empty docker rm --force --volumes > /dev/null
      docker volume ls --quiet --filter "$label" | xargs --no-run-if-empty docker volume rm > /dev/null
      docker network ls --quiet --filter "$label" | xargs --no-run-if-empty docker network rm > /dev/null
      remaining+="$(docker ps --all --quiet --filter "$label"; docker volume ls --quiet --filter "$label")"
    done
    if [[ -n "$(docker image ls --quiet "filesentry-api:$project")" ]]; then
      docker image rm "filesentry-api:$project" > /dev/null
    fi
    rm --recursive --force -- "$work_dir"

    if [[ -e "$work_dir" || -n "$remaining" ]]; then
      printf "FAILED: Cleanup of project '%s' is incomplete.\n" "$project" >&2
      ((exit_code != 0)) || exit_code=1
    fi
  fi

  if ((exit_code == 0)); then log "PASSED"; else log "FAILED (exit code $exit_code)"; fi
  exit "$exit_code"
}

# Clones the repository, so the tests see only committed files and never the user's .env.
clone_repository() {
  checkout="$work_dir/checkout"
  if [[ -n "$(git -C "$repository_root" status --porcelain)" ]]; then
    log "WARNING: Uncommitted changes are not part of this test; it uses the last commit."
  fi
  git clone --quiet --no-checkout "$repository_root" "$checkout"
}

# Usage: set_env <key> <value>. Replaces a key that .env must already contain.
set_env() {
  local file="$checkout/deploy/.env"
  grep --quiet "^$1=" "$file" || fail "deploy/.env has no setting '$1'."
  sed --in-place "s|^$1=.*|$1=$2|" "$file"
}

# Fills in what the documentation asks the operator to replace.
configure_current_settings() {
  set_env FILESENTRY_SERVICE_ID "$(cat /proc/sys/kernel/random/uuid)"
  set_env FILESENTRY_SERVICE_API_KEY "$(random_hex 32)"
  set_env FILESENTRY_API_PORT 0 # Docker picks a free port.
  ! grep --quiet 'replace-with' "$checkout/deploy/.env" \
    || fail "deploy/.env still contains a placeholder."
}

# The override changes only what would collide with a real deployment on the same host (the
# fixed image tag), and makes storage maintenance run at once instead of after 5 minutes.
use_current_compose() {
  if [[ -n "$published_image" ]]; then
    use_published_compose "$published_image"
    return
  fi
  cat > "$work_dir/current.override.yml" << YAML
services:
  migrate:
    image: filesentry-api:$project
  api:
    image: filesentry-api:$project
    environment:
      StorageMaintenance__StartupDelaySeconds: "0"
YAML
  compose=(docker compose --project-name "$project" --env-file "$checkout/deploy/.env"
    --file "$checkout/deploy/docker-compose.yml" --file "$work_dir/current.override.yml")
  use_profile
}

use_profile() {
  if [[ -z "$profile" ]]; then return; fi
  log "Using the optional file 'docker-compose.$profile.yml'."
  compose+=(--file "$checkout/deploy/docker-compose.$profile.yml")
}

# Usage: use_published_compose <image>
use_published_compose() {
  log "Using the published image '$1'."
  set_env FILESENTRY_IMAGE "$1"
  cat > "$work_dir/current.override.yml" << YAML
services:
  api:
    environment:
      StorageMaintenance__StartupDelaySeconds: "0"
YAML
  compose=(docker compose --project-name "$project" --env-file "$checkout/deploy/.env"
    --file "$checkout/deploy/docker-compose.yml" --file "$checkout/deploy/docker-compose.published.yml"
    --file "$work_dir/current.override.yml")
  use_profile
}

# The first start downloads the ClamAV signatures, which can take several minutes. Compose
# starts the API only after ClamAV is healthy and the migration succeeded.
start_current_stack() {
  "${compose[@]}" up --detach --build --quiet-pull > "$work_dir/up.log" 2>&1 \
    || { tail --lines=40 "$work_dir/up.log" >&2; fail "The stack did not start."; }
  find_api_port
  wait_until_ready
}

find_api_port() { base_url="http://$("${compose[@]}" port api 8080)"; }

wait_until_ready() {
  local deadline=$((SECONDS + 120))
  until curl -q --silent --fail --noproxy '*' --max-time 10 --output /dev/null "$base_url/health/ready"; do
    ((SECONDS < deadline)) || fail "The API did not become ready."
    sleep 1
  done
}

sql() {
  # shellcheck disable=SC2016
  "${compose[@]}" exec -T postgresql sh -c \
    'psql --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" --quiet --no-align --tuples-only --set ON_ERROR_STOP=1' <<< "$1"
}

# The database must have exactly the migrations of the checked-out version.
check_migrations() {
  local expected actual
  expected="$(find "$checkout/src/FileSentry.Api/Persistence/Migrations" -name '*.Designer.cs' \
    -exec basename --suffix=.Designer.cs {} + | LC_ALL=C sort)"
  actual="$(sql 'SELECT "MigrationId" FROM "__EFMigrationsHistory"' | LC_ALL=C sort)"
  [[ -n "$expected" && "$actual" == "$expected" ]] \
    || fail "The database has other migrations than the checked-out version: ${actual//$'\n'/, }."
}

# Usage: request <expected-status> <method> <path> [curl arguments]. Leaves the response body
# in $work_dir/body. Credentials are passed in files, never as arguments or output.
request() {
  local expected="$1" method="$2" path="$3" status
  shift 3
  status="$(curl -q --silent --show-error --noproxy '*' --max-time 120 --request "$method" \
    --output "$work_dir/body" --write-out '%{http_code}' "$@" "$base_url$path")" \
    || fail "$method $path did not complete."
  [[ "$status" == "$expected" ]] \
    || fail "$method $path returned HTTP $status instead of $expected ($(jq --raw-output '.code // empty' "$work_dir/body" 2> /dev/null))."
}

body_value() { jq --exit-status --raw-output "$1" "$work_dir/body"; }

register_user() {
  jq --null-input --arg email "$1@example.test" --arg password "Aa1!$(random_hex 16)" \
    '{email: $email, password: $password}' > "$work_dir/$1.json"
  request 201 POST /api/v1/auth/register --header 'Content-Type: application/json' --data "@$work_dir/$1.json"
}

# Writes the authorization header of the user to a file for later requests.
login() {
  request 200 POST /api/v1/auth/login --header 'Content-Type: application/json' --data "@$work_dir/$1.json"
  printf 'Authorization: Bearer %s\n' "$(body_value .accessToken)" > "$work_dir/$1.header"
}

# Usage: as <user> <expected-status> <method> <path> [curl arguments]
as() {
  local user="$1" expected="$2" method="$3" path="$4"
  shift 4
  request "$expected" "$method" "$path" --header "@$work_dir/$user.header" "$@"
}

# The samples have random content, so every run and every file has its own SHA-256.
create_samples() {
  samples="$work_dir/samples"
  mkdir "$samples"
  create_pdf "$samples/report.pdf" "$(random_hex 2048)"
  create_pdf "$samples/pending.pdf" "$(random_hex 2048)"
  create_pdf "$samples/other-user.pdf" "$(random_hex 2048)"
  { printf '\x89PNG\r\n\x1a\n'; head --bytes=$((8 * 1024 * 1024)) /dev/urandom; } > "$samples/image.png"
  { printf '\xff\xd8\xff'; head --bytes=100000 /dev/urandom; printf '\xff\xd9'; } > "$samples/photo.jpg"
  create_infected_pdf "$samples/infected.pdf"
}

# The harmless EICAR test value, assembled here so that no file in the repository contains it.
create_infected_pdf() {
  # shellcheck disable=SC2016
  create_pdf "$1" \
    "$(printf '%s' 'X5O!P%@AP[4\PZX54(P^)7CC)7}$' 'EICAR-STANDARD-ANTIVIRUS-TEST-FILE' '!$H+H*')"
}

create_pdf() {
  printf '%%PDF-1.4\n1 0 obj\n<< /Length %d >>\nstream\n%s\nendstream\nendobj\ntrailer\n<< /Root 1 0 R >>\n%%%%EOF\n' \
    "${#2}" "$2" > "$1"
}

# Usage: create_docx <file> <number>. A document that becomes 20 MB larger for each number when ClamAV
# unpacks it, so the scan takes long.
create_docx() {
  python3 -I - "$1" "$2" << 'PYTHON'
import os, sys, zipfile
types = '<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/></Types>'
relationships = '<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="r" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/></Relationships>'
document = '<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body/></w:document>'
with zipfile.ZipFile(sys.argv[1], "w", zipfile.ZIP_DEFLATED) as file:
    file.writestr("[Content_Types].xml", types)
    file.writestr("_rels/.rels", relationships)
    file.writestr("word/document.xml", document)
    for number in range(int(sys.argv[2])):
        file.writestr(f"word/media/{number}.txt", os.urandom(1000).hex() * 10000)
PYTHON
}

sha256_of() { sha256sum "$1" | cut --delimiter=' ' --fields=1; }

# Usage: upload <user> <sample>. Later calls refer to the file by its sample name.
upload() {
  as "$1" 202 POST /api/v1/files --form "file=@$samples/$2"
  [[ "$(body_value .sha256)" == "$(sha256_of "$samples/$2")" ]] \
    || fail "The upload of $2 returned a different SHA-256."
  file_ids[$2]="$(body_value .fileId)"
  file_owners[$2]="$1"
}

# Usage: wait_for_status <user> <sample> <expected-status>
wait_for_status() {
  local status deadline=$((SECONDS + 180))
  while true; do
    as "$1" 200 GET "/api/v1/files/${file_ids[$2]}"
    status="$(body_value .status)"
    [[ "$status" != "$3" ]] || return 0
    [[ "$status" =~ ^(PendingScan|Scanning)$ ]] || fail "$2 is '$status' instead of '$3'."
    ((SECONDS < deadline)) || fail "$2 is still '$status' instead of '$3'."
    sleep 1
  done
}

# Usage: check_download <user> <sample>. Both the metadata and the bytes must match.
check_download() {
  local expected actual
  expected="$(sha256_of "$samples/$2")"
  as "$1" 200 GET "/api/v1/files/${file_ids[$2]}"
  [[ "$(body_value .status)" == Clean ]] || fail "$2 is '$(body_value .status)' instead of 'Clean'."
  [[ "$(body_value .sha256)" == "$expected" ]] || fail "$2 has a different SHA-256 in its metadata."
  as "$1" 200 GET "/api/v1/files/${file_ids[$2]}/download"
  actual="$(sha256_of "$work_dir/body")"
  [[ "$actual" == "$expected" ]] || fail "$2 was downloaded with SHA-256 $actual instead of $expected."
}

# Usage: check_unavailable <user> <sample> <status>. The file has the status, the right metadata,
# and no download.
check_unavailable() {
  wait_for_status "$1" "$2" "$3"
  [[ "$(body_value .sha256)" == "$(sha256_of "$samples/$2")" ]] || fail "$2 has a different SHA-256 in its metadata."
  as "$1" 409 GET "/api/v1/files/${file_ids[$2]}/download"
  [[ "$(body_value .code)" == FILE_NOT_CLEAN ]] || fail "The download of $2 failed with an unexpected code."
}

# Usage: check_new_upload <user> <sample>
check_new_upload() {
  create_pdf "$samples/$2" "$(random_hex 2048)"
  upload "$1" "$2"
  wait_for_status "$1" "$2" Clean
  check_download "$1" "$2"
}

# Usage: check_ownership <user>... Every user sees exactly their own uploads. The files of the others
# look as if they did not exist.
check_ownership() {
  local user file path own listed
  for user in "$@"; do
    own="$(for file in "${!file_owners[@]}"; do
      if [[ "${file_owners[$file]}" == "$user" ]]; then printf '%s\n' "${file_ids[$file]}"; fi
    done | sort)"
    as "$user" 200 GET /api/v1/files
    listed="$(body_value '.[].fileId' | sort)"
    [[ "$listed" == "$own" ]] || fail "The list of '$user' does not contain exactly the files of '$user'."
    for file in "${!file_owners[@]}"; do
      if [[ "${file_owners[$file]}" == "$user" ]]; then continue; fi
      path="/api/v1/files/${file_ids[$file]}"
      as "$user" 404 GET "$path"
      as "$user" 404 GET "$path/download"
      as "$user" 404 DELETE "$path"
    done
  done
}

check_storage_maintenance() { expect_findings none; }

# Usage: expect_findings <findings> [mode]
# A run starts right after the API starts, because the override removes the delay. The start and
# the end must have the same id, because the log can also show the end of the run before the restart.
expect_findings() {
  local mode="${2:-ReportOnly}" since deadline=$((SECONDS + 60)) log_lines="" run
  run='run ([0-9a-f]+) started in '"$mode"' mode\..*run \1 completed in [0-9]+ ms: [^=]* Findings=([^[:space:]]+)'
  since="$(date --utc +%Y-%m-%dT%H:%M:%S.%NZ)"
  "${compose[@]}" restart api > /dev/null 2>&1
  until [[ "$log_lines" =~ $run ]]; do
    ((SECONDS < deadline)) || fail "Storage maintenance did not complete a run in $mode mode: $log_lines"
    sleep 1
    log_lines="$("${compose[@]}" logs --no-color --no-log-prefix --since "$since" api | grep 'Storage maintenance run' || true)"
  done
  [[ "${BASH_REMATCH[2]}" == "$1" ]] \
    || fail "Storage maintenance reported the findings '${BASH_REMATCH[2]}' instead of '$1'."
  find_api_port
  wait_until_ready
}

# Runs a shell command as root in a one-off container that has the storage volumes.
# Usage: run_in_storage <command> [docker compose run arguments]
run_in_storage() {
  local command="$1"
  shift
  "${compose[@]}" run --rm --no-deps --user root --entrypoint sh "$@" migrate -c "$command"
}

# Usage: inject_fault <fault> <sample>. Damages the stored clean bytes, to prove that a test
# notices it.
inject_fault() {
  local path="/var/lib/filesentry/clean/${file_ids[$2]//-/}.quarantine"
  log "Injecting the fault '$1'. This test must now fail."
  case "$1" in
    corrupt) run_in_storage "test -f $path && printf '\\000' | dd of=$path bs=1 seek=100 conv=notrunc status=none" ;;
    missing) run_in_storage "rm $path" ;;
    orphan) run_in_storage "cp --preserve=ownership $path /var/lib/filesentry/clean/$(random_hex 16).quarantine" ;;
  esac
}

# --- Memory of the containers ------------------------------------------------------------------

# Usage: find_cgroup <service>. Sets REPLY to the directory in which the kernel shows the resource use
# of the container. It is read on the host, so that reading it costs the container nothing.
find_cgroup() {
  local id pid
  id="$("${compose[@]}" ps --quiet "$1")"
  pid="$(docker inspect --format '{{.State.Pid}}' "$id")"
  REPLY="/sys/fs/cgroup$(sed --quiet 's/^0:://p' "/proc/$pid/cgroup")"
  [[ -r "$REPLY/memory.stat" ]] \
    || fail "The resource use of the containers cannot be read. This needs cgroup v2 and a local Docker."
}

# Sets REPLY to the memory of a container in KiB that the system cannot take back: without the
# file cache, but with the shared memory of PostgreSQL, the memory of the kernel, and swap.
read_memory() {
  local key value sum=0
  if [[ -r "$1/memory.swap.current" ]]; then read -r sum < "$1/memory.swap.current"; fi
  while read -r key value; do
    case "$key" in
      anon | shmem | kernel) sum=$((sum + value)) ;;
      slab_reclaimable) sum=$((sum - value)) ;;
    esac
  done < "$1/memory.stat"
  REPLY=$((sum / 1024))
}

# --- docs/backup-restore.md. Keep the commands in step with that guide. --------------------------

# Saves the database and the files to $backup.
back_up() {
  backup="$work_dir/backup"
  (umask 077 && mkdir "$backup")
  "${compose[@]}" stop api > /dev/null 2>&1
  # shellcheck disable=SC2016
  "${compose[@]}" exec -T postgresql \
    sh -c 'pg_dump --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" --format custom' \
    > "$backup/database.dump"
  "${compose[@]}" run --rm --no-deps -T --entrypoint tar api \
    --create --directory /var/lib/filesentry --exclude='*.tmp' quarantine clean temp \
    > "$backup/files.tar" 2> "$work_dir/run.log" || { cat "$work_dir/run.log" >&2; fail "The files could not be saved."; }
  "${compose[@]}" exec -T postgresql pg_restore --list < "$backup/database.dump" > /dev/null
  tar --list --file "$backup/files.tar" > /dev/null
}

# The signatures are not part of a backup. Keeping them only saves the download.
remove_data() {
  local volume
  "${compose[@]}" down > /dev/null 2>&1
  for volume in postgres-data filesentry-temp filesentry-quarantine filesentry-clean; do
    docker volume rm "${project}_$volume" > /dev/null
  done
}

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

# Loads $backup into empty volumes.
restore_backup() {
  "${compose[@]}" up --detach --wait postgresql > /dev/null 2>&1
  restore_database > "$work_dir/run.log" 2>&1 || { cat "$work_dir/run.log" >&2; fail "The database could not be restored."; }
  restore_files > "$work_dir/run.log" 2>&1 || { cat "$work_dir/run.log" >&2; fail "The files could not be restored."; }
}

# Usage: check_stored_files <count>. Compares all stored files, also those that nobody can download,
# with the SHA-256 in the database.
check_stored_files() {
  local count
  sql "SELECT \"Sha256\" || '  ' || lower(\"StorageState\") || '/' || \"StorageName\"
    FROM \"FileRecords\"
    WHERE \"StorageState\" IN ('Quarantine', 'Clean');" > "$work_dir/expected.sha256"
  count="$(wc --lines < "$work_dir/expected.sha256")"
  [[ "$count" == "$1" ]] || fail "The database has $count stored files instead of $1."
  "${compose[@]}" run --rm --no-deps -T --workdir /var/lib/filesentry --entrypoint sha256sum api \
    --check --quiet - < "$work_dir/expected.sha256" 2> "$work_dir/run.log" \
    || { cat "$work_dir/run.log" >&2; fail "The stored files do not match the database."; }
}
