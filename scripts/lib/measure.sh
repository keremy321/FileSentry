# shellcheck shell=bash
# Shared measurements of the scripts/benchmark*.sh files. Source it after stack-test.sh; do not run it.
#
# A benchmark compares two stacks, its "sides". It sets the array `sides` and the number of the current
# `round`, and defines `use_side <side>`, which sets `compose` and `base_url`. The files of `upload_files`
# belong to the user `<side>-<round>`, or to `uploader` if that is set.

# shellcheck disable=SC2154 # sides and round belong to the benchmark
containers=(api clamav postgresql)
declare -A cgroup=() cpu_before=()

# The signatures are downloaded once and copied, so both sides scan with the same version.
download_signatures() {
  log "Downloading the ClamAV signatures."
  use_side "${sides[0]}"
  "${compose[@]}" up --detach --wait --quiet-pull clamav > "$work_dir/up.log" 2>&1 \
    || { tail --lines=40 "$work_dir/up.log" >&2; fail "ClamAV did not start."; }
  use_side "${sides[1]}"
  "${compose[@]}" run --rm --no-deps --entrypoint sh \
    --volume "$project-${sides[0]}_clamav-signatures:/from:ro" clamav \
    -c 'cp -a /from/. /var/lib/clamav/' > "$work_dir/up.log" 2>&1 \
    || { tail --lines=40 "$work_dir/up.log" >&2; fail "The signatures were not copied."; }
  use_side "${sides[0]}"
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

# Usage: record <side> <metric> <value>. Every value of a run is one line.
record() { printf '%s\t%s\t%s\t%s\n' "$1" "$round" "$2" "$3" >> "$work_dir/results.tsv"; }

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

find_cgroups() {
  local side="$1" container
  for container in "${containers[@]}"; do
    find_cgroup "$container"
    cgroup[$side.$container]="$REPLY"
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
    curl -q --silent --show-error --noproxy '*' --max-time "${upload_timeout:-120}" --output /dev/null \
    --write-out '%{http_code} %{time_total}\n' --header "@$work_dir/${uploader:-$side-$round}.header" \
    --form 'file=@{}' "$base_url/api/v1/files" > "$work_dir/uploads"
  while read -r status seconds; do
    [[ "$status" == 202 ]] || fail "An upload returned HTTP $status."
    record "$side" "$metric" "$(jq --null-input "$seconds * 1000")"
  done < "$work_dir/uploads"
}

# Usage: record_query <side> <metric> <query>. Records every row.
record_query() {
  local value rows
  rows="$(sql "$3")"
  while read -r value; do record "$1" "$2" "$value"; done <<< "$rows"
}

# Prints the time in which the processors worked for other virtual machines, and the whole time.
read_steal() { awk '/^cpu / { for (i = 2; i <= 9; i++) total += $i; print $9, total }' /proc/stat; }
