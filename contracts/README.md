# OCR event contract (US019)

Cloud policy addition (2026-11-24): `g5.v6.schema.json`, event version 7 and `profiles/general-document.v3.json` add a closed provider execution policy while preserving earlier assets. Cloud requires explicit trusted registration; existing default readers refuse it. Offline contract checks pass; cloud processing/deployment is not activated. See the [OCR provider implementation evidence](../specs/azure-document-intelligence/verification-plan.md#implementation-evidence-adi-01-additive-cloud-contract).

## Independent multiformat additive distribution — 2026-11-19

The owner approved new G5 v5/event 6/general-document revision 2, preserving all
previous executable schemas/profiles/vectors. The canonical Paperless catalog and
C# source remain authoritative; `catalog/` and `runtime/` are synchronized copies,
with updated `manifest.sha256` and loader pin. New files include typed extraction
and input screening validators. Existing catalog/integrity/vector selection:
866 passing cases. Prototype sections below remain historical.

The separate `multiformat-requirements.txt` reuses the original engine lock and
adds hash-pinned imap-tools/humanize for independent mail handling. This optional
runtime has its own qualified manifest/engine digest and disabled-default feature;
it never reuses the old engine identity for new extraction semantics. No actual
auxiliary image/version/digest is invented. Old engine locks/manifests are unchanged.

[Approved semantics and runtime-manifest requirements](../specs/independent-multiformat-processing.md).
[Full evidence/limitations](../../specs/verification/independent-multiformat-processing.md).
Source is implemented, actual all-format qualification is blocked. No deployment.

The OCR boundary is asynchronous. Paperless communicates with its HTTP ACL; the
ACL and OCR worker communicate through Valkey/Redis Streams with Claim Check.
`POST /v1/ocr` and a JSON body containing Base64 document or archive bytes are
not part of this integration contract.

## Message flow

```text
Paperless -> HTTP ACL -> ocr.document-received.v1 -> OCR worker
OCR worker -> ocr.completed.v1 -> ACL -> Paperless
```

The ACL publishes `ocr.document-received.v1` after it has persisted the input
object. The worker reads `payload.objectKey`, verifies `payload.checksum`, and
never receives the document bytes in the stream. The worker publishes
`ocr.completed.v1`; an output archive is likewise represented by
`archiveObjectKey` and `archiveChecksum`, never by embedded bytes.

## Versioned local snapshot and green coverage

`events/` contains the versioned schemas and examples consumed by this service's
tests. They are the current `PaperlessAcl` v1 contract snapshot, copied here so
an isolated OCR checkout is reproducible. The OCR team owns keeping this snapshot
in sync with compatible `PaperlessAcl` v1 changes; a breaking change requires a
new versioned event contract, not a silent overwrite.

The local schemas explicitly set `additionalProperties: false` on envelope and
payload objects. That structurally rejects inline document or archive bytes such
as `content`, `documentBytes`, or archive bodies; object keys and checksums carry
binary artifacts. `extractedText` and processing metadata remain inline because
they are event data, not document/archive bytes.

`OcrService.EventContract.Tests` is GREEN and runs in `OcrService.sln`. It
validates both examples against the local schemas, including required fields,
primitive types, envelope constants, object references/checksums, job and
correlation continuity, every supported completion outcome (`SUCCESS`,
`EMPTY_TEXT`, `CORRUPT`, `UNSUPPORTED`, `TIMEOUT`), and invalid inline fields.

## Implementation guide status

`OcrService.Behavior.Guide` remains intentionally RED and excluded from the
solution/CI until an OCR engine exists. It is transport-independent: it guides
the worker's processing behavior and does not define the event transport. See
its README for the exact command and current RED expectation.

No worker, object storage adapter, Valkey/Redis adapter, or ACL is implemented
by these tests.

## Canonical contract distribution (G-A/SVC-3, 2026-11-04)

Added with Claude Code assistance under decision A5 (owner-authorized, 2026-11-04). The
sections above describe the older prototype snapshot and are unchanged. The snapshot is
**not** the canonical protocol.

**Authority.** The single authoritative source stays in the monolith repository:
`paperless-ngx/contracts/ocr/` (catalog) and
`paperless-ngx/PaperlessAcl/src/PaperlessAcl.Contracts/` (team-authored .NET validators).
This directory holds a digest-pinned, byte-identical **vendored copy**, so the service builds
without that checkout. Never edit vendored files in place: change the source, then re-vendor.
Team authorship and reuse across the two projects are owner-confirmed. No software license is
assigned here, and external redistribution licensing is unresolved (L1).

| Path              | Content                                                                                                                                                       |
| ----------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `catalog/`        | 25 immutable JSON assets: 11 schemas, 6 processing profiles and 8 compatibility-vector files. The source `README.md` is documentation and is not vendored.    |
| `runtime/`        | `PaperlessAcl.Contracts.csproj` and its three sources. Referenced by `OcrService.Application`; the `PaperlessAcl.Contracts` namespace is kept to avoid churn. |
| `manifest.sha256` | `<sha256>  <path>` for every `catalog/` file and every `runtime/` `.cs`/`.csproj` (build output excluded). Ordinal path order, LF line endings.               |
| `events/`         | Prototype v1 snapshot (above): old-protocol regression only.                                                                                                  |

**Integrity.** `OcrService.Infrastructure.Contracts.CanonicalCatalog` verifies the
distribution before loading any schema. It rejects, with `InvalidDataException`:

- a manifest whose SHA-256 is not `CanonicalCatalog.PinnedManifestSha256`;
- a malformed or non-canonical manifest;
- a missing or modified listed file;
- an unlisted catalog file or validator source;
- two schemas with the same `$id`.

This is **loader-level** fail-fast verification. No host loads the catalog at startup yet, so
API startup enforcement is **not implemented or tested** (Q-A5).

**Re-vendor procedure** (run from `ocr-service/contracts/` after the source change is reviewed):

```bash
cp ../../paperless-ngx/contracts/ocr/*.schema.json catalog/
cp ../../paperless-ngx/contracts/ocr/profiles/*.json catalog/profiles/
cp ../../paperless-ngx/contracts/ocr/vectors/*.json catalog/vectors/
cp ../../paperless-ngx/PaperlessAcl/src/PaperlessAcl.Contracts/{*.cs,*.csproj} runtime/
find catalog runtime -type f \( -path 'catalog/*' -o \( \( -name '*.cs' -o -name '*.csproj' \) \
  -not -path '*/bin/*' -not -path '*/obj/*' \) \) | LC_ALL=C sort | xargs sha256sum > manifest.sha256
sha256sum manifest.sha256   # put this value in CanonicalCatalog.PinnedManifestSha256
```

Remove any vendored file that the source no longer contains, then review the manifest diff.
`CanonicalCatalogTests` fails until the pin, manifest and files agree.

**Protocols and consumers.**

| Protocol                                                                                         | Location                                | Producers                                                                                                   | Consumers                                                                                        | Role                                                                                                |
| ------------------------------------------------------------------------------------------------ | --------------------------------------- | ----------------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------ | --------------------------------------------------------------------------------------------------- |
| Canonical v1 events (`urn:sd6:ocr:*`: `DocumentReceived`, `OcrCompleted`, `OcrFailed`) and G5 v2 | `catalog/` (vendored)                   | `OcrService.Application.TransportTestProcessor` (synthetic outcomes only); ACL `EventExchange` in harnesses | `CanonicalCatalog`; `CanonicalCatalogTests`; `PaperlessAcl` `TransportHarness`/`ContractHarness` | Canonical (A4/A5)                                                                                   |
| Prototype camelCase v1 (`outcome` = `SUCCESS`…`TIMEOUT`)                                         | `paperless-ngx/PaperlessAcl/contracts/` | `PaperlessAcl.Ocr` prototype host (`OcrVocabulary.cs`)                                                      | Prototype ACL tests                                                                              | Historical; retained until its consumers are replaced. A4 translation applies only at that boundary |
| Service snapshot of the prototype v1                                                             | `events/`                               | None in `ocr-service/src`                                                                                   | `OcrEventContractTests`                                                                          | Old-protocol regression only                                                                        |

`PaperlessAcl/tests/TransportHarness` references both `PaperlessAcl.Ocr` (source validators)
and `OcrService.Application` (vendored validators). The two `PaperlessAcl.Contracts`
assemblies have the same identity and byte-identical sources, so MSBuild unifies them.
Verified on 2026-11-04 (F30): the harness builds with 0 warnings and its results match the
pre-change baseline. If the vendored copy lags the source, the harness runs against the
vendored build, so re-vendor promptly after source changes.

## SVC-2 engine assets (2026-11-04)

`engine-manifest.json` and `engine-requirements.txt` are service-owned engine distribution
assets, separate from the frozen `catalog/` + `runtime/` unit covered by `manifest.sha256`.
No published schema, identifier, vector or validator bytes changed. The approved real failure
codes fit the existing safe-code field; this does not introduce new categories or versions.

The engine manifest records the independently installed approved baseline, tool/traineddata
fingerprints, dependency/base-image provenance and execution-settings digest. Its exact byte
SHA-256 is `5f9f3993cf4b854f5ffb3e522a5279ca629c6149c15d7d8693d5e9402a4be978`, pinned in the host
Engine configuration and available for the existing G5 snapshot engine-manifest binding.
Startup rejects changed binaries/data, manifest/configuration drift and catalog tampering.
Changing processing semantics, dependencies or fingerprinted execution settings requires a
new qualified descriptor/digest and relevant equivalence evidence; never reinterpret a prior
snapshot. Do not add these service-owned files to the canonical catalog's authority by inference.

The Python requirements contain the OCR-only 29-package closure and wheel hashes derived from
the verified legacy lock, installed independently using binary-only/hash-checked resolution.
They do not import, install or execute the Paperless application. The API image exposes health
and development OpenAPI only; the real processor is not an event publisher or a result endpoint.
Full scope, image identity, tests and limits: [SVC-2 verification](../specs/overview.md#svc-2-restricted-g5-implementation-and-verification-2026-11-04).

## Runtime Azure administrative registry (2026-11-27, NOT VERIFIED)

[Administrative configuration v1](azure-administration-v1.md) is separate from all
G5 document/event schemas. The owner-authorized UI configuration change adds a
trusted host-only policy lookup to the canonical C# validator and re-vendors that
source with a regenerated distribution manifest and loader pin. No JSON schema,
profile, vector or event shape changes. The default validator still refuses Cloud
without a trusted registry. No tests or runtime verification were run for this change.
