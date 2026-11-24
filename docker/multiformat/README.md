# Local multiformat deployment preparation

Status: configuration IMPLEMENTED and locally VERIFIED; image builds and live deployment NOT VERIFIED. The project owner authorized this preparation and prohibits startup until explicit approval of the final command. AI assistance: Codex. This includes security-sensitive deployment drafts requiring responsible review; it does not accept or activate them.

## Actual gaps found

- `/tmp/sd6-kikiki-profile.yaml` is absent. This procedure defines an explicit new opt-in configuration; it does not claim to recover its historical contents.
- The original three-file launcher selects OCR's `final` stage and does not select the multiformat stage or activation overlays.
- Existing private Django configuration selects `general-pdf`. The new overlay explicitly selects `general-multiformat`, leaving the private file untouched. The source profile maps to wrapper 3, G5 v5/event 6, general-document revision 2. [Source: ocr_general.py:22](../../../paperless-ngx/src/documents/ocr_general.py#L22).
- The existing stack has no Tika/Gotenberg dependencies, HTTPS conversion gateway, measured deployment manifest, or matching new ACL pin.
- The integration overlay sets ACL catalog root to `/app/canonical-contracts/catalog`, but its existing Dockerfile copies the canonical catalog directly to `/app/canonical-contracts`. The new overlay repairs this path. No schemas or contract content change.
- ACL uses the workspace root as its existing build context and had no Dockerfile-specific filter or root filter. The added filter permits only the inputs its Dockerfile copies and excludes private files/metadata.
- Saved qualification manifests bind `/app/qualification/...` and qualification-built assemblies. They are evidence, not usable deployment manifests. Qualification TLS is also short-lived test material and is not a deployment credential.

## Composition and preserved state

Use [multiformat-compose.sh](../multiformat-compose.sh), from any working directory. It always loads the same four existing private env files in the established order and fixes project `sd6-ocr-local`. It supplies these files in order:

1. `compose.yaml`
2. `compose.iam.yaml`
3. `compose.local-integration.yaml`
4. `compose.ocr-enabled.local.yaml`
5. `compose.general-ocr.local.yaml`
6. `compose.jpeg-enabled.local.yaml`
7. `compose.compatibility-v4.local.yaml`
8. `compose.multiformat.local.yaml`

Paths above are relative to `ocr-service/docker/compose/`. Compatibility v3 remains on disk; v4 supplies the current complete base-engine pin and budgets, so adding v3 to this new procedure would only add a superseded pin/mount. The old temporary profile file is replaced by the explicit profile in the last overlay. No default launcher or production selection changes.

The twelve runtime services are the original nine plus `tika`, `gotenberg`, and `ocr-converters`. The migration service retains its explicit profile and is never included in startup/build commands. Existing database, broker, Keycloak definitions and all nine named volumes remain identical to the available base composition. Current Docker container identity/state could not be inspected because daemon access is denied. The user reports the nine SD6 containers stopped and a separate installation running on port 8000; this session does not independently verify those states.

```text
Django -- existing HTTPS/OIDC --> PaperlessAcl -- existing TLS/signed G5 --> OCR
                                                                     |
                                            internal HTTPS conversion network
                                                                     |
                                                            ocr-converters
                                                           /              \
                                              internal Tika net    internal Gotenberg net
                                                   Tika                Gotenberg
```

Tika/Gotenberg are independent HTTP dependency containers, not subprocesses in the OCR image. The existing service adapters invoke four allowlisted routes through the TLS gateway. Gateway backend HTTP traffic is confined to distinct internal networks. Only the OCR worker joins the gateway's front network; Django and ACL do not. No converter or diagnostic ports are published. Gotenberg uses the exact qualified disable-JavaScript, deny-URL, disable-download, disable-webhook flags. Tika receives the adapter's no-OCR headers; backend isolation denies external network access. No cloud OCR is configured.

The only application URL is **http://localhost:18000**. Existing Keycloak stays on its current loopback HTTPS port. The other installation's port 8000 is not used by this configuration.

## Required settings and TLS prerequisite

Private inputs are reused without edits:

- `paperless-ngx/.env`
- `paperless-ngx/PaperlessAcl/.env`
- `ocr-service/.env`
- `ocr-service/iam/.env`

Existing mounted file secrets, CA/trust registry, IAM realm/certificates, runtime database credentials, signing identities, artifact directory and database/broker persistence remain in place. Their values are never printed by the validation helper. Compose JSON is parsed in memory, not written to reports. File-backed settings are checked for existence without printing content.

The last overlay adds or resolves these public settings:

| Component | Required setting |
| --- | --- |
| Django | `OCR_SERVICE_MICROSERVICE=true`, G1/connector/I8 intake enabled; `PAPERLESS_OCR_SERVICE_PROFILE=general-multiformat` |
| Django | Legacy `PAPERLESS_TIKA_ENABLED=false`; remote multiformat admission uses the existing independent parser shell [source: ocr_intake.py:520](../../../paperless-ngx/src/documents/ocr_intake.py#L520), [format admission: parsers.py:21](../../../paperless-ngx/src/documents/parsers.py#L21) |
| ACL | `Acl__G5__Runtime__CatalogRoot=/app/canonical-contracts`; `Acl__G5__Runtime__MultiformatEngineDigest` matches worker |
| OCR | `Engine__Profile=General`, image preparation and `Engine__MultiformatEnabled=true` |
| OCR | `Engine__MultiformatManifestPath=/app/deployment/multiformat-manifest.json`; measured SHA from build |
| OCR | Preparation/extraction scripts under `/app/Engines/`; existing `/opt/ocr/bin/python` |
| OCR | HTTPS `Engine__TikaEndpoint=https://ocr-converters:8443/tika/` and `Engine__GotenbergEndpoint=https://ocr-converters:8443/gotenberg/` |
| Limits | Existing qualified values: 20 MiB input/PDF, 2 MiB text, 1,000 pages, 25 million decoded pixels, deadline 120 seconds, concurrency 1; Django wait 180 seconds |
| Pins | Existing v4 base pin unchanged; separate generated `SD6_MULTIFORMAT_MANIFEST_SHA256` used by OCR and ACL |

The converter gateway needs **existing, separately provisioned** certificate/key files. Default host paths are:

```text
ocr-service/ocr-env-export/.local/inputs/converters/server.crt
ocr-service/ocr-env-export/.local/inputs/converters/server.key
```

The dedicated files are present in the 2026-11-21 continuation. The certificate/key pair loads successfully, and certificate verification against the existing CA and hostname passes. Effective gateway access remains NOT VERIFIED: the restricted agent namespace maps only its own user, so other owners appear as overflow UID/GID 65534. That value cannot establish actual host ownership or prove a gateway permission failure.

The certificate must cover `ocr-converters`, be current, and chain to the existing `inputs/public/ca.pem`. The key must match, deny all access to other users, and be readable as gateway UID/GID 1654. Both mounts remain read-only; the gateway retains its non-root identity and dropped capabilities. No key is generated, replaced or permission-changed by these tools.

On the Docker host, first run the read-only configuration check:

```bash
./ocr-service/docker/multiformat-compose.sh validate
```

Then check actual access using the existing local image:

```bash
./ocr-service/docker/multiformat-compose.sh tls-check
```

`tls-check` creates and removes one temporary gateway container with the configured UID/GID, read-only binds, read-only root filesystem and existing security restrictions. It starts no dependency or server, pulls no image, and restarts no existing container. It verifies that the identity can load the matching certificate/key and CA without printing them. A missing local image or denied daemon access remains a blocker. `start`, when explicitly authorized, also performs this probe after checking source/image identity and before starting any dependency. A pending namespace/file-ACL check can only be cleared by the successful runtime probe; other startup blockers remain binding.

If that probe fails, inspect ownership and file ACLs **on the Docker host**, including any Docker user-namespace mapping, before changing access. For a rootful daemon without UID remapping, an owner can grant only the gateway user read access to the existing dedicated files, preserving their contents and owner:

```bash
sudo setfacl --modify u:1654:r-- \
  ocr-service/ocr-env-export/.local/inputs/converters/server.crt \
  ocr-service/ocr-env-export/.local/inputs/converters/server.key
./ocr-service/docker/multiformat-compose.sh validate
./ocr-service/docker/multiformat-compose.sh tls-check
```

Use the resolved bind-source paths when overrides are configured. For rootless/remapped Docker, the host ACL must name the mapped host identity, not assume host UID 1654. Do not run the repair merely because this agent sees overflow IDs. No directory traversal grant is needed inside the container for these individual file mounts. Do not make the key world-readable, run the gateway as root, reuse another service's key, or rotate credentials to resolve a read-access problem. Responsible security review and actual runtime verification remain required.

If suitable TLS files already exist elsewhere, export only their paths as `SD6_CONVERTER_TLS_CERT_FILE` and `SD6_CONVERTER_TLS_KEY_FILE` in the same shell used for validation/start. Absolute paths are supported. The public [path template](settings.env.example) documents these names; no existing `.env` needs changing. The existing CA remains authoritative; an unrelated CA requires a separate reviewed trust change and is not silently concatenated here.

## Validate and build — safe before startup approval

From `/home/university/Documents/kikiki`:

```bash
./ocr-service/docker/multiformat-compose.sh validate
PYTHONDONTWRITEBYTECODE=1 python3 ocr-service/tests/OcrService.Engine.Integration.Tests/Fixtures/test_local_multiformat_deployment.py
./ocr-service/docker/multiformat-compose.sh build
./ocr-service/docker/multiformat-compose.sh validate
```

`validate` renders the full Compose model privately and checks project, role flags, original dependency definitions, persistent volumes, safe ports/networks, file-backed inputs, database TLS, canonical/service profile identity, and pin/certificate consistency where available. Syntax/configuration validity is separate from startup readiness: the report lists pending prerequisites and the `start` command refuses them. A zero validation exit with pending prerequisites does not authorize or establish readiness.

`build` checks daemon access first, ensures the two digest-pinned conversion images are present (pulling only if absent), then rebuilds **OCR Service, ACL, and Django** using their existing contexts/Dockerfiles. OCR selects the opt-in `multiformat-local` packaging target derived from the existing `multiformat` target. The default final image is unchanged. BuildKit source-control inspection and .NET source-control queries remain disabled; private material stays outside build contexts.

The installed Compose build CLI has no `--provenance` option. The launcher uses `BUILDX_NO_DEFAULT_ATTESTATIONS=1` with Compose and an explicit `--provenance=false` only for direct Buildx export, alongside disabled source-control information/labels/dirty checks. These are the documented [Docker build variables](https://docs.docker.com/build/building/variables/); no version upgrade is required.

During the OCR build, [build_manifest.py](build_manifest.py) first verifies actual runtime tools, Python executable, traineddata and preparation helper against the unchanged v4 base manifest. It then measures the three published assembly files, both dependency locks, canonical distribution manifest and service script paths/hashes, binding the qualified auxiliary image digests and new HTTPS endpoints. Build fails on base runtime drift instead of inventing a replacement base pin.

Buildx exports only the measured manifest and public `deployment-pins.env` through a scratch export target, without creating or starting application containers. The launcher then saves public image identities and build-input fingerprints under `ocr-service/docker/.local/multiformat/`. Startup checks these for drift. No hand-entered manifest digest or qualification assembly hash is accepted as a replacement for this measurement. A rebuilt deployment image still needs controlled runtime verification; the old 97/97 evidence is not a deployment result.

Current result: Compose configuration valid; offline guards pass. Build attempt stopped at daemon access, before a build or container action. No generated deployment pins exist yet. [Evidence](../../../analysis-artifacts/qualification/multiformat-deployment-preparation/).

## Startup command — prepared, not executed or approved

After resolving the listed prerequisites, reviewing security-sensitive gateway/TLS configuration and retained-work obligations, and obtaining the owner's explicit approval of this command:

```bash
cd /home/university/Documents/kikiki
./ocr-service/docker/multiformat-compose.sh start
```

This command:

1. Revalidates configuration, TLS, pins, build image identities and source fingerprints.
2. Requires all six existing dependency containers to belong to `sd6-ocr-local`. Starts them with `--no-recreate --no-build --pull never --wait`, preserving container IDs and mounted data, and verifies that preservation. It does not create replacement database/broker containers or remove orphans.
3. Runs a new temporary Django preflight container with s6 startup bypassed and PostgreSQL forced read-only. It reuses the original file-backed credentials privately and refuses pending migrations before normal Django startup. It performs no migrations. A failure leaves application startup withheld; schema changes need separate review. This preflight is only part of the later approved startup, not executed during preparation.
4. Starts the three converter services and waits for the TLS gateway's real Tika/Gotenberg readiness checks.
5. Starts/recreates only OCR and ACL from the rebuilt images, then Django, with no implicit builds, pulls or dependency recreation. Existing stopped SD6 application containers may be recreated; persistent volumes remain attached.
6. Checks every expected container's running/health state, runtime application image identities and selected public settings, Django→ACL HTTPS readiness, effective Django microservice/profile selection (using the initialized s6 environment), and the worker's embedded manifest digest.

Startup can resume previously retained queues/work under existing semantics. This task has not inspected live jobs or pending schema state. Review those obligations before approval; never reset queues, alter retained requests, repin snapshots, release recovery holds, or infer safe post-admission fallback.

The verification distinguishes **configured microservice backend** from **proved document execution attribution**. Without processing a separately authorized synthetic document, it cannot prove that OCR/canonical apply used the service for a particular input. Existing conclusive pre-admission fallback and durable recovery behavior remain unchanged. No document upload or E2E test is included in any launcher action.

## Logs and later checks

```bash
./ocr-service/docker/multiformat-compose.sh ps
./ocr-service/docker/multiformat-compose.sh verify
./ocr-service/docker/multiformat-compose.sh logs
```

Open **http://localhost:18000** only after successful approved startup. `logs` follows Django, ACL, OCR and conversion services, and uses the same exact project/files/env sources. Do not paste credentials, tokens, or document text if runtime logs reveal them. Database/broker/Keycloak status is included in `ps`/`verify`; no public diagnostics are enabled.

## Modified files and evidence

Implementation: `ocr-service/Dockerfile`, `ocr-service/Dockerfile.dockerignore`, `paperless-ngx/PaperlessAcl/Dockerfile.dockerignore`, the new Compose overlay, launcher, this directory's configuration/helper/runbook files, and the focused Python deployment test file. Navigation/status updates: `ocr-service/docker/README.md`, root/OCR/Paperless status files. New evidence stays under `analysis-artifacts/qualification/multiformat-deployment-preparation/`. No production source, contract, private configuration, existing qualification evidence, database, broker, artifact storage or corpus files changed.
