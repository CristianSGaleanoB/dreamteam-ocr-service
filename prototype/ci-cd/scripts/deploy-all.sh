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

# On a cold start Compose --wait can give up before slow services (Keycloak,
# Elasticsearch, Paperless migrations) are healthy; a rerun resumes from there.
retry() {
    attempt=1
    until "$@"; do
        [ "$attempt" -lt 3 ] || return 1
        attempt=$((attempt + 1))
        echo "Retrying ($attempt/3): $*"
        sleep 20
    done
}

for repo in "$paperless" "$frontend"; do
    [ -d "$repo" ] || { echo "Missing sibling checkout: $repo" >&2; exit 1; }
done

step "OCR + Search + observability ($ocr)"
cd "$ocr"
./scripts/docker/setup.sh
./scripts/docker/config.sh
[ "$build" -eq 0 ] || ./scripts/docker/build.sh
retry ./scripts/docker/up.sh
retry ./scripts/docker/status.sh

step "Paperless integrated with OCR and Search ($paperless)"
cd "$paperless"
./scripts/docker/setup.sh
./scripts/docker/integrate.sh --ocr-state "$("$ocr/scripts/docker/paths.sh")"
./scripts/docker/config.sh
[ "$build" -eq 0 ] || ./scripts/docker/build.sh
retry ./scripts/docker/up-integrated.sh
retry ./scripts/docker/status.sh

step "Frontend ($frontend)"
cd "$frontend"
[ "$build" -eq 0 ] || ./docker/frontend.sh build
./docker/frontend.sh up

step "Health check"
"$ocr/prototype/ci-cd/scripts/healthcheck.sh"
