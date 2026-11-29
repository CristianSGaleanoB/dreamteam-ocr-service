# Official Keycloak component

Authority: the [accepted owner directive](../../../specs/ADRs/adr-ocr-csharp-acl-owner-directive.md).
Keycloak is an official application component. The existing ASP.NET Core JwtBearer
implementation remains the OCR resource server; its DRAFT/Critical-review state is not
changed by moving configuration out of the PoC/demo directories. No Python ACL or
legacy user-login migration is introduced.

## Configuration and policy

`../compose/compose.iam.yaml` reuses the existing Keycloak 26.8.1/PostgreSQL 18.4 setup, with TLS-only
loopback publication and persistent IAM data. `ocr-realm.json` retains realm `ocr-svc6`,
the existing positive clients `ocr-svc6-acl` / `ocr-svc6-operator`, RS256, 60-second
access tokens and optional `ocr.status.read`. Negative-test clients are excluded.
Each client receives its own privately supplied credential. `ocr.admin` remains reserved
and is not assigned here. Browser/password/implicit client flows remain disabled.

The bounded P-I5-IAM addition registers confidential machine client `paperless-django-ocr`,
audience `paperless-acl` and optional `ocr.dispatch`. It uses its own
`KEYCLOAK_DJANGO_CLIENT_SECRET`; the two diagnostics clients retain their original
audience and scopes. The new credential is required by the Compose template and must
be supplied privately; no existing `.env` or deployed realm is modified automatically.

This is the official baseline configuration. Local runtime evidence is scoped below;
it is **NOT ACCEPTED** and production hardening/activation still requires its own review.
`start` uses the configured TLS/hostname/database settings without development-mode HTTP
defaults. Selecting this startup mode is not production activation. Existing PoC/demo
assets and their evidence are preserved.
The selected OCR diagnostics policy does **not** authorize Django calls to C# ACL.
P-I5-IAM supplies the bounded machine policy, not document authorization. The new C#
receipt-only policy component is a Critical-review draft and is not registered in the
ACL runtime host. The wrapper freeze and runtime integration remain separate work.

## Owner-supplied prerequisites

- Reuse existing IAM/client credentials in a private `iam/.env` (mode 0600), following
  [`iam/.env.example`](../../iam/.env.example); do not overwrite an existing file or regenerate credentials/keys.
  If that private file is absent, run `umask 077` then `cp .env.example .env` from
  `ocr-service/iam/` and complete reviewed values privately.
  Keep this component file separate from the OCR runtime `.env`.
- Existing TLS certificate chain/key with DNS SAN `keycloak`; supply absolute paths
  through `KEYCLOAK_TLS_CERT_FILE` / `KEYCLOAK_TLS_KEY_FILE`. Mounts are read-only;
  Keycloak's UID must be able to read the private key without making it world-readable.
- Existing public CA bundle via `KEYCLOAK_CA_CERT_FILE`; include the OCR DB CA too
  when needed, or use its existing approved certificate mount.
- Existing independent migrated OCR database/runtime credentials, reachable from IAM's
  network; never use the monolith/IAM database. `ConnectionStrings__OcrDb` must retain
  `SSL Mode=VerifyFull` and a restricted role. A missing database needs separate approval.
- Existing OCR image and explicit approved `Authentication__ClockSkewSeconds`,
  `Authentication__MetadataTimeoutSeconds`, `Authentication__RefreshIntervalSeconds`,
  `Authentication__AutomaticRefreshIntervalSeconds`. Valid ranges remain in
  `src/OcrService.Api/DiagnosticsAuthenticationOptions.cs`; this configuration invents no
  production defaults. Provide these to Compose privately through the existing root
  `.env`/environment convention. Do not print resolved Compose configuration.

Keycloak manages its JWT signing keys in its own database. TLS keys and G3 event keys
are independent; neither is supplied to the OCR JWT validator, which uses public JWKS.
If an approved IAM deployment/realm already exists, preserve its issuer, data volume,
credentials and signing keys rather than starting a parallel copy from this baseline.
Any state/storage migration or additional provisioning requires its bounded owner approval.

