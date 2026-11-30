# Deployment and CI/CD (Lab 9)

How the integrated SD6 system is built, tested, published and deployed, and how
to check that it is healthy. The team's `scripts/docker` wrappers remain the
only deployment path; this page puts them in order and explains the pipeline
around them.

## 1. Pipeline (GitLab CI)

`.gitlab-ci.yml` runs on merge requests and on the default branch. It includes
`prototype/ci-cd/gitlab-ci.yml` for the Lab 9 jobs.

| Stage | Job | What it proves |
| --- | --- | --- |
| restore | `restore` | NuGet dependencies resolve from the locked versions. |
| build | `build` | The solution compiles in Release. |
| test | `test` | Unit and integration tests of the whole solution, as a non-root user. |
| test | `ocr-contracts` | Event-contract and API-startup tests (TRX artifacts in `ci-results/`). |
| test | `azure-offline-components` | Cloud provider components with synthetic, offline inputs. |
| test | `observability-compose` | The observability stack and its override resolve as Compose. |
| test | `prometheus-config` | `promtool` accepts the scrape configuration and the alert rules. |
| test | `grafana-dashboards` | Every dashboard is valid JSON with a uid, a title and panels. |
| test | `deploy-scripts` | `shellcheck` accepts the deploy, health and export scripts. |
| docker | `docker-build` | The runtime image (`multiformat` target) builds. |
| docker | `image-publish` | Default branch only: builds and pushes `$CI_REGISTRY_IMAGE/ocr-service:<sha>` and `:latest`. |

**Failure rules**

- Every job fails the pipeline; none uses `allow_failure`.
- `image-publish` has `needs: [test, ocr-contracts, azure-offline-components]`, so a failing unit, contract or provider test never publishes an image.
- Merge requests build and test but never push images.
- Keep "Pipelines must succeed" enabled in the GitLab project's merge settings, so a red pipeline blocks the merge.

The Paperless, Search and frontend repositories run their own pipelines (lint,
backend smoke tests, .NET tests, Vitest, image builds). The integrated
end-to-end check below needs all four checkouts and a Docker daemon, so it runs
on a developer machine rather than on the shared runners.

## 2. Deploying everything

Put the four checkouts side by side (`ocr-service`, `paperless-ngx`,
`search-service`, `frontend`). From `ocr-service`:

```bash
prototype/ci-cd/scripts/deploy-all.sh            # first time, or after code changes
prototype/ci-cd/scripts/deploy-all.sh --no-build # restart with the images already built
```

The script runs the documented chain from paperless-ngx's README
("Integrated deployment"). If a step fails, the script stops there.

1. **OCR + Search + observability:** `setup.sh`, `config.sh`, `build.sh`, `up.sh`, `status.sh`.
2. **Paperless integrated:** `setup.sh`, `integrate.sh --ocr-state <path printed by …/paths.sh>`, `config.sh`, `build.sh`, `up-integrated.sh`, `status.sh`.
3. **Frontend:** `docker/frontend.sh build` and `up`.
4. **Health check:** `prototype/ci-cd/scripts/healthcheck.sh`.

When an `up` step fails, the script does not re-run it straight away. On a cold
machine, and especially on Docker Desktop/WSL where Paperless initialization
can take over five minutes, Compose `--wait` gives up while the services are
still starting, and `up-integrated` force-recreates the webserver, which would
restart that initialization from zero. Instead the script polls `status.sh`
every 15 seconds for up to 15 minutes of real elapsed time
(`DEPLOY_POLL_INTERVAL` >= 1, `DEPLOY_WAIT_TIMEOUT` >= 0; invalid values are
rejected at startup). If the services never come up, `up` is re-run once, which
may recreate a container that was merely slow, and then the script waits again.
A hard failure therefore takes up to twice the bound to report; it ends with a
"Gave up" message and the visible output and exit code of `status.sh`. The final
health check waits the same way, because the frontend container may have been
recreated moments earlier, and then runs once to print its PASS/FAIL table. All
scripts are idempotent: state, credentials and data volumes are preserved.

### Local Compose override

`prototype/ci-cd/docker-compose.override.yml` holds the local deployment policy
for the observability stack. Services restart unless stopped, and carry
`com.sd6.*` labels. `scripts/docker/observability.py` merges it over
`prototype/observability/docker-compose.yml` on every up, status and stop.

## 3. Checking health

```bash
prototype/ci-cd/scripts/healthcheck.sh
```

It checks the published entry points: frontend, Paperless API, Grafana and
Prometheus. Then it reads Prometheus's blackbox probes for the internal
services: ocr-service, search-api, ACL, Keycloak and Paperless. Its exit status
is the number of failures, so it can gate any script or job.

| Entry point | URL |
| --- | --- |
| Frontend | <http://127.0.0.1:3000> |
| Paperless API (the monolith route) | <http://127.0.0.1:18000/api/> |
| Grafana | <http://127.0.0.1:3001> (login in `$(scripts/docker/paths.sh)/grafana-login.txt`) |
| Prometheus | <http://127.0.0.1:19090> |

The OCR and Search services are not published on the host. They are reached
through the monolith: Paperless → ACL → ocr-service / search-api. That is the
"exposed route" the integrated deployment guarantees.

## 4. Observability

See `prototype/observability/README.md` for the stack, the dashboards and how
"new service vs legacy" is measured. Use `prototype/observability/export-logs.sh`
to snapshot centralized logs into `logs/`.
