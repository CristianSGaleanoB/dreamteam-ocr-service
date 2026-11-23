#!/bin/sh
# Explicit opt-in companion to local-compose.sh; no action is implicit.
set -eu
export BUILDX_GIT_INFO=false
export PYTHONDONTWRITEBYTECODE=1
exec python3 "$(dirname -- "$0")/multiformat/control.py" "$@"
