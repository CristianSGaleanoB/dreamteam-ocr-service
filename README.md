# ocr-service

OCR microservice of the Dream Team project, built with ASP.NET Core (.NET 10).

> **Status:** project initialization (US-016). The service is empty but buildable, testable and runnable. It exposes only a health endpoint and the OpenAPI document.

## Purpose and scope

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
├── src/
│   ├── OcrService.Domain/
│   ├── OcrService.Application/
│   ├── OcrService.Infrastructure/
│   └── OcrService.Api/
├── tests/
│   ├── OcrService.Api.Tests/
│   ├── OcrService.Application.Tests/
│   ├── OcrService.Architecture.Tests/
│   ├── OcrService.Behavior.Guide/      # OCR-01..43 behavior tests, RED (outside the solution)
│   ├── OcrService.EventContract.Tests/ # Green checks of the canonical ACL event contract
│   └── OcrService.Domain.Tests/
├── contracts/                 # event-contract documentation (see contracts/README.md)
├── Directory.Build.props      # shared build settings (net10.0, nullable, warnings as errors)
├── Directory.Packages.props   # central package versions
├── global.json                # pinned .NET SDK
├── Dockerfile
├── docker-compose.yml
├── .env.example
├── .gitlab-ci.yml
└── OcrService.sln
```

Code inside each layer is organized by feature (for example `Jobs`, `Engines`), not by technical type. Engine adapters will live in `OcrService.Infrastructure/Engines/<EngineName>`.

## Configuration

Variables are read from a `.env` file used by Docker Compose. Copy `.env.example` to `.env` to create it. `.env` is ignored by Git.

| Variable | Description | Default |
|---|---|---|
| `HTTP_PORT` | Host port mapped to the container port 8080. | `8080` |
| `ASPNETCORE_ENVIRONMENT` | ASP.NET Core environment. OpenAPI is only exposed in `Development`. | `Development` |


## Prerequisites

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

```bash
cp .env.example .env
docker compose up --build -d
for i in $(seq 1 20); do curl -fsS http://localhost:8080/health && break || sleep 1; done
curl -i http://localhost:8080/openapi/v1.json
docker compose down
```

- `GET /health` must return `200 OK`.
- The OpenAPI document is available at `/openapi/v1.json` when `ASPNETCORE_ENVIRONMENT` is `Development`.

If you changed `HTTP_PORT`, use that port in the `curl` commands.

## Continuous integration

Every merge request to `main` runs the GitLab pipeline with these jobs: restore, build, test and Docker image build. A failing build or test breaks the pipeline.

## Branching and commit conventions

- `main` is protected. Direct pushes are not allowed; all changes go through merge requests with a green pipeline.
- Create short-lived branches from `main`: `feature/<short-description>`, `fix/<short-description>`, `chore/<short-description>`.
- Commits follow [Conventional Commits](https://www.conventionalcommits.org/): `feat:`, `fix:`, `docs:`, `test:`, `chore:`, `refactor:`.
- Keep commits small and focused on one change.

## Roadmap

Upcoming stories, to be detailed in their own issues:

1. Domain model and event contracts.
2. Application ports and the use case that handles incoming documents.
3. Architecture tests that enforce the layer dependencies.
4. OCR engine adapters.
5. Message broker adapter.
6. Job status endpoints.
7. Structured logging and OpenTelemetry setup.

