#!/bin/sh
# Official local stack; arguments are passed directly to Docker Compose.
set -eu
workspace=$(CDPATH= cd -- "$(dirname -- "$0")/../.." && pwd)
cd "$workspace"

# Prevent automatic source-control inspection by Buildx.
export BUILDX_GIT_INFO=false

case "${1:-}" in
    build) set -- --profile migration "$@" ;;
    start)
        shift
        # Start missing services only; never rebuild or recreate existing ones.
        set -- up -d --no-recreate --no-build --pull never "$@"
        ;;
esac

exec docker compose \
    --env-file paperless-ngx/.env \
    --env-file paperless-ngx/PaperlessAcl/.env \
    --env-file ocr-service/.env \
    --env-file ocr-service/iam/.env \
    -p sd6-ocr-local \
    -f ocr-service/docker/compose/compose.yaml \
    -f ocr-service/docker/compose/compose.iam.yaml \
    -f ocr-service/docker/compose/compose.integration.yaml "$@"
# Standalone frontend lives in the frontend repo: frontend/docker/frontend.sh
