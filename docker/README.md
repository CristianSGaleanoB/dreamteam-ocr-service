# Docker configuration

All active Compose definitions are in `docker/compose/`. Run commands from the OCR
Service repository root, with existing reviewed private configuration. Standalone
base commands retain their repository-root build context. The isolated integration
builds repository source through Dockerfile-specific allowlists, with an additional
database migration image target. It requires no temporary build-context directory.

| File | Purpose |
|---|---|
| [compose/compose.yaml](compose/compose.yaml) | OCR base service; repository-root build context and optional root `.env` injection |
| [compose/compose.keycloak.yaml](compose/compose.keycloak.yaml) | Official diagnostics overlay; combine after the base file |
| [compose/compose.iam.yaml](compose/compose.iam.yaml) | Standalone existing Keycloak/PostgreSQL stack; separate IAM project and private environment |
| [compose/compose.local-integration.yaml](compose/compose.local-integration.yaml) | Isolated Django → ACL → OCR preparation; combine after base and IAM, always with `-p sd6-ocr-local` |
| [keycloak/ocr-realm.json](keycloak/ocr-realm.json) | Unchanged official realm imported by IAM Compose |

The [official local integration runbook](../../specs/migration/ocr/local-deployment-integration.md)
contains owner inputs, filtered source builds, validation, startup, processing
and rollback commands. The [activation readiness checkpoint](../../specs/migration/ocr/local-activation-readiness.md)
separates the pending migration/cohort/security approvals and UI reprocess support
from the unsupported WebUI intake channel. The local OCR service now declares
`init: true` for engine descendant reaping; applying it requires approved recreation.
Its security-sensitive wiring is a review draft; all G5
activation flags and isolation assertions default to false. It does not touch the
running Paperless installation. Do not combine it with the diagnostics-only overlay.

From the workspace root, use the existing four private environment files:

```bash
./ocr-service/docker/local-compose.sh build
./ocr-service/docker/local-compose.sh start
```

Startup is an owner action after the runbook's input and migration review. It keeps
existing containers (`start` expands to `up -d --no-recreate --no-build --pull never`).
Paperless uses http://localhost:18000; Keycloak alone also
publishes loopback HTTPS port 18443 by default. Internal databases, brokers, ACL and
OCR Service publish no host ports. All resources use project `sd6-ocr-local`.

## Component examples and private runtime sources

OCR owns [root `.env.example`](../.env.example); the independent IAM component owns
[`iam/.env.example`](../iam/.env.example). Each example can be copied directly to
its adjacent private `.env`, with no preprocessing.

From `ocr-service/`, for **missing** private files only:

```bash
umask 077
cp .env.example .env
(cd iam && cp .env.example .env)
```

Complete only the component's reviewed settings privately. Preserve existing files
and symlinks; merge needed values manually without printing
credentials. A direct .NET launcher still needs explicit environment injection.

Keep root `.env` **OCR-only** and `iam/.env` **IAM-only**. The base service retains
its optional `env_file` pointing to root `.env`. IAM uses explicit
`--env-file iam/.env` for interpolation into its existing `environment` mappings.
Do not point OCR's `env_file` at the IAM private file.
Compose interpolation is separate from container injection; IAM client/database
credentials must never be copied into the OCR runtime source. Shared port/CA inputs
can be supplied to both invocations without sharing client or database credentials.

Both examples document the shared HTTPS port and public CA path. IAM retains the
active `KEYCLOAK_HTTPS_PORT=18443` default; OCR retains its commented example.
Keep shared connection values consistent across private files. IAM client/database
credentials remain exclusive to IAM; all other assignments retain their values and states.

## Existing commands at their new paths

```bash
docker compose -f docker/compose/compose.yaml config --quiet
docker compose --env-file iam/.env -p sd6-ocr-iam -f docker/compose/compose.iam.yaml config --quiet
docker compose -p sd6-ocr-with-iam -f docker/compose/compose.yaml -f docker/compose/compose.keycloak.yaml config --quiet
```

These validate configuration; they do not prove live TLS, database or OCR readiness.
The [IAM runbook](keycloak/README.md) retains the existing authorized startup and
diagnostics procedure. The isolated SVC-6 demo overlay and its `SVC6_*` public inputs
were removed; use the official IAM configuration above. Historical demo records
remain evidence only; see the [cleanup classification](../../specs/verification/obsolete-demo-cleanup.md).

Use the base OCR file first. All files resolve relative paths from `docker/compose/`:
`../..` is the OCR build context, `../../.env` is its runtime environment source,
and `../keycloak/ocr-realm.json` is the IAM import source. `Dockerfile` remains
relative to the build context. Supply certificate paths as existing absolute host
paths; mounts and container paths are unchanged. Avoid adding `--project-directory`
without reviewing its path effects.

Top-level names preserve the previous implicit project identities (`ocr-service`
and `iam`); existing explicit `-p` names still override them. Keep the existing IAM
deployment's project name so it continues to address the same volumes/network.
No live stack is started by this reorganization.

Bare `docker compose` no longer discovers a root Compose file: external commands
must supply the new `-f` paths. Update scheduled/manual deployment commands accordingly.
The removed root/`infra/` paths have no compatibility wrappers.

The earlier file reorganization added no services or runtime capabilities. The new
local integration is separately described above. Embedded
[OCR migration SQL](../src/OcrService.Infrastructure/Persistence/Migrations/001_jobs_outbox.sql)
and test-generated Valkey/TLS assets stay with their existing producers.
See [verification and move mapping](../specs/docker-configuration.md) and the
[shared environment guide](../../specs/migration/ocr/environment-configuration.md).
