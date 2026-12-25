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
images="$(docker compose --file "$repository_root/deploy/docker-compose.monitoring.yml" \
  config --no-interpolate --format json | jq --raw-output '.services.prometheus.image, .services["prometheus-proxy"].image')"
{ read -r image; read -r proxy_image; } <<< "$images"
[[ "$image" =~ ^prom/prometheus:v3\.[0-9]+\.[0-9]+-distroless@sha256:[0-9a-f]{64}$ ]] \
  || fail "Prometheus uses '$image' instead of an exact version with a digest."
[[ "$proxy_image" =~ ^nginx:1\.[0-9]+\.[0-9]+-alpine-slim@sha256:[0-9a-f]{64}$ ]] \
  || fail "The proxy uses '$proxy_image' instead of an exact version with a digest."

deployment="$(env --ignore-environment "PATH=$PATH" "HOME=$HOME" ${DOCKER_HOST:+"DOCKER_HOST=$DOCKER_HOST"} \
  docker compose --env-file "$repository_root/deploy/.env.example" \
  --file "$repository_root/deploy/docker-compose.yml" \
  --file "$repository_root/deploy/docker-compose.monitoring.yml" config --format json)"

services="$(jq --raw-output '.services | keys | sort | join(" ")' <<< "$deployment")"
[[ "$services" == "api clamav migrate postgresql prometheus prometheus-proxy" ]] \
  || fail "With monitoring, the deployment starts '$services'."
# Only the proxy publishes a port besides the API, and only on loopback.
ports="$(jq --compact-output '[.services | to_entries[] | select(.key != "api" and .value.ports)
  | [.key, (.value.ports[] | .host_ip, .target)]]' <<< "$deployment")"
[[ "$ports" == '[["prometheus-proxy","127.0.0.1",8080]]' ]] || fail "These ports are published: $ports."
jq --exit-status '
  def networks(service): .services[service].networks | keys | sort;
  .networks.monitoring.internal
    and .networks.monitoring.driver_opts["com.docker.network.bridge.gateway_mode_ipv4"] == "isolated"
    and networks("prometheus") == ["monitoring"]
    and networks("prometheus-proxy") == ["monitoring", "prometheus-ui"]
    and networks("api") == ["default", "monitoring"]
    and ([networks("postgresql", "clamav", "migrate")[]] | unique) == ["default"]' <<< "$deployment" > /dev/null \
  || fail "The containers are in other networks than expected, or the network of Prometheus is not isolated."
docker run --rm --network none --read-only --tmpfs /tmp --user 101:101 --entrypoint nginx \
  --volume "$repository_root/deploy/nginx/prometheus.conf:/etc/nginx/nginx.conf:ro" "$proxy_image" -t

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

log "PASSED: $(wc --lines <<< "$alerts") alert rules, and only the proxy is published, on loopback."
