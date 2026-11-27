# Docker operations and Compose configuration

Compose V2 **2.38.2** was inspected. Project-controlled configurations use `.yaml`;
upstream `.yml` examples and genuine editor/laboratory configurations keep their
established paths. Dockerfiles remain beside their source contexts. No dependency,
image-base version, runtime user, public port, security policy or application contract
is changed by this reorganization. No `container_name` is added.

Use `scripts/docker/` from any working directory. `scripts/dev/*.sh` are compatibility
forwarders because those commands were already published; they contain no parallel
provisioning implementation. Move existing automation to the new paths before a future
explicit removal of these wrappers. The Python implementation is `deployment.py`.

The fresh default projects are `paperless` and `ocr`. Set both a unique
`SD6_PAPERLESS_PROJECT`/`SD6_OCR_PROJECT` and external
`SD6_PAPERLESS_STATE`/`SD6_OCR_STATE` for parallel installations; also select available
`SD6_WEB_PORT`/`SD6_IAM_PORT` **before setup**. Existing ready.json project identities
remain authoritative by default. An explicit conflicting project is refused; changing
an environment variable does not migrate data. Legacy `_DEV_PROJECT`/`_DEV_STATE`
inputs and the internal `SD6_DEV_STATE` interpolation alias remain supported.

Container names follow `<project>-<service>-<replica>`. Internal service DNS keys stay
unchanged: they participate in TLS certificates, issuers, connection strings and
recovery configuration. `container.sh SERVICE` resolves exactly one running container
through Compose labels; `project.sh` prints the selected project. Neither depends on
the physical container name. Multiple replicas require an explicitly selected instance.

The naming update is an operational refactor, not production-readiness acceptance.
Historical specification commands retain their citation context; the table below maps
their original paths. No compatibility versions or experimental configurations were
deleted or consolidated. Existing `extends`/overlays share runtime definitions without
mixing distinct manifests, frozen profiles or security boundaries.

## Layout and supported compositions

```text
Dockerfile                         # API/engine/migrator targets and frozen v4 gate
Dockerfile.dockerignore            # Explicit source/build allowlist
docker/
  compose/                         # Base, standalone, integration, IAM, Cloud, compatibility
  azure/                           # PDF/A build/runtime inputs
  compatibility/                   # Exact v4 helper and scoped source-AST verifier
  keycloak/                        # Realm and IAM guidance
  manifests/                       # Versioned identities, preserved
  multiformat/                     # Existing converter, measurement and retained launcher
  local-compose.sh                 # Retained single-project integration
  multiformat-compose.sh           # Retained explicit multiformat entry
  prepare-build-contexts.py        # Optional source-only portable build packaging
scripts/
  docker/                          # Supported independent deployment operations
  dev/*.sh                         # Published-path compatibility forwarders
```

The independent launcher loads **compose.iam.yaml → compose.runtime.yaml →
compose.standalone.yaml**, then its saved network plan. Optional Cloud capability adds
**compose.cloud.yaml** last. A migrated installation adds **compose.retained-resources.yaml**
after all generated/feature overlays. The migrator is profile `migration`; ordinary
runtime consists of eight services. Cloud reuses the same worker, database, broker,
converters and IAM. Local provisioning needs no Azure credential. Cloud credentials
and synthetic-submission approval remain separate, explicit operations.

`compose.yaml` alone is the minimal API build definition, not the full durable worker
deployment. `compose.keycloak.yaml` adds authenticated diagnostics to that base; it
does not become a second result path. `compose.iam.yaml` can also run as its existing
separate IAM project. The retained single-project integration loads base → IAM →
integration; its local/general/JPEG/compatibility/multiformat overlays stay opt-in.
Use the retained launchers for those combinations, rather than mixing them with the
independent operational launcher.

Keep the first Compose file in `docker/compose/`. `../..` remains the repository build
context; relative mounts remain anchored to that directory. Do not change the project
directory to compensate for a renamed overlay.

## Compose inventory

