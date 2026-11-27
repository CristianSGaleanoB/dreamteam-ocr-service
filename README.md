# OCR Service

Independent **ASP.NET Core/.NET 10** OCR microservice for the SD6 Capstone. It owns
OCR processing, multiformat preparation/conversion, durable jobs/results and recovery.
Local OCR (Tesseract/OCRmyPDF) is the fresh-installation default and needs no Azure.
Optional Azure Document Intelligence uses the **same service and infrastructure**.
Paperless retains canonical documents, content, users and permissions behind its C# ACL.

## Table of contents

- [Quick Start: standalone Local OCR](#quick-start-standalone-local-ocr)
- [Prerequisites](#prerequisites)
- [Clone and workspace](#clone-and-workspace)
- [Integrated deployment](#integrated-deployment)
- [Use Local OCR through Paperless](#use-local-ocr-through-paperless)
- [Optional Azure Cloud OCR](#optional-azure-cloud-ocr)
  - [Refreshing an existing Cloud policy](#refreshing-an-existing-cloud-policy)
- [Daily operations and logs](#daily-operations-and-logs)
- [Configuration changes and source updates](#configuration-changes-and-source-updates)
- [Private configuration and secrets](#private-configuration-and-secrets)
- [Docker architecture and containers](#docker-architecture-and-containers)
- [Persistence and safe lifecycle](#persistence-and-safe-lifecycle)
- [PostgreSQL and provider observability](#postgresql-and-provider-observability)
- [Troubleshooting](#troubleshooting)
- [Verification evidence and limits](#verification-evidence-and-limits)
- [Development and historical references](#development-and-historical-references)

## Quick Start: standalone Local OCR

After checking prerequisites and cloning this repository, from its parent directory:

```bash
cd ocr-service

./scripts/docker/setup.sh
./scripts/docker/config.sh
./scripts/docker/build.sh
./scripts/docker/up.sh
./scripts/docker/status.sh
```

Run each command only after the preceding command succeeds. This starts **eight
runtime containers** without Paperless or Azure. `ocr-migrate` runs temporarily, not
as a ninth long-running service. OCR has **no standalone document-upload UI or host
application port**; use [Integrated deployment](#integrated-deployment) for uploads
through Paperless. An idle healthy worker has not processed a document.

| Command     | Purpose                                                                                                                                                                                                   |
| ----------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `setup.sh`  | Generate private OCR/IAM/migrator configuration, credentials, CA/certificates, signing/trust inputs and database bootstrap files outside the checkout. Repeated setup validates/preserves existing state. |
| `config.sh` | Validate generated inputs and the Compose model without displaying resolved secrets.                                                                                                                      |
| `build.sh`  | Build the unified OCR and explicit migrator images, export measured multiformat manifests/pins and pull missing infrastructure images; start no services.                                                 |
| `up.sh`     | Start persistent infrastructure, run the explicit migrator, then start conversion dependencies and recreate OCR/converter applications from prepared images.                                              |
| `status.sh` | Check expected containers, selected image/provider and runtime readiness; document execution/materialization require separate evidence.                                                                   |

## Prerequisites

The documented host target is Linux with a **local rootful Docker Engine**, Docker
Compose **v2** and Buildx. Linux under WSL2 must satisfy the same filesystem/UID
requirements. Compose needs `!override` and `--wait` support; **2.38.2** is the qualified
reference version, not a newly measured minimum.

Required: Git for cloning, Bash for examples, a POSIX shell for wrappers, **Python
3.10+**, **OpenSSL 3+**, `setfacl`/`getfacl` (Debian/Ubuntu package `acl`), an ACL-capable
filesystem and host UID mappings covering **999, 1000, 1654**. Setup rejects insufficient
UID mappings. Your host account must be permitted to use Docker. Verify locally:

```bash
docker --version
docker compose version
docker buildx version
git --version
bash --version
python3 --version
openssl version
command -v setfacl
command -v getfacl
docker info
```

Initial builds require network access to Docker Hub, GHCR, Microsoft Container Registry,
Quay and the package/dependency sources in the checked-in Dockerfiles. Missing images
are fetched; no developer-specific image is required. The Docker build provides .NET,
Java, OCR engines/helpers and converters; PostgreSQL, Valkey and Keycloak run in
containers. Host .NET, Node.js, Java, databases and OCR engines are unnecessary.

Only IAM publishes a loopback port, **19443** by default (TLS with the configured
Keycloak hostname). Worker, database, broker and converter ports are internal. Optional
Paperless normally publishes **18000**. Rootless/remapped Docker, remote daemons,
native Windows/macOS binds and SELinux labeling are unqualified.

**Operational recommendation:** allow substantial disk space for image layers/build
cache, databases and artifacts, plus RAM headroom for all eight services (14 when
integrated). No official hardware minimum has been measured. Check `docker system df`,
`df -h /` and `free -h`. Dozzle is an optional external viewer, not a dependency.

## Clone and workspace

Ask the team for the SD6 repository URLs and matching delivery revision/branch.
Replace these quoted placeholders before running; use a credential helper rather
than credentials in clone URLs. Remote URLs/branches were not verified through Git.

```bash
mkdir -p SD6-System
cd SD6-System

git clone --branch '<OCR_BRANCH>' '<OCR_REPOSITORY_URL>' ocr-service
# Required only for Paperless integration:
git clone --branch '<PAPERLESS_BRANCH>' '<PAPERLESS_REPOSITORY_URL>' paperless-ngx
```

Replace both URL and branch placeholders with the team's delivery values; the two
repositories may use different branch names. If the team confirms the remote default
branch is correct, omit its `--branch '<...>'` option. Do not assume `main` is the
SD6 delivery branch.

These repositories are independent. OCR standalone needs only `ocr-service`;
Paperless standalone needs only `paperless-ngx`. Integration expects named siblings:

```text
<workspace>/
├── paperless-ngx/
└── ocr-service/
```

The parent directory name/location is arbitrary. Scripts locate their own checkout;
ACL builds use the common parent and selected OCR trust source. References below to
`paperless-ngx/README.md` mean that sibling checkout's README, not a shipped local file.

## Integrated deployment

For a fresh installation, start in the parent directory containing both checkouts.
Run each command only after the preceding command succeeds.

**1. Prepare and start OCR Service (Local, without Azure):**

```bash
cd ocr-service

./scripts/docker/setup.sh
./scripts/docker/config.sh
./scripts/docker/build.sh
./scripts/docker/up.sh
./scripts/docker/status.sh
```

**2. Initialize Paperless, configure integration, then build and start it:**

```bash
cd ../paperless-ngx

./scripts/docker/setup.sh
ocr_state=$(../ocr-service/scripts/docker/paths.sh)
./scripts/docker/integrate.sh --ocr-state "$ocr_state"
./scripts/docker/config.sh
./scripts/docker/build.sh
./scripts/docker/up-integrated.sh
./scripts/docker/status.sh
```

**Build Paperless after integration configuration:** the saved integration adds the
ACL image to its build. OCR's build must already have exported its measured manifests;
OCR's database, TLS G5 broker, Keycloak, worker and conversion services must be ready
before integrated Paperless starts. Both projects use the same local Docker daemon.

`paths.sh` prints only the private state path for that OCR checkout. `integrate.sh`
validates those generated inputs and measured provider manifests, then writes private
Django/ACL configuration, a dedicated connector credential and the saved binding. It
prepares configuration without starting containers or creating networks. Compose joins
the existing OCR `g5` and `iam` networks and creates a private Paperless connector
network at startup. Generated CA/certificates, role-specific broker credentials,
signing/trust inputs and IAM configuration secure the connection; no manual TLS or
internal-file editing is needed. Azure endpoints and keys stay with OCR Service.

`up-integrated.sh` retains persistent dependencies and explicitly recreates ACL and
webserver to apply the selected images, configuration and networks. Default projects
are **`paperless`** and **`ocr`**, with **six + eight = 14 runtime containers**.
Open **http://localhost:18000** once Paperless status passes. Integrated status checks
ACL HTTPS readiness and prints `Remote general-multiformat backend configured`;
readiness alone does not demonstrate completed OCR.

If Paperless is already running standalone, finish/quiesce imports and run its
`stop.sh` before this first integrated transition. Repeating `setup.sh` preserves a
saved integration; it does not switch that installation back to standalone.

From `paperless-ngx/`, retrieve the initial account only on your local terminal:

```bash
state=$(./scripts/docker/paths.sh)
cat "$state/login.txt"
```

Never share this output. Initial account creation is automatic on an empty Paperless
database. See its README for user management and account recovery.

## Use Local OCR through Paperless

1. Open **http://localhost:18000** (or the port saved at setup) and sign in with
   the generated Paperless account.
2. Open **Configuration → OCR Settings → Remote OCR**. There is no separate
   “OCR Local” button: use **Remote OCR Mode = `workflow_only`** with no Cloud
   workflow/reprocess override. An empty effective engine also selects Local unless
   Cloud was explicitly requested. Save the application configuration.
3. Upload a synthetic scanned PDF or PNG through the Paperless web upload control.
   A reproducible example is `paperless-ngx/src/documents/tests/samples/simple.png`
   in the Paperless checkout: its text is **“This is a test document.”** Keep the
   fixture unchanged; select it in the browser. Do not upload it again if already
   imported: duplicate detection may reject an identical document.
4. Wait for the consumption task to finish, open the document and inspect its
   **Content** text, preview and archive. An upload acknowledgement is only task
   admission; a waiting task is not completion.
5. Check Paperless, ACL and OCR logs using the commands below. Correlate request ID,
   correlation ID and generation; confirm provider `local` and successful outcome,
   followed by Paperless materialization and completed consumption.

The integrated flow is:

```text
Paperless → ACL → G5 Broker → OCR Service → Local OCR Provider
         ← ACL / Paperless ← durable result / outbox event
```

OCR Service persists its own jobs, result artifacts and durable outbox. ACL consumes
validated signed outcomes into durable receipt/materialization state; Django obtains
checked artifacts through its own ACL requests, then continues original canonical
persistence and marks the intake applied after consumption completes. OCR Service
never calls Django or writes Paperless's database. Event delivery, receipt and final
canonical application are distinct stages.

Authenticated API uploads to `/api/documents/post_document/` and web uploads using
that API are eligible for integrated new-document intake. Existing-document reprocess
has its own guarded integration. The `consume` folder, mail ingestion and other
noneligible channels can retain legacy handling; **copying a file into `consume` is
not an integrated API upload**. Remotely selected multiformat preparation/conversion
runs inside OCR Service and its dependencies. Full format/option parity is not implied
by this example.

If the remote connector is conclusively unavailable **before registration/admission**,
existing guards may choose original legacy processing. Admitted work or uncertain
publication remains remote for durable recovery. An outage, timeout or Cloud
configuration failure is not permission to replay the document through legacy OCR.
Inspect the task and correlated logs instead of uploading duplicates.

## Optional Azure Cloud OCR

Complete the Local installation first; **Azure is optional and disabled in fresh
state**. Obtain an Azure account/subscription and an approved **Azure AI Document
Intelligence** resource, its HTTPS endpoint, API key, pricing tier (`F0` or `S0`),
and an agreed quota/budget. Resource provisioning is external to these scripts; the
scripts do not create an Azure account or resource. Real submissions require separate
human data/security/budget authorization and synthetic documents only.

From `ocr-service/`, after imports/jobs are idle, prepare the optional capability:

```bash
./scripts/docker/stop-apps.sh
./scripts/docker/setup-cloud.sh
./scripts/docker/prepare-cloud.sh
./scripts/docker/select-azure.sh
./scripts/docker/config.sh
./scripts/docker/up.sh
./scripts/docker/status.sh
```

`setup-cloud.sh` prompts for endpoint (for example,
`https://<RESOURCE_NAME>.cognitiveservices.azure.com/`), tier and API key using hidden
terminal input. Enter the actual key locally; never place it in command arguments.
New settings/key files are created under
`${XDG_CONFIG_HOME:-$HOME/.config}/sd6-azure/`; OCR's private state receives `azure.env`
and the required bindings. Existing settings are reused without rotation. No files
from another developer's environment are needed.

`prepare-cloud.sh` measures the existing unified image **offline, without networking
or Azure credential mounts**. It saves immutable policy bundles and measured image
bindings, enables optional Cloud/recovery capability through the guarded provider
transition, and refreshes a discovered sibling Paperless binding. It preserves the
administrative default and paused submissions. `select-azure.sh` sets the administrative
provider required by the submission-resume gate; per-request UI Local selection still
works. `stop-apps.sh` also stops a discovered paired Paperless webserver/ACL, while
leaving databases, brokers and IAM running. Resolve every refusal before continuing.

For an **existing Paperless integration**, deploy its refreshed configuration after
OCR preparation, from the sibling `paperless-ngx/`:

```bash
./scripts/docker/integrate.sh --refresh-provider
./scripts/docker/setup.sh
./scripts/docker/config.sh
./scripts/docker/build.sh
./scripts/docker/up-integrated.sh
./scripts/docker/status.sh
```

Refresh must precede setup when the saved binding is stale. For a **new Paperless
installation**, use the fresh integration sequence with `setup.sh` then
`integrate.sh --ocr-state "$ocr_state"` instead. No Azure endpoint/key is copied to
Paperless, and no separate Cloud stack or additional runtime container is created.

**Selection in Paperless:** in **Configuration → OCR Settings → Remote OCR**, set
**Remote OCR Engine = `azureai`** and **Remote OCR Mode = `always`**, then save.
Alternatively, `workflow_only` requires an explicit Cloud workflow/reprocess override.
The UI **Remote OCR Endpoint** and **Remote OCR API Key** fields belong to the original
legacy Cloud path; they do not configure or synchronize OCR Service. Its credentials
must be configured through the service-owned scripts above. Stored application settings
have precedence over environment defaults; clearing a stored field can reveal a fallback.

Preparation and UI selection do not unpause Azure. After separate authorization, with
no unrelated Cloud work queued, use these commands from `ocr-service/`:

```bash
./scripts/docker/cloud.sh resume-submissions --authorize-synthetic-submissions
# Upload the separately authorized synthetic document once through Paperless.
# After observing its outcome, pause new submissions:
./scripts/docker/cloud.sh pause-submissions
```

These gate changes may recreate the OCR application. Pausing prevents new submissions
while preserving supported saved-operation retrieval/recovery. Do not resume merely to
check readiness. Cloud status can report healthy containers but unavailable readiness
while paused; it makes no Azure health request.

For a bounded recognition demonstration, use one approved one-page synthetic PDF,
OCR mode `force`, clean `none`, deskew/rotation disabled and color strategy `RGB`.
A digital PDF may otherwise use source text without calling Azure. Redo and active
clean/deskew/rotation/color transforms are not fully supported by the Cloud path;
unsupported options fail explicitly. This is not a full Cloud compatibility claim.
Confirm provider **`azure-document-intelligence`**, execution phase and successful
outcome, then confirm Paperless's resulting content and completed intake. The UI alias
`azureai`, provider identity or a completed job alone does not prove an external call
or final materialization. On uncertainty, pause and retain the existing request.

**Return to Local for new Paperless work:** set `workflow_only`, remove any Cloud
workflow/reprocess override and save. This UI change needs no rebuild or restart;
admitted requests keep their original provider. Pause Cloud submissions when the
approved Cloud exercise ends. To change the administrative service default as well,
from `ocr-service/`, after quiescing work:

```bash
./scripts/docker/stop-apps.sh
./scripts/docker/select-local.sh
./scripts/docker/config.sh
./scripts/docker/up.sh
./scripts/docker/status.sh
```

Restart paired Paperless with its `up-integrated.sh` and `status.sh` afterward.
Selecting Local retains configured Cloud recovery and never discards admitted jobs.

### Refreshing an existing Cloud policy

A rebuild can change assembly/preparation measurements or the immutable image identity.
The accepted `cloud-image.env` binds an execution image, even if a familiar tag now points
elsewhere. Docker-only reconstruction preserves private policy files but can remove that
image and broker groups; a fresh clone has no such retained policy or execution history.
Never replace image IDs/pins manually or delete policy artifacts as repair.

From the **parent directory containing both sibling checkouts**, the following is the
maintenance sequence for an existing optional Cloud binding.
It is for an idle environment with the existing infrastructure running; every refusal
must be resolved before continuing. Run the Local selection before rebuilding a currently
valid Cloud deployment. If an already-stale Azure-default binding cannot select Local,
retain/restore its trusted original execution image for reviewed recovery; do not bypass
the transition guard.

```bash
./ocr-service/scripts/docker/cloud.sh pause-submissions &&
./ocr-service/scripts/docker/stop-apps.sh &&
./ocr-service/scripts/docker/select-local.sh &&
./ocr-service/scripts/docker/build.sh &&
./ocr-service/scripts/docker/cloud.sh prepare-policy-probe &&
./ocr-service/scripts/docker/prepare-cloud.sh --refresh-policy &&
./ocr-service/scripts/docker/select-azure.sh &&
./paperless-ngx/scripts/docker/integrate.sh --refresh-provider &&
./paperless-ngx/scripts/docker/setup.sh &&
./paperless-ngx/scripts/docker/config.sh &&
./paperless-ngx/scripts/docker/build.sh &&
./ocr-service/scripts/docker/up.sh &&
./ocr-service/scripts/docker/status.sh &&
./paperless-ngx/scripts/docker/up-integrated.sh &&
./paperless-ngx/scripts/docker/status.sh
```

`prepare-policy-probe` is for existing installations: with applications stopped,
it recreates only the owned broker, preserving its AOF volume and private inputs,
to enable the restricted read-only policy-refresh check. Fresh onboarding already
includes this identity. Leave databases, broker and IAM running for recovery checks;
`stop.sh` stops too much.

Refresh refuses unfinished/uncertain jobs, unpublished outcomes, pending/unread
requests and unknown delivery lag. Historical acknowledged entries may remain. It
never consumes/acknowledges requests or resets consumer groups. Missing stream/group
state is accepted only for a provably new empty environment. Resolve a refusal through
reviewed recovery, retaining trusted execution images and policies. Accepted new bundles
preserve old policies; refresh keeps submissions paused.

## Daily operations and logs

From the parent directory containing both repositories, for an already configured
integrated installation:

```bash
# Start OCR first, then Paperless.
./ocr-service/scripts/docker/up.sh
./ocr-service/scripts/docker/status.sh
./paperless-ngx/scripts/docker/up-integrated.sh
./paperless-ngx/scripts/docker/status.sh

# View containers and focused live logs (default project names).
docker ps
docker logs -f ocr-ocr-service-1
docker logs -f paperless-acl-1
```

Finish/quiesce imports before shutdown; stop Paperless before OCR:

```bash
./paperless-ngx/scripts/docker/stop.sh
./ocr-service/scripts/docker/stop.sh
```

**Do not repeat setup or build on every start.** `up` uses prepared images and saved
configuration without a build or registry pull. OCR startup runs the explicit migrator
and recreates OCR/converter applications; integrated Paperless startup recreates its
ACL/webserver. Their persistent services/data are retained. For standalone operation,
use only that repository's `up.sh`, `status.sh` and `stop.sh`.

From `ocr-service/`, use the bounded snapshot or resolve a dynamic container name:

```bash
./scripts/docker/logs.sh
docker logs --since 1m -f "$(./scripts/docker/container.sh ocr-service)"
# Additional infrastructure diagnostics:
docker logs --tail 100 "$(./scripts/docker/container.sh keycloak)"
docker logs --tail 100 "$(./scripts/docker/container.sh g5-broker)"
```

`logs.sh` shows the last **100 lines** of `ocr-service`, `ocr-db`, `keycloak` and
`ocr-converters`, redacting generated 64-hex values. It has **no service or follow
option**. Paperless's snapshot covers webserver/ACL. Direct Docker logs are unredacted;
keep contents, request bodies, signed URLs, tokens and credentials local.

Structured JSON `.State` metadata includes `Provider`, `RequestId`, `CorrelationId`,
`Generation`, `Disposition`, `OutcomeType`, and execution/recovery phase fields.
Canonical provider IDs are **`local`** and **`azure-document-intelligence`**; `azureai`
is the UI alias. Optional host `jq` can show only selected metadata:

```bash
docker logs --since 10m "$(./scripts/docker/container.sh ocr-service)" 2>&1 |
  jq -R 'fromjson? | select(.State.Provider == "local" or .State.Provider == "azure-document-intelligence") | {RequestId: .State.RequestId, CorrelationId: .State.CorrelationId, Generation: .State.Generation, Provider: .State.Provider, Disposition: .State.Disposition, OutcomeType: .State.OutcomeType}'
```

Correlate admission, execution phase, successful terminal `OcrCompleted`, confirmed
outbox publication, ACL receipt/materialization and completed Paperless consumption.
`Disposition=Completed` is a terminal commit; it can still carry `OcrFailed`.
Paperless success emits `ocr.remote.materialized`, then `ocr.remote.completed` and
`ocr.processing.completed`. Verify final document text/archive/preview too; neither
readiness nor provider identity alone proves successful recognition or materialization.

## Configuration changes and source updates

UI Local/Cloud changes affect new requests without rebuild/restart. Administrative
`select-local.sh` / `select-azure.sh` change deployment default/recovery availability
through guarded transitions; they never rewrite admitted provider identity. Preserve
unfinished/uncertain jobs, old measured images and policies when updating.

For an **existing Local integration**, after draining imports/jobs, from the parent:

```bash
./ocr-service/scripts/docker/stop-apps.sh
./ocr-service/scripts/docker/build.sh
./paperless-ngx/scripts/docker/integrate.sh --refresh-provider
./paperless-ngx/scripts/docker/setup.sh
./paperless-ngx/scripts/docker/config.sh
./paperless-ngx/scripts/docker/build.sh
./ocr-service/scripts/docker/up.sh
./ocr-service/scripts/docker/status.sh
./paperless-ngx/scripts/docker/up-integrated.sh
./paperless-ngx/scripts/docker/status.sh
```

For standalone OCR, omit Paperless commands. The stop helper discovers matching sibling
Paperless state and stops its idle webserver/ACL with OCR/converters, retaining databases,
brokers, IAM and conversion dependencies. Check both installations if custom state/paths
are used. Refresh Paperless **before** its setup: setup rejects a stale manifest binding.
For Paperless-only changes, use its README's application rebuild instructions.

When Azure policy/recovery is configured, select Local before rebuilding, then follow
[the policy-refresh sequence](#refreshing-an-existing-cloud-policy) before starting
applications. New measured images cannot silently replace admitted execution identities.

For an existing installation update, review the team-provided release/source changes,
back up volumes and complete private state, drain work, and use the applicable path
above. `build.sh` pulls **missing** dependency images; it does not refresh cached tags.
Intentional dependency-image refresh and optional older-installation project migration
are in [Docker operations](docker/README.md). Fresh collaborators do **not** run
`migrate-project.sh` and need no state/data from an older machine.

## Private configuration and secrets

Setup normally uses
`${XDG_STATE_HOME:-$HOME/.local/state}/sd6/ocr-<checkout-path-hash>/`.
`./scripts/docker/paths.sh` prints only its absolute path. Generated inputs include
`ocr.env`, `migrator.env`, `iam.env`, database-role bootstrap, certificates/CA,
role-specific Valkey credentials/configuration, signing/trust registry, connector
metadata, network plan, integrity records and measured build manifests. No repository
`.env` copy or manual credential transfer is required.

Optional Cloud adds `azure.env`, private external key/settings references, immutable
policy bundles and a current-policy binding. The endpoint/key is never exported into
Paperless UI configuration or G5 events. Keep all private inputs outside source control;
never publish `.env` files, keys, tokens or generated passwords.

Repeated setup preserves/validates state rather than rotating credentials or replacing
partial/altered files. Pair state/artifacts with their Docker volumes for backup and
recovery. Moving checkout/private paths is not an automatic migration. For parallel
installations choose a distinct external absolute `SD6_OCR_STATE`, unique
`SD6_OCR_PROJECT` and available `SD6_IAM_PORT` **before setup**, retaining the same
overrides for every command. Changing a project variable does not migrate data.
Generated local security material remains subject to designated production security
review; successful startup is not that acceptance.

## Docker architecture and containers

```text
ocr-service/
├── Dockerfile
├── Dockerfile.dockerignore
├── docker/
│   ├── compose/
│   ├── compatibility/
│   ├── manifests/
│   ├── azure/
│   ├── keycloak/
│   ├── multiformat/
│   └── README.md
└── scripts/
    ├── docker/
    └── dev/
```

`scripts/docker/` is the primary operating interface. `scripts/dev/*.sh` are compatibility
forwarders. The launcher combines IAM, runtime and standalone overlays with its generated
network plan, adding the Cloud overlay only when enabled. Bare `compose.yaml` is not
this complete worker deployment. Retained launchers/prototypes serve different historical
compositions; do not mix them with fresh onboarding.

| Default container      | Responsibility                                                                     |
| ---------------------- | ---------------------------------------------------------------------------------- |
| `ocr-ocr-service-1`    | .NET worker/API, Local/optional Cloud processing, durable jobs/outbox/recovery     |
| `ocr-ocr-converters-1` | TLS conversion gateway and shared-image preparation dependencies                   |
| `ocr-ocr-db-1`         | OCR-owned PostgreSQL jobs, outcomes, provider checkpoints and recovery             |
| `ocr-postgres-1`       | Separate PostgreSQL database for Keycloak identities/configuration                 |
| `ocr-keycloak-1`       | IAM realm, client identities and tokens; loopback TLS port 19443 by default        |
| `ocr-g5-broker-1`      | TLS/authenticated Valkey Streams for versioned G5 requests/results; persistent AOF |
| `ocr-tika-1`           | Multiformat text/document extraction behind the gateway                            |
| `ocr-gotenberg-1`      | Document-to-PDF conversion behind the gateway                                      |

These eight services let OCR run without Paperless's database, broker or converters.
`ocr-migrate` is an explicit temporary schema-migration task. Integration adds Paperless's
six containers, including ACL, for **14 total**. Dozzle is external. Default names are
Compose-generated; `project.sh` and `container.sh SERVICE` resolve the saved installation.
No OCR application, database, broker or converter port is exposed to the host.
See [Docker operations](docker/README.md) for full composition/network ownership and
[frozen v4 maintenance](docker/compatibility/README.md) for retained build-input rules.

## Persistence and safe lifecycle

| Operation                       | Effect on persisted data                                                                  |
| ------------------------------- | ----------------------------------------------------------------------------------------- |
| Stop                            | Stops services; keeps containers, networks, volumes and private state.                    |
| Start                           | Uses prepared images and the same saved resources; migrator validates/applies schema.     |
| Restart                         | Stop then documented startup; persistent data survives.                                   |
| Build                           | Creates images/manifests without starting services or deleting data.                      |
| Container recreation            | Replaces selected containers, reusing named volumes/private bind mounts.                  |
| Permanent volume/state deletion | Destroys databases, streams, artifacts or recovery/trust inputs; exceptional maintenance. |

Named volumes retain OCR PostgreSQL, IAM PostgreSQL and broker AOF. Artifacts,
provider checkpoints and private configuration/certificates use external generated
state paths. Back up both volumes and complete private state, preserving ownership,
POSIX ACLs and xattrs. A database dump alone is not a full artifact/trust backup.
Do not delete volumes to fix routine failures or run global Docker cleanup.
Older-installation data-preserving migration/rollback is optional and covered by the
[specialized Docker guide](docker/README.md#existing-integrated-installation-migration-and-rollback).
It is not a clean-clone step or an instruction to reset this installation.

## PostgreSQL and provider observability

OCR uses **PostgreSQL 18.4**. `up.sh` runs the explicit migrator before the worker;
migrations **001–004** are applied/digest-checked without resetting existing data.
First-volume role bootstrap is a different initialization step.

For optional operator-only inspection from `ocr-service/`, this read-only query shows
recent durable provider identity and migration versions without request bodies:

```bash
docker exec -i "$(./scripts/docker/container.sh ocr-db)" sh -ec '
psql -U "$POSTGRES_USER" -d "$POSTGRES_DB" -P pager=off -v ON_ERROR_STOP=1
' <<'SQL'
SELECT request_id, correlation_id, generation, provider, state, created_at, updated_at
FROM ocr_service.job_providers
ORDER BY created_at DESC
LIMIT 20;

SELECT version, digest FROM ocr_service.schema_migrations ORDER BY version;
SQL
```

`job_providers` is a **view**, projecting saved request identity. Invalid/ambiguous
historical contracts can return NULL. `provider_executions` records Cloud execution
phases; Local jobs need not have those rows. `schema_migrations` has `version` and
`digest`, not an applied timestamp. Provider/job state alone does not prove engine
invocation, successful publication or canonical Paperless materialization. This is an
operator inspection of the OCR-owned database, never an application integration path.

## Troubleshooting

Use these non-destructive diagnostics locally:

```bash
docker info
docker ps -a
docker system df
docker stats --no-stream
df -h /
free -h
```

| Symptom                                           | Action                                                                                                                                                                                       |
| ------------------------------------------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Docker daemon unavailable                         | Start the local Docker daemon and confirm `docker info` succeeds. Check the selected local Docker context.                                                                                   |
| Docker permission denied                          | Ask the host administrator for Docker socket access through the approved host configuration. Docker access is privileged; avoid making the socket world-writable.                            |
| Image build/download failure                      | Check disk/RAM, registry access and the named build step. Rerun `build.sh` after resolving the cause; startup does not build or pull. Do not substitute another developer's temporary image. |
| Insufficient disk/RAM                             | Inspect the commands above, free unrelated capacity through the owner's normal process or allocate more resources. Do not reset project volumes.                                             |
| Missing generated configuration                   | On a fresh clone run `setup.sh`. On an existing install check `paths.sh`, the original user and state overrides; preserve partial/changed state for review.                                  |
| Paperless slow on first start                     | Database initialization, migrations and worker startup can take several minutes. Inspect webserver logs and retry status after initialization; do not delete data.                           |
| Keycloak slow on first start                      | Allow database initialization/realm import and inspect Keycloak logs. Wait for OCR status before integrated Paperless startup.                                                               |
| OCR Service unavailable                           | Check OCR status/logs and its database, broker, IAM and converter health. Keep admitted/uncertain work for recovery.                                                                         |
| Integration configuration missing                 | Complete OCR build/start/status, then Paperless setup/integrate/config/build/up-integrated in that order. Both checkouts must use the same Docker daemon.                                    |
| Provider/manifest binding changed                 | On an existing integration run `integrate.sh --refresh-provider` before Paperless setup/config/build/start. Do not hand-edit measured pins.                                                  |
| TLS, broker or authentication failure             | Check host time, certificate validity, matching state/volumes and supported ACL/UID mappings. Preserve TLS, authentication and integrity checks.                                             |
| Cloud disabled / `OCR_CLOUD_POLICY_CONFIGURATION` | Complete service-owned setup/policy preparation and integration refresh. UI endpoint/key values alone do not configure OCR Service. Local needs no Azure.                                    |
| Missing Azure configuration                       | Obtain the approved resource endpoint/tier/key and run `setup-cloud.sh` in a secure terminal. Configuration grants no submission authorization.                                              |
| Cloud configured but no recognition               | Check pause gate, effective UI mode/overrides, accepted policy and supported options. Source-text handling may need no external recognition.                                                 |

If **19443 is occupied**, choose a free `SD6_IAM_PORT` before initial OCR setup and
keep the override. Existing state retains its saved port. If **18000 conflicts**, use
Paperless's `SD6_WEB_PORT` before provisioning a fresh separate configuration.

For `Policy refresh requires stopped OCR/ACL applications`, run `stop-apps.sh` and leave
persistent infrastructure running. If refresh reports missing broker policy-probe
permissions, use `cloud.sh prepare-policy-probe` with applications stopped, then retry.
Unread/pending requests, unknown lag or unfinished/uncertain jobs require reviewed
recovery, not consumer-group resets. Preserve trusted original images/policies.
A generic Docker-operation error suppresses private output: inspect the named operation,
owned network/mount availability and local logs without printing resolved environments.

## Verification evidence and limits

Recorded **November 27, 2026** campaigns passed Paperless standalone, OCR Service
standalone, integrated Local OCR, clean deployment, authentication, durable receipt
and intake materialization, restart/persistence qualification, Cloud offline
qualification, and synthetic project migration/rollback. The infrastructure regression
campaign recorded **94 passed, one skipped, zero failures**; it was not rerun for this
README update.

The clean installation used the existing workspace and qualified build cache/images;
earlier reproducibility checks used independent source copies. **A real clone from
remote repositories and a full build without cache have not been verified.** No real
Azure request was made during the current clean installation. Historical Azure
experiments are separate evidence. These results do not establish complete format
parity, full CI/CD, production/security acceptance or human approval. This documentation
update uses static checks only. See [Docker qualification evidence](docker/README.md)
for the earlier campaigns and their boundaries.

## Development and historical references

Docker onboarding needs no host SDK. For optional native development, install the SDK
selected by `global.json`; packages are pinned in `Directory.Packages.props`. From
`ocr-service/` (source-control queries disabled):

```bash
dotnet restore -p:EnableSourceControlManagerQueries=false -p:EnableSourceLink=false
dotnet build --no-restore -p:EnableSourceControlManagerQueries=false -p:EnableSourceLink=false
dotnet test --no-build --no-restore
```

Warnings are treated as errors. These are developer commands, not installation checks
or tests executed for this README update. See the [behavior guide](tests/OcrService.Behavior.Guide/README.md),
[tools](tools/README.md) and [contract catalog](contracts/README.md). GitLab CI and human
review remain separate checks. Preserve applicable licenses, dependency locks and credits.

Historical contribution guidance uses protected `main`, merge requests, short-lived
`feature/<description>`, `fix/<description>` and `chore/<description>` branches and
[Conventional Commits](https://www.conventionalcommits.org/). This does not identify the
current checkout/delivery branch. Workspace version-control operations remain user-owned.

Original US-016 established the layered solution, health/OpenAPI, SDK/packages and CI;
its exclusion of engines/messaging/persistence is historical, not a current limitation.
Research origins: [US-008 spike](https://gitlab.com/groups/jala-university1/cohort-3/ES.CSSD-365.GA.T2.26.M2/SC/dreamteam/-/wikis/spikes/spike-us-008-search-OCR-analysis)
and [US-009 ADR](https://gitlab.com/groups/jala-university1/cohort-3/ES.CSSD-365.GA.T2.26.M2/SC/dreamteam/-/wikis/architecture/adrs/adr-us-009-search-OCR-analysis).
Historical November 24 Local and November 25 owner-reported real Azure synthetic-page
experiments remain separate from the November 27 clean Local deployment.

Coordination-only records (`status.md`, `specs/dev-onboarding-verification.md`,
`specs/dev-onboarding-cloud-verification.md`, `specs/paperless-ui-provider-routing.md`,
`specs/azure-document-intelligence/`, and the workspace's shared `specs/`) provide further
history where available; they are not prerequisites assumed to ship in remote clones.
