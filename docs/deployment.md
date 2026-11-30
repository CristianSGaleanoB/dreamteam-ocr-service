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
2. **Paperless integrated:** `setup.sh`, `integrate.sh --ocr-state "$(…/paths.sh)"`, `config.sh`, `build.sh`, `up-integrated.sh`, `status.sh`.
3. **Frontend:** `docker/frontend.sh build` and `up`.
4. **Health check:** `prototype/ci-cd/scripts/healthcheck.sh`.

The `up` and `status` steps are retried up to three times. On a cold machine,
Compose `--wait` can give up before Keycloak, Elasticsearch or the Paperless
migrations are ready, and a rerun continues from there. All scripts are
idempotent: state, credentials and data volumes are preserved.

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
