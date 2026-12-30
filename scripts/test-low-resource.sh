#!/usr/bin/env bash
# Tests the optional low-resource profile, deploy/docker-compose.low-resource.yml. Measures the memory
# of the complete stack, and the time without scans, while ClamAV updates its signatures under load. Then it stops
# ClamAV for lack of memory, and gives it signatures that it cannot load. No file may be released without a scan.
# SignatureUpdateTests checks what happens when an update goes wrong.
#
# The first start downloads the signatures from the ClamAV servers. They allow only few downloads, so
# the updates then come from a small server of this test, which has a copy. With FILESENTRY_TEST_SIGNATURES, a
# directory with *.cvd files, nothing is downloaded.
#
# Usage: scripts/test-low-resource.sh [--rounds <number>] [--default] [--output <directory>]
#   --rounds   how often a reload and each update are measured; the default is 2
#   --default  measures the default deployment instead, for a comparison, and checks no limit
#   --output   also save the results there

source "$(dirname "${BASH_SOURCE[0]}")/lib/stack-test.sh"

maximum_mib=2048
maximum_clamav_mib=1050
maximum_seconds_without_scans=60
containers=(api clamav postgresql)
declare -A cgroup=()
rounds=2
default=false
output=""
uploads_pid=""
answers_pid=""
test_signatures="${FILESENTRY_TEST_SIGNATURES:-}"
signatures="" # their number, which must be the same after every update

while (($# > 0)); do
  case "$1" in
    --rounds)
      [[ "${2:-}" =~ ^[1-9]$ ]] || fail "--rounds needs a number from 1 to 9."
      rounds="$2"
      shift
      ;;
    --default) default=true ;;
    --output)
      [[ -n "${2:-}" ]] || fail "--output needs a directory."
      output="$(realpath --canonicalize-missing "$2")"
      shift
      ;;
    *) fail "Unknown option '$1'. The options are described at the top of $0." ;;
  esac
  shift
done

# Ends the uploads before the directory they use is removed.
stop_and_clean_up() {
  local exit_code=$?
  trap '' INT TERM
  set +e
  if [[ -n "$uploads_pid" ]]; then
    touch "$work_dir/stop"
    wait "$uploads_pid" 2> /dev/null
  fi
  if [[ -n "$answers_pid" ]]; then kill "$answers_pid" 2> /dev/null; fi
  (exit "$exit_code")
  cleanup
}

# Usage: wait_for <seconds> <message> <command...>. Repeats the command until it succeeds.
wait_for() {
  local deadline=$((SECONDS + $1)) message="$2"
  shift 2
  until "$@"; do
    ((SECONDS < deadline)) || fail "$message"
    sleep 1
  done
}

# Different files, because ClamAV remembers files it has seen: small and large ones that cannot be
# compressed, and a document that becomes 100 MB when ClamAV unpacks it.
create_load_file() {
  case $(($1 % 4)) in
    0) { printf '\x89PNG\r\n\x1a\n'; head --bytes=$((8 * 1024 * 1024)) /dev/urandom; } > "$2.png" && REPLY="$2.png" ;;
    1)
      create_docx "$2.docx" 5
      REPLY="$2.docx"
      ;;
    *) { printf '\x89PNG\r\n\x1a\n'; head --bytes=100000 /dev/urandom; } > "$2.png" && REPLY="$2.png" ;;
  esac
}

# One lane of uploads. It keeps at most a few files waiting, so that ClamAV always has work, but the
# test does not end with a long backlog.
upload_lane() {
  local number=0 status
  while [[ -d "$work_dir" && ! -e "$work_dir/stop" ]]; do
    create_load_file "$number" "$work_dir/lane-$1"
    status="$(curl -q --silent --noproxy '*' --max-time 120 --output /dev/null --write-out '%{http_code}' \
      --header "@$work_dir/load.header" --form "file=@$REPLY" "$base_url/api/v1/files" || true)"
    rm "$REPLY"
    printf '%s\n' "$status" >> "$work_dir/uploads"
    [[ "$status" == 202 ]] || sleep 1
    number=$((number + 1))
    sleep 3
  done
}

