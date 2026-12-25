#!/usr/bin/env bash
# Compares the resource use and the speed of two versions of the complete default deployment, and
# fails when the candidate breaks a budget. docs/performance.md explains the method and the budgets.
# Both stacks run at the same time in disposable Compose projects, and the measurements alternate
# between them. Nothing else should run on the machine.
#
# Usage: scripts/benchmark.sh [options]
#   --candidate <version>        what to check; the default is "local"
#   --baseline <version>         what to compare it with; the default is "v1.1.0"
#   --candidate-override <file>  one more Compose file for this side, for example to test a setting
#   --baseline-override <file>
#   --short                      fewer rounds and files, for the weekly run
#   --output <directory>         also save the report and every single value there
#   --fault                      the candidate is a slower and larger v1.1.0; the test must then fail
#
# A version is "v1.1.0" (the published image and the Compose files of that tag), "local" (built from
# the last commit), or an image. An image runs with the Compose files of the last commit.

source "$(dirname "${BASH_SOURCE[0]}")/lib/stack-test.sh"

release_image=ghcr.io/keremy321/filesentry-api@sha256:92f6b7c112674ff324bf86f123b8f84b51efffdb56d41555516788c6c62d9ea6
sides=(baseline candidate)
containers=(api clamav postgresql)
declare -A version=([baseline]=v1.1.0 [candidate]=local) override=() image=() cgroup=() cpu_before=()
command_line="scripts/benchmark.sh"
output=""
mode=full
fault=false

while (($# > 0)); do
  case "$1" in
    --short | --fault)
      if [[ "$1" == --short ]]; then mode=short; else fault=true; fi
      command_line+=" $1"
      ;;
    --baseline | --candidate | --baseline-override | --candidate-override | --output)
      [[ -n "${2:-}" ]] || fail "$1 needs a value."
      # The report can be published, so it shows no local paths.
      case "$1" in
        --output) ;;
        *-override) command_line+=" $1 ${2##*/}" ;;
        *) command_line+=" $1 $2" ;;
      esac
      case "$1" in
        --output) output="$(realpath --canonicalize-missing "$2")" ;;
        *-override)
          [[ -f "$2" ]] || fail "'$2' does not exist."
          side="${1#--}"
          override[${side%-override}]="$(realpath "$2")"
          ;;
        *) version[${1#--}]="$2" ;;
      esac
      shift
      ;;
    *) fail "Unknown option '$1'. The options are described at the top of $0." ;;
  esac
  shift
done

# The number of rounds must be even: the side that is measured second has a small disadvantage, and
# the median cancels it only if each side is second equally often.
rounds=4
if [[ "$mode" == full ]]; then
  idle_seconds=60 single_files=30 small_files=200 large_files=15 backlog_files=1000
else
  idle_seconds=30 single_files=15 small_files=200 large_files=10 backlog_files=0
fi
reload_rounds=2 # a reload takes long, and its memory hardly varies
settle_seconds=20
small_bytes=100000
large_bytes=$((8 * 1024 * 1024))

# --- The two stacks ---------------------------------------------------------------------------

resolve_image() {
  local side="$1"
  case "${version[$side]}" in
    v1.1.0) image[$side]="$release_image" ;;
    local)
      image[$side]="filesentry-api:$project"
      if [[ -z "$(docker image ls --quiet "${image[$side]}")" ]]; then
        log "Building the last commit."
        git -C "$repository_root" archive HEAD \
          | docker build --quiet --file src/FileSentry.Api/Dockerfile --tag "${image[$side]}" - > /dev/null
      fi
      ;;
    *) image[$side]="${version[$side]}" ;;
  esac
  docker image inspect "${image[$side]}" > /dev/null 2>&1 || docker pull --quiet "${image[$side]}" > /dev/null
}

