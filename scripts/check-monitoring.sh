#!/usr/bin/env bash
# Quick checks of the optional monitoring, deploy/docker-compose.monitoring.yml: how Prometheus is
# reachable, its configuration, and the alert rules with their test cases. Starts no stack and needs no
# image of the API. scripts/test-monitoring.sh tests the same rules with a real stack.
#
# Usage: scripts/check-monitoring.sh

source "$(dirname "${BASH_SOURCE[0]}")/lib/stack-test.sh"

(($# == 0)) || fail "Usage: $0"
require_commands docker jq

rules="$repository_root/deploy/prometheus/alerts.yml"
tests=("$repository_root"/tests/prometheus/*.test.yml)

# The variables are not interpolated, so an image that depends on the environment is rejected too.
image="$(docker compose --file "$repository_root/deploy/docker-compose.monitoring.yml" \
  config --no-interpolate --format json | jq --raw-output '.services.prometheus.image')"
[[ "$image" =~ ^prom/prometheus:v3\.[0-9]+\.[0-9]+-distroless@sha256:[0-9a-f]{64}$ ]] \
  || fail "Prometheus uses '$image' instead of an exact version with a digest."

deployment="$(env --ignore-environment "PATH=$PATH" "HOME=$HOME" ${DOCKER_HOST:+"DOCKER_HOST=$DOCKER_HOST"} \
  docker compose --env-file "$repository_root/deploy/.env.example" \
  --file "$repository_root/deploy/docker-compose.yml" \
  --file "$repository_root/deploy/docker-compose.monitoring.yml" config --format json)"

services="$(jq --raw-output '.services | keys | sort | join(" ")' <<< "$deployment")"
[[ "$services" == "api clamav migrate postgresql prometheus" ]] \
  || fail "With monitoring, the deployment starts '$services'."
ports="$(jq --compact-output '[.services.prometheus.ports[] | [.host_ip, .target]]' <<< "$deployment")"
[[ "$ports" == '[["127.0.0.1",9090]]' ]] || fail "Prometheus is published on '$ports', not only on loopback."
jq --exit-status '
  (.services.prometheus.networks | keys) as $networks
  | .networks.monitoring.internal and ($networks | sort) == ["monitoring", "prometheus-ui"]
    and ([.services | to_entries[] | select(.key != "prometheus" and .key != "api") | .value.networks | keys[]]
      | all(. as $network | $networks | index($network) | not))' <<< "$deployment" > /dev/null \
  || fail "Prometheus shares a network with PostgreSQL or ClamAV, or the network of the API is not internal."

promtool() {
  docker run --rm --network none --volume "$repository_root:/src:ro" --entrypoint /bin/promtool "$image" "$@"
}
promtool check config --lint=all --lint-fatal /src/deploy/prometheus/prometheus.yml
promtool check rules --lint=all --lint-fatal /src/deploy/prometheus/alerts.yml
promtool test rules "${tests[@]/#$repository_root//src}"

# Every alert has a case that fires, one that does not, and instructions.
alerts="$(sed --quiet 's/^ *- alert: //p' "$rules")"
[[ -n "$alerts" ]] || fail "There are no alert rules."
while read -r alert; do
  # A test case of an alert that must fire has "exp_samples:" before the next one begins.
  cases="$(awk -v selector="alertname=\"$alert\", alertstate=\"firing\"}" '
    function finish() { if (open) print "silent"; open = 0 }
    /expr:/ { finish(); open = index($0, selector) > 0 }
    /exp_samples:/ { if (open) print "fires"; open = 0 }
    /- name:/ { finish() }
    END { finish() }' "${tests[@]}")"
  [[ "$cases" == *fires* && "$cases" == *silent* ]] || fail "$alert needs a test case that fires and one that does not."
  grep --quiet "^### $alert\$" "$repository_root/docs/monitoring.md" || fail "docs/monitoring.md does not explain $alert."
  grep --quiet "docs/monitoring.md#${alert,,}\$" "$rules" || fail "$alert has no link to its instructions."
done <<< "$alerts"

log "PASSED: $(wc --lines <<< "$alerts") alert rules, and Prometheus only on loopback."
