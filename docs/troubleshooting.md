# Troubleshooting report: Search outage drill (Lab 9)

A controlled failure was injected into the integrated stack and investigated
using only the observability stack. All times are UTC on 2026-11-30.

## Summary

| | |
| --- | --- |
| Injected fault | Search engine stopped: `docker stop ocr-elasticsearch-1` |
| User-visible symptom | Every document search and autocomplete answered **503** after a **5 s** wait |
| Detection | `ServiceDown` alert firing for `search-api` about 90 s after the fault; failed `search.backend.selected` events in Loki |
| Root cause found in | search-api health check log: `Search engine is unavailable.` |
| Fix | `docker start ocr-elasticsearch-1` (or `scripts/docker/up.sh`) |
| Time to recover | 2 min 37 s from injection; 31 s after the engine was healthy |
| Data loss | None. Paperless keeps documents; Search was not reindexed. |

## Timeline

| Time | Observation | Source |
| --- | --- | --- |
| 11:38:12 | Baseline: 4 searches → 200 | API |
| 11:38:12 | Fault injected: Elasticsearch stopped | operator |
| 11:38:51 | 4 searches → 503; each took 5.0 s | API, `duration_ms: 5009.2` in the event |
| 11:39:41 | `probe_success{service="search-api"} == 0`; alert `ServiceDown:search-api` **firing**, `SlowHealthCheck` pending | Prometheus |
| 11:39:41 | 4 events `search.backend.selected` with `backend: search-service`, `outcome: failed` | Loki (dashboard *Nuevo vs legado*) |
| 11:39:41 | Paperless: `Delegated search failed: ReadTimeout (correlation ID 2032c6d8-…)` | Loki, container `paperless-webserver-1` |
| 11:39:41 | search-api: `Health check search-engine with status Unhealthy … 'Search engine is unavailable.'` | Loki, container `ocr-search-api-1` |
| 11:40:18 | Fix applied; Elasticsearch healthy | Docker health |
| 11:40:49 | 4 searches → 200; no probe down | API, Prometheus |

The raw timeline is in `analysis-artifacts/labs/images/lab09/incident-timeline.txt`.

## Diagnosis, step by step

1. **Symptom.** In *SD6 · Nuevo vs legado*, "Búsquedas fallidas" went from 0
   to 4, and the p95 search time jumped to about 5 s. The failures were in
   `search-service`, so the new path broke; nothing fell back to Tantivy,
   which is by design (`search_acl.py` has no fallback).
2. **Which component.** In *SD6 · OCR, Search y sistema*, only `search-api`
   turned red. Its health check rose to 5 s and its availability dropped to
   60%. The ACL, ocr-service, Keycloak and Paperless stayed green, so the
   bridge and the monolith were fine.
3. **Why.** The search-api error lines in Loki show its readiness check
   failing with "Search engine is unavailable". The memory panel for
   `ocr-elasticsearch-1` dropped to zero at the same minute, meaning the
   container was gone.
4. **Request path.** The failed event carries
   `correlation_id 2032c6d8-…`. Searching that ID in Loki returns the
   Paperless warning (`ReadTimeout`). Paperless waited for its HTTP timeout
   instead of getting a fast error.

## Fix and verification

Start the engine again (`docker start ocr-elasticsearch-1`, or rerun
`scripts/docker/up.sh`, which only starts what is missing). After Elasticsearch
reported healthy, searches returned 200 within 31 s and `healthcheck.sh` passed.

## Findings and follow-ups

| # | Finding | Proposed action |
| --- | --- | --- |
| 1 | A down engine costs each user request a full 5 s timeout before the 503. search-api stays "live" and accepts requests while its readiness is unhealthy. | Have search-api fail fast with 503 when readiness is unhealthy, or lower the ACL timeout for search. |
| 2 | The correlation ID only appeared in Paperless's logs. The ACL and search-api do not log the `X-Correlation-Id` they receive, so the trace stops at the monolith. | Add the correlation ID to the ACL's and search-api's logging scope; search-api's JSON console logs (search-service `feature/lab09-json-logs`) make it a searchable field. |
| 3 | Without the new `search.backend.selected` event, a Search outage was invisible in the dashboards: successful and failed searches logged nothing. | Merge paperless-ngx `feature/lab09-search-backend-event`. |
| 4 | `ServiceDown` needs about 1–1.5 min to fire (15 s scrape + 1 min `for`). Users see errors first. | Acceptable locally; add a faster rule on `search.backend.selected` failures if needed. |

## How to repeat the drill

```bash
docker stop ocr-elasticsearch-1      # fault
# search in the frontend, watch Grafana: Nuevo vs legado, OCR/Search y sistema
docker start ocr-elasticsearch-1     # fix
prototype/ci-cd/scripts/healthcheck.sh
```
