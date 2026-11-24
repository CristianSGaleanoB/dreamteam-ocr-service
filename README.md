# ocr-service

OCR microservice of the Dream Team project, built with ASP.NET Core (.NET 10).

> Current development: independent .NET 10 OCR worker, durable PostgreSQL/outbox, TLS Valkey, Keycloak and service-owned multiformat conversion. The US-016 skeleton sections below are historical scope, not current runtime limitations.
> New onboarding is IMPLEMENTED; independent startup/readiness and non-root G3 key staging were runtime VERIFIED on 2026-11-24. Clean builds, OCR E2E and Critical review remain NOT VERIFIED.

Current bounded implementation and review state: [status.md](status.md). Repository layout,
move mapping and verification: [repository structure](specs/repository-structure.md).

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

This repository starts independently: **Paperless does not need to be cloned or running**.
The development project is `sd6-ocr-dev`. The existing `sd6-ocr-local` deployment,
its four private `.env` files, networks, data and launchers are retained.

### Prerequisites

Use Linux (or a Linux WSL2 distribution) with a **rootful local Docker Engine**,
Docker Compose **2.38.2 or newer**, Buildx, Python **3.10+**, OpenSSL **3+**, Git
and POSIX ACL utilities (`setfacl`/`getfacl`, package `acl` on Debian/Ubuntu).
The host filesystem must support POSIX ACLs. Rootless/user-remapped Docker,
native Windows/macOS binds, remote Docker daemons and SELinux labeling have not
been qualified. Do not install a host .NET/Python OCR toolchain for Docker builds.

Ensure Docker is accessible, registries/package sources are reachable, and inspect
free disk/RAM before building (`df -h`, `free -h`, `docker system df`). A measured
clean-build resource minimum is pending; this task did not run a full build.
No external cloud OCR account or credentials are required.

GitLab SSH access to this repository is also required.

### Quick Start

Select the SD6 delivery branch explicitly:

```bash
git clone --branch sprint-1 git@gitlab.com:jala-university1/cohort-3/ES.CSSD-365.GA.T2.26.M2/SC/dreamteam/ocr-service.git
cd ocr-service

./scripts/dev/setup.sh
./scripts/dev/config.sh
./scripts/dev/build.sh
./scripts/dev/up.sh
./scripts/dev/status.sh
```

No manual `.env`, PostgreSQL, Valkey, Keycloak, TLS, signing-key, trust-registry
or host-directory preparation is needed. After a successful start, `status.sh`
must report `PASS: runtime/readiness checks`. The service has no browser UI or
published application port; this script verifies the existing internal readiness endpoint.

Locate generated configuration and credentials without displaying their values:

```bash
state=$(./scripts/dev/paths.sh)
printf '%s\n' "$state"
```

The private directory contains `ocr.env`, `migrator.env` and `iam.env`, plus
per-component files under `inputs/`. They are provisioned automatically; no
credential copying or editing is required for startup or readiness checks.

### Generated configuration and startup

`setup` is local file generation only. It generates distinct cryptographic credentials,
a private development CA, five hostname-bound server certificates, separate event-signing
identities, a matching pinned public trust registry, native broker grants and fresh-volume
PostgreSQL role initialization. It never reads/replaces repository `.env` files.
The ACL identity and Django machine secret are prepared for the optional integration;
no ACL or Django container runs in this project.

Private state is stored outside the repository, by default under
`${XDG_STATE_HOME:-$HOME/.local/state}/sd6/ocr-<checkout-path-hash>/`.
`./scripts/dev/paths.sh` prints **only its path**. `SD6_OCR_DEV_STATE` can select an
explicit absolute external directory; use the same value for every command.
Keep this directory with its associated Docker volumes. Do not regenerate credentials
against retained databases. Repeated setup verifies existing inputs without changing them;
incomplete or modified inputs and unsafe permissions cause a refusal and are preserved
for inspection. State-path labels prevent adoption of another checkout's resources.

The development overlay copies the ACL-readable worker signing input into a private
tmpfs as UID/GID 1654 before starting .NET. Its runtime key is owner-only (`0600`)
inside a `0700` directory; G3 still rejects group-mode permissions. The source mounts
remain read-only and generated credentials are not changed. The copy disappears when
the container stops. See [startup verification](specs/dev-onboarding-verification.md).

`config` resolves the three official files in order: `compose.iam.yaml`,
`compose.ocr-runtime.yaml`, `compose.ocr-dev.yaml`, under `docker/compose/`.
The runtime/converter/IAM definitions are shared with the current deployment, rather
than a second implementation. Resolved configuration and credentials are suppressed.
The explicit migration profile is included in validation/build; it is not a background service.

`build` builds the existing `multiformat-local` OCR target and migration target,
exports the measured multiformat manifest/pin and pulls the existing pinned converter
images. Later starts use existing images with no build/pull/recreation.
`up` starts dependencies, runs the existing transactional, version-checked OCR migrator,
and starts OCR/converters. PostgreSQL bootstrap SQL runs only on an empty volume.
Existing Keycloak realms are skipped by startup import. No database reset, automatic
credential rotation or production activation is performed.

### Access, logs, stop and subsequent development

The OCR application and converters have **no public host port**. `status.sh` checks
container health and the internal OCR `/health/ready` endpoint. Keycloak TLS is mapped
to loopback `https://localhost:19443`; its certificate/issuer intentionally uses the
internal DNS name `keycloak:18443`. Do not bypass certificate checks. The imported
realm contains machine clients; a Keycloak administrator is not needed or automatically
created. This environment has no document UI; use the optional Paperless integration.