## Start and inspect after review/prerequisites

Run from `ocr-service/`. Keep the same HTTPS port in both commands (default 18443).
The IAM `.env` holds only IAM settings; the OCR command uses the root service settings.
No application build or test runner is invoked.

```bash
docker compose --env-file iam/.env -p sd6-ocr-iam -f docker/compose/compose.iam.yaml config --quiet
docker compose --env-file iam/.env -p sd6-ocr-iam -f docker/compose/compose.iam.yaml up -d --wait
docker compose -p sd6-ocr-with-iam -f docker/compose/compose.yaml -f docker/compose/compose.keycloak.yaml config --quiet
docker compose -p sd6-ocr-with-iam -f docker/compose/compose.yaml -f docker/compose/compose.keycloak.yaml up -d --no-build ocr-service
```

The OCR override uses `https://keycloak:18443/realms/ocr-svc6`, audience `ocr-service`,
scope `ocr.status.read`, full JWT/HTTPS validation and `SSL_CERT_FILE` for the public
CA. It joins the existing `sd6-ocr-iam_iam` network. Messaging/artifacts/G3 activation
remain off: diagnostics cannot turn incomplete I5/I6 processing on.

From the host, retain the issuer hostname while directing requests to loopback:

```bash
export KEYCLOAK_HTTPS_PORT=18443
curl --silent --show-error --fail --noproxy keycloak --cacert "$KEYCLOAK_CA_CERT_FILE" \
  --resolve "keycloak:${KEYCLOAK_HTTPS_PORT}:127.0.0.1" \
  "https://keycloak:${KEYCLOAK_HTTPS_PORT}/realms/ocr-svc6/.well-known/openid-configuration"
```

Do not substitute `localhost` in the issuer, disable HTTPS validation or delete IAM
volumes to fix a credential mismatch. Keycloak does not reimport an existing realm;
updating its registered credential is a separate reviewed operation.

## Obtain and send a legitimate token

Run the whole pipeline from `ocr-service/`, with shell tracing off. The private form
is piped directly to curl; do not execute the Python producer separately or print the
response/token. The existing operator client uses `client_credentials`, not human login.

```bash
set +x
set -o pipefail
OCR_TOKEN_RESPONSE="$(python3 - <<'PY' | curl --silent --show-error --fail --noproxy keycloak \
  --cacert "$KEYCLOAK_CA_CERT_FILE" --resolve "keycloak:${KEYCLOAK_HTTPS_PORT}:127.0.0.1" \
  --header 'Content-Type: application/x-www-form-urlencoded' --data-binary @- \
  "https://keycloak:${KEYCLOAK_HTTPS_PORT}/realms/ocr-svc6/protocol/openid-connect/token"
from pathlib import Path
from urllib.parse import urlencode
values = dict(line.split('=', 1) for line in Path('iam/.env').read_text().splitlines()
              if line.strip() and not line.lstrip().startswith('#'))
print(urlencode({'grant_type': 'client_credentials', 'client_id': 'ocr-svc6-operator',
                 'client_secret': values['KEYCLOAK_OPERATOR_CLIENT_SECRET'], 'scope': 'ocr.status.read'}))
PY
)" || { unset OCR_TOKEN_RESPONSE; exit 1; }
OCR_ACCESS_TOKEN="$(python3 -c 'import json,sys; print(json.load(sys.stdin)["access_token"])' <<<"$OCR_TOKEN_RESPONSE")"
unset OCR_TOKEN_RESPONSE
read -rp 'Existing synthetic request UUID: ' OCR_REQUEST_ID
printf 'Authorization: Bearer %s\n' "$OCR_ACCESS_TOKEN" | \
  curl --silent --show-error --header @- --write-out '\nHTTP %{http_code}\n' \
  "http://127.0.0.1:${HTTP_PORT:-18081}/ocr/jobs/${OCR_REQUEST_ID}"
unset OCR_ACCESS_TOKEN
```

Keep private template values as simple unquoted `NAME=value` lines for this token
example, or use the existing credential store to supply the same form privately.
Set `HTTP_PORT` explicitly to the actual host mapping; the service root `.env` may
select 8080 instead of 18081. A token expires after 60 seconds: reacquire it.