# The same application without precompiled and optimized code, with more memory before a garbage
# collection, more frequent polling, and 20 MB more to download.
build_fault_image() {
  log "Building a slower and larger v1.1.0. This test must now fail."
  image[candidate]="filesentry-api:$project"
  docker build --quiet --tag "${image[candidate]}" - > /dev/null << DOCKERFILE
FROM $release_image
ENV DOTNET_ReadyToRun=0 DOTNET_TC_CallCountingDelayMs=7FFFFFFF DOTNET_GCgen0size=8000000 ScannerWorker__PollingIntervalMilliseconds=100
RUN head -c 20000000 /dev/urandom > /app/ballast
DOCKERFILE
}

# Prepares the installation of one side as the documentation describes.
prepare_side() {
  local side="$1" files=HEAD
  if [[ "${version[$side]}" == v1.1.0 ]]; then
    files=v1.1.0
    git -C "$repository_root" rev-parse --quiet --verify "$files^{commit}" > /dev/null \
      || fail "The Git tag $files is missing."
  fi
  checkout="$work_dir/$side"
  mkdir "$checkout"
  git -C "$repository_root" archive "$files" deploy | tar --extract --directory "$checkout"
  cp "$checkout/deploy/.env.example" "$checkout/deploy/.env"
  set_env POSTGRES_PASSWORD "$(random_hex 24)"
  set_env FILESENTRY_JWT_SIGNING_KEY "$(random_hex 48)"
  set_env FILESENTRY_IMAGE "${image[$side]}"
  configure_current_settings
}

# The only change to the default configuration: a load needs more than 10 uploads per minute. The
# limit is a number in memory, so it does not change the resource use.
write_load_override() {
  cat > "$work_dir/load.override.yml" << 'YAML'
services:
  api:
    environment:
      UploadRateLimit__PermitLimit: "1000"
YAML
}

use_side() {
  local side="$1"
  compose=(docker compose --project-name "$project-$side" --env-file "$work_dir/$side/deploy/.env"
    --file "$work_dir/$side/deploy/docker-compose.yml"
    --file "$work_dir/$side/deploy/docker-compose.published.yml"
    --file "$work_dir/load.override.yml")
  if [[ -n "${override[$side]:-}" ]]; then compose+=(--file "${override[$side]}"); fi
  if [[ -f "$work_dir/$side/url" ]]; then base_url="$(< "$work_dir/$side/url")"; fi
}

# The signatures are downloaded once and copied, so both sides scan with the same version.
download_signatures() {
  log "Downloading the ClamAV signatures."
  use_side baseline
  "${compose[@]}" up --detach --wait --quiet-pull clamav > "$work_dir/up.log" 2>&1 \
    || { tail --lines=40 "$work_dir/up.log" >&2; fail "ClamAV did not start."; }
  use_side candidate
  "${compose[@]}" run --rm --no-deps --entrypoint sh \
    --volume "$project-baseline_clamav-signatures:/from:ro" clamav \
    -c 'cp -a /from/. /var/lib/clamav/' > "$work_dir/up.log" 2>&1 \
    || { tail --lines=40 "$work_dir/up.log" >&2; fail "The signatures were not copied."; }
  use_side baseline
  signatures="$(signature_version)"
}

signature_version() { "${compose[@]}" exec -T clamav clamdscan --version | tr -d '\r'; }

# ClamAV looks for new signatures by itself. Other signatures need other time and memory.
check_signatures() {
  local side current
  for side in "${sides[@]}"; do
    use_side "$side"
    current="$(signature_version)"
    [[ "$current" == "$signatures" ]] \
      || fail "The signatures of the $side changed from '$signatures' to '$current'. Run the benchmark again."
  done
}

# --- Measurements -----------------------------------------------------------------------------

# Usage: record <side> <metric> <value>. Every value of a run is one line.
record() { printf '%s\t%s\t%s\t%s\n' "$1" "$round" "$2" "$3" >> "$work_dir/results.tsv"; }

sql() {
  # shellcheck disable=SC2016
  "${compose[@]}" exec -T postgresql sh -c \
    'psql --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" --quiet --no-align --tuples-only --set ON_ERROR_STOP=1' <<< "$1"
}

milliseconds() { printf '%s\n' "$((${EPOCHREALTIME/[.,]/} / 1000))"; }

