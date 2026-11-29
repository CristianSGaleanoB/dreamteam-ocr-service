#!/bin/sh
# Standalone frontend stack (US-53) for the current scripts/docker path.
# Lifts only the React SPA in its own Compose project; the browser calls
# Django directly, so no shared network or ownership marker is touched.
# Start the OCR/Paperless stacks first, then: ./docker/frontend.sh up
set -eu
workspace=$(CDPATH= cd -- "$(dirname -- "$0")/../.." && pwd)
cd "$workspace"

FRONTEND_DIR="$workspace/frontend"
if [ ! -f "$FRONTEND_DIR/Dockerfile" ]; then
    echo "frontend checkout missing next to ocr-service: $FRONTEND_DIR" >&2
    exit 1
fi

compose() {
    docker compose \
        -p sd6-frontend \
        -f ocr-service/docker/compose/compose.frontend.yaml "$@"
}

case "${1:-}" in
    build) compose build ;;
    up) compose up -d ;;
    down) compose down ;;
    ps) compose ps ;;
    logs) compose logs --tail=100 "$@" ;;
    config) compose config --quiet && echo OK ;;
    *)
        echo "Usage: ./docker/frontend.sh {build|up|down|ps|logs|config}" >&2
        echo "Env: FRONTEND_PORT (default 3000), FRONTEND_API_BASE_URL (default http://127.0.0.1:18000/api/)" >&2
        exit 2
        ;;
esac