| Previous file                                        | Current file                                   | Responsibility and services                                                                           | Composition / inputs                                                                                                        | Consumers and disposition                                                    |
| ---------------------------------------------------- | ---------------------------------------------- | ----------------------------------------------------------------------------------------------------- | --------------------------------------------------------------------------------------------------------------------------- | ---------------------------------------------------------------------------- |
| `docker/compose/compose.azure-ocr.yaml`              | `docker/compose/compose.cloud.yaml`            | Optional Cloud capability/provider configuration; ocr-service                                         | Standalone composition. Private Azure key path; measured policy path/digest; saved provider                                 | Renamed/moved: cloud_onboarding.py; provider-selection/cloud tests           |
| `docker/compose/compose.ocr-runtime.yaml`            | `docker/compose/compose.runtime.yaml`          | Shared durable runtime/broker/database; ocr-service, ocr-db, g5-broker, ocr-migrate                   | compose.iam.yaml; extends compose.yaml. SD6_LOCAL_* roots; OCR/migrator env files; existing feature flags                   | Renamed/moved: Standalone/integration launchers; onboarding tests            |
| `docker/compose/compose.compatibility-v4.local.yaml` | `docker/compose/compose.compatibility-v4.yaml` | Frozen compatibility revision 4; ocr-service, acl, django                                             | JPEG integration composition. Distinct v4 image/snapshot identity                                                           | Renamed/moved: multiformat/control.py; retained evidence                     |
| `docker/compose/compose.yaml`                        | `docker/compose/compose.yaml`                  | Base runtime; ocr-service                                                                             | None; default target multiformat. Optional OCR env file, HTTP_PORT                                                          | Kept: Direct Compose; CI builds Dockerfile directly                          |
| `docker/compose/compose.general-ocr.local.yaml`      | `docker/compose/compose.general.yaml`          | General admission profile; ocr-service                                                                | Integration + local OCR. TLS OCR database connection                                                                        | Renamed/moved: multiformat/control.py                                        |
| `docker/compose/compose.ocr-enabled.local.yaml`      | `docker/compose/compose.local-ocr.yaml`        | Local OCR engine and result materialization; ocr-service, acl, django                                 | Single-project integration. Retained signed/profile inputs                                                                  | Renamed/moved: multiformat/control.py; historical integration commands       |
| `docker/compose/compose.jpeg-enabled.local.yaml`     | `docker/compose/compose.jpeg.yaml`             | JPEG-capable versioned profile; ocr-service, acl                                                      | Integration + local OCR + General. Pinned image/snapshot assets                                                             | Renamed/moved: multiformat/control.py                                        |
| `docker/compose/compose.iam.yaml`                    | `docker/compose/compose.iam.yaml`              | Standalone IAM; postgres, keycloak                                                                    | Standalone or before runtime. KEYCLOAK_* TLS/client/database inputs                                                         | Kept: IAM runbook; Docker launcher; onboarding tests                         |
| `docker/compose/compose.compatibility-v2.local.yaml` | `docker/compose/compose.compatibility-v2.yaml` | Frozen compatibility revision 2; ocr-service, acl                                                     | JPEG integration composition. Distinct v2 image/snapshot identity                                                           | Renamed/moved: Retained compatibility runbooks; no CI consumer found         |
| `docker/compose/compose.multiformat.local.yaml`      | `docker/compose/compose.multiformat.yaml`      | Multiformat worker/converters/dependencies; ocr-service, acl, django, tika, gotenberg, ocr-converters | v4 integration; service definitions also extended by standalone. Converter TLS files; measured manifest digest; input roots | Renamed/moved: Standalone launcher; multiformat/control.py; onboarding tests |
| `docker/compose/compose.keycloak.yaml`               | `docker/compose/compose.keycloak.yaml`         | Optional authenticated diagnostics; ocr-service                                                       | compose.yaml. Authentication__*, ConnectionStrings__OcrDb, KEYCLOAK_CA_CERT_FILE                                            | Kept: IAM diagnostic runbook                                                 |
| `docker/compose/compose.compatibility-v3.local.yaml` | `docker/compose/compose.compatibility-v3.yaml` | Frozen compatibility revision 3; ocr-service, acl                                                     | JPEG integration composition. Distinct v3 image/snapshot identity                                                           | Renamed/moved: Retained compatibility runbooks; no CI consumer found         |
| `docker/compose/compose.ocr-dev.yaml`                | `docker/compose/compose.standalone.yaml`       | Independent operational composition; Nine definitions including profile-only migrator                 | IAM + runtime; extends multiformat services. Generated state; SD6_IAM_PORT; Broker__RequestStream                           | Renamed/moved: scripts/docker/deployment.py; onboarding/cloud tests          |
| `docker/compose/compose.local-integration.yaml`      | `docker/compose/compose.integration.yaml`      | Retained single-project integration; OCR + ACL + django + own legacy/database/broker + IAM            | Base + IAM; extends shared runtime. Reviewed private inputs/artifacts; explicit G5/selection flags                          | Renamed/moved: docker/local-compose.sh; multiformat/control.py               |

