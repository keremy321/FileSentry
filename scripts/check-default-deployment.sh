#!/usr/bin/env bash
# Quick checks that the default deployment stays lightweight: the same services as v1.1.0, no
# telemetry unless the operator sets it up, and an API image of about the same size. Starts nothing
# and measures no time, so the same image always gives the same result.
#
# The size of the application changes only with a commit. The complete image also contains the
# Ubuntu updates of the day it was built, so its limit leaves more room. docs/performance.md gives
# the reason for each limit and says what to do when one is reached.
#
# Usage: scripts/check-default-deployment.sh <API image>

source "$(dirname "${BASH_SOURCE[0]}")/lib/stack-test.sh"

[[ $# == 1 ]] || fail "Usage: $0 <API image>"
image="$1"
require_commands docker jq python3

# v1.1.0 has 3,359,719 and 108,266,088 bytes, plus 3 MB and 10 MB.
maximum_application_bytes=6359719
maximum_image_bytes=118266088

deployment="$(env --ignore-environment "PATH=$PATH" "HOME=$HOME" ${DOCKER_HOST:+"DOCKER_HOST=$DOCKER_HOST"} \
  docker compose --env-file "$repository_root/deploy/.env.example" \
  --file "$repository_root/deploy/docker-compose.yml" config --format json)"

services="$(jq --raw-output '.services | keys | sort | join(" ")' <<< "$deployment")"
[[ "$services" == "api clamav migrate postgresql" ]] \
  || fail "The default deployment starts '$services' instead of 'api clamav migrate postgresql'."

# Lists the names of all telemetry endpoints that have a value: in the environment that Compose
# sets, in the image, and in the application settings.
endpoints="$(
  {
    jq '.services[].environment // {}' <<< "$deployment"
    docker image inspect "$image" \
      | jq '.[0].Config.Env // [] | map(capture("^(?<key>[^=]+)=(?<value>.*)$"; "s")) | from_entries'
    jq '[paths(scalars) as $path | {key: ($path | join("__")), value: getpath($path)}] | from_entries' \
      "$repository_root/src/FileSentry.Api/appsettings.json"
  } | jq --raw-output 'to_entries[]
    | select((.key | test("otel|otlp|telemetry"; "i")) and (.key | test("endpoint"; "i")))
    | select(.value != null and .value != "") | .key'
)"
[[ -z "$endpoints" ]] || fail "Telemetry is on by default: ${endpoints//$'\n'/, }."

read -r image_bytes application_bytes < <(python3 -I "$repository_root/scripts/lib/image-size.py" "$image")
((application_bytes <= maximum_application_bytes)) \
  || fail "The application has $application_bytes compressed bytes; the limit is $maximum_application_bytes."
((image_bytes <= maximum_image_bytes)) \
  || fail "The API image has $image_bytes compressed bytes; the limit is $maximum_image_bytes."

log "PASSED: services '$services', telemetry off, application $application_bytes bytes, image $image_bytes bytes."
