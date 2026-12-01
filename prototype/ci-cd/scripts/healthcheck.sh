#!/bin/sh
# One-shot health check of the integrated stack, from the host.
# Exit status is the number of failed checks (0 = everything healthy), so CI and
# deploy-all.sh can fail on it.
#
# Checks the published entry points, then asks Prometheus which internal services
# its blackbox probes see as down.
set -u

frontend=${SD6_FRONTEND_URL:-http://127.0.0.1:3000/}
paperless=${SD6_PAPERLESS_URL:-http://127.0.0.1:18000/api/}
grafana=${SD6_GRAFANA_URL:-http://127.0.0.1:3001}
prometheus=${SD6_PROMETHEUS_URL:-http://127.0.0.1:19090}
failed=0

check() { # name url accepted-status...
    name=$1 url=$2
    shift 2
    code=$(curl -s -o /dev/null -w '%{http_code}' --max-time 10 "$url" || echo 000)
    for ok in "$@"; do
        if [ "$code" = "$ok" ]; then
            printf 'PASS  %-22s %s (%s)\n' "$name" "$url" "$code"
            return
        fi
    done
    printf 'FAIL  %-22s %s (%s)\n' "$name" "$url" "$code"
    failed=$((failed + 1))
}

check frontend "$frontend" 200
# Without a token the API answers 401, or 302 towards the login page: it is up.
check "paperless api" "$paperless" 200 302 401
check grafana "$grafana/api/health" 200
check prometheus "$prometheus/-/ready" 200

# Internal services are only reachable inside Docker networks: read the probes.
probes=$(curl -s --max-time 10 "$prometheus/api/v1/query" --data-urlencode 'query=probe_success' |
    python3 -c '
import json, sys
try:
    results = json.load(sys.stdin)["data"]["result"]
except (ValueError, KeyError):
    results = []
for item in results:
    print(item["metric"].get("service", "?"), item["metric"].get("generation", "?"), item["value"][1])')
if [ -z "$probes" ]; then
    echo "FAIL  internal probes         Prometheus returned no probe results yet"
    failed=$((failed + 1))
else
    while read -r service generation up; do
        if [ "$up" = 1 ]; then
            printf 'PASS  %-22s %s\n' "$service" "($generation, internal probe)"
        else
            printf 'FAIL  %-22s %s\n' "$service" "($generation, internal probe)"
            failed=$((failed + 1))
        fi
    done <<EOF
$probes
EOF
fi

[ "$failed" -eq 0 ] && echo "Healthy." || echo "$failed check(s) failed."
exit "$failed"
