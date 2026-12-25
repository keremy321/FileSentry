#!/usr/bin/env bash
# Tests the optional monitoring, deploy/docker-compose.monitoring.yml, with a real stack: every metric
# and attribute in the alert rules must arrive in Prometheus under that name, a healthy installation must
# have no alert, and a stopped ClamAV, a full backlog, low disk space, and a stuck worker must have one.
#
# The test uses shorter intervals and shortens the time that an alert waits ("for"). The expressions of
# the rules are not changed. The first start downloads the ClamAV signatures.
#
# Usage: scripts/test-monitoring.sh

source "$(dirname "${BASH_SOURCE[0]}")/lib/stack-test.sh"

(($# == 0)) || fail "Usage: $0"

lock_seconds=480 # longer than a healthy scanner may need for one step

# Usage: prometheus <path> [curl arguments]. Prints the answer of the HTTP API.
prometheus() {
  local path="$1"
  shift
  curl -q --silent --show-error --fail --noproxy '*' --max-time 10 "$@" "$prometheus_url/api/v1/$path"
}

firing_alerts() {
  prometheus alerts | jq --raw-output '[.data.alerts[] | select(.state == "firing") | .labels.alertname] | unique[]'
}

# Usage: wait_for_alert <seconds> <alert>
wait_for_alert() {
  local deadline=$((SECONDS + $1))
  until firing_alerts | grep --line-regexp "$2" > /dev/null; do
    ((SECONDS < deadline)) || fail "The alert '$2' does not fire. These do: $(firing_alerts | tr '\n' ' ')"
    sleep 2
  done
  log "'$2' fires: $(prometheus alerts | jq --raw-output --arg alert "$2" \
    '[.data.alerts[] | select(.labels.alertname == $alert) | .annotations.summary] | join(" ")')"
}

# Usage: wait_for_no_alert <seconds>. Prometheus shows old values for 5 minutes.
wait_for_no_alert() {
  local deadline=$((SECONDS + $1))
  until [[ -z "$(firing_alerts)" ]]; do
    ((SECONDS < deadline)) || fail "These alerts still fire: $(firing_alerts | tr '\n' ' ')"
    sleep 2
  done
}

require_commands docker git curl jq
start_test monitoring
clone_repository
git -C "$checkout" checkout --quiet --detach "$(git -C "$repository_root" rev-parse HEAD)"
cp "$checkout/deploy/.env.example" "$checkout/deploy/.env"
set_env POSTGRES_PASSWORD "$(random_hex 24)"
set_env FILESENTRY_JWT_SIGNING_KEY "$(random_hex 48)"
set_env FILESENTRY_MAXIMUM_WAITING_FILES 2
set_env FILESENTRY_PROMETHEUS_PORT 0 # Docker picks a free port.
configure_current_settings
use_current_compose

mkdir "$work_dir/prometheus"
sed 's/evaluation_interval: .*/evaluation_interval: 5s/' \
  "$checkout/deploy/prometheus/prometheus.yml" > "$work_dir/prometheus/prometheus.yml"
sed 's/^\( *for:\) .*/\1 10s/' "$checkout/deploy/prometheus/alerts.yml" > "$work_dir/prometheus/alerts.yml"
chmod --recursive a+rX "$work_dir/prometheus"
# A database command without a time limit is the simplest way to let the worker hang later.
# shellcheck disable=SC2016 # Compose reads the variables
sed "s|<directory>|$work_dir/prometheus|" > "$work_dir/monitoring.override.yml" << 'YAML'
services:
  api:
    environment:
      ConnectionStrings__PostgreSql: Host=postgresql;Database=${POSTGRES_DB};Username=${POSTGRES_USER};Password=${POSTGRES_PASSWORD};Command Timeout=0
      ClamAV__ScanTimeoutSeconds: "10"
      Jwt__AccessTokenLifetimeMinutes: "60"
      Telemetry__IntervalSeconds: "5"
  prometheus:
    volumes:
      - <directory>:/etc/prometheus:ro
YAML
compose+=(--file "$checkout/deploy/docker-compose.monitoring.yml" --file "$work_dir/monitoring.override.yml")

log "Building and starting the stack. The first ClamAV start takes several minutes."
start_current_stack
address="$("${compose[@]}" port prometheus 9090)"
[[ "$address" == 127.0.0.1:* ]] || fail "Prometheus is published on '$address'."
prometheus_url="http://$address"
curl -q --silent --fail --noproxy '*' --retry 10 --retry-all-errors --output /dev/null "$prometheus_url/-/ready" \
  || fail "Prometheus is not ready."
prometheus query --request GET --header 'Origin: https://example.com' --data-urlencode query=1 --get \
  --dump-header "$work_dir/headers" --output /dev/null
if grep --ignore-case '^access-control-allow-origin' "$work_dir/headers"; then fail "Other websites may read from Prometheus."; fi

# Docker does not forward anything between two networks.
container="$("${compose[@]}" ps --quiet prometheus)"
for service in postgresql clamav; do
  shared="$(docker inspect "$container" "$("${compose[@]}" ps --quiet "$service")" \
    | jq --compact-output '(.[0].NetworkSettings.Networks | keys) - ((.[0].NetworkSettings.Networks | keys) - (.[1].NetworkSettings.Networks | keys))')"
  [[ "$shared" == '[]' ]] || fail "Prometheus and '$service' share the networks $shared."
done

log "Uploading files to a healthy installation."
create_samples
register_user alice
login alice
upload alice report.pdf
wait_for_status alice report.pdf Clean
check_download alice report.pdf
upload alice infected.pdf
check_unavailable alice infected.pdf Infected
# The age of the signatures and the backlog are measured shortly after the start.
wait_for_no_alert 120
sleep 60
wait_for_no_alert 0

log "Stopping ClamAV and filling the backlog of 2 files."
"${compose[@]}" stop clamav > /dev/null 2>&1
upload alice image.png
upload alice photo.jpg
as alice 503 POST /api/v1/files --form "file=@$samples/pending.pdf"
wait_for_alert 180 FileSentryClamAvUnavailable
wait_for_alert 120 FileSentryBacklogNearLimit
wait_for_alert 30 FileSentryBacklogFull

log "Requiring more free space than the disk has."
set_env FILESENTRY_MINIMUM_FREE_BYTES 1000000000000000
"${compose[@]}" up --detach --no-deps api > /dev/null 2>&1
find_api_port
"${compose[@]}" up --detach --wait --no-deps clamav > /dev/null 2>&1 || fail "ClamAV did not start again."
wait_until_ready
for ((number = 0; number < 3; number++)); do
  as alice 507 POST /api/v1/files --form "file=@$samples/pending.pdf"
done
wait_for_alert 120 FileSentryLowDiskSpace
wait_for_alert 120 FileSentryUploadsFail
wait_for_alert 180 FileSentryFilesWaitForStorage

log "Repairing it. The waiting files must continue."
set_env FILESENTRY_MINIMUM_FREE_BYTES 1073741824
"${compose[@]}" up --detach --no-deps api > /dev/null 2>&1
find_api_port
wait_until_ready
wait_for_status alice image.png Clean
wait_for_status alice photo.jpg Clean
check_download alice image.png

log "Checking the names that the alert rules use."
known="$(prometheus label/__name__/values | jq --raw-output '.data[]'; prometheus labels | jq --raw-output '.data[]')"
missing="$(sed 's/#.*//' "$checkout/deploy/prometheus/alerts.yml" | grep --only-matching --word-regexp 'filesentry_[a-z_]*' \
  | sort --unique | grep --invert-match --line-regexp --fixed-strings "$known" || true)"
[[ -z "$missing" ]] || fail "Prometheus did not receive: ${missing//$'\n'/, }."
unhealthy="$(prometheus rules | jq --raw-output '.data.groups[].rules[] | select(.health != "ok") | .name')"
[[ -z "$unhealthy" ]] || fail "Prometheus cannot evaluate: ${unhealthy//$'\n'/, }."

log "Locking the table of the files, so that the scanner hangs. This takes 6 minutes."
sql "BEGIN; LOCK TABLE \"FileRecords\"; SELECT pg_sleep($lock_seconds);" > /dev/null 2>&1 &
background_pid=$!
wait_for_alert "$lock_seconds" FileSentryWorkerStuck
wait_for_alert 5 FileSentryBacklogUnknown
sql "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE query LIKE '%pg_sleep%' AND pid <> pg_backend_pid()" > /dev/null
wait "$background_pid" 2> /dev/null || true
background_pid=""

log "The scanner must continue, and all alerts must end."
check_new_upload alice after.pdf
wait_for_no_alert 420
