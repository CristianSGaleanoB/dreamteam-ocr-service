#!/bin/sh
# Export centralized logs from Loki into logs/ as JSON Lines (evidence for Lab 9).
#
#   prototype/observability/export-logs.sh [LogQL selector] [minutes]
#   prototype/observability/export-logs.sh '{service="webserver"} |= "ocr."' 60
#
# Runs the query from inside the observability network (no Loki port is
# published) and writes logs/<timestamp>-loki.jsonl. Redacted secrets stay redacted.
set -eu
repo=$(CDPATH='' cd -- "$(dirname -- "$0")/../.." && pwd)
query=${1:-'{project=~".+"}'}
minutes=${2:-60}
project=$("$repo/scripts/docker/project.sh")-observability
out="$repo/logs/$(date -u +%Y%m%dT%H%M%SZ)-loki.jsonl"
end=$(date -u +%s)
start=$((end - minutes * 60))
encoded=$(printf '%s' "$query" | od -An -tx1 | tr -d ' \n' | sed 's/../%&/g')
container=$(docker ps -q --filter "label=com.docker.compose.project=$project" \
    --filter "label=com.docker.compose.service=prometheus")
[ -n "$container" ] || { echo "Observability stack is not running (scripts/docker/up.sh)" >&2; exit 1; }
docker exec "$container" wget -qO- \
    "http://loki:3100/loki/api/v1/query_range?query=$encoded&start=${start}000000000&end=${end}000000000&limit=5000&direction=forward" \
    > "$out"
echo "Wrote $out"
