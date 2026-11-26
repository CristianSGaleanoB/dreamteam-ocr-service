# ocr-service

OCR microservice of the Dream Team project, built with ASP.NET Core (.NET 10).

> Current development: independent .NET 10 OCR worker, durable PostgreSQL/outbox, TLS Valkey, Keycloak and service-owned multiformat conversion. The US-016 skeleton sections below are historical scope, not current runtime limitations.
> Onboarding is IMPLEMENTED. Local startup/key staging and representative integrated ingestion were previously runtime VERIFIED on 2026-11-24; one representative real Azure F0 synthetic-page E2E was user-runtime-verified on 2026-11-25. See [verification boundaries](#troubleshooting-and-verification-limits) and [Azure runtime evidence](#actual-real-azure-runtime-evidence--november-25-2026). Clean-clone/build, full qualification, CI, security review and production acceptance remain pending; current local readiness is not claimed.

Implementation and review history: [status.md](status.md); older pending entries may predate the runtime evidence below. Repository layout,
move mapping and verification: [repository structure](specs/repository-structure.md).

## Quick Navigation

- [Prerequisites](#prerequisites)
- [Choosing local or cloud OCR](#choosing-local-or-cloud-ocr)
- [Local OCR Quick Start](#quick-start)
- [Local Paperless integration](#local-ocr-service-integration-with-paperless)
- [Azure F0 setup](#azure-f0-isolated-submissions-paused)
- [Obtaining Azure credentials](#obtaining-azure-credentials)
- [Cloud Paperless integration](#azure-cloud-integration-with-paperless)
- [Switching between Local and Azure Cloud OCR](#switching-between-local-and-azure-cloud-ocr)
- [Provider and processing verification](#provider-and-processing-verification)
- [Managing environments](#managing-environments)
- [Troubleshooting](#troubleshooting-and-verification-limits)

## Historical US-016 initialization scope

`ocr-service` is the microservice decided in the architecture decision record to take over OCR extraction. This repository provides the common, reproducible base on which the next stories are built.

**In scope (this story)**

- Solution skeleton with four layers and a test project.
- `GET /health` endpoint and OpenAPI document (Development only).
- Pinned SDK and centrally managed NuGet versions.
- Dockerfile, Docker Compose for local development and a GitLab CI pipeline.

**Out of scope (this story)**

- OCR engines, Valkey/Redis Streams, object storage and database implementations.
- Business logic and domain model beyond the versioned US019 event-contract snapshots and tests.
- Any REST endpoint other than `/health`.

## Related documents

- [Azure Document Intelligence implementation and secure configuration](specs/azure-document-intelligence/README.md) — opt-in cloud runtime and bridge implemented; representative offline verification and one user-verified real F0 synthetic-page E2E. Broader qualification and production acceptance remain pending. Local remains the default.
- Spike (US-008): https://gitlab.com/groups/jala-university1/cohort-3/ES.CSSD-365.GA.T2.26.M2/SC/dreamteam/-/wikis/spikes/spike-us-008-search-OCR-analysis 
- ADR (US-009): https://gitlab.com/groups/jala-university1/cohort-3/ES.CSSD-365.GA.T2.26.M2/SC/dreamteam/-/wikis/architecture/adrs/adr-us-009-search-OCR-analysis
## Architecture

The solution follows a layered structure. Dependencies point inward only.

| Layer | Project | Responsibility | Depends on |
|---|---|---|---|
| Domain | `OcrService.Domain` | Core business concepts. | Nothing |
| Application | `OcrService.Application` | Use cases and the interfaces (ports) the service needs. | Domain |
| Infrastructure | `OcrService.Infrastructure` | Implementations of the ports (engines, messaging, persistence, storage). | Application |
| Api | `OcrService.Api` | HTTP entry point and composition root. | Application, Infrastructure |

`Api` references `Infrastructure` only to register its implementations at startup.

## Tech stack

| Component | Version |
|---|---|
| .NET SDK | 10.0.402 (pinned in `global.json`, `rollForward: latestFeature`) |
| Target framework | `net10.0` |
| ASP.NET Core / OpenAPI | 10.0.13 |
| Test framework | xUnit 2.9.3 |
| Integration testing | Microsoft.AspNetCore.Mvc.Testing 10.0.13 |
| Container images | `mcr.microsoft.com/dotnet/sdk:10.0` (build), `mcr.microsoft.com/dotnet/aspnet:10.0` (runtime) |
| CI | GitLab CI |

NuGet package versions are managed centrally in `Directory.Packages.props`.

## Folder structure

```text
ocr-service/
├── src/                       # Api, Application, Domain, Infrastructure (unchanged)
├── tests/                     # Existing unit, contract and integration projects
├── contracts/
│   ├── catalog/               # Digest-pinned canonical distribution
│   ├── runtime/               # Vendored validators; retained namespaces
│   └── events/                # Historical prototype regression fixtures
├── docker/
│   ├── compose/               # Base, diagnostics overlays and standalone IAM
│   └── keycloak/              # Unchanged realm and IAM runbook
├── tools/
│   ├── OcrService.Database.Migrate/  # Explicit production migration entry point
│   └── testing/               # Synthetic transport and interruption hosts
├── ci/                       # Test settings; pipeline entry point stays at root
├── specs/                    # Service implementation specifications
├── Directory.Build.props
├── Directory.Packages.props
├── global.json
├── Dockerfile                # Root build entry point; unchanged context and COPY paths
├── .env.example              # One public inventory; render separate runtime sources
└── OcrService.sln
```

Code inside each layer is organized by feature (for example `Jobs`, `Engines`), not by technical type. Engine adapters will live in `OcrService.Infrastructure/Engines/<EngineName>`.

## Independent development and optional integration

OCR Service runs independently: **Paperless need not be cloned or running**.
For document uploads and canonical document storage, optionally integrate a sibling
Paperless checkout through its existing C# `PaperlessAcl` host. Local OCR Service
(Tesseract/OCRmyPDF in this service) is distinct from the original OCR embedded in
standalone Paperless. Starting standalone Paperless alone does not connect this service.

### Prerequisites

Use Linux or Linux WSL2 with a **rootful local Docker Engine**, Docker Compose
**2.38.2+**, Docker Buildx, Python **3.10+**, OpenSSL **3+**, Git and GitLab SSH
access. Install POSIX ACL utilities (`setfacl`, `getfacl`; Debian/Ubuntu package
`acl`) and use a filesystem supporting POSIX ACLs. Rootless/user-remapped Docker,
native Windows/macOS binds, remote Docker daemons and SELinux labeling remain
unqualified. Setup needs host UID mappings covering 999, 1000 and 1654.

Run these read-only prerequisite checks from any directory:

```bash
docker version
docker compose version
docker buildx version
python3 --version
openssl version
git --version
command -v setfacl
command -v getfacl
df -h
free -h
docker system df
```

Allow sufficient disk space, RAM and network connectivity to image registries and
package sources; measured minimum hardware requirements are not established.
Host .NET, Tesseract, OCRmyPDF, PostgreSQL and frontend toolchains are **not required**
for Docker onboarding. Host Python orchestrates setup; OCR dependencies run in containers.
Azure credentials are required only for the cloud option.

### Repository cloning and directory layout

From any parent directory you choose, clone the delivery branch:

```bash
git clone --branch sprint-1 git@gitlab.com:jala-university1/cohort-3/ES.CSSD-365.GA.T2.26.M2/SC/dreamteam/ocr-service.git
# Optional: required only for complete Paperless integration.
git clone --branch sprint-1 git@gitlab.com:jala-university1/cohort-3/ES.CSSD-365.GA.T2.26.M2/SC/dreamteam/paperless-ngx.git
```

These are independent repositories. For integration, keep them as siblings:

```text
workspace/
├── ocr-service/
└── paperless-ngx/
```

The parent name is arbitrary; no auxiliary workspace repository, README or historical
directory layout is required. All commands below state their working directory.

### Choosing local or cloud OCR

| Characteristic | Local OCR | Azure Cloud OCR |
|---|---|---|
| Provider | Tesseract / OCRmyPDF | Azure AI Document Intelligence |
| Selection | Default development scripts | Explicit cloud scripts |
| Azure account | Not required | Required |
| Azure API usage | None | Subject to Azure quota and pricing |
| Paperless integration | Optional | Optional |
| Runtime | Local OCR environment | Isolated cloud environment |
| Preferred Paperless UI port | 18000 | 18001 |

Local remains the default; cloud is explicitly opt-in through separate generated
configuration and onboarding scripts. This selection is **not a Paperless UI toggle**
and requires no application-source or Compose-YAML edits. Cloud does not silently
fall back to local OCR. Both environments can coexist with separate configuration,
projects, state, volumes, images and networks, subject to capacity and available ports.
Azure does not promise full Tesseract feature parity; supported preparation and
conversion remain available within its [documented capabilities](specs/azure-document-intelligence/configuration-and-operations.md#current-implemented-configuration-boundary).

### Quick Start

**Option A — Local OCR Service.** From `ocr-service/`:

```bash
./scripts/dev/setup.sh
./scripts/dev/config.sh
./scripts/dev/build.sh
./scripts/dev/up.sh
./scripts/dev/status.sh
```

| Command | Purpose |
|---|---|
| `setup.sh` | Generate private development configuration and credentials. |
| `config.sh` | Validate Compose configuration and required generated inputs. |
| `build.sh` | Build local OCR and migration targets; export the measured manifest/pin and prepare dependency images. |
| `up.sh` | Start dependencies, run the explicit database migration, then start OCR/converters. |
| `status.sh` | Check running containers, health and internal readiness. |

Successful local readiness ends with:

```text
PASS: runtime/readiness checks. OCR execution and canonical receipt application are separate E2E checks.
```

No manual `.env`, database, TLS, signing-key, trust-registry or credential-copying
steps are required. OCR Service has **no browser UI or published application HTTP
port**. The local development project is normally `sd6-ocr-dev`; its IAM host port
is 19443. Keycloak's certificate/issuer uses internal DNS `keycloak:18443`; the
loopback publication is not a reason to bypass certificate validation.

Discover this checkout's state, without copying another developer's path:

```bash
./scripts/dev/paths.sh
```

### Generated configuration and startup

Setup creates private state outside the checkout, normally under
`${XDG_STATE_HOME:-$HOME/.local/state}/sd6/ocr-<checkout-path-hash>/` for local OCR.
It generates `ocr.env`, `migrator.env`, `iam.env`, component credentials, a private
CA, hostname-bound certificates, event-signing identities, a pinned trust registry,
broker grants and first-volume database-role initialization. No repository `.env`
is read or replaced. Keep generated state with its associated persistent volumes.
Repeated setup validates existing inputs; it does not rotate credentials or adopt
foreign resources. Partial, changed or unsafe state is retained for human review.

The local configuration composes `compose.iam.yaml`, `compose.ocr-runtime.yaml`
and `compose.ocr-dev.yaml` under `docker/compose/`; migration is an explicit profile,
not a background service. Local build uses `multiformat-local` and the migration
target and exports measured multiformat pins. Database bootstrap runs only on an
empty volume; existing Keycloak realms are retained. No database reset or production
activation occurs. Worker signing keys are staged in private tmpfs as UID/GID 1654,
mode `0600` inside a `0700` directory, while source mounts remain read-only and G3
validation remains enforced. See [startup evidence](specs/dev-onboarding-verification.md).

<a id="optional-complete-system"></a>

### Local OCR Service integration with Paperless

First build/start local OCR as above. From the sibling **`paperless-ngx/`**:

```bash
./scripts/dev/setup.sh
ocr_state=$(../ocr-service/scripts/dev/paths.sh)
./scripts/dev/integrate.sh --ocr-state "$ocr_state"
./scripts/dev/config.sh
./scripts/dev/build.sh
./scripts/dev/up-integrated.sh
./scripts/dev/status.sh
```

If standalone Paperless is already running, finish or quiesce active imports and
run `./scripts/dev/stop.sh` in that Paperless checkout before `up-integrated.sh`.
The initial explicit integrated startup attaches its existing webserver to the
integration networks. Ordinary standalone `up.sh` does not establish remote OCR.

Integration needs the generated OCR state and measured manifest; it joins existing
OCR dependencies rather than creating another OCR database, broker or Keycloak.
`PaperlessAcl` stays in the Paperless repository. Requests and results retain the
G5/I8 event-driven integration; Paperless owns users, permissions, durable receipts
and canonical materialization. No Azure credentials are needed. Changed bindings
or pins are refused rather than silently replaced.

The normal local UI is **http://localhost:18000**. From `paperless-ngx/`, read its
URL and generated login privately on your own terminal:

```bash
state=$(./scripts/dev/paths.sh)
cat "$state/login.txt"
```

If a different port was configured, `login.txt` is authoritative. Do not paste its
contents into shared logs or issues. Further Paperless details are in its
[delivery-branch README](https://gitlab.com/jala-university1/cohort-3/ES.CSSD-365.GA.T2.26.M2/SC/dreamteam/paperless-ngx/-/blob/sprint-1/README.md#optional-remote-ocr-integration).

### Azure F0 (isolated, submissions paused)

**Option B — Azure Cloud OCR Service.** The verified development case used Azure AI
Document Intelligence / FormRecognizer, model `prebuilt-read`, API `2024-11-30` and
F0. Prefer F0 where available and eligible; it is quota-limited, not unlimited free usage.

#### Obtaining Azure credentials

1. Open the [Azure Portal](https://portal.azure.com/).
2. Sign in with an authorized Microsoft Azure account.
3. Search for **Azure AI Document Intelligence**.
4. Open an existing authorized Document Intelligence resource.
5. If no resource exists, ask the authorized resource owner or administrator to provision one.
6. Confirm its actual pricing tier and available quota with the resource owner; prefer F0 when available and eligible.
7. Open the resource's **Keys and Endpoint** section.
8. Copy the endpoint and one API key, such as **KEY 1**, privately. Do not share them in issues, logs or screenshots.
9. Return to a secure terminal in **`ocr-service/`** and run:

```bash
./scripts/dev/setup-cloud.sh
```

When prompted, enter:

| Prompt | What to enter |
|---|---|
| `Azure Document Intelligence HTTPS endpoint:` | The endpoint copied from Azure Portal. |
| `Pricing tier [F0]:` | The resource's actual tier; press Enter only if it is F0. This implementation accepts F0 or S0. |
| `Azure API key (hidden):` | The copied API key from Keys and Endpoint. Input is hidden and requires a secure terminal. |

Generic endpoint example:

```text
https://<resource-name>.cognitiveservices.azure.com/
```

Compatible existing private settings and credentials may be reused without prompts.
Setup/build manage private credential storage and permissions, generated configuration,
external state directories, cloud project identity, build directories, saved selection,
measured-manifest preparation, a free IAM port and nonoverlapping networks. Normal
onboarding requires no manual JSON, `chmod`, environment exports or YAML edits.
Setup does **not** create Azure resources, change their pricing tiers or authorize
recognition submissions. The initial cloud environment has **new submissions paused**;
setup, measurement and readiness checks perform no Azure recognition requests.

Continue from **`ocr-service/`**:

```bash
./scripts/dev/cloud.sh config
./scripts/dev/cloud.sh build
./scripts/dev/cloud.sh up
./scripts/dev/cloud.sh status
```

Discover the saved cloud state and generated project name from `ocr-service/`:

```bash
./scripts/dev/cloud.sh paths
./scripts/dev/cloud.sh project
```

Advanced, optional image reuse replaces the cloud build command with:

```bash
./scripts/dev/cloud.sh build --image IMAGE
```

`IMAGE` must already exist and be compatible and verified. The scripts retain its
immutable image identity and measure its actual configuration/binaries/utilities.
Repeated measurement verifies retained policy bytes; changing a retained image/policy
requires separately prepared state, not overwriting accepted pins. Image reuse is
not a fresh-clone prerequisite.

### Azure Cloud integration with Paperless

After starting cloud OCR, from the sibling **`paperless-ngx/`**:

```bash
./scripts/dev/cloud.sh setup
./scripts/dev/cloud.sh integrate
./scripts/dev/cloud.sh build
./scripts/dev/cloud.sh up-integrated
./scripts/dev/cloud.sh status
```

Integration discovers the selected OCR cloud state, networks and measured policy
without a copied state hash. Azure endpoint/key configuration stays exclusively in
OCR Service. Paperless cloud has separate project identity, generated state,
database/volumes, images, integration configuration and web port; existing local
Paperless is preserved. The preferred UI port is **18001**, but setup saves an
available port rather than guaranteeing that number.

From `paperless-ngx/`, obtain the actual URL and login privately:

```bash
state=$(./scripts/dev/cloud.sh paths)
cat "$state/login.txt"
```

Cloud integration selects supported preparation defaults in its new binding.
Active cleaning, deskew, rotation/color transforms and Redo are not fully supported
cloud cells and can fail before recognition; source-text handling and supported
conversion remain available. Check persisted Paperless OCR settings as they may
override generated defaults. Do not change local defaults to accommodate cloud.

### First controlled Azure OCR test

Before running, the resource owner must confirm resource-use authorization,
security and synthetic-data approval, remaining F0 allowance, and an otherwise
idle isolated test environment. From **`paperless-ngx/`**:

```bash
./scripts/dev/cloud.sh test --authorize-f0-single-page
```

The command generates and uploads **one synthetic raster-PDF page** through the
integrated Paperless API, without retrying an uncertain upload. It waits at most
240 seconds for the task and pauses new submissions afterward, including ordinary
errors or interruptions. Existing finite per-operation retries apply. Saved-operation
retrieval/recovery remain available; an uncatchable host/process failure may require
a manual pause. Do not repeat an uncertain upload or use this as a production load test.

The successful user-verified run included:

```text
PASS: Paperless Compose and generated inputs
One synthetic page uploaded through Paperless. Task: ...
PASS: synthetic Paperless task completed. Verify its text and archive in the isolated UI.
Cloud submissions paused. Saved-operation retrieval and recovery remain intact.
```

Verify the extracted text and archive in the isolated Paperless UI; task success
alone does not assess visual quality or all document capabilities.

### Actual real Azure runtime evidence — November 25, 2026

**One representative real Azure F0 synthetic-page E2E workflow was user-runtime-verified
on 2026-11-25.** The following is owner-supplied evidence from actual PostgreSQL
queries and application logs, not a new execution performed while editing this README.

| Evidence | Observed result |
|---|---|
| Provider / model / API | `azure-document-intelligence` / `prebuilt-read` / `2024-11-30` |
| Tier / input | F0 / one synthetic raster-PDF page |
| OCR job state / provider phase | `completed` / `result_ready` |
| Submission attempts / status calls / read failures | 1 / 2 / 0 |
| Last failure | `null` |
| Requires review / authentication blocked | `false` / `false` |
| OCR job duration | 20.04 seconds |
| Paperless E2E task duration | Approximately 24.25 seconds |
| Extracted text / materialized archive | 62 characters / 75,413 bytes |
| Persisted jobs / provider executions / outbox records | 1 / 1 / 1 |
| Paperless durable receipt / canonical document | Recorded / materialized |
| New Azure submissions afterward | Paused |
| Runtime services | Eight cloud OCR; six integrated Paperless, including ACL |

The checkpoint retained an Azure OperationId and SubmissionId. Paperless logs
confirmed remote OCR start, receipt materialization, document consumption and task
completion. No identifiers or private resource details are reproduced here.
`result_ready` does **not** mean checkpoint cleanup completed: cleanup eligibility
was `false` at the observed point. Durations/call counts describe this run, not fixed
acceptance thresholds. This does not establish complete Azure, format, security,
clean-clone, CI or production qualification.

### Switching between Local and Azure Cloud OCR

Local OCR (Tesseract/OCRmyPDF) and Azure Cloud OCR (Azure AI Document Intelligence)
are **separate development environments**, each with its own Paperless integration,
configuration, project, database, volumes, images and networks. Select the corresponding
environment scripts and integrated Paperless instance; no YAML/source edits or
provider option inside the Paperless UI are required. Standalone Paperless's original
legacy OCR is not the integrated local OCR Service.

First complete the corresponding setup, build and integration procedures above.
Switching then reuses existing configuration, credentials, images and persistent
data; a rebuild is not normally necessary. Stopping preserves data. The two Paperless
instances have separate databases and document storage: documents, users, tasks and
processing history are **not automatically transferred**. Switching does not migrate
an existing OCR job to another provider; cloud operations retain their original
provider binding and durable recovery state. Cloud never silently falls back to local.
Never delete volumes, reset databases, regenerate credentials or overwrite measured
manifests to switch providers.

All scenario commands below run from the **parent directory containing both repositories**.

#### Scenario A — Switch from Local OCR to Azure Cloud OCR

Finish or quiesce active local imports. Stop local Paperless before local OCR,
then start the already configured cloud environments:

```bash
./paperless-ngx/scripts/dev/stop.sh
./ocr-service/scripts/dev/stop.sh

./ocr-service/scripts/dev/cloud.sh up
./ocr-service/scripts/dev/cloud.sh status
./paperless-ngx/scripts/dev/cloud.sh up-integrated
./paperless-ngx/scripts/dev/cloud.sh status
```

Use explicit integrated startup after stopping the webserver. Ordinary
`./paperless-ngx/scripts/dev/cloud.sh up` is appropriate when a running webserver
already carries the integrated marker; it reuses that configuration and starts missing
services. The guard can require `up-integrated` when that running marker is unavailable.

Open the saved cloud UI URL, preferably **http://localhost:18001**. Retrieve the
actual URL and login privately:

```bash
state=$(./paperless-ngx/scripts/dev/cloud.sh paths)
cat "$state/login.txt"
```

Switching does not enable recognition automatically. Only after reviewing pending
work, security/data authorization and remaining Azure allowance may new submissions
be enabled:

```bash
./ocr-service/scripts/dev/cloud.sh resume-submissions
```

For initial qualification, prefer the controlled helper **instead of manually
resuming**; it requires submissions to be paused, enables its single-page test and
pauses afterward:

```bash
./paperless-ngx/scripts/dev/cloud.sh test --authorize-f0-single-page
```

If already resumed, pause with `./ocr-service/scripts/dev/cloud.sh pause-submissions`
before using that helper. Apply the [controlled-test prerequisites](#first-controlled-azure-ocr-test).

#### Scenario B — Switch from Azure Cloud OCR to Local OCR

Finish or quiesce active cloud imports, then pause new Azure submissions:

```bash
./ocr-service/scripts/dev/cloud.sh pause-submissions
```

Allow outstanding saved-operation retrieval and recovery to finish where applicable
before stopping cloud Paperless and then cloud OCR. Start the existing local integration:

```bash
./paperless-ngx/scripts/dev/cloud.sh stop
./ocr-service/scripts/dev/cloud.sh stop

./ocr-service/scripts/dev/up.sh
./ocr-service/scripts/dev/status.sh
./paperless-ngx/scripts/dev/up-integrated.sh
./paperless-ngx/scripts/dev/status.sh
```

As with cloud, `./paperless-ngx/scripts/dev/up.sh` can reuse a running integrated
webserver; initial selection or a stopped webserver may require explicit
`up-integrated.sh`. These switching commands use that explicit path.
Open the local UI, normally **http://localhost:18000**, using its actual saved login:

```bash
state=$(./paperless-ngx/scripts/dev/paths.sh)
cat "$state/login.txt"
```

This instance uses the local OCR microservice and consumes no Azure recognition quota.

#### Scenario C — Run both environments simultaneously

Stopping one environment is optional when host resources and ports allow both.
With both integrations configured and built, start them from the parent directory:

```bash
# Local OCR and integrated Paperless
./ocr-service/scripts/dev/up.sh
./paperless-ngx/scripts/dev/up-integrated.sh

# Azure Cloud OCR and integrated Paperless
./ocr-service/scripts/dev/cloud.sh up
./paperless-ngx/scripts/dev/cloud.sh up-integrated
```

Finish/quiesce imports before invoking explicit integrated startup for an already
running instance. Verify each environment:

```bash
./ocr-service/scripts/dev/status.sh
./paperless-ngx/scripts/dev/status.sh
./ocr-service/scripts/dev/cloud.sh status
./paperless-ngx/scripts/dev/cloud.sh status
```

| Environment | OCR provider | Preferred Paperless URL |
|---|---|---|
| Local | Tesseract / OCRmyPDF | http://localhost:18000 |
| Cloud | Azure AI Document Intelligence | http://localhost:18001 |

Actual saved ports and generated login files are authoritative. Select the OCR
environment by opening its corresponding **integrated Paperless instance**. Cloud
recognition remains governed by its submission gate even when both environments run.

#### Verify after switching

Run the selected status commands, then check cloud configuration from **`ocr-service/`**:

```bash
cloud_project=$(./scripts/dev/cloud.sh project)
docker exec "${cloud_project}-ocr-service-1" printenv Ocr__Provider
docker exec "${cloud_project}-ocr-service-1" printenv CloudExecution__SubmissionPaused
```

Expected cloud provider: `azure-document-intelligence`. Local defaults to `local`;
an absent explicit provider environment variable can be compatible with that default.
Readiness and provider selection alone do not prove document processing. Use the
existing local job query or cloud provider-execution query in
[Provider and processing verification](#provider-and-processing-verification), then
correlate the authorized synthetic upload with the durable result and Paperless document.

### Provider and processing verification

**Level 1 — Runtime readiness.** From `ocr-service/`, select one:

```bash
./scripts/dev/status.sh          # Local
./scripts/dev/cloud.sh status    # Cloud
```

Readiness/container health is not proof that a document was processed. Cloud may
report the following while paused or Azure execution readiness is unverified:

```text
PASS: cloud migrations, worker-role TLS broker connectivity, TLS converters and preparation tools; no Azure request.
PASS: container health; Azure readiness unavailable while paused/unverified. No Azure health request sent.
```

This expected condition is not itself an authentication failure. The Azure runtime
readiness observation is process-local and may be unverified again after restart.

**Level 2 — Provider configuration.** From `ocr-service/`:

```bash
cloud_project=$(./scripts/dev/cloud.sh project)
docker exec "${cloud_project}-ocr-service-1" printenv Ocr__Provider
docker exec "${cloud_project}-ocr-service-1" printenv CloudExecution__SubmissionPaused
```

Expected provider: `azure-document-intelligence`; the gate should be `true` after
controlled testing. These use generated Compose project names and service-container
suffixes, not another machine's project hash. Local provider options default to
`local`; an absent explicit `Ocr__Provider` variable is compatible with the default
local selection. Changing one variable alone does not switch the full environment.

**Level 3 — Actual document processing.** From `ocr-service/`, inspect cloud jobs
using the verified read-only query:

```bash
cloud_project=$(./scripts/dev/cloud.sh project)
docker exec -i "${cloud_project}-ocr-db-1" \
  psql -U ocr_admin -d ocr <<'SQL'
SELECT
    j.request_id,
    j.state,
    p.binding_json::jsonb #>> '{Policy,ProviderId}' AS provider,
    p.phase,
    p.progress_json::jsonb ->> 'SubmissionAttempts' AS submissions,
    p.progress_json::jsonb ->> 'StatusCalls' AS status_calls,
    ROUND(EXTRACT(EPOCH FROM
        (j.updated_at - j.created_at)), 2) AS seconds
FROM ocr_service.jobs j
JOIN ocr_service.provider_executions p
    USING (request_id, generation)
ORDER BY j.created_at DESC;
SQL
```

The representative result, omitting its private request identifier, was:

```text
state     | provider                    | phase        | submissions | status_calls | seconds
completed | azure-document-intelligence | result_ready | 1           | 2            | 20.04
```

Application tables are in schema `ocr_service`. A plain `\dt` may list none because
the default search path excludes it; use `\dt ocr_service.*`. Keep `docker exec -i`
when supplying SQL through a heredoc. A provider binding establishes selection;
the saved operation, submission/status counters, successful result and Paperless
materialization together establish the observed workflow. Supported digital
source-text handling can avoid Azure recognition: not every document submits to Azure.

For **local** OCR jobs, from `ocr-service/` with the normal local project running:

```bash
docker exec -i sd6-ocr-dev-ocr-db-1 \
  psql -U ocr_admin -d ocr <<'SQL'
SELECT request_id, generation, state, created_at, updated_at
FROM ocr_service.jobs
ORDER BY created_at DESC;
SQL
```

Local jobs do not require Azure provider-execution rows. Upload a synthetic scan
through the local integrated Paperless UI; correlate its upload/task and G5/I8
request with the local OCR job, signed durable result/outbox, Paperless receipt and
materialized document. Use each selected environment's logs below, then inspect
text/archive/thumbnail in the UI. Keep identifiers private; do not dump request
bodies, provider payloads, signed URLs, keys or complete generated environment files.

<a id="access-logs-stop-and-subsequent-development"></a>

### Managing environments

Run each column's commands from the indicated checkout; never substitute a project
hash or another developer's state directory.

| Operation | OCR local (`ocr-service/`) | OCR cloud (`ocr-service/`) |
|---|---|---|
| Setup | `./scripts/dev/setup.sh` | `./scripts/dev/setup-cloud.sh` |
| Validate | `./scripts/dev/config.sh` | `./scripts/dev/cloud.sh config` |
| Build | `./scripts/dev/build.sh` | `./scripts/dev/cloud.sh build` |
| Start | `./scripts/dev/up.sh` | `./scripts/dev/cloud.sh up` |
| Status | `./scripts/dev/status.sh` | `./scripts/dev/cloud.sh status` |
| Logs | `./scripts/dev/logs.sh` | `./scripts/dev/cloud.sh logs` |
| State path | `./scripts/dev/paths.sh` | `./scripts/dev/cloud.sh paths` |
| Project name | Normally `sd6-ocr-dev` | `./scripts/dev/cloud.sh project` |
| Stop | `./scripts/dev/stop.sh` | `./scripts/dev/cloud.sh stop` |

From **`paperless-ngx/`**, for already integrated environments:

| Operation | Paperless local | Paperless cloud |
|---|---|---|
| Status | `./scripts/dev/status.sh` | `./scripts/dev/cloud.sh status` |
| Logs | `./scripts/dev/logs.sh` | `./scripts/dev/cloud.sh logs` |
| State path | `./scripts/dev/paths.sh` | `./scripts/dev/cloud.sh paths` |
| Stop | `./scripts/dev/stop.sh` | `./scripts/dev/cloud.sh stop` |
| Later start | `./scripts/dev/up.sh` | `./scripts/dev/cloud.sh up` |

The first remote selection requires `up-integrated.sh` (local) or
`cloud.sh up-integrated` (cloud). Later `up` reuses an existing webserver marked
integrated and starts missing services, including ACL. If no running integrated
webserver is available, the guard can require explicit integrated startup again;
configuration alone does not authorize a first switch. Finish/quiesce imports before
an integrated transition. Stop the selected **Paperless first, then its OCR Service**.
Stop commands preserve containers, networks, volumes, databases and credentials.
Never use volume deletion, global pruning or credential resets as routine operations.

Ordinary OCR `up` uses retained images without building, pulling or recreating
containers. After local source changes, rebuild explicitly; applying rebuilt images
to existing containers requires separately reviewed targeted recreation. Cloud builds
preserve immutable image/policy bindings; do not overwrite pins for retained work.

OCR `/health` is internal liveness; `/health/ready` checks registered dependencies.
Protected diagnostic `/ocr/jobs/{requestId}` is disabled by generated
`Diagnostics__Enabled=false`; it is not a result channel or required onboarding step.
Log wrappers suppress generated 256-bit hexadecimal values, including same-shaped
public digests, but logs must still be kept private.

The separate historical `docker/multiformat-compose.sh validate|build|start|verify|logs|ps`
workflow targets `sd6-ocr-local` and retained private deployment inputs. It is not
this onboarding procedure and is not needed to start a fresh development checkout.

### Azure submission control

From **`ocr-service/`**, only after reviewing pending work, data authorization,
security approval and remaining Azure allowance:

```bash
./scripts/dev/cloud.sh resume-submissions
```

Resume permits new Azure recognition submissions. It is **not a mandatory startup
step**, and a successful single-page test does not authorize continuous or bulk use.
When controlled testing finishes, pause:

```bash
./scripts/dev/cloud.sh pause-submissions
```

Pause prevents new submissions while preserving supported saved-operation retrieval
and recovery. The controlled helper pauses automatically; uncatchable host/process
failure may require the manual command. Uploads while paused should not be assumed
to trigger recognition. Do not manually edit `azure.env` or bypass this gate.

### Configuration ownership

The cloud overlay [compose.azure-ocr.yaml](docker/compose/compose.azure-ocr.yaml)
contains the provider selection:

```yaml
Ocr__Provider: azure-document-intelligence
Ocr__CloudEnabled: 'true'
Ocr__AllowedProviders__0: azure-document-intelligence
```

Onboarding manages the matching image, measured manifest, generated private environment
and policy binding. The API key uses the existing private file-based mechanism and
owner-only runtime staging. Never put it in YAML, repository `.env`, source, command
arguments or version control. A matching state/image/manifest is required; changing
only an environment variable is not the supported complete-provider switch.
Public root/IAM `.env.example` files inventory manually provisioned deployments;
they are not files to copy for this Quick Start. See the
[scenario-specific variable inventory](specs/dev-onboarding-environment-audit.csv).

### Troubleshooting and verification limits

Latest **user-provided observations**, not a live check performed for this edit:

| Environment | Observed state |
|---|---|
| Local OCR | Compose validation passed; eight existing runtime containers stopped; status reported `FAILED: Service not running: postgres`. |
| Local Paperless | Webserver/dependencies running, ACL stopped; status reported `FAILED: Service not running: acl`. |
| Cloud OCR | Eight services running; health/internal connectivity passed; submissions paused; status made no Azure request. |
| Cloud Paperless | Six services running; remote general-multiformat backend configured; readiness/HTTP checks passed. |

Stopped services do not establish a new local OCR defect. These observations are
snapshots, not a guarantee of current readiness on this or another host.

| Symptom | Action |
|---|---|
| `Service not running` | Check that the selected environment was started. Use its documented start sequence and rerun status; do not regenerate state. |
| Paperless UI runs but ACL is stopped | The UI alone does not prove integration. Finish/quiesce imports, stop the selected Paperless project and use its explicit integrated startup. |
| Missing image or measured manifest/pin | Complete the selected build sequence; integration requires its measured pin. Never hand-enter or weaken digest checks. |
| Cloud uploads do not submit | Check the nonsecret pause flag. Resume only under the authorization/budget conditions above. |
| Cloud health passes, Azure readiness unverified | Expected before an observed operation or after restart; this alone is not an authentication failure. Do not submit just to satisfy status. |
| Occupied port | Read the selected generated login/port. Cloud saves free IAM/UI ports at setup; a later conflict needs review. Local IAM normally uses 19443; local UI normally uses 18000. |
| Ownership conflict, partial or changed state | Preserve inputs/resources and review state labels/checkout ownership. Never adopt unknown resources, overwrite pins or reset credentials. |
| Missing POSIX ACL support or UID mapping | Install `acl`, use an ACL-capable filesystem and run setup on the supported Docker host outside restricted user namespaces. Never make keys world-readable. |
| TLS, authentication or G3 trust mismatch | Check clocks, certificate/trust validity, matching state and volumes, and the required private key-staging overlay. Retain TLS/ownership checks; renewal/rotation needs review. |
| Insufficient disk/RAM or registry failure | Inspect prerequisite checks and registry/package connectivity. No other developer's private files are needed; do not prune shared resources as a workaround. |
| Cloud capability rejection | Use supported mode/preparation options; check persisted Paperless settings. Azure parity is not established. |
| Standalone OCR is idle | It has no document producer. Integrate Paperless and upload an authorized synthetic document; readiness alone is not an OCR test. |

Evidence boundaries: local startup/key staging and representative integrated local
OCR were previously verified on 2026-11-24; representative offline cloud workflow
and isolated startup were verified on 2026-11-25. The owner subsequently verified
one real Azure F0 synthetic-page E2E case as recorded above. Older pending statements
in [onboarding evidence](specs/dev-onboarding-verification.md),
[cloud repair evidence](specs/dev-onboarding-cloud-verification.md) and historical
[status](status.md) predate that user-supplied runtime evidence and do not describe
its later result. Historical test counts are not current test results.

Still pending: clean-clone/clean-build qualification, comprehensive formats and OCR
quality, full local regressions after the latest changes, complete CI/CD verification,
Critical security review and production acceptance. No complete security approval,
full compatibility or present local runtime readiness is claimed.

Optional host-side onboarding checks remain `python3 -B tools/testing/test_dev_onboarding.py`
from `ocr-service/`; they use temporary fixtures and require supported host UID/ACL
behavior. The optional real .NET/G3 probe additionally needs the host SDK:

```bash
dotnet publish tools/testing/OcrService.Trust.Probe -c Release -o /tmp/ocr-trust-probe -p:EnableSourceControlManagerQueries=false -p:EnableSourceLink=false -p:NuGetAudit=false
SD6_OCR_TRUST_PROBE=/tmp/ocr-trust-probe python3 -B tools/testing/test_dev_onboarding.py
```

That opt-in check uses disposable offline containers and synthetic credentials with
`sd6-ocr-dev/ocr-service:local` (override via `SD6_OCR_TRUST_IMAGE`). It is separate
from normal Docker onboarding and does not replace current runtime/E2E qualification.

## Optional native .NET development

- .NET SDK 10.0.402 or a later feature band allowed by `global.json`
- Docker and Docker Compose

## Build and test

From the repository root:

```bash
dotnet restore
dotnet build --no-restore
dotnet test --no-build
```

The build treats warnings as errors. All tests in `OcrService.sln` must pass.

### Tests that guide the OCR implementation (US019)

The behavior guide is intentionally outside `OcrService.sln` because it is RED
until the OCR implementation exists. It is the acceptance guide for the worker:

| Suite | Asserts | Run |
|---|---|---|
| `OcrService.Behavior.Guide` | OCR-01..43: behavior of `IOcrProcessor` on the shared Paperless corpus, plus the option-to-engine rules | see its README |
| `OcrService.EventContract.Tests` | The local, versioned snapshot of ACL schemas and examples for `ocr.document-received.v1` and `ocr.completed.v1` | runs with the solution (GREEN) |

The integration contract is asynchronous: Paperless calls its HTTP ACL; the ACL
publishes `ocr.document-received.v1` to Valkey/Redis Streams using Claim Check;
the OCR worker publishes `ocr.completed.v1`. No `POST /v1/ocr` contract or inline
document/archive bytes are part of this boundary.

## First run

Use the independent development procedure above. The base `compose.yaml` alone is
an API-only configuration and does not start the authenticated OCR worker dependencies.
Do not use a generic `docker compose up` for the complete environment.

## Continuous integration

Every merge request to `main` runs the GitLab pipeline with these jobs: restore, build, test and Docker image build. A failing build or test breaks the pipeline.

## Branching and commit conventions

- `main` is protected. Direct pushes are not allowed; all changes go through merge requests with a green pipeline.
- Create short-lived branches from `main`: `feature/<short-description>`, `fix/<short-description>`, `chore/<short-description>`.
- Commits follow [Conventional Commits](https://www.conventionalcommits.org/): `feat:`, `fix:`, `docs:`, `test:`, `chore:`, `refactor:`.
- Keep commits small and focused on one change.

## Historical initialization roadmap

Upcoming stories, to be detailed in their own issues:

1. Domain model and event contracts.
2. Application ports and the use case that handles incoming documents.
3. Architecture tests that enforce the layer dependencies.
4. OCR engine adapters.
5. Message broker adapter.
6. Job status endpoints.
7. Structured logging and OpenTelemetry setup.

