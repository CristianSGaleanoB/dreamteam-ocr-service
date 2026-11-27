# Azure administration v1 (Critical-review draft)

Separate control plane; G5 document and result contracts are unchanged.
Django retains configuration permissions. ACL and OCR Service require a validated
RS256 Keycloak token for `paperless-django-ocr`, scope `ocr.config.manage`, audience
`paperless-acl` and `ocr-service` respectively. HTTPS is mandatory on both hops.
The config scope adds the OCR audience only to configuration tokens.

ACL: GET/PUT `/api/ocr/configuration`. Service: GET/PUT `/admin/azure`.
Every request requires `X-Correlation-ID` (UUID). PUT is bounded to 8192 bytes:
`operation_id` (UUID), `expected_revision` (nonnegative integer), `endpoint`
(HTTPS Azure resource root), `api_key` (optional; omission preserves key),
`authorized` (boolean; explicit external-content authorization).
All-asterisk keys are rejected by the service, omitted by Django.

GET returns `revision`, `configured`, `authorized`, `policy_digest`, `endpoint`,
`policy_digests` (retained accepted identities). No credential is returned.
PUT returns the same metadata. 400 = incomplete/invalid input; 409 = concurrent
revision or conflicting operation ID; 503 = persistence/configuration unavailable.
Bodies/errors must never include supplied values. No Azure call validates a save.
A successful save means persisted and measured, not provider connectivity verified.

Updates are serialized by a PostgreSQL advisory transaction lock; operation IDs
are durable idempotency keys. Retrying the same ID/body returns its original result.
A different body using that ID is rejected. A failed/uncertain Paperless save must
be retried with the original ID; it must not be reported as active. Old policies remain available. Inactive encrypted key values are retained while
unfinished, unpublished or review-held work requires them and through the existing
checkpoint retention period; otherwise a periodic sweep erases only the key value.
A new policy permits new admission only while active and explicitly authorized.
Local selection revokes new Cloud admission without deleting keys or policies.

Machine-readable definition: [OpenAPI 3.1](azure-administration.v1.openapi.yaml).
The policy-only GET is `/admin/azure/policies` (ACL `/api/ocr/configuration/policy`),
with `ocr.policy.read` for the exact ACL service identity. Its metadata never includes
keys; ordinary Django processing accesses it through the existing dispatch scope.