Public `/health` and `/health/ready` do not execute OCR. `/ocr/jobs/{requestId}` is
protected and returns status only. `/openapi/v1.json` exists in Development only and
uses the authenticated fallback policy when diagnostics are on. There is no HTTP OCR
result endpoint. 401 means token/issuer/audience/RS256/expiry/JWKS trust failed; 403
means `ocr.status.read` is missing. A healthy database can return 404 for an unknown
request; 503 indicates storage availability, not a need to bypass authentication.

Stop only these named projects with the same Compose options and `stop`. Do not
delete volumes or signing keys. Owner review and secure deployment inputs remain
required independently of the disposable runtime verification below.

## Disposable verification of the official configuration

From the workspace root:

```bash
python3 ocr-service/tests/OcrService.Security.Integration.Tests/run-official-iam.py
```

This lane uses **these official Compose and realm files**, without an IAM policy
override or extra negative-test clients. It chooses an available loopback port,
creates a uniquely named temporary IAM project and synthetic client/database credentials,
and generates a one-day test certificate for `keycloak`. Existing private environment
files, keys, identities and credentials are not read or changed. The private test
directory is mode 0700 and private files mode 0600; the mounted key must be readable by
Keycloak's UID 1000 (the verified local host also uses UID 1000).

Prerequisites are Docker Compose and the existing cached Keycloak/PostgreSQL/.NET SDK
images, .NET SDK 10.0.402 with the existing offline package cache, OpenSSL and curl. No
dependencies are installed. Source is copied to ordinary temporary files with source-control
queries and SourceLink disabled. Only the six `OfficialIamAccessTests` cases are selected;
the existing `run-keycloak.py --minimum 5` lane separately selects its original five cases.

The tests verify trusted HTTPS discovery/JWKS, rejection without the test CA, separate
client credentials, exact diagnostics audience/scope, expiration, malformed/tampered/missing
tokens, arbitrary user headers, and absence of the internal application HTTP listener.
ASP.NET Core uses normal HTTPS metadata and certificate validation; no insecure-authority
option or certificate-validation callback is enabled. Test tokens are never printed.

The API test host uses the existing synthetic engine-startup fixture and an empty status
reader spy. Authorized requests return 404 for the absent synthetic job; rejected requests
never call the reader. This proves the official IAM configuration and production JWT
middleware together, **not OCR processing, a live job database, Django integration or
end-to-end result application**. The runner checks nonzero discovery/no skips, scans its
logs for token/credential leakage, deletes only its own Compose project/volume and temporary
private files, and checks pre-existing container state. Public certificates and redacted
logs/TRX remain in its printed `/tmp/official-iam-*` directory for review.

