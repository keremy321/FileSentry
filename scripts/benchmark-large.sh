#!/usr/bin/env bash
# Measures an installation with a million file records, and the same with few records, so that it is visible
# what grows. docs/deployment.md, "Large installations", has the results. It changes nothing in the
# application and compares with no older version; scripts/benchmark.sh does that.
#
# Both stacks are disposable Compose projects. They are filled with records, scan attempts, audit events,
# and small files as FileSentry leaves them. Nothing else should run on the machine.
#
# Usage: scripts/benchmark-large.sh [options]
#   --records <number>        records of the large installation; the default is 1000000
#   --small-records <number>  records of the small one; the default is 10000
#   --rounds <number>         how often everything is measured; the default is 3
#   --steps <step,...>        measure only these: maintenance, idle, sampler, requests, backlog, cap, plans
#   --smoke                   very few records and files, only to see that the script works
#   --keep                    stop both stacks at the end instead of removing them
#   --continue <directory>    more rounds with stacks that were kept. --rounds 0 only removes them
#   --output <directory>      also save the report, every single value, and the statements of PostgreSQL there
#
# It uses the last commit, or the image in FILESENTRY_TEST_IMAGE. With 1 million records it needs about 5 GB
# of memory, 20 GB of disk, and 1.2 million free inodes.

source "$(dirname "${BASH_SOURCE[0]}")/lib/stack-test.sh"
source "$(dirname "${BASH_SOURCE[0]}")/lib/measure.sh"

sides=(small large)
declare -A records=([small]=10000 [large]=1000000)
backlogs=(0 1000 10000)
steps=(maintenance idle sampler requests backlog cap plans)
rounds=3
round=0
idle_seconds=60 settle_seconds=20 single_uploads=50 parallel_uploads=100 warm_up_uploads=20 scans=600
small_bytes=100000
upload_timeout=3600 # seconds; the first upload with a total limit takes long
command_line="scripts/benchmark-large.sh"
kept=""
keep=false
output=""
base_time="" # everything newer was added by a measurement

while (($# > 0)); do
  case "$1" in
    --records | --small-records | --rounds)
      [[ "${2:-}" =~ ^[0-9]{1,8}$ ]] || fail "$1 needs a number."
      command_line+=" $1 $2"
      case "$1" in
        --records) records[large]=$((10#$2)) ;;
        --small-records) records[small]=$((10#$2)) ;;
        --rounds) rounds=$((10#$2)) ;;
      esac
      shift
      ;;
    --steps)
      [[ "${2:-}" =~ ^((maintenance|idle|sampler|requests|backlog|cap|plans)(,|$))+$ ]] || fail "--steps needs a list of steps."
      command_line+=" $1 $2"
      IFS=, read -ra steps <<< "$2"
      shift
      ;;
    --smoke)
      command_line+=" $1"
      records=([small]=500 [large]=3000)
      backlogs=(0 100 300)
      rounds=1 idle_seconds=10 settle_seconds=5 single_uploads=5 parallel_uploads=12 warm_up_uploads=4 scans=60
      ;;
    --keep) keep=true ;;
    --continue | --output)
      [[ -n "${2:-}" ]] || fail "$1 needs a directory."
      if [[ "$1" == --output ]]; then output="$(realpath --canonicalize-missing "$2")"; else kept="$(realpath "$2")"; fi
      shift
      ;;
    *) fail "Unknown option '$1'. The options are described at the top of $0." ;;
  esac
  shift
done

# --- The two stacks ---------------------------------------------------------------------------

use_side() {
  local side="$1"
  compose=(docker compose --project-name "$project-$side" --env-file "$work_dir/$side/deploy/.env"
    --file "$work_dir/$side/deploy/docker-compose.yml"
    --file "$work_dir/$side/deploy/docker-compose.published.yml"
    --file "$work_dir/$side/settings.yml")
  if [[ -f "$work_dir/$side/url" ]]; then base_url="$(< "$work_dir/$side/url")"; fi
}

# Usage: configure <side> [<key>=<value>...]. The settings of the API that are not the default. PostgreSQL also
# counts its statements, which costs it very little.
configure() {
  local side="$1" setting
  shift
  {
    printf 'services:\n  postgresql:\n    command: ["postgres", "-c", "shared_preload_libraries=pg_stat_statements"]\n'
    printf '  api:\n    environment:\n      UploadRateLimit__PermitLimit: "1000"\n'
    for setting in "$@"; do printf '      %s: "%s"\n' "${setting%%=*}" "${setting#*=}"; done
  } > "$work_dir/$side/settings.yml"
}