start_uploads() {
  rm --force "$work_dir/stop"
  : > "$work_dir/uploads"
  { for lane in 1 2 3; do upload_lane "$lane" & done; wait; } &
  uploads_pid=$!
}

stop_uploads() {
  local count
  touch "$work_dir/stop"
  wait "$uploads_pid"
  uploads_pid=""
  count="$(sort "$work_dir/uploads" | uniq --count | tr --squeeze-repeats ' \n' ' ')"
  log "Uploads (number and status):$count"
  if grep --quiet --invert-match '^202$' "$work_dir/uploads"; then fail "Not all uploads were accepted."; fi
  (($(wc --lines < "$work_dir/uploads") >= 15)) || fail "There were too few uploads for a load."
}

start_memory_samples() {
  local container
  for container in "${containers[@]}"; do
    find_cgroup "$container"
    cgroup[$container]="$REPLY"
  done
  while true; do
    line="" total=0
    for container in "${containers[@]}"; do
      read_memory "${cgroup[$container]}"
      line+="$REPLY "
      total=$((total + REPLY))
    done
    read -r cache < "${cgroup[clamav]}/memory.current"
    printf '%s%s %s\n' "$line" "$total" "$((cache / 1024))"
    sleep 0.2
  done > "$work_dir/memory" &
  background_pid=$!
}

# Asks ClamAV all the time whether it answers, in the same way as the API, and writes the time of each answer. The
# first and the last line are the start and the end, so that an outage at the end counts too.
start_answer_samples() {
  # shellcheck disable=SC2016
  "${compose[@]}" exec -T clamav sh -c 'rm -f /tmp/enough; cut -d " " -f 1 /proc/uptime; until [ -e /tmp/enough ]; do
    if [ "$(echo PING | nc -w 1 127.0.0.1 3310 2> /dev/null)" = PONG ]; then cut -d " " -f 1 /proc/uptime; fi
    sleep 0.1
  done; cut -d " " -f 1 /proc/uptime' > "$work_dir/answers" &
  answers_pid=$!
}

# Records the highest memory in MiB of each container, the highest sum at one moment, the memory of ClamAV with the
# file cache, the longest time without an answer of ClamAV, and the time until the signatures were in use.
stop_samples() {
  local what="$1" seconds="$2" result
  "${compose[@]}" exec -T clamav touch /tmp/enough
  wait "$answers_pid" || fail "The answers of ClamAV were not recorded until the end."
  answers_pid=""
  kill "$background_pid" 2> /dev/null || fail "The memory was not recorded until the end."
  wait "$background_pid" 2> /dev/null || true
  background_pid=""
  result="$(awk 'NF == 5 { for (i = 1; i <= 5; i++) if ($i > peak[i]) peak[i] = $i }
    END { for (i = 1; i <= 5; i++) printf "%d ", peak[i] / 1024 }' "$work_dir/memory")"
  result+="$(awk 'NR > 1 && $1 - last > gap { gap = $1 - last } { last = $1 } END { printf "%.1f", gap }' "$work_dir/answers")"
  printf '%s %s %s\n' "$what" "$result" "$seconds" >> "$work_dir/results"
}

check_no_kill() {
  local container
  for container in "${containers[@]}"; do
    grep --quiet '^oom_kill 0$' "${cgroup[$container]}/memory.events" || fail "'$container' ran out of memory."
  done
}