New `compose.retained-resources.yaml` contains external-volume/network bindings only.
It is selected solely through integrity-protected migration metadata, never for fresh
setup. Its required `SD6_RETAINED_PROJECT` has no machine-specific default.
The full discovered variable/profile/extends/consumer inventory and private resolved
model comparisons are session evidence, not runtime dependencies. No OCR CI job
references the renamed Compose files: `.gitlab-ci.yml` still builds the unchanged
Dockerfile `multiformat` target; focused infrastructure tests now use the new paths.

## Fresh Local operation

From this repository, after prerequisites in the main README:

```bash
./scripts/docker/setup.sh
./scripts/docker/config.sh
./scripts/docker/build.sh
./scripts/docker/up.sh
./scripts/docker/status.sh
./scripts/docker/logs.sh
./scripts/docker/stop.sh
```

Each command must succeed before the next. Build and start remain separate. Setup
uses private state outside the source tree, generates protected inputs and preserves
existing state. Stop retains containers, volumes, networks and private inputs.
See the [main README](../README.md#optional-azure-cloud-ocr) for UI-driven Azure
configuration and explicit submission authorization. Normal Local onboarding needs
no Azure credentials or policy. For optional Paperless integration, finish Local
onboarding, then follow the Paperless runbook below. Existing realms need the
[configuration scope migration](keycloak/README.md#azure-administration-scope-migration).

The earlier v4 build blocker is resolved with an exact frozen build artifact and a
scoped AST gate against the documented source; see [its maintenance policy](compatibility/README.md).
The frozen manifest and its hash remain unchanged. The unified image, measured Local
target and source-copy standalone/integrated Local onboarding have been qualified.
Historical v2/v3 profiles retain their distinct identities and are not qualified by v4.

`build.sh` pulls dependency images with `--policy missing`. This supports fresh hosts
while preserving cached tags; it does **not** check whether a tag has been updated.
For an intentional dependency-image refresh, after reviewing the existing references,
run from this repository with the same state override:

```bash
PYTHONPATH=scripts/docker python3 -B - <<'PY'
import deployment as d
d.check()
d.docker(*d.compose_without_azure('pull', '--policy', 'always',
    'postgres', 'keycloak', 'ocr-db', 'g5-broker', 'tika', 'gotenberg'), show=True)
PY
```

This does not start or recreate containers. Record the resolved image IDs/digests
before a separately reviewed update. Digest-pinned images stay pinned; version tags
may resolve to new bytes. Requalify affected images and measured policies before use;
a cached build is not evidence of a registry refresh.

## Network and persistent-resource ownership

OCR PostgreSQL owns jobs, provider execution, outbox and recovery state; IAM PostgreSQL
owns Keycloak identities/configuration; Valkey owns event-stream/AOF data. Do not query
another component's database as an integration mechanism.

| Logical volume | Existing physical volume   | Consumer / mount             |
| -------------- | -------------------------- | ---------------------------- |
| ocr-database   | sd6-ocr-dev_ocr-database   | ocr-db /var/lib/postgresql   |
| g5-broker-data | sd6-ocr-dev_g5-broker-data | g5-broker /data              |
| iam-data       | sd6-ocr-dev_iam-data       | postgres /var/lib/postgresql |

Artifacts, certificates, signing/trust inputs and provider checkpoints outside those
volumes stay at their original private bind paths. Logical networks are `g5`, `iam`,
`ocr-database`, `iam-database`, `conversion`, `tika-conversion`, `gotenberg-conversion`.
The database/broker/conversion isolation is unchanged; only Keycloak publishes its
existing loopback port (default 19443 for this launcher). OCR publishes no host port.
Paperless explicitly joins only the OCR integration networks. DNS names `ocr-db`,
`postgres`, `keycloak`, `g5-broker` and `ocr-converters` retain their existing TLS meaning.

Fresh volumes/networks use the chosen project prefix. Existing deployments retain
their recorded names. During the migration below, those physical resources remain
external under their old names; no copy or empty replacement volume is created.
Historical image tags are also preserved because measured recovery policies bind
immutable images. New deployments use `ocr/ocr-service:local` and `ocr/migrate:local`.

The broker stages its existing TLS key and generated policy ACL in private
`/run/ocr-broker` tmpfs (64 KiB, directory 0700, files 0600, Valkey ownership).
Its root entrypoint regenerates them before dropping privileges through the original
image entrypoint. Read-only source binds, TLS/authentication and grants remain enabled.
This avoids overwriting Valkey-owned files in sticky `/tmp` after restart. Only these
derived files are ephemeral; `/data` remains the separate persistent AOF volume.

## Existing integrated installation: migration and rollback

This procedure is prepared for the inspected, independently managed two-project
installation. **It has not been applied.** Default helper invocation only plans;
`--apply` changes backed-up private project metadata and never operates containers.
It refuses live source/target containers, occupied target projects, foreign/missing
resources, interrupted provider transitions or a previous migration journal. A pending
metadata transaction blocks ordinary operation until rollback. Review and authorize
downtime and verified data/state backups before executing the stop/apply/start steps.
Do not export new project overrides against the old saved state.

From the parent containing both repositories (or use absolute script paths):

```bash
# Read-only plans; safe while the current system remains running.
./ocr-service/scripts/docker/migrate-project.sh --to ocr
./paperless-ngx/scripts/docker/migrate-project.sh --to paperless

# AFTER explicit downtime authorization: quiesce imports and applicable Cloud
# submissions through the existing guarded flow. Never force unresolved work.
./ocr-service/scripts/docker/pause-submissions.sh
./ocr-service/scripts/docker/stop-apps.sh
./paperless-ngx/scripts/docker/stop.sh
./ocr-service/scripts/docker/stop.sh
```

After both projects are stopped, make verified local backups of all nine named
volumes and both complete private state/artifact trees. Keep protected backups outside
source repositories. For example, on the same infrastructure with the already
available Alpine image, without pulling or exposing database credentials. Select
a protected persistent backup directory on this infrastructure before downtime;
do not rely on temporary storage for the original installation's recovery copy:

```bash
umask 077
backup_dir=$(mktemp -d "${SD6_BACKUP_ROOT:?Set an existing protected backup directory}/sd6-compose-backup.XXXXXX")
ocr_project=$(./ocr-service/scripts/docker/project.sh)
paperless_project=$(./paperless-ngx/scripts/docker/project.sh)
ocr_state=$(./ocr-service/scripts/docker/paths.sh)
paperless_state=$(./paperless-ngx/scripts/docker/paths.sh)
tar --acls --xattrs --numeric-owner -cpf "$backup_dir/private-state.tar" \
  "$ocr_state" "$paperless_state"
tar -tf "$backup_dir/private-state.tar" >/dev/null
for volume in $(docker volume ls -q --filter "label=com.docker.compose.project=$ocr_project") \
              $(docker volume ls -q --filter "label=com.docker.compose.project=$paperless_project"); do
  docker run --rm --pull=never --network none --read-only \
    --mount "type=volume,src=$volume,dst=/source,readonly" \
    --mount "type=bind,src=$backup_dir,dst=/backup" \
    --entrypoint /bin/sh alpine:3.20 -ec \
    'umask 077; tar -cpf "/backup/$1.tar" -C /source .; tar -tf "/backup/$1.tar" >/dev/null; chown "$2:$3" "/backup/$1.tar"' \
    -- "$volume" "$(id -u)" "$(id -g)"
done
(cd "$backup_dir" && sha256sum ./*.tar > SHA256SUMS && sha256sum -c SHA256SUMS)
```

Require successful commands, exactly nine volume archives and one private-state
archive, sufficient disk space, and complete access to all private-state inputs.
If archive creation reports unreadable data, stop before migration and use a reviewed
privileged backup preserving owners, ACLs and xattrs. Confirm the Alpine image is
available before downtime. Archive listing and checksums verify archive integrity;
they do not prove database restorability. Rehearse restoration into **new isolated
volumes/state**, preserving original resources, and validate PostgreSQL, broker AOF,
documents/users and private-file grants before authorizing the metadata switch.
Never test a restore by overwriting the original volumes or private state.

Preserve any external artifact root separately if it is not under the saved state
directories. Metadata snapshots alone are not database/document backups. The helper
keeps private metadata snapshots in `project-migration-backup/`; their content must
never be published. Both original Docker projects and all physical resources remain.

```bash
./ocr-service/scripts/docker/migrate-project.sh --to ocr --apply
./paperless-ngx/scripts/docker/migrate-project.sh --to paperless --apply
./paperless-ngx/scripts/docker/integrate.sh --refresh-provider
./ocr-service/scripts/docker/config.sh
./paperless-ngx/scripts/docker/config.sh

# Review resolved model privately: old external volume/network names and the
# original measured images must be selected. Start OCR before Paperless.
./ocr-service/scripts/docker/up.sh
./ocr-service/scripts/docker/status.sh
./paperless-ngx/scripts/docker/up-integrated.sh
./paperless-ngx/scripts/docker/status.sh
```

No rebuild, credential rotation, repinning or real Azure submission belongs to the
rename procedure. Validate all nine mounts, users/documents, durable jobs/provider
states/outbox, identities, broker recovery, TLS readiness and one separately authorized
synthetic Local request through final Paperless materialization. Do not infer E2E
success from container health. Resume Cloud submissions only under their own approval.

If any validation fails, stop the **new** applications/projects first, retaining their
data, then restore only the backed-up metadata and refresh integration:

```bash
./ocr-service/scripts/docker/stop-apps.sh
./paperless-ngx/scripts/docker/stop.sh
./ocr-service/scripts/docker/stop.sh
./paperless-ngx/scripts/docker/migrate-project.sh --rollback
./ocr-service/scripts/docker/migrate-project.sh --rollback
./paperless-ngx/scripts/docker/integrate.sh --refresh-provider
./ocr-service/scripts/docker/config.sh
./paperless-ngx/scripts/docker/config.sh
./ocr-service/scripts/docker/up.sh
./ocr-service/scripts/docker/status.sh
./paperless-ngx/scripts/docker/up-integrated.sh
./paperless-ngx/scripts/docker/status.sh
```

Rollback restores the exact original ready/connector metadata bytes after checking
snapshot digests and stopped projects. New stopped containers remain for inspection;
neither project may run concurrently against the shared persistent resources. If
ordinary stop/configuration is unavailable, stop only explicitly identified containers
by inspected Compose labels before metadata rollback. Do not delete volumes, run
prune, `down -v`, or automatically retry an uncertain admitted request.

## Portability and retained workspace launchers

Independent OCR operations require only this repository. A conventional sibling layout
is convenient for integration, not mandatory. `SD6_PAPERLESS_REPOSITORY` points OCR's
guarded cross-application tooling at another Paperless checkout; also supply its
`SD6_PAPERLESS_STATE` when using a nondefault state. Paperless accepts
`SD6_OCR_REPOSITORY` for initial discovery and records the actual selected OCR state.
The source-only packager accepts explicit repository paths; see the Paperless runbook
for its optional ACL build context.

The workspace `run-kikiki-compose.sh` is a historical, unmodified script. It references
a temporary `/tmp` overlay and former paths and is not an official entry point or a
clone dependency. Current two-project operation uses `scripts/docker/` in each repo;
retained single-project scenarios use the repository launchers above.

<a id="refactor-qualification"></a>

## Refactor qualification — 2026-11-27

This is bounded local qualification on Linux/rootful Docker, using ordinary source
copies with new private state, synthetic documents and separate Compose projects.
It is not a Git-clone, full CI, production or security-acceptance claim.

| Area                                | Result and scope                                                                                                                                                                                                                                                                                                                        |
| ----------------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Source builds                       | BUILD VERIFIED: Paperless, ACL, OCR final/default, multiformat, measured multiformat-local/manifests, migration and current Cloud target. Unchanged build-input evidence was reused; the Cloud target was rebuilt after the v4 correction.                                                                                              |
| Independent onboarding              | RUNTIME VERIFIED: standalone Paperless authentication/ingestion/restart persistence and standalone eight-service OCR readiness on independent synthetic state.                                                                                                                                                                          |
| Integrated Local                    | RUNTIME VERIFIED: three authenticated API uploads completed through ACL, TLS/signed streams, durable jobs/outbox and canonical materialization; request/correlation identities match, receipts are received and intakes applied.                                                                                                        |
| Broker lifecycle                    | PASS: restart, stop/up and recreation regenerate private tmpfs staging with the same AOF volume; TLS, owner-only files and broker grants retained.                                                                                                                                                                                      |
| Integrated persistence              | PASS: exact durable rows, documents/text/users, IAM identities, physical volumes, images and network topology preserved across restart, migration and rollback; no duplicate jobs/reapplication. The intake path has zero application-table rows; its evidence is the applied intake and received receipt.                              |
| Synthetic project migration         | PASS: both projects changed identities, reused nine physical volumes and existing networks, regained readiness/authentication and processed another Local request. Rollback retained that new document/job and restored the original synthetic identities. Sole-project volume consumers verified; all owned synthetic stacks stopped.  |
| Cloud configuration/offline runtime | PASS: actual measured unified image/policies and helper integrity; 11 completed synthetic jobs including PDF/text, EML/PNG/XLSX, Off, Force and PDF/A-2; signed publication/receipt before ACK, 503 recovery and provider-default switches preserve admitted provider identity. Five POSTs targeted only the internal Azure substitute. |
| Cloud durable restore               | PASS: actual PostgreSQL dump/restore, with matching fingerprints for jobs, job_providers, outbox, provider_executions, provider_payloads, checkpoint_capacity, provider_rate and schema_migrations.                                                                                                                                     |
| Real Azure E2E                      | NOT EXECUTED: no real Azure request, credential change or quota consumption in this intervention.                                                                                                                                                                                                                                       |
| Final infrastructure regression     | PASS: 95 tests run, 94 passed, one opt-in Docker trust test SKIPPED, zero failures. The focused 17-pass suite is a subset. Sandbox prerequisite failures remain separate historical evidence; the successful run used required ACL/socket access.                                                                                       |
| Original installation               | NOT MIGRATED / PENDING AUTHORIZATION: 14 original container IDs/images/start times/restart counts/mounts/networks and nine original volumes preserved. Read-only plans retain the original physical resources and image namespace.                                                                                                      |

Measured synthetic downtime was 338.37 seconds for migration including archive
creation, and 299.89 seconds for rollback. These are not original-installation downtime
guarantees; original backup size/restore validation and host contention remain factors.
Synthetic volume/private-state tar archives were listed and checksummed; original
data/state backup and restore rehearsal still belong to the authorized maintenance
window before applying the original migration.

Current static checks cover 62 Shell scripts, 19 Python files and 39 local file targets
in five README files, with no failures/missing targets. All 1,598 protected source,
contract and dependency baseline hashes remain unchanged. Historical 26-combination
Compose comparisons retain their original scope; the later health grace, broker tmpfs
and retained-resource models additionally have current configuration/runtime evidence.
The full extension matrix, CI/coverage and designated human/security review were not
repeated or self-approved. File inclusion in a future commit/clone must be checked by
the user; include the frozen v4 helper, verifier and required canonical JSON assets.

## Retained deployment guidance and historical checkpoints

The notes below preserve earlier configuration/evidence boundaries. Their scoped
approvals do not establish new runtime or security acceptance for this refactor.

## Workspace hygiene and retained build inputs

Local virtual environments and caches, confirmed .NET build/test output and editor
backups are not source/build inputs. Keep them outside published source contexts or
exclude them using the existing ignore files; never hide fixtures, contracts, dependency
locks or evidence. Before cleanup, check references, unique content and active use.
Any necessary localized backup belongs outside repositories. Preserve `.local` runtime
state, export trees, held document artifacts and private `.env`/credential files.

The C#/.NET service uses legitimate external Python OCR dependencies, preparation/
extraction helpers and test automation. `contracts/multiformat-requirements.txt`, the
three `Engines/*.py` helpers, `docker/multiformat/`, its launcher, qualification fixtures
and tests have functional build/runtime/test references; they are not disposable local
environments. Do not port or remove them as hygiene. Preserve versioned G5/profile/vector
assets and all image manifests. The multiformat launcher references the JPEG,
compatibility-v4 and multiformat overlays; v2/v3 and the original manifest retain historical/pin obligations.
No configuration consolidation or Docker topology change is authorized by cleanup.

For functional restrictions and future priorities, read the complete
[compatibility master](../../specs/migration/ocr/ocr-compatibility-and-restrictions-master.md)
and latest owner amendments (§§23–26). Earlier PDF-only, retained-local-extraction and
environment-label prerequisites are historical for the approved remote scope. Frozen
profiles, actual TLS/trust, finite limits and durable recovery remain mandatory. Current
hygiene documentation does not qualify images, resolve incidents or authorize deployment.

## Existing deployment guidance and historical checkpoints

The [2026-11-20 restriction cleanup](../../specs/verification/production-restriction-remediation.md)
removes synthetic/General isolation declarations as processing prerequisites.
General configurations use `Engine__Profile=General`, verified PostgreSQL TLS,
the existing TLS broker roles, G3 trust, artifact storage and G5 admission settings.
`Broker__IsolatedGeneral` and `Database__IsolatedGeneral` are no longer required.
The historical plaintext exception remains limited to explicitly isolated synthetic
tests and is rejected for General, including diagnostics-only composition.

For Django, select the implemented `PAPERLESS_OCR_SERVICE_PROFILE` explicitly:
`general-pdf`, `general-document` or `general-multiformat`. General needs no synthetic
document IDs, task IDs, fixture hashes or frozen snapshot file. Keep
`OCR_SERVICE_MICROSERVICE=false` until separately approved activation. The public
selector derives intake/reprocess selection; `PAPERLESS_OCR_I8_INTAKE_ENABLED` is
not an additional requirement when that selector is configured. G1 coordination,
authenticated connector, finite budgets and artifact paths remain mandatory.
`PAPERLESS_OCR_I8_ENVIRONMENT` namespaces durable ingress/recovery identities;
`Trust__Environment` binds signed events. Preserve their existing values for
retained work; neither is a synthetic-document enrollment switch.

Rebuild changed service assemblies and export their measured multiformat manifest
before deployment. Existing saved requests and old engine identities must not be
repinned. The cleanup does not qualify a new image or authorize a restart. Current
verification reports Docker socket denial, unreadable converter TLS files for the
configured gateway UID/GID, and separate diagnostics regressions.

For the explicitly requested existing-stack multiformat preparation, see the
[opt-in local multiformat runbook](multiformat/README.md). Its dedicated launcher
uses the existing private inputs/project and durable overlays, validates without
starting, and keeps builds/startup separate. Current preparation is not deployment
approval; the default launcher and image target below remain unchanged.

All active Compose definitions are in `docker/compose/`. Run commands from the OCR
Service repository root, with existing reviewed private configuration. Standalone
base commands retain their repository-root build context. The isolated integration
builds repository source through Dockerfile-specific allowlists, with an additional
database migration image target. It requires no temporary build-context directory.

| File                                                                 | Purpose                                                                                             |
| -------------------------------------------------------------------- | --------------------------------------------------------------------------------------------------- |
| [compose/compose.yaml](compose/compose.yaml)                         | OCR base service; repository-root build context and optional root `.env` injection                  |
| [compose/compose.keycloak.yaml](compose/compose.keycloak.yaml)       | Official diagnostics overlay; combine after the base file                                           |
| [compose/compose.iam.yaml](compose/compose.iam.yaml)                 | Standalone existing Keycloak/PostgreSQL stack; separate IAM project and private environment         |
| [compose/compose.integration.yaml](compose/compose.integration.yaml) | Isolated Django → ACL → OCR preparation; combine after base and IAM, always with `-p sd6-ocr-local` |
| [keycloak/ocr-realm.json](keycloak/ocr-realm.json)                   | Unchanged official realm imported by IAM Compose                                                    |

The optional [compatibility revision 2 overlay](compose/compose.compatibility-v2.yaml)
and [candidate manifest](manifests/engine-manifest-image.compatibility-v2.json) bind
the corrected host/helper without overwriting the original manifest or activating
a backend. Candidate image qualification and retained old-pin disposition are
mandatory before applying it. The [consolidated verification and owner commands](../../specs/verification/general-ocr-compatibility.md#manifest-integrity-rebuild-deployment-and-e2e-commands)
cover the coordinated Django/OCR rebuild, isolated engine tests and conditional
deployment; no existing container was restarted by this correction.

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

## Public integration contracts

The optional Paperless integration uses the sibling repository's canonical
`paperless-ngx/contracts/ocr/` catalog. Source packaging and retained integration
Compose files use that public path; no `specs/` directory is needed. Independent
OCR continues to use its unchanged, digest-pinned `contracts/catalog/` and
`contracts/runtime/` distribution. See the
[deployment verification record](../../paperless-ngx/docker/contract-deployment-verification.md)
in the paired Paperless checkout. The normal standalone onboarding commands are
unchanged.

## UI-driven Azure configuration and upgrades

Use the existing Paperless Remote OCR fields and explicit Cloud authorization.
The application control plane uses authenticated HTTPS; OCR events remain unchanged.
Local is the default without Azure credentials. No terminal Azure provisioning,
manual policy generation or provider activation is required on a fresh installation.

OCR Service encrypts Azure versions in its own PostgreSQL database. Its automatically
created Data Protection keys persist in the private `azure-keyring` volume mounted
at `/var/ocr-secrets`. Back up and restore that volume together with the OCR database.
Host/root access to both permits decryption; this is local deployment secret storage,
not an external KMS. Losing the key ring makes retained credentials unrecoverable.
Never publish it, put it in images, or remove it as cleanup.

Normal `up.sh` verifies the new IAM scopes before recreating applications. Fresh
realms import them automatically; existing realms use the additive
[operator IAM upgrade](keycloak/README.md#azure-administration-scope-migration).
It requires a separate administrator token, not new Azure terminal provisioning.
No runtime identity receives realm-management permissions.

The explicit OCR migrator applies checksum-verified migration **005**, adding the
service-owned encrypted policies, active revision and idempotency records. Existing
jobs and earlier migration digests remain unchanged. Integrated Paperless startup
applies Django **0017**, which adds non-secret accepted-configuration metadata.
Neither migration was applied to the active environment during this task.

Historical `azure.env`, key files and measured policy mounts are compatibility inputs
only. Fresh startup requires none of them. Existing mounted policy/key material is
imported encrypted once; it cannot replace a UI-managed revision or authorize new
submissions. Files and historical policy evidence are never deleted automatically.
New admission uses the active authorized policy; admitted jobs retain their own
immutable policy/credential version. Application-image updates refuse unfinished,
unpublished or review-held work. Drain or resolve it on its original trusted image.

Administrative retry records contain an encrypted request fingerprint, not another
copy of the API key. An inactive credential value is erased only after the configured
checkpoint terminal-retention period and when no unfinished, recently completed,
unpublished or review-held job needs it. Immutable policy evidence stays available.
A periodic sweep performs this independently of configuration saves. Backups retain
their own security/retention obligations. Local selection retains the active encrypted
credentials; switching back requires explicit authorization.

### Focused verification of the UI configuration change

Observed on November 27, 2026, using synthetic credentials and isolated fixtures:

- OCR solution and ACL solution: compiled, zero warnings/errors.
- Angular application: `ngc -p tsconfig.app.json --rootDir src`; configuration component
  and service: 15 tests passed.
- Django configuration API and credential tests: 50 tests and ten subtests passed;
  migration consistency: no changes detected. A separate transport regression checks
  configuration/policy scopes and correlation headers. Combined final API/transport and
  Python contract-parity run: 868 tests and 12 subtests passed. G5 .NET contracts: 986 passed.
- Configuration and General routing, including UI Local overriding a historical Azure
  environment setting: 45 tests and two subtests passed; legacy resolution preserved.
- OCR administration JWT and provider composition: 31 tests passed; ACL configuration
  transport/permission and connector authentication: 29 passed. One additional runtime
  dependency-injection test passed without Azure credentials or a static Cloud policy.
- PostgreSQL migration, encryption, recreation, rotation, revisions, idempotency,
  retention, historical imports and durable execution tests: 36 passed in an isolated temporary server.
- Azure SDK/recovery/preparation/SSRF regressions: 108 passed with offline HTTP fixtures.
- Existing provisioning fixtures: 13 Cloud onboarding and 16 provider-selection tests
  passed; 25 general onboarding tests passed, one existing opt-in container test skipped.
- IAM upgrade: five isolated fixtures passed. No active realm was changed.

Initial checks exposed the UI retry/authorization defects, dynamic-form compiler
typing, duplicate measured utility paths, stale migration inventory and configuration
response expectations; the affected checks passed after
correction. Sandbox socket/ACL restrictions required approved execution outside the
sandbox. Native compiler checking used an explicit TypeScript 6 root directory;
frontend dependencies were installed from the unchanged lockfile.

These are component/offline boundary checks, not an integrated Docker or real Azure
E2E claim. Updated-image deployment, real Azure E2E and post-publication fresh-clone
verification remain **NOT RUN**. Existing runtime and the separate verification
workspace were preserved. Critical review of authentication, authorization, encrypted
storage, SSRF filtering, credential retention and IAM upgrade remains a human gate.