# Usage: start_api <side> [<key>=<value>...]. A new API container with these settings, and new statistics.
start_api() {
  local side="$1" start attempt
  configure "$@"
  use_side "$side"
  "${compose[@]}" up --detach --no-deps postgresql clamav > "$work_dir/up.log" 2>&1 \
    || { cat "$work_dir/up.log" >&2; fail "The stack did not start."; }
  "${compose[@]}" rm --force --stop api > /dev/null 2>&1
  sql 'SELECT pg_stat_statements_reset()' > /dev/null
  # Docker picks a port at random, and sometimes another program already uses it.
  for ((attempt = 1; attempt <= 5; attempt++)); do
    start="$(milliseconds)"
    if "${compose[@]}" up --detach --no-deps api > "$work_dir/up.log" 2>&1; then
      wait_for_api "$side" "$start"
      return
    fi
  done
  cat "$work_dir/up.log" >&2
  fail "The API did not start."
}

# A step that failed can have left files behind.
start_kept_stacks() {
  local side
  for side in "${sides[@]}"; do
    use_side "$side"
    "${compose[@]}" up --detach --wait --no-deps postgresql clamav > "$work_dir/up.log" 2>&1 \
      || { cat "$work_dir/up.log" >&2; fail "The kept stack did not start."; }
    remove_new_files "$side"
  done
}

prepare_side() {
  local side="$1"
  checkout="$work_dir/$side"
  mkdir "$checkout"
  git -C "$repository_root" archive HEAD deploy | tar --extract --directory "$checkout"
  cp "$checkout/deploy/.env.example" "$checkout/deploy/.env"
  set_env POSTGRES_PASSWORD "$(random_hex 24)"
  set_env FILESENTRY_JWT_SIGNING_KEY "$(random_hex 48)"
  set_env FILESENTRY_IMAGE "$image"
  configure_current_settings
  configure "$side"
}

build_image() {
  image="${published_image:-filesentry-api:$project}"
  commit="$(git -C "$repository_root" rev-parse HEAD)"
  if [[ -n "$published_image" ]]; then return; fi
  log "Building the last commit."
  git -C "$repository_root" archive HEAD \
    | docker build --quiet --file src/FileSentry.Api/Dockerfile --tag "$image" - > /dev/null
}

# With --keep, the volumes stay for the next call. A stack that was not filled is of no use.
finish() {
  local exit_code=$? side
  set +e
  if [[ "$keep" == false || ! -f "$work_dir/state" ]]; then
    (exit "$exit_code")
    cleanup
  fi
  trap - EXIT
  trap '' INT TERM
  if [[ -n "$background_pid" ]]; then kill "$background_pid" 2> /dev/null; fi
  if ((exit_code != 0)); then "${compose[@]}" logs --no-color --tail 40 >&2; fi
  for side in "${sides[@]}"; do
    use_side "$side"
    "${compose[@]}" stop > /dev/null 2>&1
  done
  log "Ended with exit code $exit_code. Both stacks are stopped and kept. Go on, or remove them, with: --continue $work_dir"
  exit "$exit_code"
}

save_state() { declare -p records round base_time image commit signatures > "$work_dir/state"; }

# Only continues what this script made: the directory names the project, and the project has the test prefix.
continue_test() {
  local variable
  work_dir="$kept"
  [[ -f "$work_dir/state" ]] || fail "'$work_dir' is not a kept benchmark."
  project="$(basename "$work_dir")"
  project="${project%.*}"
  [[ "$project" =~ ^filesentry-test-[a-z0-9-]+$ ]] || fail "'$project' is not a disposable project."
  for variable in "${!FILESENTRY_@}" "${!POSTGRES_@}" "${!CLAMAV_@}" "${!COMPOSE_@}"; do unset "$variable"; done
  projects=("${sides[@]/#/$project-}")
  # shellcheck disable=SC1090
  source <(sed 's/^declare --/declare -g/; s/^declare -A/declare -gA/' "$work_dir/state")
  # A round that failed starts again, so its first values must not stay.
  awk -F '\t' -v last="$round" '$2 <= last' "$work_dir/results.tsv" > "$work_dir/results.new"
  mv "$work_dir/results.new" "$work_dir/results.tsv"
  project_claimed=true
  trap 'exit 130' INT
  trap 'exit 143' TERM
  log "Continuing the disposable project '$project' after round $round."
}