The implemented anonymous `/health` endpoint reports liveness; `/health/ready`
checks the registered database and broker dependencies. Both are internal to the
container. Protected job status at `/ocr/jobs/{requestId}` is disabled by the
generated `Diagnostics__Enabled=false` setting; it is not a result endpoint or a
required standalone verification step. `status.sh` performs the readiness request
inside the service container, so no host port or manually acquired token is needed.

```bash
./scripts/dev/logs.sh          # OCR, database, Keycloak and converter logs; last 100 lines
./scripts/dev/stop.sh          # Stop only this project; preserve containers/networks/volumes
./scripts/dev/up.sh            # Normal subsequent start; reuses configuration and images
./scripts/dev/status.sh
```

The logs wrapper redacts generated 256-bit hexadecimal credentials (and public
digests of that shape). Keep application logs private regardless.

After source changes, explicitly run `build.sh` before the next start. `up.sh` intentionally
refuses to recreate existing containers; applying rebuilt images to a running development
project requires an explicitly reviewed targeted recreation. It does not silently deploy changes.

### Optional complete system

Clone Paperless next to this repository only when needed:

```text
any-directory/
  ocr-service/
  paperless-ngx/
```

Start OCR using the commands above, then follow the **optional integration** commands
in [Paperless README](../paperless-ngx/README.md#optional-remote-ocr-integration).
They connect Paperless's own project to this project's G5/IAM networks and shared
artifact store, using an explicit generated state path. No repository-private file
is transferred. The ACL stays with Paperless, results stay event-only, and monolith
users/permissions/canonical materialization stay unchanged.

The separately maintained existing environment still uses
`docker/multiformat-compose.sh validate|build|start|verify|logs|ps` and all eight
historical/current overlays. Those commands operate on `sd6-ocr-local` and existing
private inputs. **They are not this fresh-install procedure.** The old workspace
`run-kikiki-compose.sh` with a `/tmp` overlay is not needed here.

### Troubleshooting and verification limits

- Missing `setfacl`/invalid UID mapping: install `acl` and run setup on the Docker host
  outside restricted user namespaces. Never make private keys world-readable.
- Partial setup or changed input: stop and inspect the external state. Setup refuses
  replacement; back up relevant state before human-led repair. Never delete database
  volumes or regenerate secrets to address an authentication error.
- Missing image/pin: complete `build.sh`; `up.sh` verifies the exported manifest digest.
- Port 19443 occupied or development-project ownership conflict: inspect the named
  process/project before starting. These scripts never adopt unknown existing resources.
- Build/download failure: check network access and disk space; no private file from
  another developer is a prerequisite. Package/registry availability is externally required.
- The root and IAM `.env.example` files describe manually provisioned deployments.
  Do not copy or edit them for this Quick Start: `setup.sh` generates the required
  external configuration, secrets and paths automatically. A copied example alone
  does not initialize TLS, database roles, broker credentials or IAM clients.
  See the [scenario-specific variable inventory](specs/dev-onboarding-environment-audit.csv)
  for generated, defaulted and manual-deployment-only settings; it contains no secrets.
- Authentication/TLS failures: check machine clocks, one-year certificate/trust validity,
  matching generated state and persisted volumes. Renewal/rotation is a separate reviewed action.
- `Invalid G3 trust configuration`: retain all credentials and digest verification.
  The host signing input's named-user ACL has a `0640` mode mask; it is a transport
  input, not the owner-only runtime key. Ensure the independent development overlay's
  tmpfs/entrypoint is applied. A Compose-only update needs targeted OCR recreation,
  not credential regeneration. The optional Paperless ACL needs separate qualification
  of the same permission boundary; its runtime startup is not established here.
- OCR has no queued work: standalone startup has no document producer. Readiness is not
  an OCR test. Integrated qualification must upload synthetic documents, correlate G5/I8
  request/job/outbox/receipt/application evidence and verify canonical output/duplicates.

Host-side black-box checks (including optional integration configuration) can be run
with `python3 -B tools/testing/test_dev_onboarding.py` when the sibling source is available;
the integration case is skipped when it is absent. They use temporary source fixtures,
synthetic pins and fresh credentials, never build/run a stack, and require real host UID
mapping for POSIX ACL checks. See [verification evidence](specs/dev-onboarding-verification.md).
An opt-in container regression uses the real .NET G3 implementation and fresh generated
test inputs. With the host .NET SDK available, publish the existing probe and run:

```bash
dotnet publish tools/testing/OcrService.Trust.Probe -c Release -o /tmp/ocr-trust-probe -p:EnableSourceControlManagerQueries=false -p:EnableSourceLink=false -p:NuGetAudit=false
SD6_OCR_TRUST_PROBE=/tmp/ocr-trust-probe python3 -B tools/testing/test_dev_onboarding.py
```

This uses the existing `sd6-ocr-dev/ocr-service:local` image (override with
`SD6_OCR_TRUST_IMAGE`), disposable offline containers and temporary test credentials.
It does not start a stack or replace existing state. Independent UID/key access,
startup and readiness are now **runtime VERIFIED** within the recorded checkout/image
boundary. Security provisioning remains a **Critical-review draft**. Clean image builds,
migration replay, optional integrated startup and synthetic remote OCR E2E remain
**NOT VERIFIED by this repair**. Prior successful onboarding stages were user-reported.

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

