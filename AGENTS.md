# OCR service: agent rules

These rules narrow the root instructions; read only task-relevant context.

## Git operations are exclusively user-owned

The [root Git prohibition](../AGENTS.md#git-operations-are-exclusively-user-owned)
applies to every task here, including indirect tool/script access. Use ordinary files
for inspection; ask the user for any required version-control information.

## Responsibility and reading order

This environment owns the independent OCR implementation: internal architecture,
components/dependencies, configuration, local tests and service-specific decisions.
Keep its implementation specifications in `specs/`. Services must not depend on
legacy internal models or acquire authority over canonical document permissions.

Start with `../AGENTS.md`, this file, local/root `status.md`, and the relevant local
specification. Shared planning: `../specs/migration/ocr/README.md`; contracts:
`../specs/contracts/ocr/README.md`; research: `../analysis-artifacts/pocs/README.md`.
Local PoC evidence stays in `pocs/f052-keycloak/`; it is indexed globally without
becoming production security or integration approval.

## .NET implementation conventions

- Follow [shared engineering rules](../AGENTS.md#engineering-quality) and the
  [TDD workflow](../process.md#development-workflow). Inspect existing implementations
  before adding code; implement only the authorized card and stop for review.
- Preserve Clean Architecture dependency direction: Domain remains independent;
  Application depends on domain concepts and boundary interfaces; Infrastructure
  implements adapters; the API/host composes dependencies. Do not introduce dependencies
  from Domain/Application onto hosts, infrastructure or legacy internals.
- Use constructor injection and the existing .NET DI container with appropriate lifetimes;
  avoid service locators, manual singletons and global mutable state. Add interfaces only
  at meaningful seams, not for every class.
- Follow existing C# naming, nullable and build conventions. Use `async`/`await` for
  asynchronous work; propagate `CancellationToken` through application calls, adapters,
  I/O and engine execution/cleanup. Do not swallow cancellation or interpret an uncertain
  published request as permission to replay legacy work.
- Bind deployment settings to strongly typed options and validate required values at
  startup with `ValidateOnStart`. Reuse existing sections and environment-variable binding;
  follow [shared configuration rules](../AGENTS.md#configuration).
- Add tests to the appropriate existing `tests/OcrService.*.Tests` project by layer;
  preserve unit/contract/integration boundaries. The behavior guide and isolated harnesses
  provide scoped evidence, not substitutes for discovered automated tests or legacy comparison.
- C# XML triple-slash documentation, such as `/// <summary>...</summary>`, is recommended
  only when it explains a meaningful contract, constraint or behavior beyond names/types.
  Avoid redundant comments and style-only rewrites; do not enable documentation-generation
  build settings incidentally.
- Security and messaging integration follow the selected card's approved contracts and
  [readiness gates](../specs/migration/ocr/risks-and-decisions.md#implementation-readiness-gate-2026-11-03).
  Apply the [Keycloak workflow](../process.md#development-workflow) only where required;
  PoC identities, native broker grants and proposed scopes are not production authorization.

## Preservation and evidence

Legacy business logic is protected. Documentation organization does not authorize
changes to legacy, ACL, OCR or experimental source, tests, executable contracts,
builds, runtime configuration or infrastructure. Do not copy PoC code into another
environment. A successful PoC is experimental evidence within its stated boundary;
it does not prove production readiness, verified legacy behavior or ADR acceptance.
Preserve PROPOSED, APPROVED, IMPLEMENTED, VERIFIED, NOT VERIFIED and BLOCKED,
including bounded approvals and remaining human/security/activation gates.

## OCR compatibility planning

Before planning input-format expansion or restriction refactoring, read the complete shared
[compatibility and restrictions master](../specs/migration/ocr/ocr-compatibility-and-restrictions-master.md).
It is the primary reference for functional restrictions and future priorities. Its latest
explicit owner amendments supersede earlier temporary limits within their stated scope.
§§23–24 approve independent service/dependency processing of all 24 legacy extensions
plus compatible Markdown, with additive versioned contracts; source is implemented,
full runtime compatibility is not verified. PDF-only/PDF-JPEG and retained-local-extraction
recommendations are historical for that remote scope; old profiles stay immutable and
legacy-selected work retains its original handlers. §§25–26 supersede obsolete
synthetic/General environment declarations, preserving actual TLS/trust safeguards.
I1–I9, accepted ADRs and approved contracts remain the foundation. Distinguish frozen
synthetic restrictions from General processing; preserve security, integrity, finite
budgets and durable recovery. Proposed removal grants no implementation permission.
Implement only an explicitly authorized bounded task and update the master's affected
restriction IDs, decisions, evidence and status for each compatibility change. Runtime
activation and real-document handling require their own applicable authorizations.

Application/domain/infrastructure coordination remains C#/.NET. Referenced Python
OCR dependencies, bounded preparation/extraction helpers and test/automation scripts
are distinct from a parallel application or ACL; do not delete or port them merely
because of their language. Keep locks, synthetic fixtures and qualification evidence.
Exclude local `.venv`/`venv`, caches and confirmed build output from source/build
contexts. Check references, uniqueness and active use before cleanup; preserve any
uncertain candidate and never remove `.local` runtime state or document artifacts.
Hygiene/documentation work grants no functional refactoring or restriction-removal scope.
