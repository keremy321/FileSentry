#!/usr/bin/env bash
# Tests the optional monitoring, deploy/docker-compose.monitoring.yml, with a real stack: every metric
# and attribute in the alert rules must arrive in Prometheus under that name, a healthy installation must
# have no alert, and a stopped ClamAV, a full backlog, low disk space, and a stuck worker must have one.
# From the host, it must be possible to read from Prometheus, but not to write.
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

# Usage: metrics_request <metric>. Prints a valid OTLP request with one value.
metrics_request() {
  jq --null-input --compact-output --arg name "$1" --arg time "$(date +%s)000000000" '{resourceMetrics: [{
    resource: {attributes: [{key: "service.name", value: {stringValue: "test"}}]},
    scopeMetrics: [{metrics: [{name: $name, gauge: {dataPoints: [{timeUnixNano: $time, asDouble: 1}]}}]}]}]}'
}

# Usage: check_refused <method> <path> [curl arguments]. Sends metrics to the published port. The path goes
# out exactly as given. The answer must come from the proxy, not from Prometheus.
check_refused() {
  local method="$1" path="$2" status
  shift 2
  status="$(curl -q --silent --noproxy '*' --max-time 10 --request "$method" --request-target "$path" \
    --header 'Content-Type: application/json' --data "$(metrics_request intruder)" \
    --output "$work_dir/body" --write-out '%{http_code}' "$@" "$prometheus_url/")" || fail "$method $path did not complete."
  if [[ ! "$status" =~ ^4(00|03|05|13)$ || "$(< "$work_dir/body")" != *'<center>nginx</center>'* ]]; then
    fail "$method $path returned HTTP $status and was not refused by the proxy."
  fi
}

check_proxy() {
  local receiver=/api/v1/otlp/v1/metrics path method names address
  # The same request is valid, and works in the private network.
  metrics_request allowed > "$work_dir/allowed.json"
  "${compose[@]}" exec -T prometheus-proxy wget -q -O /dev/null --header 'Content-Type: application/json' \
    --post-data "$(cat "$work_dir/allowed.json")" "http://prometheus:9090$receiver" || fail "Prometheus accepts no metrics."

  for path in "$receiver" "/$receiver" "$receiver/" "$receiver?/api/v1/labels" /api/v1//otlp/v1/metrics \
    /api/v1/labels/../otlp/v1/metrics /api/v1/labels/%2e%2e/otlp/v1/metrics /api/v1/labels/..%2fotlp/v1/metrics \
    /api/v1%2Fotlp/v1/metrics /api/v1/%6ftlp/v1/metrics /API/V1/OTLP/v1/metrics "/api/v1/labels;/../otlp/v1/metrics" \
    "/api/v1/labels#$receiver" "/assets/..$receiver" "http://localhost$receiver" \
    /api/v1/write /api/v1//write /api/v1/read /api/v1/admin/tsdb/snapshot /api/v1/admin/tsdb/delete_series \
    /-/reload /-/quit /debug/pprof/heap /metrics /federate; do
    check_refused POST "$path" --header 'X-HTTP-Method-Override: GET' --header "X-Original-URL: $receiver"
    check_refused GET "$path" --header 'X-HTTP-Method-Override: POST' --header "X-Original-URL: $receiver"
  done
  check_refused POST "/api/v1/labels?x=/../../otlp/v1/metrics"
  for method in PUT PATCH DELETE OPTIONS TRACE; do
    check_refused "$method" "$receiver"
    check_refused "$method" /api/v1/labels
  done
  check_refused GET /query --header 'Host: website.example'
  head --bytes=100000 /dev/zero | tr '\0' a > "$work_dir/large"
  check_refused POST /api/v1/labels --data "@$work_dir/large"

  names="$(prometheus label/__name__/values | jq --raw-output '.data[]')"
  grep --line-regexp allowed <<< "$names" > /dev/null || fail "The valid metric did not arrive."
  if grep intruder <<< "$names"; then fail "The host can send metrics to Prometheus."; fi

  # The interface, its script, a query, and the suggestions of its input field.
  curl -q --silent --fail --noproxy '*' --output "$work_dir/body" "$prometheus_url/query" || fail "The interface does not work."
  path="$(grep --only-matching '/assets/[^"]*\.js' "$work_dir/body")"
  curl -q --silent --fail --noproxy '*' --output /dev/null "$prometheus_url$path" || fail "The interface has no script."
  [[ "$(prometheus query --get --data-urlencode 'query=1 + 1' | jq --raw-output '.data.result[1]')" == 2 ]] \
    || fail "A query does not work."
  prometheus series --data-urlencode 'match[]=allowed' | jq --exit-status '.data | length == 1' > /dev/null \
    || fail "The input field gets no suggestions."

  # Only over the proxy. With rootless Docker, the host never reaches the address of a container.
  [[ -z "$("${compose[@]}" port prometheus 9090 2> /dev/null | grep --invert-match ':0$' || true)" ]] || fail "Prometheus publishes its port."
  address="$(docker inspect --format '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}' "$("${compose[@]}" ps --quiet prometheus)")"
  if curl -q --silent --noproxy '*' --max-time 5 --output /dev/null "http://$address:9090/-/ready"; then
    fail "The host reaches Prometheus without the proxy."
  fi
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
address="$("${compose[@]}" port prometheus-proxy 8080)"
[[ "$address" == 127.0.0.1:* ]] || fail "Prometheus is published on '$address'."
prometheus_url="http://$address"
curl -q --silent --fail --noproxy '*' --retry 10 --retry-all-errors --output /dev/null "$prometheus_url/-/ready" \
  || fail "Prometheus is not ready."
prometheus query --request GET --header 'Origin: https://example.com' --data-urlencode query=1 --get \
  --dump-header "$work_dir/headers" --output /dev/null
if grep --ignore-case '^access-control-allow-origin' "$work_dir/headers"; then fail "Other websites may read from Prometheus."; fi

log "Checking what the host can do with the published port."
check_proxy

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