# --- The data ---------------------------------------------------------------------------------

create_data() { python3 -I "$repository_root/scripts/lib/large-installation.py" "$@"; }

# Usage: copy_rows <table> <columns> <arguments of create_data>...
copy_rows() {
  local table="$1" columns="$2"
  shift 2
  # shellcheck disable=SC2016
  create_data "$@" | "${compose[@]}" exec -T postgresql sh -c \
    'exec psql --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" --quiet --set ON_ERROR_STOP=1 --command "$1"' - \
    "COPY \"$table\" (\"${columns// /\", \"}\") FROM STDIN (FORMAT csv)"
}

# Usage: add_files <count> <first> <end> <owner>. Writes the records and the stored files as the API does:
# with its user, its modes, and next to the markers of the storage.
add_files() {
  copy_rows FileRecords "Id OwnerId OriginalFileName StorageName StorageState SizeBytes Sha256 DetectedMediaType ClientMediaType CorrelationId Status ScanAttemptCount ScanCompletedAtUtc DetectionName LastScannerVersion LastScanFailureCode CreatedAtUtc UpdatedAtUtc" records "$@"
  copy_rows ScanAttempts "Id FileRecordId AttemptNumber StartedAtUtc CompletedAtUtc Result FailureCode IsRetryable DetectionName ScannerVersion" attempts "$@"
  copy_rows AuditEvents "Id ActorUserId FileRecordId EventType OccurredAtUtc CorrelationId PreviousStatus NewStatus FailureCode DurationMilliseconds" events "$@"
  create_data files "$@" | "${compose[@]}" run --rm --no-deps -T --entrypoint tar api \
    --extract --preserve-permissions --keep-old-files --directory /var/lib/filesentry 2> "$work_dir/run.log" \
    || { cat "$work_dir/run.log" >&2; fail "The files could not be stored."; }
}

fill_side() {
  local side="$1"
  use_side "$side"
  # The first start creates the tables and the markers of the storage.
  "${compose[@]}" up --detach --quiet-pull > "$work_dir/up.log" 2>&1 \
    || { tail --lines=40 "$work_dir/up.log" >&2; fail "The stack did not start."; }
  wait_for_api "$side" "$(milliseconds)"
  register_user "$side-main"
  register_user "$side-other"
  login "$side-main"
  as "$side-main" 200 GET /api/v1/auth/me
  body_value .userId > "$work_dir/$side/owner"
  "${compose[@]}" stop api > /dev/null 2>&1
  log "Adding ${records[$side]} files to the $side installation."
  copy_rows AspNetUsers "Id CreatedAtUtc UserName NormalizedUserName Email NormalizedEmail EmailConfirmed PhoneNumberConfirmed TwoFactorEnabled LockoutEnabled AccessFailedCount" owners
  add_files "${records[$side]}" 0 "$base_time" "$(< "$work_dir/$side/owner")"
  sql 'CREATE EXTENSION pg_stat_statements'
  # PostgreSQL does this by itself some time after so many changes.
  sql 'VACUUM ANALYZE'
  record_query "$side" size.database 'SELECT pg_database_size(current_database()) / 1048576'
  record "$side" size.files "$(run_in_storage 'du --summarize --block-size=1M /var/lib/filesentry' -T 2> /dev/null | cut --fields=1)"
}

# Removes everything that a measurement added, so that every measurement starts with the same data.
remove_new_files() {
  local side="$1"
  use_side "$side"
  "${compose[@]}" stop api > /dev/null 2>&1
  sql "DELETE FROM \"AuditEvents\" WHERE \"OccurredAtUtc\" > to_timestamp($base_time)"
  sql "DELETE FROM \"FileRecords\" WHERE \"CreatedAtUtc\" > to_timestamp($base_time) RETURNING \"StorageName\"" \
    | run_in_storage 'cd /var/lib/filesentry/quarantine && sed p | sed "n;s|^|../clean/|" | xargs --no-run-if-empty rm --force' -T \
      2> /dev/null
  sql 'VACUUM "FileRecords", "ScanAttempts", "AuditEvents"'
}