Two runtime defects were reproduced before correction: the import mount target must be
`ocr-svc6-realm.json` for realm `ocr-svc6`, and development startup opened internal HTTP
despite the environment setting. The official configuration now uses that import target
and `start`. See the [service verification record](../../specs/overview.md#official-iam-runtime-verification-2026-11-05)
for exact results, failed attempts, commands and remaining gates.

Final local result (2026-11-05): **6 passed, 0 failed/skipped** in
`/tmp/official-iam-uo7o58pd/official-iam.trx`, including trusted HTTPS, actual token expiry
and refusal of internal HTTP. Owned test resources/private files were removed and
pre-existing containers were unchanged. This supersedes the earlier configuration-only
NOT VERIFIED state for this disposable IAM scope; production deployment, security
acceptance, user federation and authenticated OCR E2E remain unverified or blocked.

References: [Keycloak import naming](https://www.keycloak.org/server/importExport#_import_file_naming_conventions),
[startup modes](https://www.keycloak.org/server/configuration#_starting_keycloak),
[Keycloak TLS](https://www.keycloak.org/server/enabletls),
[hostname](https://www.keycloak.org/server/hostname),
[management](https://www.keycloak.org/server/management-interface),
[.NET Linux trust](https://learn.microsoft.com/en-us/dotnet/standard/security/cross-platform-cryptography).

## I5 machine-client verification (2026-11-06)

The extended existing disposable runner passed **8 tests, 0 failed/skipped**, using
real TLS Keycloak issuance and the existing status-reader fixture. It verifies the
new Django client, optional processing scope, audience/TTL and credential separation;
its tokens cannot access OCR diagnostics. Evidence: `/tmp/official-iam-g2avvkbm/`.
Owned resources/private files were removed and pre-existing containers stayed unchanged.
This does not demonstrate the unregistered C# G5 endpoint or real OCR receipt round trip.
The [connector recovery record](../../../paperless-ngx/specs/ocr-migration-design/verification/i5-csharp-preparation.md#interrupted-connector-recovery-2026-11-06-codex)
records the missing wrapper freeze and remaining runtime work. Critical review and
production deployment/provisioning remain separate human gates.

## Azure administration scope migration

The current realm import defines two narrow optional scopes:

- `ocr.config.manage`: assigned only to `paperless-django-ocr`; includes the additional
  `ocr-service` audience mapper for configuration tokens. The client retains its
  `paperless-acl` audience. Dispatch tokens do not request this scope.
- `ocr.policy.read`: assigned only to `ocr-svc6-acl`, with its existing `ocr-service`
  audience. This identity can read accepted non-sensitive policy metadata, never
  configure credentials or authorize Cloud.

## Search identities (US-55)

The realm import also defines the Search machine identities in `ocr-svc6`:

- `paperless-django-search`: audience `paperless-search-acl`, optional scope
  `search.request` (Django calls the Search ACL with it).
- `paperless-acl-search`: audience `search-service`, optional scope
  `search.query` (the ACL calls the Search Service with it).

Secrets are generated per state (`KEYCLOAK_DJANGO_SEARCH_SECRET`,
`KEYCLOAK_ACL_SEARCH_SECRET`); OCR and Search credentials are never shared.
`up.sh` verifies both grants over certificate-validated HTTPS. States created
before US-55 have no Search identities: verification prints a notice and keeps
the previous OCR-only behavior; regenerate state to enable unified Search.

**Existing realms are not overwritten by startup imports.** Normal `up.sh` verifies
that both existing service clients can obtain the exact required scopes and audiences,
over certificate-validated HTTPS. A missing scope stops startup before application
recreation. Fresh imports already contain the required definitions.

For an existing realm, obtain a short-lived Keycloak administrator access token using
your established operator login (with client/scope management rights for `ocr-svc6`).
Store it in an owner-only ordinary file outside either checkout, with shell tracing off.
From `ocr-service/`, run:

```bash
./scripts/docker/upgrade-iam.sh --admin-token-file /absolute/private/operator-token
./scripts/docker/up.sh
```

The upgrade adds only missing `ocr.config.manage` / `ocr.policy.read` definitions,
the configuration audience mapper, and the two exact optional-client assignments.
It is repeatable after partial failure, preserves users, existing client IDs/secrets,
unrelated scopes and permissions, and refuses conflicting existing definitions.
It never deletes or recreates a realm. No runtime identity receives realm-management
rights. The token file is neither printed nor removed by the script; dispose of it
through your normal credential procedure after use. The configured IAM port and CA
come from the existing private deployment state; TLS SNI remains `keycloak` while
connecting to the loopback publication. Redirects and HTTP are not accepted.

If there is no established administrator, follow Keycloak's
[administrator recovery procedure](https://www.keycloak.org/server/bootstrap-admin-recovery)
in a separately reviewed IAM maintenance window. Its bootstrap command requires all
Keycloak nodes to be stopped. Do not reset the database or grant realm management to
an OCR identity. This task did not create an operator or mutate the active realm.
Keycloak documents why startup imports skip existing realms in its
[import guide](https://www.keycloak.org/server/importExport).

Verification: five isolated realm fixtures cover fresh scope assignment, repeat and
partial upgrades, conflicting definitions, and preservation of unrelated state.
The active IAM realm was not modified. Critical security review remains required;
fixture validation does not establish live-realm or production acceptance.