wait_for_scans() {
  local deadline=$((SECONDS + 600))
  until [[ "$(sql "SELECT count(*) FROM \"FileRecords\" WHERE \"Status\" IN ('PendingScan', 'Scanning')")" == 0 ]]; do
    ((SECONDS < deadline)) || fail "Files still wait for a scan."
    sleep 1
  done
}

# Usage: clamav_logged <since> <text>
clamav_logged() { [[ "$("${compose[@]}" logs --no-color --since "$1" clamav 2>&1)" == *"$2"* ]]; }

clamav_answers() { [[ "$("${compose[@]}" exec -T clamav sh -c 'echo PING | nc -w 1 127.0.0.1 3310' 2> /dev/null)" == PONG ]]; }

# ClamAV writes this number only into its file, not into the log of the container.
loaded_signatures() {
  "${compose[@]}" exec -T clamav sed -n 's/.* Loaded \([0-9]*\) signatures.*/\1/p' /var/log/clamav/clamd.log | tail --lines=1
}

# Usage: signatures_loaded <since> <update or reload>. True after ClamAV has loaded all signatures. After
# an update, only a load counts that came after the last downloaded file.
signatures_loaded() {
  local lines loaded
  lines="$("${compose[@]}" logs --no-color --since "$1" clamav 2>&1)"
  if [[ "$2" != reload && "$default" == false ]]; then
    [[ "$lines" != *"did not pass their test"* ]] || fail "The new signatures did not pass their test."
    [[ "$lines" == *"ClamAV uses new signatures"*"There were no scans for"* ]] || return 1
    loaded="$(loaded_signatures)"
  else
    if [[ "$2" != reload ]]; then
      [[ "$lines" == *"Clamd successfully notified"* ]] || return 1
      lines="${lines##*Clamd successfully notified}"
    fi
    [[ "$lines" =~ correctly\ reloaded\ \(([0-9]+)\ signatures\) ]] || return 1
    loaded="${BASH_REMATCH[1]}"
  fi
  [[ "$loaded" == "$signatures" ]] || fail "ClamAV loaded '$loaded' instead of $signatures signatures."
}

# Usage: measure <what> <command in the ClamAV container>. The command makes ClamAV load signatures.
measure() {
  local what="$1" command="$2" since start
  start_uploads
  sleep 10
  start_memory_samples
  start_answer_samples
  since="$(date --utc +%Y-%m-%dT%H:%M:%S.%NZ)"
  start=$SECONDS
  "${compose[@]}" exec -T clamav sh -c "$command" > /dev/null
  wait_for 600 "ClamAV did not load the signatures." signatures_loaded "$since" "$what"
  start=$((SECONDS - start))
  wait_for 120 "ClamAV does not answer after it has loaded the signatures." clamav_answers
  sleep 10
  stop_samples "$what" "$start"
  if [[ "$what" != reload && "$default" == true ]]; then
    clamav_logged "$since" 'Testing database' || fail "The new signatures were not tested before they were used."
  fi
  check_no_kill
  stop_uploads
  wait_for_scans
}

# Copies the signatures that ClamAV has just downloaded, and lets it get its updates from the copy.
use_mirror() {
  local file
  for file in main daily bytecode; do
    "${compose[@]}" cp "clamav:/var/lib/clamav/$file.cvd" "$work_dir/mirror/" > /dev/null 2>&1 \
      || fail "ClamAV has no complete file '$file.cvd'."
  done
  chmod 755 "$work_dir/mirror"
  chmod 644 "$work_dir/mirror"/*.cvd
  "${compose[@]}" exec -T clamav sh -c 'echo "PrivateMirror http://signature-mirror:8080" >> /etc/clamav/freshclam.conf'
  "${compose[@]}" restart clamav > /dev/null 2>&1
  "${compose[@]}" up --detach --wait --no-recreate clamav > /dev/null 2>&1 || fail "ClamAV did not start again."
}

require_commands docker git curl jq python3
if [[ "$default" == false ]]; then export FILESENTRY_TEST_PROFILE=low-resource; fi
start_test low-resource
trap stop_and_clean_up EXIT
clone_repository
git -C "$checkout" checkout --quiet --detach "$(git -C "$repository_root" rev-parse HEAD)"
cp "$checkout/deploy/.env.example" "$checkout/deploy/.env"
set_env POSTGRES_PASSWORD "$(random_hex 24)"
set_env FILESENTRY_JWT_SIGNING_KEY "$(random_hex 48)"
set_env FILESENTRY_DEFAULT_OWNER_QUOTA_BYTES 107374182400
configure_current_settings
use_current_compose
cat > "$work_dir/load.override.yml" << YAML
services:
  api:
    environment:
      UploadRateLimit__PermitLimit: "1000"
      Jwt__AccessTokenLifetimeMinutes: "60"
  signature-mirror:
    image: $(awk '/image: clamav/ { print $2 }' "$checkout/deploy/docker-compose.yml")
    entrypoint: ["nc", "-lk", "-p", "8080", "-e", "/signature-mirror.sh"]
    healthcheck: { disable: true } # the one of ClamAV
    volumes:
      - "$work_dir/mirror:/mirror:ro"
      - "$checkout/scripts/lib/signature-mirror.sh:/signature-mirror.sh:ro"
YAML
compose+=(--file "$work_dir/load.override.yml")

mkdir "$work_dir/mirror"
if [[ -n "$test_signatures" ]]; then
  "${compose[@]}" run --rm --no-deps --volume "$(realpath "$test_signatures"):/from:ro" --entrypoint sh clamav \
    -c 'cp /from/*.cvd /var/lib/clamav/' > "$work_dir/run.log" 2>&1 \
    || { cat "$work_dir/run.log" >&2; fail "The signatures could not be copied."; }
fi
log "Building and starting the stack. The first ClamAV start takes several minutes."
start_current_stack
use_mirror
signatures="$(loaded_signatures)"
[[ "$signatures" =~ ^[0-9]+$ ]] || fail "The number of signatures is unknown."
log "ClamAV uses $signatures signatures."
create_samples
register_user alice
login alice
register_user load
login load

# The daily file changes every day. With the profile, the next update starts when the pause before it ends.
if [[ "$default" == true ]]; then
  # shellcheck disable=SC2016
  update='kill -USR1 $(pidof freshclam)'
else
  # Without the old lines, the number of signatures can only come from this update.
  update=": > /var/log/clamav/clamd.log; pkill -xf 'sleep 86400'"
fi
for ((round = 1; round <= rounds; round++)); do
  log "Round $round of $rounds."
  login load
  measure reload 'clamdscan --reload'
  measure daily "rm -f /var/lib/clamav/daily.c?d; $update"
  measure all "rm -f /var/lib/clamav/*.c?d; $update"
done
printf 'update api clamav postgresql total clamav+cache unanswered seconds\n' | cat - "$work_dir/results" | column --table
if [[ -n "$output" ]]; then mkdir --parents "$output" && cp "$work_dir/results" "$output"; fi
sql 'SELECT "Status", "ScanAttemptCount", count(*), max("UpdatedAtUtc" - "CreatedAtUtc") FROM "FileRecords" GROUP BY 1, 2 ORDER BY 1, 2'
[[ "$(sql "SELECT count(*) FROM \"FileRecords\" WHERE \"Status\" <> 'Clean'")" == 0 ]] \
  || fail "Not every file is clean after the updates."
if [[ "$default" == true ]]; then exit; fi
[[ "$(sql 'SELECT count(*) FROM "FileRecords" WHERE "ScanAttemptCount" <> 1')" == 0 ]] \
  || fail "A file needed more than one attempt because of an update."
awk -v maximum="$maximum_mib" '$5 >= maximum { exit 1 }' "$work_dir/results" \
  || fail "The stack needed $maximum_mib MiB or more."
awk -v maximum="$maximum_clamav_mib" '$3 > maximum { exit 1 }' "$work_dir/results" \
  || fail "ClamAV needed more than $maximum_clamav_mib MiB."
awk -v maximum="$maximum_seconds_without_scans" '$7 > maximum { exit 1 }' "$work_dir/results" \
  || fail "There were no scans for more than $maximum_seconds_without_scans seconds."
# ClamAV needs much more than that, so the measurement itself did not work then.
awk '$3 < 100 || $7 < 1 { exit 1 }' "$work_dir/results" || fail "The memory or the time without scans was not measured."

log "Checking the protection after the updates."
upload alice infected.pdf
check_unavailable alice infected.pdf Infected
# The first bytes of a CAB file after an image. ClamAV cannot always scan such a file completely.
{ cat "$samples/image.png"; printf 'MSCF\0\0\0\0size\0\0\0\0file\0\0\0\0'; } > "$samples/incomplete.png"
upload alice incomplete.png
check_unavailable alice incomplete.png ScanFailed

log "Stopping ClamAV for lack of memory."
container="$("${compose[@]}" ps --quiet clamav)"
docker update --memory 300m --memory-swap 300m "$container" > /dev/null
find_cgroup clamav
clamav_cgroup="$REPLY"
clamav_was_killed() {
  "${compose[@]}" exec -T clamav clamdscan --reload > /dev/null 2>&1 || true
  grep --quiet '^oom_kill [1-9]' "$clamav_cgroup/memory.events"
}
wait_for 60 "ClamAV was not stopped." clamav_was_killed
upload alice report.pdf
create_infected_pdf "$samples/infected-later.pdf"
upload alice infected-later.pdf
sleep 60
for file in report.pdf infected-later.pdf; do
  as alice 200 GET "/api/v1/files/${file_ids[$file]}"
  [[ "$(body_value .status)" == PendingScan ]] || fail "$file is '$(body_value .status)' without a scanner."
  as alice 409 GET "/api/v1/files/${file_ids[$file]}/download"
done
# A new container, because Docker cannot remove a memory limit.
"${compose[@]}" up --detach --wait --force-recreate --no-deps clamav > /dev/null 2>&1 || fail "ClamAV did not start again."
wait_for_status alice report.pdf Clean
check_download alice report.pdf
check_unavailable alice infected-later.pdf Infected

# After a failed reload by hand, ClamAV has no signatures at all with this profile. It must not answer "clean" then,
# and it must be started again. It does not start with broken signatures, so files wait.
log "Giving ClamAV signatures that it cannot load."
container="$("${compose[@]}" ps --quiet clamav)"
clamav_was_restarted() { (($(docker inspect --format '{{.RestartCount}}' "$container") > 0)); }
since="$(date --utc +%Y-%m-%dT%H:%M:%S.%NZ)"
"${compose[@]}" exec -T clamav sh -c 'echo broken > /var/lib/clamav/broken.ndb && clamdscan --reload' > /dev/null
wait_for 120 "ClamAV did not try to load the signatures." clamav_logged "$since" 'Database load failed'
wait_for 60 "ClamAV was not started again." clamav_was_restarted
create_infected_pdf "$samples/infected-again.pdf"
upload alice pending.pdf
upload alice infected-again.pdf
sleep 60
for file in pending.pdf infected-again.pdf; do
  as alice 200 GET "/api/v1/files/${file_ids[$file]}"
  [[ "$(body_value .status)" == PendingScan ]] || fail "$file is '$(body_value .status)' without a scanner."
  as alice 409 GET "/api/v1/files/${file_ids[$file]}/download"
done

log "Repairing the signatures."
clamav_logged "$since" 'ClamAV ends: its signatures do not pass the test.' || fail "ClamAV does not say why it ended."
"${compose[@]}" stop clamav > /dev/null 2>&1
"${compose[@]}" run --rm --no-deps --entrypoint rm clamav /var/lib/clamav/broken.ndb > /dev/null 2>&1
"${compose[@]}" start clamav > /dev/null 2>&1
wait_for_status alice pending.pdf Clean
check_download alice pending.pdf
check_unavailable alice infected-again.pdf Infected