# Usage: add_waiting_files <side> <count>
add_waiting_files() {
  if (($2 == 0)); then return; fi
  use_side "$1"
  "${compose[@]}" stop api > /dev/null 2>&1
  # New files every time, because ClamAV remembers files.
  add_files "$2" "$(date +%s)00000" "$(date +%s)" "$(< "$work_dir/$1/owner")"
}

# --- Measurements -----------------------------------------------------------------------------

login_users() {
  login "$1-main"
  login "$1-other"
}

# Usage: record_statement <side> <metric> <part of the statement>. The mean time in PostgreSQL. A statement that
# was changed in the code and is not found ends the test.
record_statement() {
  local value
  value="$(sql "SELECT sum(total_exec_time) / sum(calls) FROM pg_stat_statements WHERE query LIKE '%$3%'")"
  [[ -n "$value" ]] || fail "PostgreSQL ran no statement like '$3'."
  record "$1" "$2" "$value"
}

# Usage: save_statements <side> <step>. Keeps what costs most, with the pages of 8 KB that one call reads.
save_statements() {
  sql "SELECT concat_ws(E'\t', '$1', $round, '$2', calls, round(total_exec_time::numeric, 1), round(mean_exec_time::numeric, 3),
      round(max_exec_time::numeric, 3), shared_blks_hit / calls, shared_blks_read / calls,
      left(regexp_replace(query, '\s+', ' ', 'g'), 400))
    FROM pg_stat_statements WHERE query NOT LIKE '%pg_stat_statements%' ORDER BY total_exec_time DESC LIMIT 15" \
    >> "$work_dir/statements.tsv"
}

# Usage: get_files <side> <metric> <user> <count> <path>
get_files() {
  local side="$1" metric="$2" count="$4" path="$5" arguments=() status seconds
  for ((; count > 0; count--)); do arguments+=(--output /dev/null "$base_url$path"); done
  curl -q --silent --show-error --noproxy '*' --max-time 300 --write-out '%{http_code} %{time_total}\n' \
    --header "@$work_dir/$side-$3.header" "${arguments[@]}" > "$work_dir/gets"
  while read -r status seconds; do
    [[ "$status" == 200 ]] || fail "$path returned HTTP $status."
    record "$side" "$metric" "$(jq --null-input "$seconds * 1000")"
  done < "$work_dir/gets"
}

