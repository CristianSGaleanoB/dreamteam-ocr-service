CREATE TABLE ocr_service.provider_rate (
    resource_key text PRIMARY KEY CHECK (resource_key ~ '^[a-f0-9]{64}$'),
    next_submit_at timestamptz NOT NULL,
    next_read_at timestamptz NOT NULL,
    credential_revision integer NOT NULL CHECK (credential_revision > 0),
    authentication_blocked boolean NOT NULL DEFAULT false
);
REVOKE ALL ON ocr_service.provider_rate FROM PUBLIC;
