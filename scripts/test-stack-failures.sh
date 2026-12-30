#!/usr/bin/env bash
# Breaks parts of a complete stack while it receives, scans, and releases files: a full disk, stopped
# containers, a reload of the signatures, a full backlog, a killed API, read-only storage, and a broken
# collector. After each scenario, every accepted file must have its result and the right content, nothing
# else may be downloaded, storage maintenance may find nothing that this test cannot explain, and the metrics
# must have shown the failure and its end.
#
# The storage volumes and the one of ClamAV are small and in memory, so that a full disk is really full. The metrics go to
# Prometheus every second, through a small server that can also answer slowly or with garbage.
#
# Usage: scripts/test-stack-failures.sh [scenario...]
#   Without a scenario, all of them run, in the order of the list below. "checks" breaks what the checks look
#   at, one thing at a time, and requires that they notice it.
#   FILESENTRY_TEST_SIGNATURES  a directory with ClamAV signatures (*.cvd), instead of a download. The
#                               ClamAV servers allow only few downloads.

source "$(dirname "${BASH_SOURCE[0]}")/lib/stack-test.sh"

all_scenarios=(checks full-disk-uploads full-disk-promotions full-disk-scans postgresql-stopped clamav-stopped signature-reload
  full-backlog killed-during-uploads killed-during-scan killed-during-promotion read-only-storage collector)
scenarios=("$@")
if (($# == 0)); then scenarios=("${all_scenarios[@]}"); fi
for scenario in "${scenarios[@]}"; do
  [[ " ${all_scenarios[*]} " == *" $scenario "* ]] || fail "Unknown scenario '$scenario'. There are: ${all_scenarios[*]}"
done
signatures="${FILESENTRY_TEST_SIGNATURES:-}"

# Longer than the three attempts of a scan need, about 30 seconds, and than the longest delay between
# two attempts, 60 seconds.
outage_seconds=65
outage_start=0
backlog_limit=30
minimum_free_bytes=10485760 # the smallest allowed value
# PostgreSQL is only used for its shell and its tools here.
tools_image=""
prometheus_url=""
lanes_pid=""
watcher_pid=""
old_temporary=0

# One line for each upload: good or infected, the SHA-256, the HTTP status, the file ID or the error code, and
# the seconds it took. The status is 000 if the client got no complete answer.
uploads=""
# Whose uploads they are: the user bob, or the service with its key.
sender=bob

# --- Uploads -------------------------------------------------------------------------------------------

# Usage: send <kind> [curl arguments]. The kinds are small, big (8 MB), slow (a long scan), infected, and two that ClamAV
# must unpack into temporary files: pdf, and page, a web page inside a DOCX.
send() {
  local kind="$1" file extension=png content=good result status seconds answer
  shift
  file="$(mktemp "$work_dir/files/XXXXXXXX")"
  case "$kind" in
    small) { printf '\x89PNG\r\n\x1a\n'; head --bytes=100000 /dev/urandom; } > "$file" ;;
    big) { printf '\x89PNG\r\n\x1a\n'; head --bytes=$((8 * 1024 * 1024)) /dev/urandom; } > "$file" ;;
    slow) extension=docx && create_docx "$file" 3 ;;
    pdf) extension=pdf && create_unpacked_pdf "$file" ;;
    page) extension=docx && create_docx "$file" 0 && add_web_page "$file" ;;
    infected)
      extension=pdf content=infected
      create_infected_pdf "$file"
      sed --in-place "s/^%%EOF\$/% $(random_hex 16)\n&/" "$file" # another SHA-256 for each file
      ;;
    *) fail "Unknown kind of file '$kind'." ;;
  esac
  result="$(curl -q --silent --noproxy '*' --max-time 60 --output "$file.answer" --write-out '%{http_code} %{time_total}' \
    --header "@$work_dir/$sender.header" --form "file=@$file;filename=file.$extension" "$@" "$base_url/api/v1/files")" \
    || result="000 ${result#* }"
  read -r status seconds <<< "$result"
  answer="$(jq --raw-output '.fileId // .code // "-"' "$file.answer" 2> /dev/null || true)"
  printf '%s\t%s\t%s\t%s\t%s\n' "$content" "$(sha256_of "$file")" "$status" "${answer:--}" "$seconds" >> "$uploads"
  rm --force "$file" "$file.answer"
}

# Usage: create_unpacked_pdf <file>. It has a stream of 60 MB, compressed.
create_unpacked_pdf() {
  python3 -I - "$1" << 'PYTHON'
import os, sys, zlib
stream = zlib.compress((os.urandom(1000).hex() + "\n").encode() * 30000)
with open(sys.argv[1], "wb") as file:
    file.write(b"%PDF-1.4\n1 0 obj\n<< /Length " + str(len(stream)).encode() + b" /Filter /FlateDecode >>\nstream\n")
    file.write(stream + b"\nendstream\nendobj\ntrailer\n<< /Root 1 0 R >>\n%%EOF\n")
PYTHON
}

# Usage: add_web_page <DOCX file>. ClamAV writes more copies of this page with 40 MB, for example without its comments.
add_web_page() {
  python3 -I - "$1" << 'PYTHON'
import os, sys, zipfile
with zipfile.ZipFile(sys.argv[1], "a", zipfile.ZIP_DEFLATED) as file:
    file.writestr("word/page.html", "<html><body>" + ("<p>" + os.urandom(1000).hex() + "</p>\n") * 20000 + "</body></html>")
PYTHON
}

# Usage: count_uploads <pattern for the status>
count_uploads() { awk -F '\t' -v status="^($1)\$" '$3 ~ status { count++ } END { print count + 0 }' "$uploads"; }

# Usage: check_answers [pattern]. Every upload of this scenario until now must be accepted, or have an answer that
# matches the pattern: the status and the error code, or 000.
check_answers() {
  if answers | grep --invert-match --line-regexp --extended-regexp "202|${1:-202}" > /dev/null; then
    fail "Uploads got other answers than expected: $(describe_uploads)."
  fi
}

answers() { awk -F '\t' '{ print $3 ($3 ~ /^(202|000)$/ ? "" : " " $4) }' "$uploads"; }

describe_uploads() {
  answers | sort | uniq --count \
    | awk '{ printf "%s%d x %s%s", (NR > 1 ? ", " : ""), $1, $2, ($3 ? " " $3 : "") }'
}

upload_lane() {
  local kinds=(small infected small small big) number="$1"
  while [[ -d "$work_dir" && ! -e "$work_dir/stop" ]]; do
    send "${kinds[number % ${#kinds[@]}]}"
    number=$((number + 1))
    sleep 0.7
  done
}

# Uploads files until stop_lanes, also while they are rejected.
start_lanes() {
  rm --force "$work_dir/stop"
  { for lane in 1 2; do upload_lane "$lane" & done; wait; } &
  lanes_pid=$!
}

stop_lanes() {
  if [[ -z "$lanes_pid" ]]; then return; fi
  touch "$work_dir/stop"
  wait "$lanes_pid" || true
  lanes_pid=""
  log "Uploads (number and status): $(describe_uploads)."
}