# The first requests after a start are slow, because .NET still compiles and connections are opened.
warm_up() {
  login_users "$1"
  get_files "$1" warm_up other 20 /api/v1/files
  create_files "$warm_up_uploads" "$small_bytes"
  uploader="$1-other"
  upload_files "$1" warm_up 4 "$work_dir"/files/*.png
}

# Usage: measure_uploads <side> <metric> <user>. Files of 100 KB, first one after the other, then 4 at once.
measure_uploads() {
  uploader="$1-$3"
  create_files "$single_uploads" "$small_bytes"
  upload_files "$1" "$2.single" 1 "$work_dir"/files/*.png
  create_files "$parallel_uploads" "$small_bytes"
  upload_files "$1" "$2.parallel" 4 "$work_dir"/files/*.png
}

measure_maintenance() {
  local side="$1" since line="" deadline=$((SECONDS + 3600))
  since="$(date --utc +%Y-%m-%dT%H:%M:%S.%NZ)"
  start_api "$side" StorageMaintenance__StartupDelaySeconds=15
  start_memory_samples "$side"
  start_cpu "$side"
  until [[ "$line" =~ (completed in|ended incomplete after)\ ([0-9]+)\ ms.*(Findings|FoundSoFar)=([^[:space:]]+) ]]; do
    ((SECONDS < deadline)) || fail "Maintenance did not end."
    sleep 1
    line="$("${compose[@]}" logs --no-color --no-log-prefix --since "$since" api | grep -E 'Storage maintenance run [0-9a-f]+ (completed|ended)' || true)"
  done
  [[ "${BASH_REMATCH[1]}" == "completed in" && "${BASH_REMATCH[4]}" == none ]] || fail "Maintenance did not find correct data: $line"
  record "$side" maintenance.seconds "$(jq --null-input "${BASH_REMATCH[2]} / 1000")"
  record_cpu "$side" maintenance.cpu 1000000
  record_memory maintenance "$side"
  save_statements "$side" maintenance
}

# Both sides at the same time, so they see the same conditions.
measure_idle() {
  local side start elapsed
  for side in "${order[@]}"; do start_api "$side"; done
  sleep "$settle_seconds"
  start_memory_samples "${order[@]}"
  start="$(milliseconds)"
  for side in "${order[@]}"; do start_cpu "$side"; done
  sleep "$idle_seconds"
  elapsed=$(($(milliseconds) - start))
  for side in "${order[@]}"; do record_cpu "$side" idle.cpu "($elapsed * 10)"; done # percent of one core
  record_memory idle "${order[@]}"
  for side in "${order[@]}"; do
    use_side "$side"
    record_statement "$side" idle.next_due 'SELECT LEAST('
    save_statements "$side" idle
  done
}

# Usage: record_samples <side> <metric>. Waits for the first measurement of the sampler.
record_samples() {
  local side="$1" metric="$2" deadline=$((SECONDS + 60))
  until [[ -n "$(sql "SELECT calls FROM pg_stat_statements WHERE query LIKE '%coalesce(sum(\"SizeBytes\")%'")" ]]; do
    ((SECONDS < deadline)) || fail "The sampler did not read the totals within 5 seconds."
    sleep 1
  done
  record_statement "$side" "$metric.backlog" 'SELECT count(*)::int, min('
  record_statement "$side" "$metric.status" 'SELECT "Status", count('
  record_statement "$side" "$metric.bytes" 'coalesce(sum("SizeBytes")'
  save_statements "$side" "$metric"
}

# With an exporter whose collector does not answer. The first time without any cached page of the database.
measure_sampler() {
  local side="$1"
  use_side "$side"
  "${compose[@]}" stop api postgresql > /dev/null 2>&1
  # shellcheck disable=SC2016
  "${compose[@]}" run --rm --no-deps -T --entrypoint sh postgresql \
    -c 'sync; find "$PGDATA" -type f -exec dd if={} iflag=nocache count=0 status=none \;' 2> /dev/null
  "${compose[@]}" up --detach --wait --no-deps postgresql > /dev/null 2>&1
  start_api "$side" Telemetry__Endpoint=http://127.0.0.1:9
  record_samples "$side" sampler.cold
  start_api "$side" Telemetry__Endpoint=http://127.0.0.1:9
  start_memory_samples "$side"
  record_samples "$side" sampler.warm
  sleep 2
  record_memory sampler "$side"
}

measure_requests() {
  local side="$1"
  start_api "$side" ScannerWorker__Enabled=false
  record "$side" restart "$REPLY"
  warm_up "$side"
  start_memory_samples "$side"
  create_data walk "$base_url" "$work_dir/$side-main.header" > "$work_dir/pages"
  record_memory walk "$side"
  head --lines=50 "$work_dir/pages" | while read -r REPLY; do record "$side" list.first "$REPLY"; done
  tail --lines=50 "$work_dir/pages" | while read -r REPLY; do record "$side" list.deep "$REPLY"; done
  get_files "$side" usage main 20 /api/v1/files/usage
  start_memory_samples "$side"
  measure_uploads "$side" upload.other other
  measure_uploads "$side" upload.main main
  record_memory upload "$side"
  save_statements "$side" requests

  # The list without paging is one response with all files of the owner.
  start_api "$side" ScannerWorker__Enabled=false
  start_memory_samples "$side"
  get_files "$side" list.full main 1 /api/v1/files
  record_memory full "$side"
  remove_new_files "$side"
}

# Usage: measure_rejections <side> <metric>
measure_rejections() {
  local number
  for ((number = 0; number < 20; number++)); do
    [[ "$(curl -q --silent --noproxy '*' --max-time 60 --output /dev/null --write-out '%{http_code} %header{retry-after} %{time_total}' \
      --header "@$work_dir/$1-other.header" --form "file=@$work_dir/files/0.png" "$base_url/api/v1/files")" =~ ^503\ 30\ (.*)$ ]] \
      || fail "A full backlog did not reject the upload."
    record "$1" "$2" "$(jq --null-input "${BASH_REMATCH[1]} * 1000")"
  done
}

# Usage: wait_for_results <time> <count>. Sets REPLY to the number of scans that ended since then. Waits in one
# statement, because every new database session costs CPU time that would count.
wait_for_results() {
  sql "DO \$\$ BEGIN
    FOR attempt IN 1..6000 LOOP
      IF (SELECT count(*) FROM \"ScanAttempts\" WHERE \"CompletedAtUtc\" > '$1') >= $2 THEN RETURN; END IF;
      PERFORM pg_sleep(0.2);
    END LOOP;
    RAISE EXCEPTION 'The scans did not finish in time.';
  END \$\$;"
  REPLY="$(sql "SELECT count(*) FROM \"ScanAttempts\" WHERE \"CompletedAtUtc\" > '$1'")"
}

# Usage: measure_scans <side> <waiting files>. The worker scans the waiting files, or single uploads if none wait.
measure_scans() {
  local side="$1" metric="scan.$2" count=$(($2 < scans ? $2 : scans)) since before
  since="$(sql 'SELECT now()')"
  start_api "$side" ScanBacklog__MaximumWaitingFiles=100000
  start_memory_samples "$side"
  if (($2 == 0)); then
    count=$((warm_up_uploads + single_uploads))
    warm_up "$side"
    wait_for_results "$since" "$warm_up_uploads"
    create_files "$single_uploads" "$small_bytes"
  else
    wait_for_results "$since" $((count / 10))
  fi
  before="$REPLY"
  start_cpu "$side"
  if (($2 == 0)); then upload_files "$side" "$metric.upload" 1 "$work_dir"/files/*.png; fi
  wait_for_results "$since" "$count"
  record_cpu "$side" "$metric.cpu" "(1000 * ($REPLY - $before))" # milliseconds per file
  record_memory "$metric" "$side"
  record_query "$side" "$metric.throughput" "SELECT count(*) / extract(epoch FROM max(\"CompletedAtUtc\") - min(\"StartedAtUtc\"))
    FROM \"ScanAttempts\" WHERE \"CompletedAtUtc\" > '$since'"
  record_statement "$side" "$metric.claim" 'ORDER BY COALESCE(f."NextScanAttemptAtUtc", f."CreatedAtUtc")'
  save_statements "$side" "$metric"
  [[ "$(sql "SELECT count(*) FROM \"ScanAttempts\" WHERE \"CompletedAtUtc\" > '$since' AND \"Result\" <> 'Clean'")" == 0 ]] \
    || fail "A scan failed, so the measurement is not valid."
}

measure_backlog() {
  local side="$1" waiting
  for waiting in "${backlogs[@]}"; do
    add_waiting_files "$side" "$waiting"
    # Far below the limit, so an upload counts all waiting files.
    start_api "$side" ScannerWorker__Enabled=false ScanBacklog__MaximumWaitingFiles=100000
    warm_up "$side"
    measure_uploads "$side" "backlog.$waiting.upload" other
    record_statement "$side" "backlog.$waiting.early_check" 'SELECT NOT EXISTS ('
    record_statement "$side" "backlog.$waiting.shared_check" 'AND NOT EXISTS ('
    save_statements "$side" "backlog.$waiting"
    if ((waiting > 0)); then
      # The last places before the limit, where uploads commit one after the other.
      start_api "$side" ScannerWorker__Enabled=false \
        "ScanBacklog__MaximumWaitingFiles=$((waiting + 2 * (warm_up_uploads + parallel_uploads) + single_uploads + 10))"
      warm_up "$side"
      create_files "$parallel_uploads" "$small_bytes"
      upload_files "$side" "backlog.$waiting.close" 4 "$work_dir"/files/*.png
      save_statements "$side" "backlog.$waiting.close"
      start_api "$side" ScannerWorker__Enabled=false "ScanBacklog__MaximumWaitingFiles=$waiting"
      measure_rejections "$side" "backlog.$waiting.rejected"
    fi
    remove_new_files "$side"
    add_waiting_files "$side" "$waiting"
    measure_scans "$side" "$waiting"
    remove_new_files "$side"
  done
}

# The optional limit for all stored bytes. The first upload waits until all stored files were listed, to find
# those that belong to no record.
measure_cap() {
  local side="$1"
  start_api "$side" ScannerWorker__Enabled=false StorageCapacity__MaximumTotalBytes=1000000000000
  login_users "$side"
  start_memory_samples "$side"
  create_files 1 "$small_bytes"
  uploader="$side-other"
  upload_files "$side" cap.first 1 "$work_dir/files/0.png"
  measure_uploads "$side" cap.upload other
  record_memory cap "$side"
  record_statement "$side" cap.sum 'WHERE f."StorageState" <> '
  save_statements "$side" cap
  remove_new_files "$side"
}

# The real plans, which PostgreSQL logs itself. That costs time, so nothing is measured here.
save_plans() {
  local side="$1" since
  use_side "$side"
  add_waiting_files "$side" "${backlogs[-1]}"
  sql "ALTER SYSTEM SET session_preload_libraries = 'auto_explain'"
  sql "ALTER SYSTEM SET auto_explain.log_min_duration = 0"
  sql "ALTER SYSTEM SET auto_explain.log_analyze = on"
  sql "ALTER SYSTEM SET auto_explain.log_buffers = on"
  sql 'SELECT pg_reload_conf()' > /dev/null
  since="$(date --utc +%Y-%m-%dT%H:%M:%S.%NZ)"
  start_api "$side" Telemetry__Endpoint=http://127.0.0.1:9 ScanBacklog__MaximumWaitingFiles=100000 \
    StorageCapacity__MaximumTotalBytes=1000000000000
  login_users "$side"
  create_files 1 "$small_bytes"
  uploader="$side-main"
  upload_files "$side" plans.upload 1 "$work_dir/files/0.png"
  as "$side-main" 200 GET '/api/v1/files?limit=100'
  sleep 12
  "${compose[@]}" stop api > /dev/null 2>&1
  "${compose[@]}" logs --no-color --no-log-prefix --since "$since" postgresql > "$work_dir/plans-$side.txt" 2>&1
  for setting in session_preload_libraries auto_explain.log_min_duration auto_explain.log_analyze auto_explain.log_buffers; do
    sql "ALTER SYSTEM RESET $setting"
  done
  sql 'SELECT pg_reload_conf()' > /dev/null
  remove_new_files "$side"
}

# --- Report -----------------------------------------------------------------------------------

# shellcheck disable=SC2016
write_report() {
  printf '# Large installation, %(%F)T\n\n' -1
  printf -- '- Command: `%s`\n' "$command_line"
  printf -- '- Compose files of the commit `%s`, image `%s`\n' "$commit" "$image"
  printf -- '- Machine: %s, %s cores, %s GiB of memory, Linux %s, Docker %s\n' \
    "$(sed --quiet 's/^model name\s*: //p' /proc/cpuinfo | head --lines=1)" "$(nproc)" \
    "$(awk '/^MemTotal/ { printf "%.0f", $2 / 1048576 }' /proc/meminfo)" "$(uname --kernel-release)" \
    "$(docker version --format '{{.Server.Version}}')"
  printf -- '- %s records against %s, %s rounds. Load average at the start: %s\n\n' \
    "${records[large]}" "${records[small]}" "$round" "$load_average"
  create_data report "$work_dir/results.tsv" "${records[small]}" "${records[large]}"
}

# --- Run --------------------------------------------------------------------------------------

require_commands docker git curl jq python3
load_average="$(cut --delimiter=' ' --fields=1-3 /proc/loadavg)"
if [[ -n "$kept" ]]; then
  continue_test
else
  start_test benchmark-large "${sides[@]}"
fi
trap finish EXIT
if [[ -z "$kept" ]]; then
  build_image
  for side in "${sides[@]}"; do prepare_side "$side"; done
  download_signatures
  # Older than anything that a measurement adds, and older than maintenance waits before it looks at a file.
  base_time=$(($(date +%s) - 86400))
  for side in "${sides[@]}"; do fill_side "$side"; done
  save_state
elif ((rounds > 0)); then
  start_kept_stacks
fi

last_round=$((round + rounds))
while ((round < last_round)); do
  round=$((round + 1))
  order=("${sides[@]}")
  if ((round % 2 == 0)); then order=(large small); fi
  for step in "${steps[@]}"; do
    log "Round $round of $last_round: $step."
    case "$step" in
      idle) measure_idle ;;
      plans) if ((round == last_round)); then for side in "${order[@]}"; do save_plans "$side"; done; fi ;;
      *) for side in "${order[@]}"; do "measure_$step" "$side"; done ;;
    esac
  done
  save_state
done

status=0
write_report > "$work_dir/report.md" || status=$?
cat "$work_dir/report.md"
if [[ -n "$output" ]]; then
  mkdir --parents "$output"
  cp "$work_dir"/{report.md,results.tsv} "$output"
  cp "$work_dir"/{statements.tsv,plans-*.txt} "$output" 2> /dev/null || true
fi
((status == 0)) || fail "The report is not complete."
