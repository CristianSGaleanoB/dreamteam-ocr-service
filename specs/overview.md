# OCR Service Spec (DRAFT)

Current restriction/priority reference: read the complete
[compatibility master](../../specs/migration/ocr/ocr-compatibility-and-restrictions-master.md),
especially latest owner amendments. §§23–24 supersede the narrow OCR-only responsibility
and historical PDF-only descriptions below for approved remote work: the existing .NET
service and dedicated dependencies own extraction/conversion/preparation/OCR for 24 legacy
extensions plus compatible Markdown. [Implementation and qualification limits](independent-multiformat-processing.md)
remain distinct; full runtime compatibility is not verified. §§25–26 supersede obsolete
environment-label prerequisites while retaining actual TLS/trust/resource/recovery controls.
Historical SVC-2 evidence and immutable profiles remain valid within their original scope.
This maintenance update authorizes no implementation, deployment or activation.

Latest I5 component evidence: [G5 processing preparation](#i5-g5-processing-preparation-2026-11-05).

Current owner architecture (2026-11-05): [Django → C# PaperlessAcl → .NET OCR Service](../../specs/ADRs/adr-ocr-csharp-acl-owner-directive.md),
with no Python ACL. Earlier Python integration evidence remains scoped historical evidence.
The [official Keycloak component](../docker/keycloak/README.md) reuses SVC-6 policy and the existing
ASP.NET Core JwtBearer implementation; security review and activation remain separate.

> Status: hypothesis. Original validation reference: `analysis-artifacts/docs/legacy-ocr-interfaces/` — UNAVAILABLE in this checkout; no replacement evidence is inferred.

## Responsibility
Extract text from scanned documents and produce an archive PDF. Nothing else.

## Behavior
1. Receives DocumentReceived (document reference, language/OCR options, correlation ID).
2. Reads the original file, runs OCR.
3. Publishes OcrCompleted (extracted text, archive PDF reference, status, correlation ID).

## Acceptance criteria
- [ ] Given a valid scanned document, when DocumentReceived arrives, then OcrCompleted is published with the extracted text.
- [ ] Duplicate or out-of-order events do not corrupt results (idempotent consumer).
- [ ] Failures retry with backoff and end in a defined error state.
- [ ] Requests without a valid token are rejected.
- [ ] Configuration comes from environment variables (12-Factor).
- [ ] Exposes a health endpoint.

## Open questions
- Exact message schema, file sharing mechanism, and which Paperless OCR options must be supported
  (answers come from the legacy analysis).

## Independent implementation and shared references

Keep service internals, dependencies, configuration, tests and local technical
specifications in this environment. Use the [global OCR migration index](../../specs/migration/ocr/README.md)
and [shared contract navigation](../../specs/contracts/ocr/README.md) rather than
copying migration guidance or legacy models here. The [legacy discovery map](../../specs/discovery/README.md)
is an available source of context, not a substitute for the unavailable original
validation target. [Local IAM PoC](../pocs/f052-keycloak/README.md) evidence stays local;
[research PoCs](../../analysis-artifacts/pocs/README.md) and
[verification](../../specs/verification/README.md) retain their bounded status.

Local documentation discovered during this reorganization: [US019 contract snapshot](../contracts/README.md)
and [behavior guide](../tests/OcrService.Behavior.Guide/README.md). These remain
service-owned; their runtime/status claims were not verified by this task. The
[global contract index](../../specs/contracts/ocr/README.md) distinguishes this
snapshot from the retained shared F048/G5 catalog without selecting new semantics.

## SVC-2 restricted G5 implementation and verification (2026-11-04)

**IMPLEMENTED; bounded runtime VERIFIED; Reinforced review/full DoD pending.** AI assistance:
Codex. Scope is [Card SVC-2](../../specs/migration/ocr/implementation-plan.md#card-svc-2),
authorized by A6 reuse direction, A7, the narrow G-A dependency and the
[A4 real failure approval](../../specs/migration/ocr/risks-and-decisions.md#owner-decision-a4-real-svc-2-failures-2026-11-04--approved).
Earlier skeleton/proposed-only descriptions remain historical outside this bounded scope.
Full G-A remains **PARTIAL**; this implementation does not waive its remaining requirements.

### Implemented behavior and ownership

- `OcrProcessor` validates in-process options against the unchanged canonical G5 options
  schema, rejects unsupported MIME/options and invalid input size, propagates cancellation,
  and rejects missing required outputs. Existing three-argument method calls remain valid;
  construction now uses DI and `IOcrEngine`.
- Only the approved one-page, synthetic allowlisted, image-only, unsigned/unencrypted PDF
  profile is processed: force/eng/plain-PDF, at most 10 MiB. Infrastructure validates physical
  PDF eligibility before OCR. Host `Engine:SyntheticInputSha256s` defaults to empty, so no
  input is admitted until its synthetic hash is explicitly configured. No processing route
  or event consumer is enabled by this setting.
- `OcrMyPdfEngine` independently invokes installed OCRmyPDF, validates the working PDF with
  qpdf, prefers a complete sidecar and otherwise uses Poppler. The G5 BOM/UTF reader, NUL
  handling, explicit Python whitespace set and ordered normalization are implemented without
  extra Unicode normalization. Empty text invokes at most one additional force call; valid
  empty text after successful processing remains success with the required PDF. Exit codes
  corresponding to InputFileError/PriorOcrFoundError get only that bounded recovery.
- The deadline covers local concurrency waiting, scratch IO and all processing/recovery
  calls; it is not refreshed on retry. Caller cancellation propagates after termination and
  cleanup. A known expired engine execution uses approved `OCR_DEADLINE_EXCEEDED`, false;
  unavailable dependencies use `OCR_ENGINE_UNAVAILABLE`, true. No automatic whole-job retry,
  legacy fallback, new category or terminal event is introduced.
- `EngineProcessRunner` uses argument lists without a shell, bounded stdout/stderr drainage,
  an owned Linux process session, group termination and root reaping. This also handles a
  root that exits while descendants retain pipe handles. Per-job scratch is private and
  removed after result bytes are copied, including failure/cancellation paths. Use container
  `--init` so orphan descendants are reaped by an init process.
- Typed `Engine` settings replace inert `Ocr`/`RemoteOcr` sections. `ValidateOnStart` checks
  configuration, the trusted engine manifest, execution-settings digest, tool/data file
  hashes and frozen canonical catalog. Configuration shape/digest calculation stays in
  Application; physical manifest/tool verification and process/file IO stay in Infrastructure.
  Host composition uses singleton engine concurrency control through existing .NET DI.

The monolith retains canonical text/archive authority, archive policy, metadata, page count,
thumbnails, permissions and continuations. Service results are processing outputs only.
No legacy/ACL, broker, database, auth, deployed routing or cloud engine changes were made.
No service code imports/calls the legacy OCR runtime.

### Independent dependency qualification

The Dockerfile builds from digest-pinned official .NET SDK/runtime and uv/Python images;
it never inherits the Paperless application image. It installs the approved OCRmyPDF 17.12.1,
Tesseract 5.5.0, Ghostscript 10.05.1 and Poppler 25.03.0 baseline with matching native package
revisions from the fixed Debian snapshot `20261104T000000Z`. Exact Ghostscript library
revisions are pinned to prevent the package solver selecting a newer incompatible revision.
The OCR-only 29-package Python closure uses the legacy lock's wheel hashes, binary-only
installation and no dependency re-resolution. No NuGet dependency was added.

| Artifact | Recorded identity |
|---|---|
| Local full service image | `sd6-svc2:20261104`, image ID `sha256:abe1d028a8aae97755020237035fd5002d47331ebfc48f9c0db064ed90069471` |
| Delivered engine manifest | [engine-manifest.json](../contracts/engine-manifest.json), SHA-256 `5f9f3993cf4b854f5ffb3e522a5279ca629c6149c15d7d8693d5e9402a4be978` |
| Python closure | [engine-requirements.txt](../contracts/engine-requirements.txt), SHA-256 `e5a3068ef9424204504baf9a44cdfda5fbdce4b93d485ccac73878b3ec8f86bd` |
| English traineddata | SHA-256 `7d4322bd2a7749724879683fc3912cb542f19906c83bcc1a52132556427170b2` |
| Frozen catalog/validator manifest | Existing SHA-256 `93a015ef6d17fcf417925f5eb829edbf92bac71437fdbf9d40a361ed6ababeee`; all 15 assets remain byte-identical to authority |

The engine descriptor records native package revisions, Python package license metadata,
tool fingerprints, base-image digests and execution configuration. Its digest is the external
G5 engine-manifest binding; it is not a new wire schema or the image's own self-referential
digest. The local image ID above identifies the tested build; no image was pushed.

Availability and hashes were checked by the successful install/build. Installed Python/native
license notices are retained, including the reused MPL/LGPL/GPL/AGPL components as separate
unmodified dependencies; direct upstream references are [OCRmyPDF](https://github.com/ocrmypdf/OCRmyPDF),
[Tesseract](https://github.com/tesseract-ocr/tesseract/blob/main/LICENSE) and
[Ghostscript licensing](https://www.ghostscript.com/licensing/). Installed copyright files and
the Python closure metadata were inspected; no project license was assigned. Existing L1
external redistribution remains unresolved and is not claimed closed by internal testing.

### Focused verification evidence

Commands were run from the workspace root against a service-only ordinary-file copy at
`/tmp/svc2-20261104/`, including the existing `.dockerignore`, with no sibling checkout or
repository metadata. Offline host restores used `/home/university/.nuget/packages`.
Every MSBuild invocation disabled source-control queries and SourceLink. Twelve resolved
project-assets files were checked: all project references stay inside the service-only copy.

| Suite / check | Result |
|---|---|
| Application options/output boundary and text normalization/reader | 46 passed, 0 failed/skipped |
| Engine integration: real OCR/blank, G5 admission, output validity/text layer, errors, recovery, process bounds, cancellation, concurrency, manifest/configuration | 38 passed, 0 failed/skipped |
| API health/OpenAPI and invalid-engine/tampered-catalog startup | 8 passed, 0 failed/skipped |
| Existing SVC-1 parameter tests; guide construction compiled | 22 passed, 0 failed/skipped |
| Existing .NET canonical catalog and snapshot regression tests | 69 passed, 0 failed/skipped |
| Total focused project cases | **183 passed, 0 failed/skipped** |
| Service solution, guide and integration project compilation; full Docker build | Passed; C# builds 0 warnings/errors |
| Fixture generator Ruff lint/format; explicit changed-file whitespace and canonical byte checks | Passed |

Real engine tests use the full image's published Release product assemblies, not stub/mock
production code. The final 38-case run passed as the image's default UID **1654**, with
`--init --network=none --read-only --cap-drop=ALL --security-opt=no-new-privileges` and private
writable `/tmp`. Only test assets and the test-console toolchain were mounted read-only.
The host smoke passed under the same default UID/restrictions: loopback-only networking,
startup integrity validation and health HTTP 200. No external service/document store was used.
The real recognition cases also validate canonical G5 snapshots bound to the exact delivered
manifest; fault tests use separately pinned disposable test manifests.

Representative executed commands (absolute project paths, workspace-root working directory):

```sh
dotnet build /tmp/svc2-20261104/OcrService.sln --no-restore -p:EnableSourceControlManagerQueries=false -p:EnableSourceLink=false -p:NuGetAudit=false --verbosity quiet
dotnet test /tmp/svc2-20261104/tests/OcrService.Application.Tests/OcrService.Application.Tests.csproj --no-build --no-restore -p:EnableSourceControlManagerQueries=false -p:EnableSourceLink=false --logger 'trx;LogFileName=application-final.trx' --results-directory /tmp/svc2-evidence --verbosity quiet
dotnet test /tmp/svc2-20261104/tests/OcrService.Behavior.Guide/OcrService.Behavior.Guide.csproj --no-restore --filter FullyQualifiedName~OcrEngineParametersTests -p:EnableSourceControlManagerQueries=false -p:EnableSourceLink=false -p:NuGetAudit=false --logger 'trx;LogFileName=parameters.trx' --results-directory /tmp/svc2-evidence --verbosity quiet
BUILDX_GIT_INFO=false BUILDX_GIT_LABELS=false docker build --provenance=false -t sd6-svc2:20261104 /tmp/svc2-20261104
```

API and EventContract test projects used the same disabled-source-control/no-restore pattern,
with `api-final.trx` and `contracts.trx`. Inside the disposable image, the engine project was
executed through the test console directly, avoiding SDK first-run state on the read-only
filesystem. The private test directory received the compiled test output, then these published
product DLLs from `/app`: Application, Infrastructure, Domain and PaperlessAcl.Contracts.
The actual console invocation was:

```sh
/usr/share/dotnet/dotnet /sdk/sdk/10.0.402/vstest.console.dll /tmp/svc2-tests/OcrService.Engine.Integration.Tests.dll '/Logger:trx;LogFileName=engine-default-user.trx' /ResultsDirectory:/results
```

TDD evidence retained: Application stubs RED 45 failures → GREEN 45; runner stubs RED 6 →
GREEN 6; real engine stub RED 8; exited-root pipe regression RED 1; non-finite options/missing
required result guards RED 2 with 44 passing. Fixes and the layer-boundary refactor converge
to the final counts above. Additional tests strengthen the scoped acceptance evidence; no
claim is made that every later regression test was separately observed RED.

Setup failures were kept separate: sandbox restore stopped without diagnostics (approved
offline retry succeeded); exact Ghostscript dependencies initially conflicted; one full-image
build omitted the existing `.dockerignore` in the temporary context and copied host restore
assets (fixed by copying that file); initial SDK entrypoint/first-run and legacy reference
source-path/cache setup attempts failed before behavioral tests. These are not RED OCR evidence.

Raw temporary TRX/logs, build output, manifest/license checks and helper scripts are in
`/tmp/svc2-evidence/`. These are local scratch artifacts, not a durable CI artifact service;
retain them for review before temporary-directory cleanup. No Git operations were used.

### Two-case legacy comparison and limits

The generator [Fixtures/generate.py](../tests/OcrService.Engine.Integration.Tests/Fixtures/generate.py)
creates only literal synthetic images/PDFs; no existing binary corpus is assumed synthetic.
Generator SHA-256: `2974ff0a1f31b72464cce45ddde36c5ace4375273b18f338d0dc0a99016d2278`.
The compared inputs and their producing generator/manifest are retained under
`/tmp/svc2-evidence/comparison/`.

The original parser was invoked only in a separate disposable, network-disabled, read-only
legacy reference image, with private temporary SQLite/configuration/local caches and these
two synthetic inputs. The service never calls that runtime. [CODE] The parser API and text
pipeline are `paperless-ngx/src/paperless/parsers/tesseract.py:235–263,492–659`, configuration
resolution `paperless-ngx/src/paperless/config.py:22–110`, and normalization/reader
`paperless-ngx/src/paperless/parsers/utils.py:114–130,196–233`.

| Synthetic case | Input SHA-256 | Normalized text | Working-PDF text layer | PDF validation |
|---|---|---|---|---|
| Recognition | `b4d458e4590bb435215fd1a16d7af734c00048660fbfa6c2c58afd6c5fd64dd3` | Exact match | Exact match | Both valid, one page |
| Blank | `4817ffd14672a17d4e0d0c7407b2f0fa677c25ff0a505108b05906dc971dc872` | Both explicit empty | Both empty | Both valid, one page |

Binary PDFs differ (recognition 34061 service / 34059 legacy bytes; blank 3032 / 3033 bytes);
byte equality is not claimed. Source hash checks confirm the reference parser, utility and
configuration files match the workspace bytes: respectively `a2bb7329d65a4936c04a7caa5364a226db2165378347229a58bc896ed548a15a`,
`02f48f8f45134ff95e873ac876de0a5e2334e58ec4e37f6cf068c647634c4c09`,
`d2158404b6f44e4715b77c2322f1c85f168d9d46b59b0b152d255dc1deb9518d`.
VCS correspondence was not queried. The scratch reference helper SHA-256 is
`54af0fb072664cd7f86fb6d9b4c1e5bc193d48394f96aa1264ba1ba57a76ff6c`.
`comparison-summary.json`, the input/source hashes and both result JSON families preserve
the observations. This is two-case processing evidence, not full D13/I6 equivalence acceptance,
PDF/A conformance, thumbnail compatibility or canonical reprocess/intake recovery verification.

### File inventory, checklist and next step

Ordinary-file write inventory, without VCS-state inference: 29 implementation/delivery/test files.

| Area | Files written |
|---|---|
| Application | `Configuration/EngineOptions.cs`; `Engines/{IOcrEngine,IOcrProcessor,OcrOptions,OcrProcessor,TextNormalization}.cs` |
| Infrastructure | `Engines/{OcrMyPdfEngine,EngineProcessRunner}.cs` |
| API | `Program.cs`, `appsettings.json`, `OcrService.Api.csproj` |
| Delivery | `Dockerfile`; `contracts/{engine-manifest.json,engine-requirements.txt}` |
| Application tests | csproj, `OcrProcessorTests.cs`, `TextNormalizationTests.cs` |
| API tests | `HealthEndpointTests.cs`, `EngineWebApplicationFactory.cs` |
| Engine tests | csproj, `G5TestEnvironment.cs`, `G5RecognitionTests.cs`, `EngineFailureTests.cs`, `Fixtures/generate.py` |
| Existing guide | csproj, `GuideComposition.cs`, construction-only edits in `OcrBehaviorTests.cs`, `OcrCatalogTests.cs`, `OcrFailureTests.cs`; assertions/IDs/hashes preserved |

Related existing Markdown updated: root/service status, decision register, implementation plan,
feature roadmap, verification index, this overview, contracts README and guide README.

- [x] English only; typed deployment configuration validated at startup
- [x] Interfaces at real boundaries; DI; refactoring limited to the card and layer responsibilities
- [x] Protected legacy/routing preserved; existing evidence reused without a broad rerun
- [x] Relevant tests pass; RED/GREEN/refactor and setup failures distinguished
- [x] Useful XML documentation only; no other new source comments
- [x] No work outside the authorized increment; no Git operations

**NOT VERIFIED / pending:** coverage thresholds/non-decrease measurement, normal CI, staging/QA
and human Reinforced review/full DoD; other platforms; broad OCR modes/formats/languages;
event admission/publication, durable jobs, artifact exchange, canonical writes/recovery and
production security/activation. Existing 817-test Python/.NET parity and F012 campaigns were
reused, not rerun. Host startup catalog enforcement is now tested in this SVC-2 scope; it does
not independently close or approve full G-A acceptance.

**Next:** stop for Reinforced review. The next documented implementation group is G-B under
its own outstanding readiness/approval gates, followed by the existing I4/I5/I6 sequence.
Broader processing belongs to later approved profiles/I8; do not activate routing or advance
another increment automatically.

## SVC-4 durable persistence and transactional outbox (2026-11-04)

**IMPLEMENTED; focused PostgreSQL verification recorded below; Reinforced/Critical
review and full DoD pending.** AI assistance: Codex. The owner explicitly authorized
Card SVC-4, A3 independent PostgreSQL, applicable A8/D11 persistence controls and a
bounded G-A dependency exception in this session. [Authorization](../../specs/migration/ocr/risks-and-decisions.md#owner-authorization-bounded-svc-4-persistence-2026-11-04).
G-A remains PARTIAL; SVC-2 review remains pending. No I3/SVC-5/I5 or activation is authorized.

### Persistence boundaries and recovery

- Application exposes `IJobStore` and `IOutbox`, provider-neutral identities, snapshots,
  fenced execution leases, dispositions and sanitized storage failures. Only Infrastructure
  depends on Npgsql. No Python runtime dependency was added.
- Admission validates the unchanged canonical v1 envelope and the existing synthetic
  transport guard before database access. `(request_id, generation)` is the job key;
  immutable event-ID fingerprints prevent rebinding. Exact duplicates return the original
  job; incompatible requests return Conflict without leaving partial identity records.
- Explicit claims use `FOR UPDATE SKIP LOCKED`, database-clock expiration, a fresh random
  fencing token and a monotonic revision. Renewal and completion require the current owner,
  token and unexpired lease. Expiration alone does not execute anything or change a job to
  success. A caller must explicitly reclaim; the store contains no automatic processing loop.
  Tokens fence persistence, not external process execution; future SVC-5 must cancel/stop
  work on ownership loss. This synthetic store does not certify real OCR crash/replay safety.
- Completion locks the job, validates canonical request/outcome binding, and atomically
  records outcome event identity, immutable terminal body and one pending outbox row.
  A final lease check precedes the terminal update. Any failure rolls back all three.
  Completed means service processing only, never Applied or document/task completion.
- Identical terminal replay is Duplicate; a different terminal outcome is Conflict. Database
  triggers and restricted column grants protect immutable request/outcome fields as well.
- Pending outbox reads return original event bytes in bounded batches. Confirmation is
  explicit and idempotent; no publisher, transport ACK, publication retry counter, deletion
  or retention sweeper is implemented. Concurrent future publishers may redeliver the same
  immutable event; downstream durable deduplication remains required.
- SQL serialization/deadlock failures are classified for the transaction owner without
  automatic retries. Before-commit cancellation rolls back. Connection loss/cancellation
  once commit starts is conservatively OutcomeUnknown where completion is uncertain:
  read the original job/outbox identity before deciding recovery; never blindly rerun a job.

### Configuration, migrations and bounded security

`AddOcrPersistence(configuration)` is opt-in composition, not called by the current API.
It validates options on startup and registers stores with the existing DI container.
The API/engine/routing remain unchanged. Configuration uses `ConnectionStrings__OcrDb`
and the existing .NET environment binding conventions:

| Database setting | Default / boundary |
|---|---|
| `Database__IsolatedSynthetic` | false; must explicitly be true for this bounded implementation |
| `Database__AllowUnencryptedIsolatedDatabase` | false; default requires `SSL Mode=VerifyFull` |
| `Database__CommandTimeoutSeconds` | 30; allowed 1–300 |
| `Database__ConnectionTimeoutSeconds` | 5; allowed 1–60 |
| `Database__MaximumPoolSize` | 10; allowed 1–100 |
| `Database__LeaseDurationSeconds` | 60; allowed 1–3600 |
| `Database__MaximumOutboxBatch` | 100; allowed 1–1000 |
| `Database__RuntimeRole` | existing restricted role, required by the migration command |

These database defaults are bounded implementation settings, not production SLOs or
publication-attempt policy. The existing A8 three-attempts/three-retries discrepancy is
explicitly deferred to the excluded publisher; neither value is selected or encoded here.

Run the separate `tools/OcrService.Database.Migrate/` executable with the migration role's
connection supplied privately through configuration. `AddOcrDatabaseOptions` validates
migration settings without registering any processing service. The migrator uses one
transaction and a database advisory lock, verifies the embedded SQL migration digest,
and grants only schema USAGE, table SELECT/INSERT and selected UPDATE columns to the
separate non-superuser runtime role. It does not create credentials, run on API startup,
perform destructive down migrations or access another service's database.

The test runner provisions independent temporary admin/migration/runtime credentials,
an internal PostgreSQL-only network, no published ports and its own labelled volume.
Plaintext is explicitly allowed only for that isolated test lane. The default rejects
plaintext/negotiable SSL settings. Real PostgreSQL TLS handshakes, credential rotation,
production secret custody and inherited-role privilege closure are NOT VERIFIED.
Provider error details and inner exceptions are not exposed; optional structured logging
emits only the storage-failure classification, never SQL parameters, event bodies or
connection strings. This is a Critical-review draft within the authorized synthetic scope.

Npgsql **10.0.3** is the only new direct NuGet package; its cached nuspec and official
[release notes](https://www.npgsql.org/doc/release-notes/10.0.html) confirm availability;
the official [Npgsql project](https://www.npgsql.org/) documents maintenance and the
PostgreSQL License. Internal use is compatible with the existing scope; no project license
or external redistribution approval is inferred. SQL migrations avoid an additional ORM.

### Focused verification and reproduction

Workspace-root entry point:

```sh
python3 ocr-service/tests/OcrService.Persistence.Integration.Tests/run-postgres.py --stage delivery
```

The runner requires Docker and the existing .NET SDK/NuGet cache. Missing infrastructure,
failed provisioning, missing TRX cases or skipped required cases fail the lane. It copies
ordinary service sources into a private `/tmp` checkout with no repository metadata;
all restores/builds disable source-control queries/SourceLink and use the local cache.
Secrets are passed only in private temporary files/child environments and removed afterward.

Recorded evidence is `/tmp/svc4-delivery-q3bj7g4u/`, a **temporary** local artifact,
not durable CI evidence. `commands.json` and `migration-commands.json` contain the exact
arguments, with no credentials. The integration command was:

```sh
dotnet test /tmp/svc4-delivery-q3bj7g4u/service/tests/OcrService.Persistence.Integration.Tests/OcrService.Persistence.Integration.Tests.csproj --no-restore --logger 'trx;LogFileName=persistence.trx' --results-directory /tmp/svc4-delivery-q3bj7g4u --verbosity minimal -p:EnableSourceControlManagerQueries=false -p:EnableSourceLink=false -p:NuGetAudit=false
```

- Final persistence suite: **41 passed, 0 failed, 0 skipped**. Covers concurrent admissions,
  request/event conflicts, concurrent completion/claims, generation separation, binding,
  failed outcomes, renewal, database-clock expiry, stale-owner fencing, atomic outcome/outbox,
  rollback on injected outbox failure, injected serialization/deadlock SQLSTATE classification, cancellation,
  unavailable DB, unknown commit connection loss, role denials, immutable terminal data,
  configuration/startup validation, migration integrity/idempotency and layer direction.
- Actual PostgreSQL restart followed by a **fresh test process**: **1 passed, 0 failed/skipped**
  (`--no-build --filter FullyQualifiedName~FreshProcessRecoveryTests`, `restart.trx`).
  Pending bytes, confirmed state and expired ownership survive restart; a terminal job
  cannot be claimed for re-execution. This is a graceful server restart, not power-loss proof.
- Separate migration executable succeeds with the migration role (exit 0), and rejects
  the runtime role (expected exit 1), before the suite. Fixture migrations also exercise
  the same embedded SQL and separate migration identity.
- PostgreSQL 18 image used by immutable local ID:
  `sha256:662db3da228c2ea2649b3ae04db4b4479e85fea5979f6a917a7f6d5cb1e7ec39`.
  Own containers/network/volume and temporary credentials were removed; pre-existing
  container IDs/start times/restart counts/running states matched the baseline.
- RED: `/tmp/svc4-red-l9e7hwha/`, **8 failed, 0 passed/skipped**, all due to the persistence
  stub after successful real DB connection. An earlier test analyzer error is setup failure,
  not RED evidence. First GREEN: 33 passed plus restart 1.
- Additional fault-test RED: `/tmp/svc4-commit-red-kket1sm1/`, **33 passed, 1 failed**:
  commit disconnection returned Unavailable instead of OutcomeUnknown. Corrected the
  committing-phase classification; subsequent 39- and final 41-case suites and restart pass.
- The disconnect test terminates its own backend from a deferred commit trigger and
  verifies conservative uncertainty plus rollback observation. A successful commit with
  a deliberately lost network confirmation, physical disk failure, HA/failover, real
  concurrent OCR processes and power-loss durability are NOT VERIFIED.
- Existing engine/host/catalog preservation: all 26 explicitly recorded file hashes match,
  including the 15 frozen contract/validator assets. No wire bytes or SVC-2 engine code changed.

### Files delivered and remaining gates

Paths below are relative to `ocr-service/`; they are an ordinary-file inventory, not Git status.

| Area | Exact paths |
|---|---|
| Application | `src/OcrService.Application/Configuration/DatabaseOptions.cs`; `src/OcrService.Application/Jobs/IJobStore.cs`; `src/OcrService.Application/Jobs/IOutbox.cs` |
| Infrastructure | `src/OcrService.Infrastructure/Persistence/PostgresDatabase.cs`; `PostgresJobStore.cs`; `PostgresOutbox.cs`; `PostgresMigrations.cs`; `PersistenceServices.cs`; `Migrations/001_jobs_outbox.sql` (all under that Persistence directory); `src/OcrService.Infrastructure/OcrService.Infrastructure.csproj` |
| Migration command | `tools/OcrService.Database.Migrate/Program.cs`; `tools/OcrService.Database.Migrate/OcrService.Database.Migrate.csproj` |
| Integration verification | `tests/OcrService.Persistence.Integration.Tests/OcrService.Persistence.Integration.Tests.csproj`; `TestDatabase.cs`; `JobStoreTests.cs`; `OutboxRecoveryTests.cs`; `PersistenceSecurityTests.cs`; `run-postgres.py` (all under that test directory) |
| Build | `Directory.Packages.props`; `OcrService.sln` |

**Pending:** Reinforced data-access review, designated Critical security review/verification,
coverage measurement/non-decrease, normal CI/staging/QA and full DoD. SVC-4 is not ACCEPTED;
G-A stays PARTIAL. No production registration, deployment, transport, canonical application,
legacy change or new engine behavior. The next service component is SVC-5 under its own
A2/A8/publication/security/G-A readiness gates; I3 remains separately gated. Do not advance.

### Affected service regressions and final checks

In the same independent service copy, `dotnet build OcrService.sln --no-restore -m:1
-nr:false -p:EnableSourceControlManagerQueries=false -p:EnableSourceLink=false
-p:NuGetAudit=false --verbosity minimal` passed with **0 warnings, 0 errors**.
The exact invoked argument arrays/working directory are retained in
`/tmp/svc4-delivery-q3bj7g4u/regression-commands.json`.

| Focused existing project | Passed | Failed / skipped |
|---|---|---|
| OcrService.Application.Tests | 46 | 0 / 0 |
| OcrService.Api.Tests (including startup) | 8 | 0 / 0 |
| OcrService.EventContract.Tests | 69 | 0 / 0 |

Commands ran from `/tmp/svc4-delivery-q3bj7g4u/service`:

```sh
dotnet test tests/OcrService.Application.Tests/OcrService.Application.Tests.csproj --no-build --no-restore -p:EnableSourceControlManagerQueries=false -p:EnableSourceLink=false -p:NuGetAudit=false --logger 'trx;LogFileName=application-regression-final.trx' --results-directory /tmp/svc4-delivery-q3bj7g4u --verbosity minimal
dotnet test tests/OcrService.Api.Tests/OcrService.Api.Tests.csproj --no-build --no-restore -p:EnableSourceControlManagerQueries=false -p:EnableSourceLink=false -p:NuGetAudit=false --logger 'trx;LogFileName=api-regression-final.trx' --results-directory /tmp/svc4-delivery-q3bj7g4u --verbosity minimal
dotnet test tests/OcrService.EventContract.Tests/OcrService.EventContract.Tests.csproj --no-build --no-restore -p:EnableSourceControlManagerQueries=false -p:EnableSourceLink=false -p:NuGetAudit=false --logger 'trx;LogFileName=eventcontract-regression-final.trx' --results-directory /tmp/svc4-delivery-q3bj7g4u --verbosity minimal
```

Sandboxed test attempts aborted before cases ran because VSTest's required local socket
was denied; approved retries passed. A sandboxed migration-tool restore also failed to
produce assets; the approved local-cache retry succeeded. These are environment failures,
not behavioral RED evidence. No legacy suite, real-engine image campaign or Python parity
campaign was repeated. Existing SVC-2/contract evidence is reused outside the focused checks.

Final runner syntax, Ruff lint/format and explicit whitespace checks passed. Runner-only
formatting, explicit subprocess status checks and minimum-case enforcement followed the
DB run; production/test C# and SQL bytes match the verified independent copy. Related
existing Markdown updates: root/service `status.md`, this overview, shared implementation
plan/decision register and verification index. No source comments beyond useful C# XML
contract documentation, no unrelated changes, no Git operations or repository metadata access.

## SVC-5 hosted worker and outcome publication (2026-11-04)

**PARTIAL increment: delivery mechanisms IMPLEMENTED and bounded integration VERIFIED;
operating-policy approval and formal acceptance remain open.** AI assistance: Codex.
The owner authorizes SVC-5-only implementation and a bounded G-A dependency exception.
G-A remains PARTIAL; SVC-4 is not ACCEPTED. [Owner record](../../specs/migration/ocr/risks-and-decisions.md#owner-authorization-bounded-svc-5-hosted-delivery-2026-11-04).

### Implemented processing and recovery

- Application owns `IEventStreams` and the synthetic processor seam; Infrastructure owns
  StackExchange.Redis, hosting and composition. The existing `TransportTestProcessor`
  implements that seam without changing its synthetic result behavior. No engine adapter,
  Python OCR runtime, monolith model or canonical writer is reachable from the worker.
- `ValkeyEventStreams` reuses the existing group/read/reclaim algorithm. It creates the
  configured group from `0-0`, scans one bounded `XAUTOCLAIM` page with a restartable cursor,
  then reads new entries. `XPENDING` supplies actual delivery counts. Entry fields must
  contain exactly one envelope. Calls are cancellable/bounded; no trim/delete command exists.
- `OcrRequestWorker` validates canonical synthetic v1 before admission. It uses SVC-4
  admission/dedup and database-clock token fencing, renews during processing, cancels on
  lost ownership, and commits the outcome/outbox before request ACK. Completed duplicates
  ACK without another processor call. DB/transport failures leave recoverable pending work;
  schema/profile/conflict failures quarantine metadata before ACK. Shutdown cancels incomplete
  processing and preserves the pending request and lease for later recovery.
- Poison delivery limits are configurable. Exhausted valid work is quarantined only after
  obtaining database ownership; its durable job is retained without an invented terminal
  result. Original stream entries are retained. Quarantine records contain source entry ID,
  safe event ID (or unknown), reason and delivery count, never the envelope. Lost quarantine
  confirmation leaves the request pending; repeated metadata entries are possible.
- `OcrOutboxPublisher` reads the existing SVC-4 outbox and publishes the exact stored body.
  It confirms only after successful XADD response. Unconfirmed publication retries use the
  same immutable event identity/body. A bounded publication invocation that exhausts its
  budget pauses the hosted publisher, retaining pending records for explicit recovery.
  DB uncertainty also pauses publication; it never schedules job re-execution.
- Multiple consumers/publishers may redeliver. Guarantees are at-least-once delivery and
  one immutable committed logical terminal outcome per job, not exactly-once execution.
  An expired owner may compute briefly before noticing loss, but its stale token cannot
  commit. Pure synthetic work can be reclaimed when no terminal record exists; these
  mechanisms are not approval for real OCR execution or canonical-effect replay.
- Backpressure bounds batch size, concurrent handlers and pending-outbox admission. The
  outbox cap is an admission threshold, not an atomic global quota across instances;
  already in-flight batches can exceed it by their bounded outstanding work.

### Default-off composition and remaining policy gates

The API calls `AddOcrMessaging(configuration)`. When `Broker:Enabled` is absent/false,
this adds no broker/database/worker dependency. No environment or deployed configuration
was changed. Explicit enablement requires `Broker:IsolatedSynthetic=true`, valid named
streams/group/consumer, TLS trust/name and password-file settings, plus validated database
and delivery settings. There is no result/processing endpoint and no Python bridge.

`Broker` settings: Endpoint, Username, PasswordFile, CertificateAuthorityFile, ServerName,
RequestStream, OutcomeStream, DeadLetterStream, RequestGroup, ConsumerName, BatchSize,
ReclaimAfterMilliseconds and OperationTimeoutMilliseconds. `Delivery` settings:
MaximumConcurrency, PollIntervalMilliseconds, LeaseRenewalMilliseconds,
MaximumPendingOutcomes, MaximumDeliveryCount, MaximumPublicationAttempts and
PublicationBackoffMilliseconds. Lease renewal must be less than half the configured DB
lease; the pending-outbox threshold cannot exceed the database batch bound.

**No operating approval is inferred from configuration or passing tests.** Publication
attempt count, delivery-count policy and publication backoff have no approved/default
values: their zero defaults reject enabled startup. The three-total-attempts versus
initial-plus-three-retries discrepancy remains unresolved. Test fixtures explicitly use
three total attempts per publication invocation, three deliveries and short backoffs as
synthetic test inputs, not an owner decision. Reinvoking publication/restarting a paused
publisher is explicit recovery with the same bytes; no durable lifetime-wide retry counter
is claimed. A2 durability/retention/topology and D11 deployment security/lifecycle still
require their bounded decisions before activation. Focused questions remain pending.

### Transport and security limits

TLS uses the same custom-root chain/name/date/serverAuth checks as the verified experiment,
with no validation bypass callback. Ephemeral test PKI uses NoCheck revocation because
there is no CRL/OCSP; this requires the isolated synthetic scope and is not production PKI.
Native role credentials come from files; disconnected commands use fail-fast backlog.
Connection attempts are bounded and can recover after initial failure. Permission rejection
is terminal to the operation; connection/timeouts remain unconfirmed/unavailable. Provider
exceptions are sanitized. Worker logs carry validated request/correlation IDs and safe
classifications, not event bodies or credentials. Liveness is not worker readiness: a paused
publisher requires operator attention; readiness/telemetry hardening remains SVC-6.

The test worker role is scoped to its private `svc5.requests.*`, `svc5.outcomes.*` and
`svc5.dead.*` namespaces, with negative publication tests. These are test namespace grants,
not an approved production ACL file or exact-stream deployment policy. Native grants cannot
constrain every XGROUP/NOACK/XADD argument; authenticated broker sessions do not authenticate
individual event origin. No JWT event fields/signatures/artifact grants are added.
Full D11/V-09, production secret/certificate lifecycle, revocation, HA and trust closure
remain NOT VERIFIED. The crash-test child receives runtime configuration only; inherited
migration/admin test configuration is removed. It still shares the test user's filesystem;
independent OS/container process isolation is not certified.

StackExchange.Redis 3.4.29 is the only new direct service dependency, matching the existing
verified transport component. Cached nuspec availability, official
[maintenance/releases](https://github.com/StackExchange/StackExchange.Redis/releases),
[configuration API](https://github.com/StackExchange/StackExchange.Redis/blob/main/docs/Configuration.md)
and [MIT license](https://github.com/StackExchange/StackExchange.Redis/blob/main/LICENSE)
were checked. No broker replacement, ORM or new wire schema was introduced.

### Focused verification evidence

Workspace-root command:

```sh
python3 ocr-service/tests/OcrService.Messaging.Integration.Tests/run-messaging.py --stage conformance --minimum 28
```

The lane provisions only its private TLS Valkey and PostgreSQL resources, with separate
migration/runtime DB roles and generated private credentials. Valkey has AOF/always fsync,
noeviction and no published ports. The runner reuses `run-postgres.py` with optional
project/minimum/prepare/restart selectors; its SVC-4 defaults remain unchanged. Missing
infrastructure, zero/missing cases or skips fail the lane. Ordinary sources are copied to
`/tmp`, with no metadata and all MSBuild source-control queries/SourceLink disabled.

Temporary evidence: `/tmp/svc4-conformance-35yq49eq/`; `commands.json` contains exact test and
restart arguments, `migration-commands.json` the migration command, and TRX/logs the results.
The directory prefix reflects the reused PostgreSQL harness, not a rerun of the SVC-4 suite.

| Lane | Passed | Failed / skipped |
|---|---|---|
| Messaging integration (`persistence.trx`, shared runner filename) | 28 | 0 / 0 |
| Fresh-process pre-restart outbox seed (`prepare-restart.trx`) | 1 | 0 / 0 |
| Fresh-process verification after actual PostgreSQL restart (`restart.trx`) | 1 | 0 / 0 |

Cases cover schema-integer decimal notation, real delivery, duplicate/conflicting requests, group reclaim, concurrent
consumers, active lease renewal, expired-owner cancellation/fencing, forced owned worker
process kill and recovery, graceful shutdown, DB failure/no ACK, outbox replay, publication
budget exhaustion/recovery, dropped ACK/publication confirmations, poison/profile rejection,
real delivery-count exhaustion, NOPERM, TLS hostname and wrong credential failures,
default-off registration and invalid-policy startup. The pending outbox is seeded in its
own process immediately before restart so other tests cannot consume the evidence first.

The lost-confirmation cases inject faults around real adapter calls; they are not a TCP
proxy or physical network partition. ACK loss is injected before sending ACK; publication
confirmation is dropped after real XADD. PostgreSQL is actually restarted; Valkey remains
running in this lane. No power-loss, broker restart, failover or physical disk test is
claimed here. Historical broker role/TLS/restart evidence remains separate.

- Behavioral RED: `/tmp/svc4-red-syxuuc4v/`, 4 failed, 0 passed/skipped on stubs after real
  dependency setup. Syntax and xUnit helper-visibility errors were setup failures, corrected.
- Intermediate run: 19 passed, 4 fixture connection failures with a 1-second setup timeout.
  Test-only connection timeout increased to 5 seconds without disabling TLS/authentication;
  subsequent runs pass. Partially initialized fixture cleanup was corrected.
- Final lane removes its own containers/networks/volumes/temporary secrets and confirms
  pre-existing container IDs/start times/restart counts/running state unchanged. Parent
  output is checked against generated broker secrets/private-key markers before printing;
  database runner scans its own generated secrets. This is a bounded scan, not global redaction proof.
- Valkey image: `valkey/valkey:9.1.2`, local ID
  `sha256:726dea3590a895d94203fe918b97ae2af8f609f04675590be0070cf64797ba88`, downloaded because
  absent from cache. PostgreSQL uses the existing pinned image from SVC-4.

### Files and review boundary

Paths are relative to `ocr-service/`; this is an ordinary-file inventory, not Git status.

| Area | Files |
|---|---|
| Application | `Configuration/BrokerOptions.cs`, `Configuration/DeliveryOptions.cs`, `Messaging/IEventStreams.cs` under `src/OcrService.Application/`; existing `TransportTestProcessor.cs` adds only its interface |
| Infrastructure | `Messaging/ValkeyEventStreams.cs`, `Messaging/ValkeyConnection.cs`, `Messaging/OcrRequestWorker.cs`, `Messaging/OcrOutboxPublisher.cs`, `Messaging/MessagingServices.cs` under `src/OcrService.Infrastructure/`; Infrastructure csproj adds the client |
| Host/build | `src/OcrService.Api/Program.cs` conditional composition; `Directory.Packages.props`; `OcrService.sln` |
| Messaging tests | `tests/OcrService.Messaging.Integration.Tests/`: csproj, `MessagingEnvironment.cs`, `DeliveryTests.cs`, `FaultStreams.cs`, `WorkerLifecycleTests.cs`, `BrokerAccessTests.cs`, `run-messaging.py` |
| Shared test runner | `tests/OcrService.Persistence.Integration.Tests/run-postgres.py` optional bounded project/minimum/preparation/restart selectors; default SVC-4 lane preserved |
| Crash-test helper | `tools/testing/OcrService.Messaging.TestHost/Program.cs`, `tools/testing/OcrService.Messaging.TestHost/OcrService.Messaging.TestHost.csproj`; synthetic interruption probe only |

No SVC-4 persistence/schema/port, frozen contract, OCR engine, legacy source, deployed
configuration or Git metadata change. API changes are only the default-off composition.
Coverage, normal CI/staging/QA, formal Reinforced/Critical review and policy-dependent
activation remain open. Stop for review. I3 and synthetic I5 are the remaining G-B
integration dependencies under their own approvals; SVC-6/I4 follow G-B acceptance.

### Final SVC-5 build and compatibility checks

From `/tmp/svc4-conformance-35yq49eq/service`:

```sh
dotnet build OcrService.sln --no-restore -m:1 -nr:false -p:EnableSourceControlManagerQueries=false -p:EnableSourceLink=false -p:NuGetAudit=false --verbosity minimal
dotnet test tests/OcrService.Api.Tests/OcrService.Api.Tests.csproj --no-build --no-restore -p:EnableSourceControlManagerQueries=false -p:EnableSourceLink=false -p:NuGetAudit=false --logger 'trx;LogFileName=api-svc5.trx' --results-directory /tmp/svc4-conformance-35yq49eq --verbosity minimal
```

Build: **0 warnings, 0 errors**. API/startup: **8 passed, 0 failed/skipped**.
`svc5-regression-commands.json` retains exact arguments and working directory.
Thirty recorded non-host preservation hashes match, including SVC-4 persistence/ports,
engine code and frozen assets. The API composition edit is the expected remaining host
hash change. All 15 vendored schema/validator assets also match their authoritative files.
All final C#/project/solution bytes match the verified isolated copy. Ruff lint/format,
explicit whitespace and new local documentation links/anchors pass. `svc5-file-inventory.json`
lists all 23 implementation/build/test paths. Six existing Markdown records updated:
root/service status, this overview, shared decision register/implementation plan and
verification index. No Git operations or metadata access; no legacy, engine, full SVC-4
or full contract test campaign rerun. No acceptance inferred from these checks.

### Schema-integer conformance correction

A final focused regression showed that valid `deadline_seconds: 10.0` passed the canonical
schema but failed the new worker's integer-literal-only `GetInt32` call. RED evidence:
`/tmp/svc4-integer-red-kk5fnwm2/`, 27 passed, 1 failed, 0 skipped (`FormatException`).
The worker now reads the already schema-validated integer through decimal conversion;
no schema, digest or deadline policy changes. Final conformance lane:
`/tmp/svc4-conformance-35yq49eq/`, **28 passed**, seed **1 passed**, fresh-process restart
**1 passed**, all zero failed/skipped. The earlier 27-case snapshots remain historical.

## SVC-6 protected diagnostics and readiness (2026-11-05)

**Status: IMPLEMENTED / locally VERIFIED; security code is a DRAFT pending the owner's
Critical review. Not accepted, not activated.** AI assistance: Claude Code. Authority:
[owner decisions A9/F24 and Critical draft request](../../specs/migration/ocr/risks-and-decisions.md#owner-decisions-a9f24-and-svc-6-critical-draft-request-2026-11-05)
on top of [Card SVC-6](../../specs/migration/ocr/implementation-plan.md#card-svc-6). Prerequisite
G-B is implemented and locally verified (not formally accepted); the owner authorized
continuing development.

### Delivered behavior

- `GET /ocr/jobs/{requestId:guid}` (contract diagnostic surface): standard ASP.NET JwtBearer,
  exactly one audience `ocr-service`, exact case-sensitive scope token `ocr.status.read`,
  issuer = configured authority, RS256 only, signed tokens and `exp` required, configurable
  clock skew, no error details, token not saved, inbound claims not remapped. Returns only
  `request_id`, `attempt_generation`, `state` (`pending`/`processing`/`completed`/`failed`),
  `correlation_id`, `failure_category`, `failure_code` (catalog-safe values) and timestamps.
  Never text, artifact references, options, manifests or authority to apply. 404 for unknown
  request; 503 without detail on storage unavailability; 500 without detail on a stored body
  that fails catalog validation or identity binding. Highest attempt generation is reported.
- Default **off** (`Diagnostics:Enabled=false`): nothing is registered or mapped. When on,
  a fallback policy requires authentication for every endpoint not marked anonymous.
  Rollback = disable the flag (unmaps the route); authentication is never weakened.
- `/health` is now explicitly liveness only (no dependency probes, unchanged response);
  new anonymous `/health/ready` runs only registered dependency probes: PostgreSQL `SELECT 1`
  with the runtime role and broker connection state (no stream command, so no new grant).
  Both return status text only.
- Correlation: each served status logs request ID, generation, correlation ID, state and the
  `azp` client; no token, text or connection detail is logged.
- `ocr.admin` remains reserved: no admin policy or operator endpoint (A9 decision).

### Configuration (no defaults for timings; enabling without them fails startup)

`Diagnostics:Enabled`; `Authentication:Authority` (absolute https, no userinfo/query/fragment),
`Audience` and `StatusScope` (single RFC 6749 token each; appsettings carries the A9 literals),
`ClockSkewSeconds` 0–300, `MetadataTimeoutSeconds` 1–30, `RefreshIntervalSeconds` 1–3600
(unknown-kid refresh floor), `AutomaticRefreshIntervalSeconds` 300–86400. Diagnostics reuse the
existing `ConnectionStrings:OcrDb`/`Database:*` validation. `AllowInsecureIsolatedAuthority`
permits plain-HTTP metadata **only for the disposable Keycloak lane**; it must never be set in
deployment configuration (Critical review item). No secrets are needed for validation.

### Files

- New: `src/OcrService.Application/Jobs/JobStatus.cs` (projection, `IJobStatusReader`, `JobStatusQuery`);
  `src/OcrService.Infrastructure/Persistence/PostgresJobStatusReader.cs` (read-only, no lock/transaction);
  `src/OcrService.Infrastructure/Diagnostics/ReadinessChecks.cs`;
  `src/OcrService.Api/{DiagnosticsAuthenticationOptions,DiagnosticEndpoints}.cs`;
  tests `OcrService.Application.Tests/JobStatusQueryTests.cs`, `OcrService.Api.Tests/{DiagnosticsTests,FakeIdentityProvider}.cs`,
  `OcrService.Persistence.Integration.Tests/JobStatusReaderTests.cs`, new project
  `tests/OcrService.Security.Integration.Tests/` (csproj, `DiagnosticAccessTests.cs`, `realms/*.json`, `run-keycloak.py`).
- Modified (additive): `Program.cs` (flagged composition, liveness/readiness split),
  `appsettings.json` (`Diagnostics`, A9 literals), `OcrService.Api.csproj` + `Directory.Packages.props`
  (`Microsoft.AspNetCore.Authentication.JwtBearer` 10.0.10, MIT, Microsoft; same version as the F052 PoC),
  `PostgresDatabase.PingAsync`, `PersistenceServices`/`MessagingServices` registrations.
- Deviations from the card's expected file list: readiness checks live in Infrastructure (they need
  infrastructure types; API only composes); `OcrTelemetry.cs` not created because the exporter/stack
  is an open deferred decision. The security project is **not** added to `OcrService.sln`, so the
  existing solution-wide CI test job does not require Keycloak; CI configuration is unchanged.

### Verification (local, 2026-11-05)

| Lane | Result |
|---|---|
| RED | Application tests failed to compile on missing status types (recorded before implementation) |
| Application.Tests | **62 passed**, 0 failed/skipped (7 new) |
| Api.Tests (Debug twice; Release `-warnaserror` once) | **44 passed**, 0 failed/skipped (8 existing + 36 new) |
| Persistence integration, disposable PostgreSQL 18 (`run-postgres.py --stage svc6 --minimum 46`) | **46 passed** + restart recovery **1 passed**; evidence `/tmp/svc4-svc6-fsy0a13y` |
| Security integration, disposable Keycloak 26.8.1 (`run-keycloak.py --minimum 5`) | **5 passed** in two consecutive sequential runs; evidence `/tmp/svc6-keycloak-ys6u4ig8`, `/tmp/svc6-keycloak-3lld6xyg` |
| Messaging regression (`run-messaging.py --stage svc6-regression`) | **28 passed** + restart **1 passed**; evidence `/tmp/svc4-svc6-regression-rtx5cmg3` |
| EventContract / Architecture | **854** / **2 passed** |
| Builds | Solution and security project Release `-warnaserror`: 0 warnings/errors; SyntheticHost, Messaging.TestHost, Database.Migrate 0/0 |

Covered: 200 for separate ACL and operator clients; 401 for missing/malformed/unsigned (`alg:none`)/
wrong audience/`ocr-service-diagnostics` alias/wrong issuer/foreign realm/expired (synthetic and real
short-lived token)/not-yet-valid/foreign key/tampered signature/tampered claims; 403 for no scope,
`ocr.admin` only, prefix/superset and case variants. **Every rejection: handler not executed, empty
body, no `error_description`.** Cached keys keep validating during metadata outage; cold metadata
outage fails closed; unknown key during outage rejected; real Keycloak key rotation and synthetic
rotation; readiness unhealthy with an unreachable database (no detail), healthy with the real runtime
role; reader does not change job revision.

Observed library semantics (documented, not changed): after a signing-key rotation the request carrying
the new `kid` fails closed and requests a refresh; refreshed keys can arrive a little later under load,
so new-kid tokens may be rejected for a short bounded window. Old-key tokens keep working while the IdP
still publishes the old key. An intermediate parallel run under heavy CPU contention failed two
timing assumptions (3 s token lifespan; immediate post-refresh success); the tests were corrected to
measure expiry from the token's own `exp` after warm metadata and to allow a bounded refresh window.
No security assertion was weakened: each rejected request must still skip the handler.

### Not verified / remaining gates

Owner **Critical review** of the draft (including `AllowInsecureIsolatedAuthority`, fallback policy,
logging fields); production realm/client provisioning, TLS metadata trust and secret handling; broker
readiness probe against a live broker (compiled, registered and regression-safe, but not asserted);
real IdP outage (simulated in Api.Tests only); rate limiting; metrics/traces export (stack undecided);
CI execution; coverage measurement; formal SVC-6/G-B acceptance. JWT diagnostics establish no event-
origin, broker, artifact or document authority (D11/G3 remain open). No legacy file changed.

## I4 artifact adapter (2026-11-05)

Service side of [I4](../../specs/migration/ocr/implementation-plan.md#i4--artifacts-options-and-local-outputs)
under the [owner D07 decision](../../specs/migration/ocr/risks-and-decisions.md#owner-decisions-d07-artifact-storage-and-i4-lease-scope-2026-11-05)
(shared infrastructure-local volume, minimal holds). `IArtifactStore` (Application) lets the service
read ACL-staged input under a `service_processing` hold and write immutable `working_archive`/`text`
outputs under a `service_producer` hold; it cannot create namespaces, change ACL holds or
dispositions, or delete. `FileSystemArtifactStore` (Infrastructure) verifies every descriptor and
byte stream with the vendored `G5Contracts.VerifyArtifact`, maps storage IO faults to retryable
`ARTIFACT_STORAGE_UNAVAILABLE` and integrity failures to non-retryable contract codes. Registration
is opt-in (`Artifacts:Enabled`, `Artifacts:Root`, `ValidateOnStart`) with an up/down `artifacts`
readiness probe. Correction of F7: the service reads only the staged processing input, never the
original file. Full evidence and open items:
[i4-artifacts.md](../../paperless-ngx/specs/ocr-migration-design/verification/i4-artifacts.md).

## I4 second pass and startup validation (2026-11-05)

`FileSystemArtifactStore` now refuses to create a request namespace (the ACL owns it) and creates
its role directories 0770 so the ACL sweeper's shared group can delete outputs; verified with the
service as a distinct uid (all writes to staged input, ACL holds and control markers denied). Known
file-permission limits (writer can delete its own output; group can read all inputs) are recorded
for the D11/G2 gateway decision. `Program.cs` runs the registered `ValidateOnStart` validators
before `app.Run()`, so invalid configuration fails before host start/disposal; this removed a
test-host race that intermittently surfaced `ObjectDisposedException` in invalid-settings tests.
Evidence: [i4-artifacts.md second pass](../../paperless-ngx/specs/ocr-migration-design/verification/i4-artifacts.md#second-pass-i3-coupling-grants-flaky-test-g3d11-inventory-2026-11-05).

## G3 event trust draft (2026-11-05)

`OcrService.Infrastructure.Trust` implements the G3 detached-signature binding (ES256, pinned
registry, owner-only signing key) with the same rules and codes as the ACL's
`documents/ocr_event_trust.py`; cross-language parity 15/15. It is a Critical-level draft: not
registered in DI, not used by `OcrRequestWorker` or `OcrOutboxPublisher`, and not reviewed.
Evidence: [g3-event-trust.md](../../paperless-ngx/specs/ocr-migration-design/verification/g3-event-trust.md).

## Official IAM runtime verification (2026-11-05)

AI assistance: Codex. Authority: the owner's request to implement and verify eligible
official Django → C# PaperlessAcl → OCR Service integration, under the accepted scoped
[C# directive](../../specs/ADRs/adr-ocr-csharp-acl-owner-directive.md). No unspecified IAM,
dispatch, storage or application policy is accepted by this verification.

### Implemented corrections and tests

- `iam/compose.yaml`: correct the import mount target to
  `/opt/keycloak/data/import/ocr-svc6-realm.json`; the source realm remains unchanged.
  Keycloak rejected the previous target with a realm/filename mismatch at startup.
- The same Compose file uses `start` instead of `start-dev`, preserving existing
  TLS/hostname/database/client settings and loopback publication. Runtime logs and a
  direct TCP regression proved that development startup opened internal port 8080
  despite `KC_HTTP_ENABLED=false`. This corrects the existing TLS-only intent; it does
  not activate a production environment or select new permission policy.
- New `tests/OcrService.Security.Integration.Tests/OfficialIamAccessTests.cs` and
  `run-official-iam.py` exercise the actual official Compose/realm files, separate
  synthetic credentials, real TLS discovery/JWKS/token issuance, unchanged ASP.NET Core
  JWT middleware and its exact diagnostic authorization. Six cases cover both clients,
  missing/malformed/tampered/unscoped/expired tokens, arbitrary identity headers,
  non-interchangeable client secrets and refusal of the internal HTTP listener.
- Existing `run-keycloak.py` selects `DiagnosticAccessTests` explicitly so the original
  five-case HTTP fixture lane and the official TLS lane run independently, without skips.
  No new package, resource policy, client scope, user provisioning or product endpoint.

The official lane uses an available host loopback port and a uniquely named project,
one-day synthetic certificate (SAN `keycloak`) and private temporary credentials. No real
environment file, TLS key, password or user identity is read/changed. Public test CA trust
is process-local through `SSL_CERT_FILE`; normal HTTPS/signature/issuer/audience/lifetime
validation remains enabled, with no validation callback or insecure-authority bypass.
The Compose IAM database is not borrowed by OCR. Temporary IAM state is removed afterward.

### Actual results and evidence

| Check | Executed result / evidence |
|---|---|
| C# G5 preparation + existing mapping/contracts | **38 passed**, 0 failed/skipped; includes the previously reported 26 preparation cases. `/tmp/ocr-official-verification-sb9m74p1/acl-g5-verified.trx` |
| Existing engine integration with freshly built product/test assemblies | **38 passed**, 0 failed/skipped; real recognition/blank and bounded failure/admission/process cases. `/tmp/ocr-official-verification-sb9m74p1/engine-results/engine.trx` |
| Existing Keycloak/JWT lane after separate test selection | **5 passed**, 0 failed/skipped; rotation, wrong audience/issuer, signature, scope and expiry. `/tmp/svc6-keycloak-1onf3w2i/security.trx` |
| First official TLS/JWT run after import-name correction | **5 passed**, 0 failed/skipped; `/tmp/official-iam-ur4nur8_/official-iam.trx`. Superseded for HTTP-listener assurance by the regression below. |
| Direct internal-HTTP regression RED | **6 discovered, 5 passed, 1 expected failure**, 0 skipped: connection to port 8080 succeeded. `/tmp/official-iam-n82qtthy/official-iam.trx` |
| Final official TLS/JWT secure-startup lane | **6 passed**, 0 failed/skipped; `/tmp/official-iam-uo7o58pd/official-iam.trx`. Trusted discovery/token issuance/JWT authorization and internal HTTP refusal verified. |
| Builds/lint | C# ACL tests, service engine integration and security project compiled with warnings as errors; 0 warnings/errors. New runner Ruff lint/format and Python compilation passed. |
| Protection | 17 selected original legacy source/canonical JSON hashes unchanged; `/tmp/ocr-official-verification-sb9m74p1/{protected,protection-check}.json`. No Git or repository-metadata access. |

The engine container had no network, a read-only root, dropped capabilities, no privilege
escalation, private writable `/tmp`, `--init`, and default UID 1654. It used cached image
`sd6-svc2:20261104` for the pinned OCR tools, with freshly built source assemblies mounted
as `/tests`. Synthetic recognition produced `SD6 OCR COMPATIBILITY`, `Synthetic test
document.` and `Invoice 12345.` plus a valid searchable working PDF of 34,058 bytes;
the test verified extracted archive text. See `engine-results/ocr/recognition.pdf.service.json`
for input/output hashes. This is an independent-engine test, not I6 equivalence or I5 delivery.

Setup/failed attempts are retained: `/tmp/official-iam-t3eu3brx/iam.log` contains the
initial import-name startup failure (no tests executed). The first sandboxed ACL VSTest
run aborted before discovery with socket permission denied (`acl-g5.trx`); the authorized
unchanged test execution passed as `acl-g5-verified.trx`. Neither is hidden or counted as
a behavior pass. New listener regression RED preceded the secure-startup correction;
other tests verify already implemented behavior, without manufactured RED failures.
All paths are local temporary evidence, not remote CI artifacts.

Final selected suites total **87 passed / 0 failed / 0 skipped** (38 + 38 + 5 + 6),
excluding superseded/intermediate runs. The final runner returned 0; its
`cleanup-checks.json` confirms successful owned-project/volume cleanup, unchanged
pre-existing containers and removal of temporary private files. The official realm and
TLS/JWT integration are **locally VERIFIED in this disposable scope**, not ACCEPTED or
deployed production IAM. Critical review, durable deployment provisioning/custody, CI/QA
and the full document-processing path remain open.

### Commands and scope limits

Working directory: workspace root. The runners use isolated ordinary-file source copies,
offline cached restore, and `EnableSourceControlManagerQueries=false`,
`EnableSourceLink=false`, `NuGetAudit=false`. The official runner uses serial build/restore
and records build/startup/test/cleanup logs without private values.

```bash
python3 ocr-service/tests/OcrService.Security.Integration.Tests/run-keycloak.py --minimum 5
python3 ocr-service/tests/OcrService.Security.Integration.Tests/run-official-iam.py
dotnet test /tmp/ocr-official-verification-sb9m74p1/copy/paperless-ngx/PaperlessAcl/tests/PaperlessAcl.Tests/PaperlessAcl.Tests.csproj \
  --no-build --no-restore \
  --filter 'FullyQualifiedName~G5RequestPreparationTests|FullyQualifiedName~MappingTests|FullyQualifiedName~ContractTests' \
  --logger 'trx;LogFileName=acl-g5-verified.trx' --results-directory /tmp/ocr-official-verification-sb9m74p1 \
  -m:1 -nr:false -p:EnableSourceControlManagerQueries=false -p:EnableSourceLink=false -p:NuGetAudit=false
docker run --rm --init --network none --read-only --cap-drop ALL --security-opt no-new-privileges \
  --tmpfs /tmp:rw,exec,mode=1777 \
  --mount type=bind,src=/tmp/ocr-official-verification-sb9m74p1/service/tests/OcrService.Engine.Integration.Tests/bin/Debug/net10.0,dst=/tests,readonly \
  --mount type=bind,src=/home/university/.dotnet/sdk,dst=/sdk,readonly \
  --mount type=bind,src=/tmp/ocr-official-verification-sb9m74p1/engine-results,dst=/results \
  --env SVC2_EVIDENCE_DIRECTORY=/results/ocr --entrypoint /usr/share/dotnet/dotnet \
  sd6-svc2:20261104 /sdk/10.0.402/vstest.console.dll /tests/OcrService.Engine.Integration.Tests.dll \
  '/Logger:trx;LogFileName=engine.trx' /ResultsDirectory:/results
```

The API security fixture uses the existing synthetic startup-engine fixture and an empty
status-reader spy; 404 establishes authorized access to an absent test job. It is not a
live OCR-job lookup or full API deployment. No Django request, C# transport dispatch,
durable G5 receipt, downstream canonical application or rollback-under-load was executed.
The existing three Paperless containers were preserved; no production activation or
feature-flag change. Original legacy business source, executable contracts, engine,
worker/store/replay and runtime middleware are unchanged.

**Full authenticated OCR E2E: BLOCKED.** Remaining gates are D11's literal inbound ACL
resource/client/processing policy and per-entry dispatch authority; the approved G5
adapter/receipt coordination contract under the C# boundary; D07/D11 shared-volume
isolation/delete disposition; applicable Critical/Reinforced review; and D13/I6 followed
by F052/G1/D06/D10/I7 application/writer/recovery decisions. User provisioning/interactive
login/token exchange remain unapproved parts of US-007; none was implemented. The
diagnostic audience/scope is not used for processing. Current worker/store/replay retain
their synthetic-only guards and do not invoke the independent real engine.

Next: owner resolves the [concrete continuation choices](../../paperless-ngx/specs/ocr-migration-design/verification/i5-csharp-preparation.md#continuation-decisions-2026-11-05-codex-proposed-choices-only)
and reviews these bounded IAM corrections. Then implement the default-off C# I5
transport/receipt slice and reviewed service G5 admission/engine/artifact/outcome wiring;
I5 remains receipt-only until separately approved I7 continuation/application.

## I5 G5 processing preparation (2026-11-05)

AI assistance: Codex. Authority: owner's first real E2E I5 implementation request,
limited to independent work that does not select unresolved security/consistency policy.
**IMPLEMENTED / locally VERIFIED component; runtime I5 and full E2E BLOCKED.**

`src/OcrService.Application/Jobs/G5JobProcessor.cs` connects the frozen G5 v2 request,
existing `IArtifactStore` and existing `IOcrProcessor`. It validates schema/profile/engine/
options/input binding before OCR, maps the resolved options without legacy defaults,
checks bytes against descriptors, and prepares a canonical correlated completion or an
existing A4 engine failure. Required working PDF and strict UTF-8 text use the already
approved artifact representations, including empty/large text. No new wire contract,
profile, dependency, engine implementation or failure vocabulary was introduced.

The caller supplies outcome identity and existing processing/producer hold identities.
The component never acquires/releases holds, publishes, commits, acknowledges or retries
work. Both holds remain live after success/failure until the future durable caller
records its terminal disposition. Cancellation propagates; the request's bounded
per-invocation deadline covers artifact IO and engine execution. Storage/contract and
unexpected faults propagate for caller disposition; they are not silently made success
or mapped to a newly invented durable recovery policy. Durable lifetime deadlines,
restart/reexecution and orphan-output disposition remain runtime integration work.

No DI registration, worker/store/outbox/replay guard, HTTP endpoint, IAM policy, broker,
database, runtime configuration or legacy hook changed. The processor is invoked only
by tests. Its contract validation is not authenticated admission or application authority.
The [owner authentication clarification](../../specs/ADRs/adr-ocr-csharp-acl-owner-directive.md#owner-clarification-preserve-django-authentication-2026-11-05)
retains Django login/users/sessions/permissions and requires no user provisioning.
Existing diagnostics JWT, native broker TLS/roles and G3 signatures remain separate;
no user access token is stored or put into an event. IAM tests were not repeated here.

| Verification | Final result |
|---|---|
| New processor TDD | Scaffold RED: 31 failed for missing implementation; GREEN: 33 passed; final expanded processor cases: 34 passed |
| Affected Application regression, including those 34 | 96 passed / 0 failed / 0 skipped |
| Existing canonical contracts, trust and I4 artifacts | 885 passed / 0 failed / 0 skipped |
| New actual engine + filesystem + G5 integration | 4 passed / 0 failed / 0 skipped |
| Existing inner-layer dependency checks | 2 passed / 0 failed / 0 skipped |
| New processor coverage, including async body | 100% line / 100% branch, existing Microsoft test SDK collector |
| Builds/analyzers, warnings as errors | 0 warnings / 0 errors |
| Selected protected ordinary-file SHA-256 checks | 21/21 unchanged |

Final distinct selected cases total **987**; intermediate/coverage reruns are not added.
Real recognition returned `SD6 OCR COMPATIBILITY`, `Synthetic test document.` and
`Invoice 12345.` with a **34,059-byte** searchable PDF. Blank success returned `""`
with a **3,033-byte** PDF. Tests verify G5 outcome binding, output hashes/lengths/types,
0440 output modes, PDF text extraction, retained holds, physical profile rejection and
missing-hold refusal. The existing engine still checks the synthetic allowlist and PDF
eligibility; no echo/mock is used as real-engine evidence. Unit tests use recording ports.

Evidence: `/tmp/i5-g5-processor-j5v0e83j/`, ordinary service-only source copy `service/`.
Final files: `final/application-final.trx`, `contracts.trx`, `architecture.trx`,
`engine-results/g5-processing-verified.trx`, `engine-results/ocr/*.service.json`,
`final/*/*.cobertura.xml`, `protected.json`. These are local scratch evidence, not CI.
The initial sandbox VSTest socket abort is `red.trx`; authorized unchanged execution
produced `red-verified.trx`. An intermediate build failed on misplaced using directives,
then was corrected. Initial integration `engine-results/g5-processing.trx` has four
fixture-setup failures: the temporary-copy helper omitted `Fixtures/generate.py`.
Copying that existing ordinary fixture fixed setup; no assertion was weakened.

Commands, from the temporary service directory (offline package cache only):

```bash
i5_msbuild_flags=(-m:1 -nr:false -p:EnableSourceControlManagerQueries=false -p:EnableSourceLink=false -p:NuGetAudit=false)
dotnet restore tests/OcrService.Application.Tests/OcrService.Application.Tests.csproj --source /home/university/.nuget/packages --disable-parallel "${i5_msbuild_flags[@]}"
dotnet test tests/OcrService.Application.Tests/OcrService.Application.Tests.csproj --no-restore --collect 'Code Coverage;Format=Cobertura' --logger 'trx;LogFileName=application-final.trx' --results-directory /tmp/i5-g5-processor-j5v0e83j/final -warnaserror "${i5_msbuild_flags[@]}"
dotnet restore tests/OcrService.Engine.Integration.Tests/OcrService.Engine.Integration.Tests.csproj --source /home/university/.nuget/packages --disable-parallel "${i5_msbuild_flags[@]}"
dotnet build tests/OcrService.Engine.Integration.Tests/OcrService.Engine.Integration.Tests.csproj --no-restore -warnaserror "${i5_msbuild_flags[@]}"
dotnet restore tests/OcrService.EventContract.Tests/OcrService.EventContract.Tests.csproj --source /home/university/.nuget/packages --disable-parallel "${i5_msbuild_flags[@]}"
dotnet build tests/OcrService.EventContract.Tests/OcrService.EventContract.Tests.csproj --no-restore -warnaserror "${i5_msbuild_flags[@]}"
dotnet test tests/OcrService.EventContract.Tests/OcrService.EventContract.Tests.csproj --no-build --no-restore --logger 'trx;LogFileName=contracts.trx' --results-directory /tmp/i5-g5-processor-j5v0e83j "${i5_msbuild_flags[@]}"
dotnet restore tests/OcrService.Architecture.Tests/OcrService.Architecture.Tests.csproj --source /home/university/.nuget/packages --disable-parallel "${i5_msbuild_flags[@]}"
dotnet build tests/OcrService.Architecture.Tests/OcrService.Architecture.Tests.csproj --no-restore -warnaserror "${i5_msbuild_flags[@]}"
dotnet test tests/OcrService.Architecture.Tests/OcrService.Architecture.Tests.csproj --no-build --no-restore --logger 'trx;LogFileName=architecture.trx' --results-directory /tmp/i5-g5-processor-j5v0e83j "${i5_msbuild_flags[@]}"
```

Real integration command, workspace-root working directory, existing image
`sd6-svc2:20261104` (`sha256:abe1d028a8aae97755020237035fd5002d47331ebfc48f9c0db064ed90069471`):

```bash
docker run --rm --init --network none --read-only --cap-drop ALL --security-opt no-new-privileges --tmpfs /tmp:rw,exec,mode=1777 \
  --mount type=bind,src=/tmp/i5-g5-processor-j5v0e83j/service/tests/OcrService.Engine.Integration.Tests/bin/Debug/net10.0,dst=/tests,readonly \
  --mount type=bind,src=/home/university/.dotnet/sdk,dst=/sdk,readonly \
  --mount type=bind,src=/tmp/i5-g5-processor-j5v0e83j/engine-results,dst=/results \
  --env SVC2_EVIDENCE_DIRECTORY=/results/ocr --entrypoint /usr/share/dotnet/dotnet sd6-svc2:20261104 \
  /sdk/10.0.402/vstest.console.dll /tests/OcrService.Engine.Integration.Tests.dll \
  '/TestCaseFilter:FullyQualifiedName~G5JobProcessingTests' '/Logger:trx;LogFileName=g5-processing-verified.trx' /ResultsDirectory:/results
```

New tests: `tests/OcrService.Application.Tests/G5JobProcessorTests.cs` and
`tests/OcrService.Engine.Integration.Tests/G5JobProcessingTests.cs`. Existing engine,
fixtures, tests, canonical catalog and legacy business source were preserved. No Git
or repository metadata access, secrets, cloud OCR or existing-container lifecycle action.
Engineering checklist: English; existing ports/DI-ready constructor; no new configuration
or speculative interface; no refactoring; bounded source/tests only; useful XML boundary
documentation only; focused TDD/integration/analyzers/coverage passed. Full acceptance,
Critical/Reinforced review, CI/QA, runtime rollback and durable recovery remain pending.

**First blocked transition: Django → C# ACL**, before authenticated durable admission.
The old caller has no bearer/G5 identity handoff (`paperless-ngx/src/paperless/parsers/acl.py:167–180`);
the prototype maps unauthenticated processing (`PaperlessAcl.Service/Endpoints/OcrEndpoints.cs:17`
and its `Program.cs`), and the accepted directive forbids inferring a connector policy.
After that, G5 durable dispatch/admission/outbox/replay/receipt and I7 application remain
unwired. The synthetic mechanisms were not upgraded or bypassed. No canonical write,
exactly-once guarantee, process-restart guarantee, authenticated processing round trip or
legacy runtime rollback is claimed. **Full E2E: BLOCKED / NOT VERIFIED.**

Next smallest increment: resolve the [bounded continuation choices](../../paperless-ngx/specs/ocr-migration-design/verification/i5-csharp-preparation.md#current-owner-clarification-and-independent-service-progress-2026-11-05),
then implement default-off authenticated C# G5 handoff and durable receipt-only runtime
wiring using this component. Django result application still requires the I7 policies,
exact writer hooks and recovery evidence; owner clarification alone does not select them.

## I5 durable adapters and resumed execution lifecycle (2026-11-05)

AI assistance: Codex. Authority: [receipt-only I5 owner approval](../../specs/migration/ocr/risks-and-decisions.md#owner-authorization-real-i5-receipt-only-implementation-2026-11-05).
**IMPLEMENTED / component verification only; full I5 E2E BLOCKED.** This section saves
work interrupted before status reporting and the subsequent resumed implementation.

### Recovered implementation and evidence

Existing files at resumption:

- `Application/Jobs/JobEventContracts.cs`: explicit synthetic/G5 durable-event validators;
  pinned G5 binding, canonical fingerprints, size/channel checks. No admission authority.
- `Infrastructure/Persistence/PostgresJobStore.cs`: existing transactions/leases/outbox
  reused through the explicit validator. The original constructor remains synthetic-only.
- `Application/Messaging/StoredOutcomeReplay.cs` and
  `Infrastructure/Messaging/OcrOutboxPublisher.cs`: optional explicit G5 validation,
  immutable stored-byte replay and event/job metadata checks. Default callers remain
  synthetic-only. No new storage schema, dependency, event contract or host registration.
- Tests: `Application.Tests/JobEventContractsTests.cs`,
  `Persistence.Integration.Tests/G5JobStoreTests.cs`,
  `EventContract.Tests/CanonicalCatalogTests.G5Delivery.cs`.

The recovered files/TRX were inspected rather than assuming the previous report:

| Recorded lane | Evidence inspected at resume | Result |
|---|---|---|
| Application | `/tmp/i5-g5-durable-aif6v6xo/final/application-final.trx` | 110 passed / 0 failed/skipped |
| Contracts/artifacts/G5 delivery | same root, `contracts.trx` | 894 passed / 0 failed/skipped |
| PostgreSQL | `/tmp/svc4-i5-g5-durable-verified-7fuphax5/persistence.trx` | 57 passed, including 11 G5 cases |
| Fresh-process DB restart | same root, `restart.trx` | 2 passed / 0 failed/skipped |
| Architecture | durable root, `architecture.trx` | 2 passed / 0 failed/skipped |
| Validator coverage | durable root, `final/*/*.cobertura.xml` | both event validators: 100% line/branch |

PostgreSQL covers admission/terminal deduplication, conflicting identities, atomic terminal
and outbox, failure outcomes, concurrent claims, expired-lease fencing and fresh-process
recovery. It does not establish G5 engine execution through a live worker/connector.
All 32 saved protected-file hashes still matched on resumption. Canonical catalogs,
original legacy business source, worker composition, engine and official realm are retained.
Earlier setup evidence remains separate: one nullable test assertion was corrected; the
first PostgreSQL run passed 57 but its command incorrectly requested a 58-case discovery
minimum, so restart did not run until the corrected 57-case invocation. No gate/test was
weakened. The exact PostgreSQL runner commands were:

```bash
python3 ocr-service/tests/OcrService.Persistence.Integration.Tests/run-postgres.py --stage i5-g5-durable-verified --minimum 57 --restart-filter 'FullyQualifiedName~FreshProcessRecoveryTests|FullyQualifiedName~G5_restart_keeps'
python3 ocr-service/tests/OcrService.Messaging.Integration.Tests/run-messaging.py --stage i5-g5-compat --minimum 28
python3 ocr-service/tests/OcrService.Messaging.Integration.Tests/run-messaging.py --stage i5-g5-compat-rerun --minimum 33
```

The runner records full restore/test/image commands in each `commands.json`. Its reported
owned-resource cleanup/pre-existing-container checks are historical run evidence, not
fresh infrastructure verification in the resumed turn, which made no Docker mutations.

### Quarantine-order failure: classified, correction proposed only

Historical snapshot before the owner's explicit test-correction authorization. See
[the subsequent implemented correction and evidence](#i5-owner-authorized-messaging-correction-and-retained-deadline-2026-11-05)
for the current result; the failed runs below remain evidence, not current failures.

Both current-component messaging runs returned **32 passed / 1 failed / 0 skipped**:
`/tmp/svc4-i5-g5-compat-4fanow8a/` and
`/tmp/svc4-i5-g5-compat-rerun-80co4160/`. The sole failure is
`SignedDeliveryTests.UnsignedTamperedAndForgedRequestsAreQuarantinedBeforeAdmission`,
line 118: expected reasons `[TRUST_MISSING, TRUST_DIGEST, TRUST_PRINCIPAL, TRUST_MALFORMED]`;
actual first two reasons were swapped. Its later no-admission/ACK assertions therefore
were not reached in that failing case; their success is not inferred.

The interrupted reference comparison completed and produced the **same 32/1 failure**:
`/tmp/svc4-i5-prechange-order-check-complete-j3zbaggx/{persistence.trx,tests.log,commands.json}`.
The three changed pre-existing components were restored from the earlier verified ordinary
copy `/tmp/i5-g5-processor-j5v0e83j/service/`; their tested hashes match
`/tmp/i5-g5-durable-aif6v6xo/prechange-reference.json`. Worker and test sources were also
compared directly. This is a bounded ordinary-file pre-change comparison, not a Git
baseline or an assertion about all historical states. Its first setup attempt omitted
`tools/` and failed migration-project discovery; no behavioral result came from that attempt.

Classification: **pre-existing order-sensitive test assumption in the compared source**,
not a newly reproduced store/outbox/replay regression, no demonstrated concurrency-contract
violation, and not the corrected migration-project setup problem. Evidence:

- Worker `RunOnceAsync` uses `Parallel.ForEachAsync`; this fixture sets concurrency to 2.
- Each quarantine append is awaited before that message's ACK; `source_id` identifies the
  source delivery. Concurrent appends need not follow request-stream insertion order.
- The transport contract requires durable-before-ACK, deduplication and reclaim. It makes
  no global quarantine insertion-order promise. G3's named **verification order** is the
  order of checks within one event, not ordering between independently handled events.
  See [transport binding](../../specs/contracts/ocr/communication-contracts.md#transport-binding-and-operational-surface-2026-11-03)
  and [G3 checks](../../specs/contracts/ocr/communication-contracts.md#g3-implementation-binding-critical-review-draft-2026-11-05).

**Smallest proposed correction, NOT APPLIED:** after the four existing sequential Submit
calls, capture their four source stream entries. Replace only the positional reason
assertion with exact per-`source_id` checks. Keep the existing absent-job and zero-pending
assertions unchanged. Do not sort reasons alone: that loses the source/reason association.
Candidate test-body replacement (local test variables only):

```csharp
var sources = await environment.Admin.GetDatabase().StreamRangeAsync(broker.RequestStream);
Assert.Equal(4, sources.Length);
var worker = Worker(broker, now);
while (await worker.RunOnceAsync() > 0) { }
var quarantined = await environment.Admin.GetDatabase().StreamRangeAsync(broker.DeadLetterStream);
Assert.Equal(sources.Length, quarantined.Length);
string[] expected = ["TRUST_MISSING", "TRUST_DIGEST", "TRUST_PRINCIPAL", "TRUST_MALFORMED"];
for (var i = 0; i < sources.Length; i++)
{
    var sourceId = sources[i].Id.ToString();
    var entry = Assert.Single(quarantined, e =>
        e.Values.Single(v => v.Name == "source_id").Value.ToString() == sourceId);
    Assert.Equal(expected[i], entry.Values.Single(v => v.Name == "reason").Value.ToString());
}
```

This preserves exact count, uniqueness, source binding, reason classification, no admission
and ACK expectations. No existing test assertion or production worker behavior was edited.
The proposal has not been executed; messaging remains **32/1**, not green. No further
unchanged rerun was performed after inspecting the completed reference result.

### New resumed implementation

`Application/Jobs/G5JobExecution.cs` joins the already admitted durable G5 job to the
existing `G5JobProcessor`, execution lease and I4 holds. It reads the saved request rather
than accepting replacement bytes; validates request/job/lease ownership; renews ownership
before IO and while processing; acquires lease-token-scoped processing/producer holds;
commits terminal output using the existing store transaction; and releases only its own
holds after a known Completed/Duplicate commit. Lease loss cancels processing; conflicts,
unknown commit, storage faults and cancellation retain holds without inventing success.
Completed redelivery validates the stored binding and never reruns OCR or clears orphan
holds. A post-commit release failure does not cause reexecution on redelivery.

It is **not registered** in DI/worker composition and performs no HTTP, broker ACK,
publication, new admission, document application or fallback. The future trusted caller
must enforce the original durable lifetime deadline/retry allowance and authorized orphan
hold reconciliation. Per-invocation processing timeouts are not restart-wide budgets.
This component grants no storage/IAM policy or permission to activate the real lane.

New tests are in `tests/OcrService.Application.Tests/G5JobExecutionTests.cs`. Recording
ports exercise lifecycle ordering/faults; they are explicitly not real OCR/E2E evidence.

| New verification | Result |
|---|---|
| TDD scaffold RED | 14 failed for missing implementation |
| Initial focused GREEN | 14 passed / 0 failed/skipped |
| Final Application regression | 137 passed / 0 failed/skipped, including 27 execution cases |
| Architecture checks | 2 passed / 0 failed/skipped; warnings-as-errors build 0/0 |
| New execution coverage | 100% line; async execution body 96.15% branch; renewal body 100% branch |

New evidence root `/tmp/i5-resume-ohzfxeg7/`: `recovered-evidence.json`,
`execution-{red,green}.trx`, `verified/application-verified.trx`,
`verified/*/*.cobertura.xml`, `architecture.trx`, `protected.json`. The server restart
interrupted the first GREEN orchestration after the source edit; no GREEN completion
artifact existed. The saved copy was checked/updated and verification completed, rather
than counting the aborted tool call as a test pass. Final commands, working directory
`/tmp/i5-resume-ohzfxeg7/service`, used the existing offline package cache:

```bash
i5_resume_flags=(-m:1 -nr:false -p:EnableSourceControlManagerQueries=false -p:EnableSourceLink=false -p:NuGetAudit=false)
dotnet test tests/OcrService.Application.Tests/OcrService.Application.Tests.csproj --no-restore --filter FullyQualifiedName~G5JobExecutionTests --logger 'trx;LogFileName=execution-green.trx' --results-directory /tmp/i5-resume-ohzfxeg7 -warnaserror "${i5_resume_flags[@]}"
dotnet test tests/OcrService.Application.Tests/OcrService.Application.Tests.csproj --no-restore --collect 'Code Coverage;Format=Cobertura' --logger 'trx;LogFileName=application-verified.trx' --results-directory /tmp/i5-resume-ohzfxeg7/verified -warnaserror "${i5_resume_flags[@]}"
dotnet build tests/OcrService.Architecture.Tests/OcrService.Architecture.Tests.csproj --no-restore -warnaserror "${i5_resume_flags[@]}"
dotnet test tests/OcrService.Architecture.Tests/OcrService.Architecture.Tests.csproj --no-build --no-restore --logger 'trx;LogFileName=architecture.trx' --results-directory /tmp/i5-resume-ohzfxeg7 "${i5_resume_flags[@]}"
```

Legacy/core Python, authentication, realm, engine, canonical contracts, synthetic worker
and existing tests were preserved. No new dependencies, source comments beyond useful XML
boundary documentation, Git operations or production activation. No OCR engine or
Keycloak suite was repeated. Reinforced/Critical review, full branch targets, CI/QA,
messaging correction verification and full DoD remain pending.

**Current I5 E2E: BLOCKED at Django → C# ACL.** Existing exact proposals
[P-I5-IAM / P-I5-CONNECTOR / P-I5-LAB](../../paperless-ngx/specs/ocr-migration-design/verification/i5-csharp-preparation.md#receipt-only-authorization-and-exact-proposals-2026-11-05)
still have no affirmative owner answer. No client/audience/scope, connector protocol or
storage exception was introduced. Service G5 execution wiring, retained budgets/hold
recovery, authenticated dispatch, Django durable receipts and receipt-confirmed ACK
still need completion; no technical round trip is claimed. I6/I7 are not started.

## I5 owner-authorized messaging correction and retained deadline (2026-11-05)

**IMPLEMENTED / focused VERIFIED; real I5 E2E BLOCKED.** AI assistance: Codex. This
continues receipt-only I5 under the accepted C# ACL directive and the owner's explicit
authorization to correct the source-ID assertion. No new IAM/connector/storage policy
is inferred. Django → C# ACL → OCR Service and the inverse ACL-mediated outcome path
remain mandatory, including status. The global overview and execution amendment now
explicitly qualify historical direct-status/Python-ACL wording without changing contracts.

### Implemented changes and reliability scope

- `tests/OcrService.Messaging.Integration.Tests/SignedDeliveryTests.cs`,
  `UnsignedTamperedAndForgedRequestsAreQuarantinedBeforeAdmission`: capture the four
  sequentially submitted request stream IDs, require exactly four quarantined entries,
  find exactly one entry per `source_id`, and assert its exact expected rejection reason.
  All no-admission and pending-count/ACK assertions remain. Neither worker concurrency
  nor production quarantine behavior changed. This corrects the reproduced pre-change
  ordering assumption; it does not grant a global append-order guarantee.
- `src/OcrService.Application/Jobs/G5JobExecution.cs`: require a caller-supplied absolute
  execution deadline and pass it into the existing processor. The trusted future caller
  must durably retain and reuse that same timestamp across retries/restarts. This change
  does not choose its epoch, numeric policy or persistence mapping.
- `src/OcrService.Application/Jobs/G5JobProcessor.cs`: an optional absolute deadline caps
  the existing canonical per-request budget. Already expired work produces the existing
  `deadline_exceeded` / `OCR_DEADLINE_EXCEEDED` failure before input read/engine IO.
  Expiry during processing cooperatively cancels it; a valid execution lease can still
  commit that failure/outbox before releasing its own holds. Caller/lease cancellation
  remains distinct. No new failure code, event field, engine or automatic legacy retry.
- Existing Application tests add four cases: expiry before reads, expiry during execution,
  same-deadline retry after unknown commit, and prevention of canonical budget extension.
  The recording hold fixture now models idempotent acquisition of the same holder.
- `tests/OcrService.Persistence.Integration.Tests/G5JobStoreTests.cs` adds three cases
  using the real store: success/failure commits are readable with their exact outbox
  bytes before hold release; terminal duplicate does not execute again; a fenced old
  lease cannot execute and reclaimed expired work commits timeout without engine IO.
  Engine/artifact doubles are explicit: these tests prove database coordination, not OCR.

G5 execution remains **unregistered and inactive**. Its new deadline argument is an
internal component API, not an external connector contract. Actual deadline persistence,
hold-acquisition IO limits, lifetime retry allowance, orphan-hold reconciliation and runtime
composition remain integration work. Completed duplicate/release uncertainty semantics
are unchanged. No terminal broker ACK or Django receipt is implemented by this component.

### Verification and reproducible evidence

| Verification | Actual result |
|---|---|
| Messaging after test-only correction | **33 passed**, 0 failed/skipped |
| Messaging restart seed / separate process after restart | **1 + 1 passed**, 0 failed/skipped |
| Deadline TDD | initial RED 3 failed (one recording-fixture defect); corrected fixture RED 1 failed for repeated engine execution; GREEN 4 passed |
| Affected Application regression | **141 passed**, 0 failed/skipped; 30 execution cases, 35 processor cases |
| PostgreSQL including new execution integration | **60 passed**, 0 failed/skipped |
| Separate-process PostgreSQL recovery after server restart | **2 passed**, 0 failed/skipped |
| Architecture boundaries | **2 passed**, 0 failed/skipped; warnings-as-errors build passed |
| Coverage | Processor 100% line/branch; execution 100% line, async body 96.15% branch (remaining instrumented branches in asynchronous `finally`); renewal 100% branch |

Messaging evidence: `/tmp/svc4-i5-source-id-correction-vbypme3m/`, including
`commands.json`, `persistence.trx`, `prepare-restart.trx`, `restart.trx`. PostgreSQL:
`/tmp/svc4-i5-execution-deadline-_h0ojy_a/`, including `commands.json`,
`persistence.trx`, `restart.trx`. Both existing runners exited 0, removed only owned
resources and reported pre-existing containers unchanged. There was no broker/DB redesign.

Deadline evidence: `/tmp/i5-deadline-2sud6g49/`, including `deadline-red.trx`,
`deadline-red-fixture-corrected.trx`, `deadline-green.trx`,
`verified/application.trx`, `verified/*/*.cobertura.xml` and
`protected-comparison.json`; `architecture.trx` records the two boundary checks.
Successful Application and architecture verification used warnings as errors.
The initial retry RED was corrected to model idempotent holds before counting its
behavioral failure; no failed/setup run is represented as a pass.

Commands from workspace root:

```bash
python3 ocr-service/tests/OcrService.Messaging.Integration.Tests/run-messaging.py --stage i5-source-id-correction --minimum 33
python3 ocr-service/tests/OcrService.Persistence.Integration.Tests/run-postgres.py --stage i5-execution-deadline --minimum 60 --restart-filter 'FullyQualifiedName~FreshProcessRecoveryTests|FullyQualifiedName~G5_restart_keeps'
```

The .NET copy at `/tmp/i5-deadline-2sud6g49/service` used cached offline restore,
`EnableSourceControlManagerQueries=false`, `EnableSourceLink=false`, `NuGetAudit=false`,
`-m:1 -nr:false`. Focused tests used the four new names joined with `|` and
`trx;LogFileName=deadline-green.trx`; full regression:

```bash
dotnet test tests/OcrService.Application.Tests/OcrService.Application.Tests.csproj --no-restore --collect 'Code Coverage;Format=Cobertura' --logger 'trx;LogFileName=application.trx' --results-directory /tmp/i5-deadline-2sud6g49/verified -warnaserror -m:1 -nr:false -p:EnableSourceControlManagerQueries=false -p:EnableSourceLink=false -p:NuGetAudit=false
```

Of the saved 32 protected hashes, **31 match**. The sole expected difference is the
declared `G5JobProcessor.cs` deadline extension. Original Django files, official realm,
synthetic request worker/composition and both canonical catalogs match. No legacy source,
authentication, document authority or canonical document was modified by this work; no
engine/Keycloak campaign, dependency, Git operation or production activation occurred.

### First blocked transition and exact next work

**Django → authenticated PaperlessAcl remains BLOCKED / NOT VERIFIED.** The accepted
ADR and latest owner instruction retain exact-policy/contract approval gates. Existing
[P-I5-IAM, P-I5-CONNECTOR and P-I5-LAB proposals](../../paperless-ngx/specs/ocr-migration-design/verification/i5-csharp-preparation.md#receipt-only-authorization-and-exact-proposals-2026-11-05)
remain unanswered: candidate machine identity/audience/scope; dispatch/receive/committed
receipt confirmation protocol; bounded synthetic shared-UID exception and explicit limits.
No Django source or C# host boundary was added while these choices remain unapproved.
Next: owner resolves those exact choices, then freeze the connector schema and implement
default-off connector/dispatch/receipt-confirmed ACK plus retained-budget runtime wiring.
No mock/isolated component evidence is counted as the real OCR round trip. Reinforced and
Critical review, CI/QA and I5 acceptance remain open; I6/I7/I8 are not started.


## Current repository navigation (2026-11-07 structural reorganization)

Historical verification sections above preserve their evidence-time filenames.
Current official IAM files are `docker/compose/compose.iam.yaml` and
`docker/keycloak/ocr-realm.json`; OCR base/diagnostics files are in `docker/compose/`. The synthetic/interruption hosts are in `tools/testing/`.
See [the current Docker/template mapping and verification](docker-configuration.md);
[the earlier structural report](repository-structure.md) remains historical.
Runtime behavior, canonical contracts and existing acceptance gates are unchanged.

## Approved independent multiformat increment — 2026-11-19

The owner explicitly authorizes additive versioned profile/G5/events/results,
existing C# ACL translation and minimal Django hooks for independent service-owned
processing of the 24 legacy extensions plus compatible Markdown. Django canonical
authority and original continuation, event-only results, durable delivery/recovery
and legacy coexistence remain. No legacy parser processes remote work. Old
contracts and saved requests remain immutable. No deployment/default activation.

[Approved implementation, exact processing boundaries and partial qualification](independent-multiformat-processing.md). Source implementation does not establish full compatibility: real
per-format artifacts, live canonical processing and runtime/security review remain
unverified. The owner supplies the decision; Codex assisted with implementation.