# Usage: wait_for_accepted <number>. Waits for more accepted uploads than now.
wait_for_accepted() {
  local wanted
  wanted=$(($(count_uploads 202) + $1))
  wait_for 120 "The uploads are not accepted." accepted_at_least "$wanted"
}

accepted_at_least() { (($(count_uploads 202) >= $1)); }

# --- The stack -----------------------------------------------------------------------------------------

# Usage: wait_for <seconds> <message> <command...>. Repeats the command until it succeeds.
wait_for() {
  local deadline=$((SECONDS + $1)) message="$2"
  shift 2
  until "$@"; do
    ((SECONDS < deadline)) || fail "$message"
    sleep 0.5
  done
}

# Runs a shell command as root in the container that keeps the storage volumes mounted, under /storage.
in_storage() { "${compose[@]}" exec -T keeper sh -c "$1"; }

# Docker gives the API a new port with each start.
api_is_ready() {
  find_api_port 2> /dev/null \
    && curl -q --silent --fail --noproxy '*' --max-time 5 --output /dev/null "$base_url/health/ready"
}

api_is_not_ready() { ! api_is_ready; }

begin_outage() { outage_start=$SECONDS; }

last_long_enough() {
  while ((SECONDS - outage_start <= outage_seconds)); do sleep 1; done
  log "The failure lasted $((SECONDS - outage_start)) seconds."
}

