# Observability for the integrated SD6 stack (Lab 9)

Prometheus, Grafana, Loki, Alloy, a Docker stats exporter and a blackbox prober for **every**
container of the integrated deployment: OCR, Search, Paperless, the ACL, the
frontend and their databases and brokers.

Its main question is **who did the work: the new microservice or the legacy
monolith?** Paperless already writes one structured event per routing decision.
These dashboards count those events and correlate them with health, latency,
CPU and memory.

## How it starts

You do not run anything extra. The team's usual `scripts/docker` chain brings it up:

```bash
cd ocr-service
./scripts/docker/setup.sh    # new or existing state: creates observability.env once
./scripts/docker/config.sh
./scripts/docker/build.sh
./scripts/docker/up.sh       # last step starts "<project>-observability"
./scripts/docker/status.sh   # adds "PASS: observability (...)"
```

`setup.sh` is idempotent. Rerunning it on an older state only adds
`observability.env` and `grafana-login.txt`, and never replaces an existing
credential. `stop.sh` stops this stack together with OCR.

| What | Where |
| --- | --- |
| Grafana | <http://127.0.0.1:3001> (home dashboard: *SD6 · Nuevo vs legado*) |
| Grafana login | `$STATE/grafana-login.txt`, mode 0600; `scripts/docker/paths.sh` prints `$STATE` |
| Prometheus | <http://127.0.0.1:19090> (targets, alerts) |
| Loki | Inside Grafana → Explore → Loki |

Both ports bind to `127.0.0.1` only.

## Pieces

| Service | Role |
| --- | --- |
| `alloy` | Reads stdout/stderr of every container through the Docker API and ships it to Loki. Labels: `container`, `project`, `service`. 64-hex secrets are redacted before storage. |
| `loki` | Log store (7 days, named volume). |
| `docker-stats` | CPU and memory per container from the Docker stats API (the source of `docker stats`). cAdvisor was tried first, but it cannot name containers on Docker Desktop's containerd image store. Metric names follow cAdvisor. |
| `blackbox` | Probes each service's health endpoint for availability and response time. It joins only the OCR `iam` network, the one non-internal network shared by ocr-service, search-api, Keycloak, the ACL and Paperless. HTTPS probes trust the stack's generated CA, never `insecure_skip_verify`. |
| `prometheus` | Scrapes all of the above; `prometheus/alerts.yml` defines `ServiceDown`, `SlowHealthCheck` and `ContainerHighMemory`. |
| `grafana` | Provisioned datasources and three dashboards in folder **SD6**. |

## Dashboards

| Dashboard | Answers |
| --- | --- |
| **SD6 · Nuevo vs legado** | How many documents went to the OCR service vs legacy OCR, how many fell back, and why. How many searches went to search-service vs Tantivy, with p50/p95 latency and failures. Shows the CPU of the new services next to the monolith. |
| **SD6 · OCR, Search y sistema** | Health and response time of every service; CPU, memory and log errors for OCR, Search and every container (filterable). |
| **SD6 · Rastreo por correlation_id** | Paste a `correlation_id`/`request_id` to see every log line from every service that mentions it, in order. |

### Where "new vs legacy" comes from

- **OCR:** `documents/ocr_backend.py` logs JSON events on logger `paperless.ocr`:
  - `ocr.backend.selected` with `backend: remote` means the new service.
  - `ocr.legacy.selected` means Paperless's own OCR.
  - `ocr.fallback.activated`, `ocr.remote.failed` and `ocr.recovery.pending` cover the failure paths.
  
  Each event carries `cohort`, `reason` and, for admitted work, `correlation_id`.
- **Search:** Paperless logs `search.backend.selected` with `backend: search-service | tantivy`, `operation`, `outcome`, `duration_ms` and `correlation_id`. The search-service side needs the paperless-ngx change that emits this event. Until it is deployed, those panels stay at 0.

## Limits

- Local development only. Alloy and docker-stats read the Docker socket (read-only mount), which still gives root-equivalent access to the local daemon.
- The trace dashboard rendered blank and then froze the browser tab during the
  Lab 9 checks; its queries answer correctly through the Grafana API. If it
  happens, close every Grafana tab and use Explore → Loki with
  `{project=~".+"} |= "<correlation_id>"` instead.
- Tracing is correlation-ID based, built on the IDs Paperless, the ACL and the services already propagate. It is not OpenTelemetry spans.
- Metrics about the services come from probes, the Docker stats API and logs. The services expose no `/metrics` endpoint of their own.