# Waits until the API is ready and sets REPLY to the seconds since the given time.
wait_for_api() {
  local side="$1" start="$2" end deadline=$((SECONDS + 120))
  find_api_port
  until curl -q --silent --fail --noproxy '*' --max-time 10 --output /dev/null "$base_url/health/ready"; do
    ((SECONDS < deadline)) || fail "The API did not become ready."
    sleep 0.05
  done
  end="$(milliseconds)"
  printf '%s' "$base_url" > "$work_dir/$side/url"
  find_cgroups "$side"
  REPLY="$(jq --null-input "($end - $start) / 1000")"
}

# The numbers come from the files of the kernel for each container. They are read on the host, so
# that reading them costs the containers nothing.
find_cgroups() {
  local side="$1" container id pid
  for container in "${containers[@]}"; do
    id="$("${compose[@]}" ps --quiet "$container")"
    pid="$(docker inspect --format '{{.State.Pid}}' "$id")"
    cgroup[$side.$container]="/sys/fs/cgroup$(sed --quiet 's/^0:://p' "/proc/$pid/cgroup")"
    [[ -r "${cgroup[$side.$container]}/memory.stat" ]] \
      || fail "The resource use of the containers cannot be read. This needs cgroup v2 and a local Docker."
  done
}

# A container that was stopped for lack of memory, also only in part, makes the numbers useless.
check_containers() {
  local side="$1" container
  use_side "$side"
  for container in "${containers[@]}"; do
    [[ "$(docker inspect --format '{{.State.Status}} {{.RestartCount}}' "$("${compose[@]}" ps --all --quiet "$container")")" == "running 0" ]] \
      || fail "The container '$container' of the $side stopped by itself."
    grep --quiet '^oom_kill 0$' "${cgroup[$side.$container]}/memory.events" \
      || fail "The container '$container' of the $side ran out of memory."
  done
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

# Usage: start_memory_samples <side>...
start_memory_samples() {
  : > "$work_dir/memory"
  while true; do
    for side in "$@"; do
      line="$side" total=0
      for container in "${containers[@]}"; do
        read_memory "${cgroup[$side.$container]}"
        line+=" $REPLY"
        total=$((total + REPLY))
      done
      printf '%s %s\n' "$line" "$total"
    done
    sleep 0.2
  done >> "$work_dir/memory" &
  background_pid=$!
}

# Usage: record_memory <metric> <side>... Records the median and the highest sample in MiB. The
# total is the highest sum at one moment, not the sum of the highest values.
record_memory() {
  local metric="$1" side column names=("${containers[@]}" total) median highest
  shift
  kill "$background_pid"
  wait "$background_pid" 2> /dev/null || true
  background_pid=""
  for side in "$@"; do
    for column in "${!names[@]}"; do
      read -r median highest < <(
        awk -v side="$side" -v column=$((column + 2)) '$1 == side && NF == 5 { print $column / 1024 }' "$work_dir/memory" \
          | sort --numeric-sort | awk '{ value[NR] = $1 } END { print value[int((NR + 1) / 2)], value[NR] }')
      record "$side" "$metric.memory.${names[column]}" "$median"
      record "$side" "$metric.peak.${names[column]}" "$highest"
    done
    check_containers "$side"
  done
}

read_cpu() {
  local key
  while read -r key REPLY; do
    [[ "$key" != usage_usec ]] || return 0
  done < "${cgroup[$1]}/cpu.stat"
}

start_cpu() {
  local container
  for container in "${containers[@]}"; do
    read_cpu "$1.$container"
    cpu_before[$1.$container]="$REPLY"
  done
}

# Usage: record_cpu <side> <metric> <divisor>. Divides the used microseconds.
record_cpu() {
  local side="$1" metric="$2" divisor="$3" container used total=0
  for container in "${containers[@]}"; do
    read_cpu "$side.$container"
    used=$((REPLY - cpu_before[$side.$container]))
    total=$((total + used))
    record "$side" "$metric.$container" "$(jq --null-input "$used / $divisor")"
  done
  record "$side" "$metric.total" "$(jq --null-input "$total / $divisor")"
}

# Usage: create_files <count> <bytes>. Random content, because ClamAV remembers files it has seen.
# Writes them to the disk at once, so that this does not slow down the first side.
create_files() {
  local number
  rm --recursive --force "$work_dir/files"
  mkdir "$work_dir/files"
  for ((number = 0; number < $1; number++)); do
    { printf '\x89PNG\r\n\x1a\n'; head --bytes="$2" /dev/urandom; } > "$work_dir/files/$number.png"
  done
  sync
}

# Usage: upload_files <side> <metric> <parallel uploads> <file>...
upload_files() {
  local side="$1" metric="$2" parallel="$3" status seconds
  shift 3
  printf '%s\n' "$@" | xargs --max-procs="$parallel" --replace \
    curl -q --silent --show-error --noproxy '*' --max-time 120 --output /dev/null \
    --write-out '%{http_code} %{time_total}\n' --header "@$work_dir/$side-$round.header" \
    --form 'file=@{}' "$base_url/api/v1/files" > "$work_dir/uploads"
  while read -r status seconds; do
    [[ "$status" == 202 ]] || fail "An upload returned HTTP $status."
    record "$side" "$metric" "$(jq --null-input "$seconds * 1000")"
  done < "$work_dir/uploads"
}

# Waits in one statement, because every new database session costs CPU time that would count.
wait_for_scans() {
  sql "DO \$\$ BEGIN
    FOR attempt IN 1..6000 LOOP
      IF NOT EXISTS (SELECT FROM \"FileRecords\" WHERE \"Status\" IN ('PendingScan', 'Scanning')) THEN RETURN; END IF;
      PERFORM pg_sleep(0.2);
    END LOOP;
    RAISE EXCEPTION 'The scans did not finish in time.';
  END \$\$;"
  [[ "$(sql "SELECT count(*) FROM \"FileRecords\" WHERE \"Status\" <> 'Clean' OR \"ScanAttemptCount\" <> 1")" == 0 ]] \
    || fail "A scan failed or was repeated, so the measurement is not valid."
}

# Usage: record_query <side> <metric> <query>. Records every row.
record_query() {
  local value rows
  rows="$(sql "$3")"
  while read -r value; do record "$1" "$2" "$value"; done <<< "$rows"
}

measure_start() {
  local start
  use_side "$1"
  "${compose[@]}" down > /dev/null 2>&1
  start="$(milliseconds)"
  "${compose[@]}" up --detach --quiet-pull > "$work_dir/up.log" 2>&1 \
    || { tail --lines=40 "$work_dir/up.log" >&2; fail "The stack did not start."; }
  wait_for_api "$1" "$start"
  record "$1" start "$REPLY"
}

restart_api() {
  local start container
  use_side "$1"
  container="$("${compose[@]}" ps --quiet api)"
  start="$(milliseconds)"
  docker restart "$container" > /dev/null
  wait_for_api "$1" "$start"
}

measure_restart() {
  restart_api "$1"
  record "$1" restart "$REPLY"
}

# Both sides at the same time, so they see the same conditions.
measure_idle() {
  local side start elapsed
  sleep "$settle_seconds"
  start_memory_samples "${order[@]}"
  start="$(milliseconds)"
  for side in "${order[@]}"; do start_cpu "$side"; done
  sleep "$idle_seconds"
  elapsed=$(($(milliseconds) - start))
  for side in "${order[@]}"; do record_cpu "$side" idle.cpu "($elapsed * 10)"; done # percent of one core
  record_memory idle "${order[@]}"
}

# One file at a time. The worker sleeps for one second after each file and each look for work. With
# an upload every 1.4 seconds, the uploads spread evenly over that second.
measure_single_files() {
  local side number since start pause
  create_files "$single_files" "$small_bytes"
  since="$(sql 'SELECT now()')" # both databases use the clock of this host
  start="$(milliseconds)"
  for ((number = 0; number < single_files; number++)); do
    pause=$((start + number * 1400 - $(milliseconds)))
    if ((pause > 0)); then sleep "$(printf '%d.%03d' $((pause / 1000)) $((pause % 1000)))"; fi
    for side in "${order[@]}"; do
      use_side "$side"
      upload_files "$side" single.upload 1 "$work_dir/files/$number.png"
    done
  done
  for side in "${order[@]}"; do
    use_side "$side"
    wait_for_scans
    record_query "$side" single.clean "SELECT 1000 * extract(epoch FROM \"UpdatedAtUtc\" - \"CreatedAtUtc\")
      FROM \"FileRecords\" WHERE \"CreatedAtUtc\" > '$since'"
  done
}

# Usage: measure_load <side> <metric>. Uploads the prepared files, 4 at once. The uploads are
# faster than the scans, so most files wait in the backlog.
measure_load() {
  local side="$1" metric="$2" since files=("$work_dir"/files/*.png)
  use_side "$side"
  since="$(sql 'SELECT now()')"
  start_memory_samples "$side"
  start_cpu "$side"
  upload_files "$side" "$metric.upload" 4 "${files[@]}"
  wait_for_scans
  record_cpu "$side" "$metric.cpu" "(1000 * ${#files[@]})" # milliseconds per file
  record_memory "$metric" "$side"
  record_query "$side" "$metric.scan" "SELECT 1000 * extract(epoch FROM \"CompletedAtUtc\" - \"StartedAtUtc\")
    FROM \"ScanAttempts\" WHERE \"StartedAtUtc\" > '$since'"
  # From the first scan, because the worker can sleep for up to a second before it.
  record_query "$side" "$metric.throughput" "SELECT count(*) / extract(epoch FROM max(\"UpdatedAtUtc\") -
    (SELECT min(\"StartedAtUtc\") FROM \"ScanAttempts\" WHERE \"StartedAtUtc\" > '$since'))
    FROM \"FileRecords\" WHERE \"CreatedAtUtc\" > '$since'"
}

# ClamAV keeps the old signatures until the new ones are loaded.
measure_reload() {
  local side="$1" container since start deadline=$((SECONDS + 180))
  use_side "$side"
  container="$("${compose[@]}" ps --quiet clamav)"
  since="$(date --utc +%Y-%m-%dT%H:%M:%S.%NZ)"
  start="$(milliseconds)"
  start_memory_samples "$side"
  "${compose[@]}" exec -T clamav clamdscan --reload > /dev/null
  until docker logs --since "$since" "$container" 2>&1 | grep --quiet 'Database correctly reloaded'; do
    ((SECONDS < deadline)) || { check_containers "$side"; fail "ClamAV did not reload its signatures."; }
    sleep 0.5
  done
  record "$side" reload.seconds "$(jq --null-input "($(milliseconds) - $start) / 1000")"
  sleep 2
  record_memory reload "$side"
}

# --- Report -----------------------------------------------------------------------------------

# shellcheck disable=SC2016
describe_side() {
  local side="$1" id
  id="$(docker image inspect --format '{{if .RepoDigests}}{{index .RepoDigests 0}}{{else}}{{.Id}}{{end}}' "${image[$side]}")"
  use_side "$side"
  printf -- '- %s: `%s`, image `%s`' "${side^}" "${version[$side]}" "$id"
  if [[ -n "${override[$side]:-}" ]]; then printf ', with `%s`' "${override[$side]##*/}"; fi
  if [[ "$side" == candidate && "$fault" == true ]]; then printf ', made slower and larger on purpose'; fi
  printf '\n'
  "${compose[@]}" config --format json \
    | jq --raw-output '.services | to_entries[] | select(.key == "clamav" or .key == "postgresql") | "  - `\(.value.image)`"'
}

# Prints the time in which the processors worked for other virtual machines, and the whole time.
read_steal() { awk '/^cpu / { for (i = 2; i <= 9; i++) total += $i; print $9, total }' /proc/stat; }

# shellcheck disable=SC2016
write_report() {
  local steal total
  read -r steal total < <(read_steal)
  printf '# Benchmark of %(%F)T\n\n' -1
  printf -- '- Command: `%s`\n' "$command_line"
  printf -- '- Commit: `%s`\n' "$(git -C "$repository_root" rev-parse HEAD)"
  printf -- '- Machine: %s, %s cores, %s GiB of memory, Linux %s, Docker %s\n' \
    "$(sed --quiet 's/^model name\s*: //p' /proc/cpuinfo | head --lines=1)" "$(nproc)" \
    "$(awk '/^MemTotal/ { printf "%.0f", $2 / 1048576 }' /proc/meminfo)" "$(uname --kernel-release)" \
    "$(docker version --format '{{.Server.Version}}')"
  printf -- '- Load average at the start: %s. Processor time taken by other virtual machines: %s%%\n' "$load_average" \
    "$(jq --null-input "1000 * ($steal - $steal_before) / ($total - $total_before) | round / 10")"
  describe_side baseline
  describe_side candidate
  printf -- '- Signatures of both sides during the whole run: %s\n' "$signatures"
  printf -- '- %s rounds, each with %s single files, %s files of 100 KB, and %s files of 8 MiB. %s signature reloads.' \
    "$rounds" "$single_files" "$small_files" "$large_files" "$reload_rounds"
  if ((backlog_files > 0)); then printf ' One backlog of %s files of 100 KB.' "$backlog_files"; fi
  printf '\n\n'
}

# --- Run --------------------------------------------------------------------------------------

((rounds % 2 == 0 && reload_rounds % 2 == 0)) || fail "The number of rounds must be even."
require_commands docker git curl jq python3
start_test benchmark "${sides[@]}"
load_average="$(cut --delimiter=' ' --fields=1-3 /proc/loadavg)"
read -r steal_before total_before < <(read_steal)
resolve_image baseline
if [[ "$fault" == true ]]; then
  version[candidate]=v1.1.0
  build_fault_image
else
  resolve_image candidate
fi
write_load_override
round=0
for side in "${sides[@]}"; do
  prepare_side "$side"
  read -r layers application < <(python3 -I "$repository_root/scripts/lib/image-size.py" "${image[$side]}")
  record "$side" image.total "$(jq --null-input "$layers / 1000000")"
  record "$side" image.application "$(jq --null-input "$application / 1000000")"
done
download_signatures

for ((round = 1; round <= rounds; round++)); do
  log "Round $round of $rounds."
  order=("${sides[@]}")
  if ((round % 2 == 0)); then order=(candidate baseline); fi

  for side in "${order[@]}"; do
    measure_start "$side"
    register_user "$side-$round"
    login "$side-$round"
  done
  check_signatures
  # Now both APIs have the same age, and their first storage maintenance comes after the loads.
  for side in "${order[@]}"; do measure_restart "$side"; done
  measure_idle
  measure_single_files
  create_files "$small_files" "$small_bytes"
  for side in "${order[@]}"; do measure_load "$side" small; done
  create_files "$large_files" "$large_bytes"
  for side in "${order[@]}"; do measure_load "$side" large; done
  if ((round <= reload_rounds)); then
    for side in "${order[@]}"; do measure_reload "$side"; done
  fi
done

if ((backlog_files > 0)); then
  round=$rounds
  log "Scanning a backlog of $backlog_files files."
  create_files "$backlog_files" "$small_bytes"
  for side in "${order[@]}"; do
    # Both APIs have the same age and a fresh login, although the first load takes minutes.
    restart_api "$side"
    login "$side-$round"
    measure_load "$side" backlog
  done
fi
check_signatures

status=0
write_report > "$work_dir/report.md"
python3 -I "$repository_root/scripts/lib/benchmark-report.py" "$work_dir/results.tsv" "$mode" \
  >> "$work_dir/report.md" || status=$?
cat "$work_dir/report.md"
if [[ -n "$output" ]]; then
  mkdir --parents "$output"
  cp "$work_dir/report.md" "$work_dir/results.tsv" "$output"
fi
((status == 0)) || fail "The candidate does not stay within the budgets."