# The scan of a slow file. Only these are DOCX files, and the scans of the others end too soon.
slow_scan_is_running() {
  [[ "$(sql "SELECT count(*) FROM \"ScanAttempts\" AS a JOIN \"FileRecords\" AS f ON f.\"ActiveScanAttemptId\" = a.\"Id\"
    WHERE a.\"CompletedAtUtc\" IS NULL AND f.\"DetectedMediaType\" LIKE '%wordprocessingml%'")" =~ ^[1-9] ]]
}

start_slow_scan() {
  send slow
  wait_for 60 "The scan did not start." slow_scan_is_running
}

# Usage: has_attempts <operator and number>. Compares the highest number of scan attempts of a file.
has_attempts() { [[ "$(sql "SELECT COALESCE(max(\"ScanAttemptCount\"), 0) $1 FROM \"FileRecords\"
    WHERE \"Status\" <> 'Deleted'")" == t ]]; }

nothing_waits() {
  [[ "$(sql "SELECT count(*) FROM \"FileRecords\"
    WHERE \"Status\" IN ('PendingScan', 'Scanning') OR \"NextScanAttemptAtUtc\" IS NOT NULL")" == 0 ]]
}

# Usage: promotions_wait <number>. So many files were scanned and wait for their promotion.
promotions_wait() {
  [[ "$(sql "SELECT count(*) FROM \"FileRecords\" AS f JOIN \"ScanAttempts\" AS a ON a.\"Id\" = f.\"ActiveScanAttemptId\"
    WHERE f.\"Status\" = 'Scanning' AND a.\"Result\" = 'Clean' AND f.\"NextScanAttemptAtUtc\" IS NOT NULL")" == "$1" ]]
}

# Usage: watch_storage <pattern> <command>. As soon as a file under /storage matches the pattern, this stops the
# process of the API at that point and runs the command. It can then continue ($process) or be killed. The output goes
# to $work_dir/watcher.
watch_storage() { watch_process api dotnet "$@"; }

# Usage: watch_process <service> <name of the process> <pattern> <command> [condition]. The same for another process. The
# condition is a command that must succeed too.
watch_process() {
  local keeper container
  keeper="$("${compose[@]}" ps --quiet keeper)"
  container="$("${compose[@]}" ps --quiet "$1")"
  : > "$work_dir/watcher"
  # shellcheck disable=SC2016
  docker run --rm --name "$project-watcher" --label "com.docker.compose.project=$project" --user root --network none \
    --pid "container:$container" --volumes-from "$keeper" --entrypoint timeout "$tools_image" 90 sh -c '
      for directory in /proc/[0-9]*; do
        read -r name < "$directory/comm" && [ "$name" = '"$2"' ] && process="${directory#/proc/}"
      done 2> /dev/null
      echo "watching process ${process:?}"
      until set -- /storage/'"$3"' && [ -e "$1" ] && '"${5:-:}"'; do :; done
      kill -STOP "$process"
      '"$4" > "$work_dir/watcher" 2>&1 &
  watcher_pid=$!
  wait_for 30 "The watcher did not start." watcher_says 'watching process'
}

watcher_says() { grep --quiet "$1" "$work_dir/watcher"; }

# Usage: wait_for_watcher <text>. It must have found its file and printed the text.
wait_for_watcher() {
  wait "$watcher_pid" || true
  watcher_pid=""
  watcher_says "$1" || fail "The process was not stopped at the right moment: $(< "$work_dir/watcher")"
}

# --- Metrics -------------------------------------------------------------------------------------------

# Usage: metric <query>. Prints the first value, or nothing. Prometheus forgets a value that is older than
# 5 seconds.
metric() {
  curl -q --silent --fail --noproxy '*' --max-time 10 --get --data-urlencode "query=$1" "$prometheus_url/api/v1/query" \
    | jq --raw-output '.data.result[0].value[1] // empty'
}

metric_exists() { [[ -n "$(metric "$1")" ]]; }

# Usage: wait_for_metric <seconds> <query with a condition>. A condition that is false has no result.
wait_for_metric() {
  wait_for "$1" "The metrics do not show: $2" metric_exists "$2"
  log "Metric: $2"
}

upload_outcome() { printf 'filesentry_uploads_total{filesentry_upload_outcome="%s"}' "$1"; }

# --- The common checks -----------------------------------------------------------------------------------

# Usage: check_not_downloadable <file ID>
check_not_downloadable() {
  as "$sender" 409 GET "/api/v1/files/$1/download"
  [[ "$(body_value .code)" == FILE_NOT_CLEAN ]] || fail "The download of $1 failed with an unexpected code."
}

# While something is broken, no file may be served that is not clean yet.
check_waiting_files() {
  local id status count=0
  as "$sender" 200 GET /api/v1/files
  jq --raw-output '.[] | select(.status != "Clean" and .status != "Deleted") | .fileId' "$work_dir/body" > "$work_dir/waiting"
  while read -r id; do
    check_not_downloadable "$id"
    count=$((count + 1))
  done < "$work_dir/waiting"
  ((count > 0)) || fail "No file waits."
  log "None of the $count waiting or infected files can be downloaded."
}

# Usage: check_files <seconds>. Waits at most this long for the results. Then compares the files of this scenario
# with what the clients sent and with the answers they got.
check_files() {
  local content sha status answer id clean=0
  local -A status_of=() sha_of=() content_of=() accepted=() unanswered=()
  wait_for "$1" "Files still wait for a result." nothing_waits
  as "$sender" 200 GET /api/v1/files
  jq --raw-output '.[] | select(.status != "Deleted") | [.fileId, .status, .sha256] | @tsv' "$work_dir/body" > "$work_dir/listed"
  while IFS=$'\t' read -r id status sha; do
    status_of[$id]="$status"
    sha_of[$id]="$sha"
  done < "$work_dir/listed"
  while IFS=$'\t' read -r content sha status answer _; do
    content_of[$sha]="$content"
    case "$status" in
      202)
        [[ "${sha_of[$answer]:-}" == "$sha" ]] || fail "The accepted file $answer is lost or has another SHA-256."
        accepted[$answer]=true
        ;;
      # The client does not know whether the file was stored.
      000) unanswered[$sha]=true ;;
    esac
  done < "$uploads"

  for id in "${!status_of[@]}"; do
    sha="${sha_of[$id]}"
    [[ -n "${accepted[$id]:-}" || -n "${unanswered[$sha]:-}" ]] || commit_is_unknown "$id" \
      || fail "The file $id is stored, but its upload was rejected or never sent."
    case "${content_of[$sha]}:${status_of[$id]}" in
      good:Clean)
        as "$sender" 200 GET "/api/v1/files/$id/download"
        [[ "$(sha256_of "$work_dir/body")" == "$sha" ]] || fail "The downloaded file $id has another SHA-256."
        clean=$((clean + 1))
        ;;
      infected:Infected) check_not_downloadable "$id" ;;
      *) fail "The ${content_of[$sha]} file $id is '${status_of[$id]}'." ;;
    esac
  done
  # Files from before all failures.
  check_download alice report.pdf
  check_download alice image.png
  log "${#status_of[@]} files have the right result, and the $clean clean ones the right content. Uploads: $(describe_uploads)."
}

# Usage: commit_is_unknown <file ID, also without its dashes>. The API logged that the database did not confirm the
# upload. The client got 500, and the API keeps the file in quarantine, because the database may have its record.
commit_is_unknown() {
  "${compose[@]}" logs --no-color --no-log-prefix api < /dev/null \
    | sed --quiet 's/.*Commit outcome of upload \([0-9a-f-]*\) is unknown.*/\1/p' | tr --delete - > "$work_dir/unknown-commits"
  grep --quiet --line-regexp --fixed-strings "${1//-/}" "$work_dir/unknown-commits"
}

# Usage: find_leftovers. Sets REPLY to the findings that the files without a record explain. Only two kinds of uploads
# may leave such files: one that a killed API did not answer, in temp and in quarantine, and one with an unknown
# commit, only in quarantine. The file in temp can be incomplete, so only the number is compared there.
find_leftovers() {
  local sha name id answer temporary orphans=0 unanswered
  # Maintenance reports only files that are older than its grace period.
  in_storage "find /storage -type f ! -name .filesentry-storage -exec touch --date '2 days ago' {} +"
  temporary="$(in_storage 'ls /storage/temp | wc --lines')"
  sql "SELECT \"StorageName\" FROM \"FileRecords\" WHERE \"StorageState\" <> 'Deleted'" > "$work_dir/recorded"
  in_storage 'cd /storage && find quarantine clean -type f ! -name .filesentry-storage -exec sha256sum {} +' > "$work_dir/stored"
  while read -r sha name; do
    if grep --quiet --line-regexp --fixed-strings "${name##*/}" "$work_dir/recorded"; then continue; fi
    answer="$(awk -F '\t' -v sha="$sha" '$2 == sha { print $3 }' "$uploads" "$work_dir/earlier-uploads")"
    id="${name##*/}"
    [[ "$answer" == 000 ]] || { [[ "$answer" == 500 ]] && commit_is_unknown "${id%.quarantine}"; } \
      || fail "The stored file $name has no record, and no interrupted upload explains it."
    orphans=$((orphans + 1))
  done < "$work_dir/stored"
  unanswered="$(count_uploads 000)"
  ((temporary - old_temporary <= unanswered)) \
    || fail "$((temporary - old_temporary)) files were left behind in temp, but only $unanswered uploads had no answer."
  old_temporary=$temporary
  REPLY=""
  if ((temporary > 0)); then REPLY="ExpiredTempFile=$temporary"; fi
  if ((orphans > 0)); then REPLY+="${REPLY:+,}OrphanedFile=$orphans"; fi
  REPLY="${REPLY:-none}"
}

check_maintenance() {
  find_leftovers
  expect_findings "$REPLY"
  log "Storage maintenance: $REPLY."
}

# Prometheus must have forgotten the counters of the API before its last start, and know the new process. Then all
# counters are 0.
wait_for_new_counters() { wait_for_metric 30 'absent(filesentry_uploads_total) and on() filesentry_backlog_limit'; }

# Usage: check_everything [pattern]. After each scenario. Without the pattern for check_answers, every upload must have
# been accepted. The files are deleted then, because the volumes are small. The API starts again for the
# maintenance, so every scenario begins with new counters.
check_everything() {
  local id
  check_answers "$@"
  check_files 240
  check_maintenance
  cut --fields=1 "$work_dir/listed" | while read -r id; do as "$sender" 204 DELETE "/api/v1/files/$id"; done
  cat "$uploads" >> "$work_dir/earlier-uploads"
  : > "$uploads"
  wait_for_new_counters
}

# --- The checks notice a problem ------------------------------------------------------------------------

# Usage: expect_failure <text> <command...>. The command must fail with a message that contains the text.
expect_failure() {
  local text="$1" status=0
  shift
  set +e
  (trap - EXIT; set -e; "$@") > "$work_dir/expected-failure" 2>&1
  status=$?
  set -e
  if ((status == 0)) || ! grep --quiet "^FAILED: .*$text" "$work_dir/expected-failure"; then
    cat "$work_dir/expected-failure" >&2
    fail "A check did not notice the problem. It should have failed with '$text'."
  fi
  log "Noticed: $(grep --max-count=1 '^FAILED: ' "$work_dir/expected-failure" | cut --characters=9-)"
}

run_checks() {
  local good infected good_path
  send small
  send infected
  check_answers
  check_files 240
  good="$(awk -F '\t' '$1 == "good" { print $4 }' "$uploads")"
  infected="$(awk -F '\t' '$1 == "infected" { print $4 }' "$uploads")"
  good_path="/storage/clean/${good//-/}.quarantine"
  cp "$uploads" "$work_dir/uploads.copy"

  log "Damaging a stored file."
  in_storage "cp --archive $good_path /storage/temp/copy && printf '\\000\\000' | dd of=$good_path bs=1 seek=100 conv=notrunc status=none"
  expect_failure 'has another SHA-256' check_files 240
  in_storage "cp --archive /storage/temp/copy $good_path"
  log "Hiding an accepted file from its owner."
  sql "UPDATE \"FileRecords\" SET \"OwnerId\" = (SELECT \"OwnerId\" FROM \"FileRecords\" WHERE \"Id\" = '${file_ids[report.pdf]}') WHERE \"Id\" = '$good'"
  expect_failure 'is lost' check_files 240
  sql "UPDATE \"FileRecords\" SET \"OwnerId\" = (SELECT \"OwnerId\" FROM \"FileRecords\" WHERE \"Id\" = '$infected') WHERE \"Id\" = '$good'"
  log "Letting a good file fail."
  sql "UPDATE \"FileRecords\" SET \"Status\" = 'ScanFailed' WHERE \"Id\" = '$good'"
  expect_failure "The good file .* is 'ScanFailed'" check_files 240
  log "Letting a file wait forever."
  sql "UPDATE \"FileRecords\" SET \"Status\" = 'PendingScan', \"NextScanAttemptAtUtc\" = now() + interval '1 day' WHERE \"Id\" = '$good'"
  expect_failure 'still wait' check_files 3
  sql "UPDATE \"FileRecords\" SET \"Status\" = 'Clean', \"NextScanAttemptAtUtc\" = NULL WHERE \"Id\" = '$good'"
  log "Taking the clean file for an infected one."
  sed --in-place 's/^good/infected/' "$uploads"
  expect_failure "The infected file .* is 'Clean'" check_files 240
  cp "$work_dir/uploads.copy" "$uploads"
  expect_failure 'returned HTTP 200 instead of 409' check_not_downloadable "$good"
  log "Taking the accepted file for a rejected one."
  sed --in-place "s/\t202\t$good/\t507\tSTORAGE_CAPACITY_EXCEEDED/" "$uploads"
  expect_failure 'its upload was rejected' check_files 240
  expect_failure 'other answers than expected' check_answers
  expect_failure 'other answers than expected' check_answers '503 SCAN_BACKLOG_FULL'
  cp "$work_dir/uploads.copy" "$uploads"

  log "Leaving files in storage."
  expect_failure 'files were left behind' check_maintenance # the copy from above
  # Also after an error of the database.
  sed --in-place "s/\t202\t$good/\t500\tUPLOAD_FAILED/" "$uploads"
  expect_failure 'files were left behind' check_maintenance
  in_storage 'mv /storage/temp/copy /storage/quarantine/0123456789abcdef0123456789abcdef.quarantine'
  expect_failure 'no interrupted upload explains it' check_maintenance
  expect_failure 'its upload was rejected' check_files 240
  cp "$work_dir/uploads.copy" "$uploads"
  expect_failure 'no interrupted upload explains it' check_maintenance
  in_storage "mv /storage/quarantine/0123456789abcdef0123456789abcdef.quarantine $good_path.promoting"
  expect_failure 'no interrupted upload explains it' check_maintenance
  log "Removing a stored file."
  in_storage "rm $good_path.promoting && mv $good_path /storage/copy"
  expect_failure "MissingBytes=1' instead of 'none'" check_maintenance
  in_storage "mv /storage/copy $good_path"
  wait_for 60 "The API is not ready again." api_is_ready

  log "Looking for failures that do not exist."
  expect_failure 'The metrics do not show' wait_for_metric 3 'filesentry_scanner_available == 0'
  expect_failure 'is not full' check_full clean
  as bob 204 DELETE "/api/v1/files/$infected"
  sed --in-place '/^infected/d' "$uploads"
  expect_failure 'No file waits' check_waiting_files
}

# --- Full disk ----------------------------------------------------------------------------------------

# Usage: fill <area>. Writes until the disk has no space left. Again, it also takes what became free.
fill() {
  in_storage "dd if=/dev/zero of=/storage/$1/ballast bs=1M oflag=append conv=notrunc 2>&1 | grep 'No space left'" > /dev/null \
    || fail "The disk of '$1' could not be filled."
}

check_full() {
  local free
  free="$(in_storage "df --output=avail /storage/$1 | tail -n 1 | tr -d ' '")"
  [[ "$free" == 0 ]] || fail "The disk of '$1' is not full."
}

empty() { in_storage "rm /storage/$1/ballast"; }

# Usage: storage_free <area>
storage_free() { printf 'filesentry_storage_free_bytes{filesentry_storage_area="%s"}' "$1"; }

uploads_arrive() {
  [[ "$(in_storage 'find /storage/temp -name "*.tmp" -size +500k | wc --lines')" == "$1" ]]
}

# Usage: start_slow_uploads <number>. They have started to arrive, and need about 15 seconds more.
start_slow_uploads() {
  local number
  for ((number = 0; number < $1; number++)); do send big --limit-rate 500K & done
  wait_for 30 "The uploads did not start." uploads_arrive "$1"
}

run_full_disk_uploads() {
  local area
  for area in temp quarantine; do
    log "Filling the disk of '$area' while three files are received."
    start_slow_uploads 3
    fill "$area"
    wait_for 60 "The uploads did not end." uploads_ended 3
    # What they had already written is free again.
    fill "$area"
    check_full "$area"
    send small
    [[ "$(cut --fields=3,4 "$uploads" | tail --lines=4 | sort --unique)" == $'507\tSTORAGE_CAPACITY_EXCEEDED' ]] \
      || fail "The uploads ended with: $(describe_uploads)."
    check_download alice report.pdf
    wait_for_metric 20 "sum($(upload_outcome storage_capacity_exceeded)) == 4"
    wait_for_metric 45 "$(storage_free "$area") < $minimum_free_bytes"

    empty "$area"
    send small
    send infected
    [[ "$(tail --lines=2 "$uploads" | cut --fields=3 | sort --unique)" == 202 ]] || fail "Uploads are still rejected."
    wait_for_metric 45 "$(storage_free "$area") > $minimum_free_bytes"
    check_everything '507 STORAGE_CAPACITY_EXCEEDED'
  done
}

uploads_ended() { [[ "$(count_uploads '.*')" == "$1" ]]; }

run_full_disk_promotions() {
  local deferrals='filesentry_promotion_deferrals_total{filesentry_promotion_reason="low_space"}'
  local copied complete=$((8 * 1024 * 1024 + 8)) space=$((4 * 1024 * 1024))
  log "Filling the disk of clean storage in the middle of a promotion."
  "${compose[@]}" pause clamav > /dev/null 2>&1
  send big
  for kind in small infected big small; do send "$kind"; done
  # shellcheck disable=SC2016
  watch_storage 'clean/*.promoting' '
    dd if=/dev/zero of=/storage/clean/ballast bs=1M 2>&1 | grep "No space left"
    truncate --size=-'"$space"' /storage/clean/ballast
    echo "copied $(stat --format %s "$1") bytes"
    kill -CONT "$process"'
  "${compose[@]}" unpause clamav > /dev/null 2>&1
  begin_outage
  wait_for_watcher 'No space left'
  copied="$(sed --quiet 's/^copied \([0-9][0-9]*\) bytes$/\1/p' "$work_dir/watcher")"
  [[ -n "$copied" ]] || fail "The size of the copy is unknown: $(< "$work_dir/watcher")"
  ((copied + space < complete)) || fail "The disk was filled too late, after $copied of $complete bytes."
  log "The API had copied $copied of $complete bytes, and there is space for $space more."
  wait_for 120 "The clean files do not wait for space." promotions_wait 4
  # The incomplete copy was removed.
  fill clean
  check_full clean
  check_waiting_files
  check_download alice report.pdf
  wait_for_metric 20 "sum($deferrals) >= 4"
  wait_for_metric 45 "$(storage_free clean) < $minimum_free_bytes"
  last_long_enough
  promotions_wait 4 || fail "The clean files do not wait anymore."

  empty clean
  wait_for_metric 45 "$(storage_free clean) > $minimum_free_bytes"
  wait_for 120 "Files still wait for a result." nothing_waits
  has_attempts '= 1' || fail "The full disk used a scan attempt."
  check_everything
}

# Usage: scan_shortages <waiting|during_scan>
scan_shortages() { printf 'sum(filesentry_scan_space_shortages_total{filesentry_scan_shortage="%s"})' "$1"; }

# Usage: is_logged <service> <since> <text>
is_logged() { "${compose[@]}" logs --no-color --since "$2" "$1" 2>&1 | grep --fixed-strings "$3" > /dev/null; }

# The last attempt of this file ended as an error of ClamAV, and another one is planned.
scan_was_rejected() {
  [[ "$(sql "SELECT f.\"ScanAttemptCount\", a.\"Result\", a.\"FailureCode\", f.\"NextScanAttemptAtUtc\" IS NOT NULL
    FROM \"FileRecords\" AS f JOIN \"ScanAttempts\" AS a ON a.\"FileRecordId\" = f.\"Id\"
    WHERE f.\"Id\" = '$1'")" == '1|Failed|ScannerError|t' ]]
}

# The disk for the temporary files of ClamAV, which can answer "OK" if it could not write them.
run_full_disk_scans() {
  local since kind id expected
  log "Filling the disk for the temporary files of ClamAV before the scans."
  since="$(date --utc +%Y-%m-%dT%H:%M:%S.%NZ)"
  fill scan
  check_full scan
  for kind in small infected pdf page; do send "$kind"; done
  begin_outage
  wait_for_metric 30 "$(scan_shortages waiting) >= 1"
  is_logged api "$since" 'Files wait in quarantine, because the disk space' || fail "The API did not log why the files wait."
  check_waiting_files
  check_download alice report.pdf
  last_long_enough
  [[ "$(sql "SELECT count(*) FROM \"FileRecords\" WHERE \"Status\" = 'PendingScan' AND \"ScanAttemptCount\" = 0")" == 4 ]] \
    || fail "The full disk used a scan attempt."
  api_is_ready || fail "The full disk for ClamAV stopped the API."
  empty scan
  wait_for 120 "Files still wait for a result." nothing_waits
  has_attempts '= 1' || fail "The files were not scanned once."
  check_everything

  log "Using up the files (inodes) on the same disk."
  in_storage 'mkdir /storage/scan/many && cd /storage/scan/many && seq 5000 | xargs touch'
  remount scan nr_inodes=22000 || fail "The number of files could not be limited."
  since="$(date --utc +%Y-%m-%dT%H:%M:%S.%NZ)"
  "${compose[@]}" restart api > /dev/null 2>&1
  wait_for 60 "The API is not ready again." api_is_ready
  # The API must read the same as the system does. There are 22,000 files in total, so only the free ones are too few.
  # shellcheck disable=SC2016
  expected="$("${compose[@]}" exec -T clamav sh -c 'set -- $(stat -f -c "%a %S %d" /var/lib/clamav-temp)
    echo "measured in /var/lib/clamav-temp. Free are $(($1 * $2)) bytes and $3 files"')"
  is_logged api "$since" "$expected" || fail "The API did not log: $expected."
  send small
  wait_for_metric 30 "$(scan_shortages waiting) >= 1"
  check_waiting_files
  in_storage 'rm -r /storage/scan/many'
  wait_for 120 "Files still wait for a result." nothing_waits
  has_attempts '= 1' || fail "The file was not scanned once."
  remount scan nr_inodes=500000
  check_everything

  # The first temporary file after a pause belongs to the self-test, which comes before the claim of the file.
  log "Filling the disk during the self-test of ClamAV."
  since="$(date --utc +%Y-%m-%dT%H:%M:%S.%NZ)"
  # shellcheck disable=SC2016
  watch_process clamav clamd 'scan/*-scantemp.*' '
    dd if=/dev/zero of=/storage/scan/ballast bs=1M 2>&1 | grep "No space left"
    kill -CONT "$process"'
  send small
  wait_for_watcher 'No space left'
  wait_for_metric 30 "$(scan_shortages waiting) >= 1"
  is_logged api "$since" 'The self-test of ClamAV does not count' || fail "The disk did not get full during the self-test."
  ! is_logged api "$since" 'ClamAV failed its self-test' || fail "The full disk looks like a wrong ClamAV."
  api_is_ready || fail "The full disk for ClamAV stopped the API."
  check_waiting_files
  has_attempts '= 0' || fail "The full disk used a scan attempt."
  empty scan
  wait_for 120 "Files still wait for a result." nothing_waits
  has_attempts '= 1' || fail "The file was not scanned once."
  check_everything

  # The web page is a part of a DOCX, and ClamAV has already unpacked it when it writes the first file for it.
  for kind in pdf page; do
    log "Filling the disk while ClamAV scans: $kind."
    since="$(date --utc +%Y-%m-%dT%H:%M:%S.%NZ)"
    # The API tests ClamAV before the scan, with contents of at most 39 KB. The disk must get full only during the scan of the
    # upload, which is larger.
    # shellcheck disable=SC2016
    watch_process clamav clamd "scan/*-scantemp.*$([[ "$kind" == pdf ]] || echo /html-tmp.\*)" '
      dd if=/dev/zero of=/storage/scan/ballast bs=1M 2>&1 | grep "No space left"
      kill -CONT "$process"' 'find /storage/scan -maxdepth 1 -name "clamav-*.tmp" -size +60k | grep -q .'
    send "$kind"
    id="$(cut --fields=4 "$uploads" | tail --lines=1)"
    wait_for_watcher 'No space left'
    wait_for 60 "The answer of ClamAV was not rejected." scan_was_rejected "$id"
    # ClamAV noticed the full disk, but its answer was "OK".
    is_logged clamav "$since" 'write error' || fail "ClamAV had enough space."
    ! is_logged clamav "$since" ' ERROR' || fail "ClamAV reported the full disk itself, so this shows nothing about the API."
    is_logged api "$since" 'A scan failed, and the disk space' || fail "The API did not log why the scan failed."
    check_waiting_files
    wait_for_metric 20 "$(scan_shortages during_scan) == 1"
    # The next attempt waits for the space.
    wait_for_metric 60 "$(scan_shortages waiting) >= 1"
    has_attempts '= 1' || fail "The full disk used another scan attempt."
    empty scan
    wait_for 120 "Files still wait for a result." nothing_waits
    has_attempts '= 2' || fail "The file was not scanned again."
    check_everything
  done
}

# --- Stopped containers ---------------------------------------------------------------------------------

# Usage: check_database_unavailable <user> <method> <path> [curl arguments]
check_database_unavailable() {
  local user="$1"
  shift
  as "$user" 503 "$@"
  [[ "$(body_value .code)" == DATABASE_UNAVAILABLE ]] || fail "$1 $2 of '$user' failed with an unexpected code."
}

# Also asks for a file of the sender and for a clean one of alice, so nothing may be released.
check_requests_without_postgresql() {
  local user path users=("$sender")
  path="/api/v1/files/$(awk -F '\t' '$1 == "good" && $3 == 202 { print $4; exit }' "$uploads")"
  if [[ "$sender" == service ]]; then
    users+=(wrong-key)
    for user in "${users[@]}"; do
      check_database_unavailable "$user" POST /api/v1/files --form "file=@$samples/photo.jpg"
    done
  fi
  for user in "${users[@]}"; do
    check_database_unavailable "$user" GET /api/v1/files
    check_database_unavailable "$user" GET /api/v1/files/usage
    check_database_unavailable "$user" GET "$path"
    check_database_unavailable "$user" GET "$path/download"
    check_database_unavailable "$user" DELETE "$path"
  done
  check_database_unavailable alice GET "/api/v1/files/${file_ids[report.pdf]}/download"
  as "$sender" 200 GET /health/live
}

# Once with a login and once with the service key, which is checked in the database.
run_postgresql_stopped() {
  log "Uploads with a login."
  stop_postgresql '500 UPLOAD_FAILED|503 STORAGE_NOT_VERIFIED' \
    'sum(filesentry_uploads_total{filesentry_upload_outcome=~"upload_failed|storage_not_verified"}) > 0'
  log "Uploads with the service key."
  sender=service
  # An upload whose key was checked just before the failure, or directly after it, can end like the ones above.
  stop_postgresql '503 DATABASE_UNAVAILABLE|500 UPLOAD_FAILED|503 STORAGE_NOT_VERIFIED' \
    'sum(http_server_request_duration_seconds_count{http_request_method="POST",http_route="api/v1/files",http_response_status_code="503"}) > 0'
  as wrong-key 401 GET /api/v1/files
  sender=bob
}

# Usage: stop_postgresql <pattern for check_answers> <condition that shows the failed uploads in the metrics>
stop_postgresql() {
  local sample='filesentry_sample_age_seconds{filesentry_sample="backlog"}'
  start_lanes
  wait_for_accepted 5
  start_slow_scan
  log "Killing PostgreSQL during uploads and a scan."
  "${compose[@]}" kill postgresql > /dev/null 2>&1
  begin_outage
  wait_for 30 "The API is still ready." api_is_not_ready
  check_requests_without_postgresql
  last_long_enough
  wait_for_metric 20 "$2"
  # Measured every minute.
  wait_for_metric 30 "$sample > 65"

  "${compose[@]}" up --detach --wait --no-recreate --no-deps postgresql > /dev/null 2>&1 || fail "PostgreSQL did not start again."
  wait_for 60 "The API is not ready again." api_is_ready
  wait_for_accepted 5
  wait_for_metric 75 "$sample < 30"
  stop_lanes
  wait_for 240 "Files still wait for a result." nothing_waits
  # The result of the scan that was running is lost.
  has_attempts '= 2' || fail "The outage did not interrupt a scan, or it used more than one attempt of a file."
  answers | grep --line-regexp --extended-regexp "$1" > /dev/null || fail "PostgreSQL was stopped, but no upload failed."
  check_everything "$1"
}

run_clamav_stopped() {
  start_lanes
  wait_for_accepted 5
  start_slow_scan
  log "Killing ClamAV during uploads and a scan."
  "${compose[@]}" kill clamav > /dev/null 2>&1
  begin_outage
  wait_for_metric 60 'filesentry_scanner_available == 0'
  last_long_enough
  check_waiting_files
  wait_for_metric 75 'filesentry_backlog_files > 0'

  "${compose[@]}" up --detach --wait --no-recreate --no-deps clamav > /dev/null 2>&1 || fail "ClamAV did not start again."
  stop_lanes
  wait_for_metric 60 'filesentry_scanner_available == 1'
  wait_for 240 "Files still wait for a result." nothing_waits
  # Only the scan that was running when ClamAV stopped counts.
  has_attempts '= 2' || fail "The outage did not interrupt a scan, or it used more than one attempt of a file."
  wait_for_metric 75 'filesentry_backlog_files == 0'
  check_everything '503 SCAN_BACKLOG_FULL'
}

signatures_were_loaded() {
  "${compose[@]}" logs --no-color --since "$1" clamav 2>&1 | grep 'Database correctly reloaded' > /dev/null
}

run_signature_reload() {
  local since start clean='filesentry_scan_files_total{filesentry_file_status="clean"}' before
  start_lanes
  wait_for_accepted 5
  start_slow_scan
  log "Reloading the signatures during uploads and a scan."
  before="$(metric "sum($clean)")"
  since="$(date --utc +%Y-%m-%dT%H:%M:%S.%NZ)"
  start=$SECONDS
  "${compose[@]}" exec -T clamav clamdscan --reload > /dev/null
  # With the low-resource profile, ClamAV does not scan while it loads the signatures.
  if [[ "$profile" == low-resource ]]; then wait_for_metric 60 'filesentry_scanner_available == 0'; fi
  wait_for 180 "ClamAV did not load the signatures." signatures_were_loaded "$since"
  log "ClamAV loaded the signatures in $((SECONDS - start)) seconds."
  wait_for_accepted 3
  stop_lanes
  wait_for_metric 60 'filesentry_scanner_available == 1'
  wait_for_metric 60 "sum($clean) > $before"
  # With that profile, the backlog can also reach its limit.
  if [[ "$profile" != low-resource ]]; then
    metric_exists "min_over_time(filesentry_scanner_available[$((SECONDS - start))s]) == 1" \
      || fail "Files had to wait for ClamAV during the reload."
    check_everything
  else
    check_everything '503 SCAN_BACKLOG_FULL'
  fi
}

run_full_backlog() {
  local number round
  log "Uploading more files than the backlog may have, $backlog_limit, while ClamAV does not answer."
  "${compose[@]}" pause clamav > /dev/null 2>&1
  for round in 1 2; do
    for ((number = 0; number < 20; number++)); do send small & done
    wait_for 120 "The uploads did not end." uploads_ended $((round * 20))
  done
  if (($(count_uploads 202) != backlog_limit)) || (($(grep --count --perl-regexp '\t503\tSCAN_BACKLOG_FULL\t' "$uploads") != 40 - backlog_limit)); then
    fail "The backlog has another limit. The uploads ended with: $(describe_uploads)."
  fi
  check_waiting_files
  wait_for_metric 20 "sum($(upload_outcome scan_backlog_full)) == $((40 - backlog_limit))"
  wait_for_metric 75 "filesentry_backlog_files == $backlog_limit and filesentry_backlog_files == filesentry_backlog_limit"

  "${compose[@]}" unpause clamav > /dev/null 2>&1
  wait_for 240 "Files still wait for a result." nothing_waits
  send small
  send infected
  [[ "$(tail --lines=2 "$uploads" | cut --fields=3 | sort --unique)" == 202 ]] || fail "Uploads are still rejected."
  wait_for_metric 75 'filesentry_backlog_files == 0'
  check_everything '503 SCAN_BACKLOG_FULL'
}

# --- The API is killed ----------------------------------------------------------------------------------

restarts() { docker inspect --format '{{.RestartCount}}' "$("${compose[@]}" ps --all --quiet api)"; }

# Usage: wait_for_restart <number of restarts before>. Docker starts the API again. The counters then start at 0.
wait_for_restart() {
  wait_for 60 "Docker did not start the API again." has_restarted "$1"
  wait_for 60 "The API is not ready again." api_is_ready
}

has_restarted() { (($(restarts) > $1)); }

run_killed_during_uploads() {
  local before
  before="$(restarts)"
  log "Killing the API while four files are received and another one is stored."
  start_slow_uploads 4
  wait_for_metric 10 'filesentry_upload_active == 4'
  # shellcheck disable=SC2016
  watch_storage 'quarantine/*.quarantine' 'ls /storage/temp /storage/quarantine; echo killed; kill -KILL "$process"'
  send small
  wait_for_watcher killed
  wait_for 60 "The uploads did not end." uploads_ended 5
  (($(count_uploads 000) >= 4)) || fail "The uploads were not interrupted: $(describe_uploads)."
  wait_for_restart "$before"
  send small
  send infected
  [[ "$(tail --lines=2 "$uploads" | cut --fields=3 | sort --unique)" == 202 ]] || fail "Uploads are rejected after the restart."
  wait_for_metric 20 'filesentry_upload_active == 0'
  wait_for_metric 20 "sum($(upload_outcome accepted)) == 2"
  check_everything 000
}

run_killed_during_scan() {
  local interrupted='filesentry_scan_attempts_total{error_type="worker_interrupted"}'
  for kind in small infected big; do send "$kind"; done
  wait_for 120 "Files still wait for a result." nothing_waits
  start_slow_scan
  log "Killing the API during a scan."
  "${compose[@]}" kill api > /dev/null 2>&1
  slow_scan_is_running || fail "The scan had already ended."
  "${compose[@]}" start api > /dev/null 2>&1
  wait_for 60 "The API is not ready again." api_is_ready
  check_waiting_files
  wait_for 240 "Files still wait for a result." nothing_waits
  # The new process counts from 0.
  wait_for_metric 20 "sum($interrupted) == 1"
  has_attempts '= 2' || fail "The interrupted scan was not repeated once."
  check_everything
}

run_killed_during_promotion() {
  local before
  before="$(restarts)"
  "${compose[@]}" pause clamav > /dev/null 2>&1
  for kind in big small infected big; do send "$kind"; done
  # shellcheck disable=SC2016
  watch_storage 'clean/*.promoting' 'ls -l /storage/quarantine /storage/clean; echo killed; kill -KILL "$process"'
  log "Killing the API during a promotion."
  "${compose[@]}" unpause clamav > /dev/null 2>&1
  wait_for_watcher killed
  watcher_says '\.promoting$' || fail "The API was not killed during a promotion."
  wait_for_restart "$before"
  wait_for 120 "Files still wait for a result." nothing_waits
  # The answer of ClamAV was already stored.
  has_attempts '= 1' || fail "The interrupted promotion used a scan attempt."
  wait_for_metric 20 'sum(filesentry_scan_files_total{filesentry_file_status="clean"}) == 3'
  check_everything
}

# --- Read-only storage -----------------------------------------------------------------------------------

# Usage: remount <area> <option>. Without the current options, because with rootless Docker they contain user IDs of the
# host. With "ro" it fails while a file is open for writing.
remount() { in_storage "mount --options-mode ignore --types tmpfs --options remount,$2 tmpfs /storage/$1"; }

run_read_only_storage() {
  local deferrals='filesentry_promotion_deferrals_total{filesentry_promotion_reason="not_writable"}'
  log "Making clean storage read-only."
  wait_for 10 "Clean storage could not be made read-only." remount clean ro
  ! in_storage 'touch /storage/clean/test' 2> /dev/null || fail "Clean storage is still writable."
  begin_outage
  for kind in big small infected small; do send "$kind"; done
  wait_for 120 "The clean files do not wait for storage." promotions_wait 3
  check_waiting_files
  check_download alice report.pdf
  wait_for_metric 20 "sum($deferrals) >= 3"
  last_long_enough
  promotions_wait 3 || fail "The clean files do not wait anymore."

  remount clean rw || fail "Clean storage could not be made writable again."
  wait_for 120 "Files still wait for a result." nothing_waits
  has_attempts '= 1' || fail "Read-only storage used a scan attempt."
  wait_for_metric 20 'sum(filesentry_scan_files_total{filesentry_file_status="clean"}) == 3'
  check_everything
}

# --- Collector --------------------------------------------------------------------------------------------

# Usage: set_collector <pass|slow|garbage>. A restart also ends the open connection of the API.
set_collector() {
  printf '%s\n' "$1" > "$work_dir/collector/mode"
  "${compose[@]}" restart --timeout 0 collector > /dev/null 2>&1
}

# Answers one connection. "slow" sends a byte every second and never ends its answer.
write_collector() {
  mkdir "$work_dir/collector"
  printf 'pass\n' > "$work_dir/collector/mode"
  cat > "$work_dir/collector/serve.sh" << 'SH'
#!/bin/sh
case "$(cat /collector/mode)" in
  pass) exec nc prometheus 9090 ;;
  slow) while sleep 1; do printf H; done ;;
  garbage) exec head -c 1000000 /dev/urandom ;;
esac
SH
  chmod --recursive a+rX "$work_dir/collector"
  chmod a+x "$work_dir/collector/serve.sh"
}

collector_failure_is_logged() {
  "${compose[@]}" logs --no-color --since "$1" api 2>&1 | grep 'could not be sent to the collector' > /dev/null
}

run_collector() {
  local mode since before start code
  for mode in stopped slow garbage; do
    log "Collector: $mode."
    # The API logs the problem only once in 10 minutes, but again after a restart.
    since="$(date --utc +%Y-%m-%dT%H:%M:%S.%NZ)"
    if [[ "$mode" == stopped ]]; then "${compose[@]}" kill collector > /dev/null 2>&1; else set_collector "$mode"; fi
    wait_for_metric 20 'absent(filesentry_backlog_limit)'
    wait_for 30 "The API did not log that the collector failed." collector_failure_is_logged "$since"
    for kind in small big infected small; do send "$kind"; done
    check_answers
    # Less than the 10 seconds after which an export ends.
    awk -F '\t' '$5 > 5 { exit 1 }' "$uploads" || fail "An upload waited for the collector."
    wait_for 60 "Files still wait for a result." nothing_waits

    # Docker would kill the API after 10 seconds.
    start=$SECONDS
    "${compose[@]}" stop api > /dev/null 2>&1
    code="$(docker inspect --format '{{.State.ExitCode}}' "$("${compose[@]}" ps --all --quiet api)")"
    [[ "$code" == 0 ]] || fail "The API ended with $code instead of 0 while the collector was $mode."
    "${compose[@]}" start api > /dev/null 2>&1
    wait_for 60 "The API is not ready again." api_is_ready
    log "The API stopped and started in $((SECONDS - start)) seconds."
    before="$(count_uploads 202)"
    send small
    send infected

    set_collector pass
    # The new process has counted these two uploads while it could not send anything.
    wait_for_metric 30 "sum($(upload_outcome accepted)) == $(($(count_uploads 202) - before))"
    check_everything
  done
}

# --- Start -------------------------------------------------------------------------------------------------

# Ends the uploads before the directory they use is removed.
stop_and_clean_up() {
  local exit_code=$?
  trap '' INT TERM
  set +e
  stop_lanes
  if ((exit_code != 0)) && [[ -s "$uploads" ]]; then
    log "Uploads of the scenario '$scenario' (number and status): $(describe_uploads)." >&2
  fi
  if ((exit_code != 0)) && [[ -s "$work_dir/watcher" ]]; then cat "$work_dir/watcher" >&2; fi
  jobs -p | xargs --no-run-if-empty kill 2> /dev/null
  wait
  (exit "$exit_code")
  cleanup
}

require_commands docker git curl jq python3
start_test failures
trap stop_and_clean_up EXIT
mkdir "$work_dir/files"
uploads="$work_dir/uploads"
: > "$uploads"
: > "$work_dir/earlier-uploads"
clone_repository
git -C "$checkout" checkout --quiet --detach "$(git -C "$repository_root" rev-parse HEAD)"
cp "$checkout/deploy/.env.example" "$checkout/deploy/.env"
set_env POSTGRES_PASSWORD "$(random_hex 24)"
set_env FILESENTRY_JWT_SIGNING_KEY "$(random_hex 48)"
set_env FILESENTRY_MINIMUM_FREE_BYTES "$minimum_free_bytes"
set_env FILESENTRY_MAXIMUM_WAITING_FILES "$backlog_limit"
set_env FILESENTRY_MAXIMUM_CONCURRENT_UPLOADS_PER_OWNER 50
set_env FILESENTRY_OTLP_ENDPOINT http://collector:4318/api/v1/otlp
set_env FILESENTRY_OTLP_INTERVAL_SECONDS 1
configure_current_settings
use_current_compose

tools_image="$(awk '/image: postgres/ { print $2 }' "$checkout/deploy/docker-compose.yml")"
write_collector
# The keeper holds the volumes, because one in memory is empty again when nobody uses it. It may mount them, so
# it has all rights. The user of the API in its image is 1654.
cat > "$work_dir/failures.override.yml" << YAML
services:
  api:
    environment:
      Jwt__AccessTokenLifetimeMinutes: "60"
      UploadRateLimit__PermitLimit: "1000"
      ScannerWorker__StuckJobTimeoutSeconds: "40"
  keeper:
    image: $tools_image
    entrypoint: ["sleep", "infinity"]
    init: true
    privileged: true
    network_mode: none
    volumes:
      - filesentry-temp:/storage/temp
      - filesentry-quarantine:/storage/quarantine
      - filesentry-clean:/storage/clean
      - clamav-temp:/storage/scan
  collector:
    image: $(awk '/image: clamav/ { print $2 }' "$checkout/deploy/docker-compose.yml")
    entrypoint: ["nc", "-lk", "-p", "4318", "-e", "/collector/serve.sh"]
    volumes: ["$work_dir/collector:/collector:ro"]
    healthcheck: { disable: true } # the one of ClamAV
  prometheus:
    image: $(awk '/image: prom/ { print $2 }' "$checkout/deploy/docker-compose.monitoring.yml")
    command:
      - --config.file=/etc/prometheus/prometheus.yml
      - --storage.tsdb.path=/prometheus
      - --web.enable-otlp-receiver
      - --query.lookback-delta=5s
    ports: ["127.0.0.1::9090"]
volumes:
  filesentry-temp: &small
    driver_opts: { type: tmpfs, device: tmpfs, o: "size=256m,mode=0700,uid=1654,gid=1654" }
  filesentry-quarantine: *small
  filesentry-clean: *small
  clamav-temp:
    driver_opts: { type: tmpfs, device: tmpfs, o: "size=1g,mode=0700,uid=100,gid=101" }
YAML
compose+=(--file "$work_dir/failures.override.yml")

if [[ -n "$signatures" ]]; then
  "${compose[@]}" run --rm --no-deps --volume "$(realpath "$signatures"):/from:ro" --entrypoint sh clamav \
    -c 'cp /from/*.cvd /var/lib/clamav/' > "$work_dir/run.log" 2>&1 \
    || { cat "$work_dir/run.log" >&2; fail "The signatures could not be copied."; }
fi
log "Building and starting the stack. The first ClamAV start takes several minutes."
start_current_stack
prometheus_url="http://$("${compose[@]}" port prometheus 9090)"
create_samples
register_user alice
login alice
upload alice report.pdf
upload alice image.png
wait_for_status alice report.pdf Clean
wait_for_status alice image.png Clean
# Sends the files of the scenarios. While PostgreSQL is stopped, an upload with the service key already fails when the
# key is checked and never reaches the code that stores files, so that scenario runs with both.
register_user bob
printf 'X-Api-Key: %s\n' "$(sed --quiet 's/^FILESENTRY_SERVICE_API_KEY=//p' "$checkout/deploy/.env")" > "$work_dir/service.header"
printf 'X-Api-Key: %s\n' "$(random_hex 32)" > "$work_dir/wrong-key.header"
check_storage_maintenance
wait_for_new_counters

for scenario in "${scenarios[@]}"; do
  log "=== $scenario ==="
  start=$SECONDS
  # A login is valid for one hour.
  login alice
  login bob
  "run_${scenario//-/_}"
  # What the checks changed must not reach the next scenario.
  if [[ -s "$uploads" ]]; then check_everything; fi
  log "=== $scenario passed after $((SECONDS - start)) seconds ==="
done

log "Removing the files that interrupted uploads left, with maintenance in Enforce mode."
find_leftovers
removed="$(sed --regexp-extended 's|=([0-9]+)|=\1/\1|g' <<< "$REPLY")"
set_env FILESENTRY_STORAGE_MAINTENANCE_MODE Enforce
"${compose[@]}" up --no-start --no-deps api > /dev/null 2>&1
expect_findings "$removed" Enforce
set_env FILESENTRY_STORAGE_MAINTENANCE_MODE ReportOnly
"${compose[@]}" up --no-start --no-deps api > /dev/null 2>&1
check_storage_maintenance
check_download alice report.pdf
check_download alice image.png
