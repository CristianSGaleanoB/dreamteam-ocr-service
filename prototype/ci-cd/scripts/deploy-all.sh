#!/bin/sh
# Deploy the whole integrated stack with the team's scripts/docker chain, in order:
#   OCR + Search + observability -> Paperless (integrated) -> frontend -> health check.
#
#   prototype/ci-cd/scripts/deploy-all.sh            # full chain, builds images
#   prototype/ci-cd/scripts/deploy-all.sh --no-build # reuse images already built
#
# Sibling checkouts are expected next to ocr-service (override with
# SD6_PAPERLESS_REPOSITORY / SD6_FRONTEND_REPOSITORY). Every step is the documented
# command from paperless-ngx/README.md "Integrated deployment"; nothing here
# replaces them. The scripts are idempotent: existing state and credentials are kept.
set -eu

build=1
case "${1:-}" in
    --no-build) build=0 ;;
    "") ;;
    *) echo "usage: $0 [--no-build]" >&2; exit 2 ;;
esac

ocr=$(CDPATH='' cd -- "$(dirname -- "$0")/../../.." && pwd)
root=$(dirname -- "$ocr")
paperless=${SD6_PAPERLESS_REPOSITORY:-$root/paperless-ngx}
frontend=${SD6_FRONTEND_REPOSITORY:-$root/frontend}

step() { printf '\n==> %s\n' "$*"; }

# require_uint <name> <value> <min>: exit with a clear error unless value is an integer >= min.
require_uint() {
    case $2 in
        '' | *[!0-9]*) echo "$1 must be an integer >= $3, got: '$2'" >&2; exit 2 ;;
    esac
    [ "$2" -ge "$3" ] || { echo "$1 must be an integer >= $3, got: '$2'" >&2; exit 2; }
}

# Poll interval and wait bound (seconds) for services that are still starting.
poll=${DEPLOY_POLL_INTERVAL:-15}
wait_limit=${DEPLOY_WAIT_TIMEOUT:-900}
require_uint DEPLOY_POLL_INTERVAL "$poll" 1
require_uint DEPLOY_WAIT_TIMEOUT "$wait_limit" 0
up_attempts=2

# Helpers run in subshells (body in parentheses) so their variables never leak.

# if_building <cmd...>: run cmd unless --no-build was given.
if_building() { [ "$build" -eq 0 ] || "$@"; }

# wait_until <timeout> <cmd...>: poll quietly until cmd succeeds; the bound is
# real elapsed time (date +%s), so a slow cmd cannot stretch it unnoticed.
wait_until() (
    deadline=$(($(date +%s) + $1))
    shift
    until "$@" >/dev/null 2>&1; do
        remaining=$((deadline - $(date +%s)))
        [ "$remaining" -gt 0 ] || return 1
        nap=$poll
        [ "$nap" -le "$remaining" ] || nap=$remaining
        echo "  not ready yet (${remaining}s left), checking again in ${nap}s"
        sleep "$nap"
    done
)

# give_up <cmd...>: say so, then run cmd once with its output visible; its exit
# code is the result.
give_up() (
    echo "Gave up after ${wait_limit}s waiting for: $*" >&2
    "$@"
)

# wait_then_run <cmd...>: wait (bounded) until cmd passes, then run it once
# visibly so its report is printed; its exit code is the result.
wait_then_run() (
    wait_until "$wait_limit" "$@" || echo "Gave up after ${wait_limit}s waiting for: $*" >&2
    "$@"
)

# up_then_wait <up-cmd> <status-cmd>: Compose --wait can give up while slow
# services (Keycloak, Elasticsearch, Paperless init on Docker Desktop/WSL) are
# still starting. Re-running a force-recreating up would restart that init from
# zero, so wait for status first and only re-run up if nothing came up.
up_then_wait() (
    up=$1
    status=$2
    attempt=1
    until "$up"; do
        echo "$up did not finish; waiting up to ${wait_limit}s for services to become healthy"
        if wait_until "$wait_limit" "$status"; then
            echo "Services are healthy; not re-running $up"
            break
        fi
        [ "$attempt" -lt "$up_attempts" ] || { give_up "$status"; return; }
        attempt=$((attempt + 1))
        echo "Services are not running; re-running $up ($attempt/$up_attempts)"
    done
    wait_then_run "$status"
)

for repo in "$paperless" "$frontend"; do
    [ -d "$repo" ] || { echo "Missing sibling checkout: $repo" >&2; exit 1; }
done

step "OCR + Search + observability ($ocr)"
cd "$ocr"
./scripts/docker/setup.sh
./scripts/docker/config.sh
if_building ./scripts/docker/build.sh
up_then_wait ./scripts/docker/up.sh ./scripts/docker/status.sh

step "Paperless integrated with OCR and Search ($paperless)"
cd "$paperless"
./scripts/docker/setup.sh
ocr_state=$("$ocr/scripts/docker/paths.sh")
./scripts/docker/integrate.sh --ocr-state "$ocr_state"
./scripts/docker/config.sh
if_building ./scripts/docker/build.sh
up_then_wait ./scripts/docker/up-integrated.sh ./scripts/docker/status.sh

step "Frontend ($frontend)"
cd "$frontend"
if_building ./docker/frontend.sh build
./docker/frontend.sh up

# The frontend container may have been recreated moments ago, so let the host-side
# check converge before showing its report.
step "Health check"
wait_then_run "$ocr/prototype/ci-cd/scripts/healthcheck.sh"
