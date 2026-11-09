CREATE TABLE ocr_service.event_identities (
    event_id uuid PRIMARY KEY,
    fingerprint text NOT NULL CHECK (fingerprint ~ '^[0-9a-f]{64}$')
);
CREATE TABLE ocr_service.jobs (
    request_id uuid NOT NULL,
    generation bigint NOT NULL CHECK (generation BETWEEN 1 AND 9007199254740991),
    request_body text NOT NULL CHECK (octet_length(request_body) <= 65536),
    fingerprint text NOT NULL CHECK (fingerprint ~ '^[0-9a-f]{64}$'),
    state text NOT NULL DEFAULT 'pending' CHECK (state IN ('pending', 'leased', 'completed')),
    revision bigint NOT NULL DEFAULT 0 CHECK (revision >= 0),
    lease_token uuid,
    lease_owner text,
    lease_until timestamptz,
    outcome_body text,
    outcome_fingerprint text,
    outcome_event_id uuid UNIQUE REFERENCES ocr_service.event_identities(event_id),
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY (request_id, generation),
    CHECK ((state = 'leased' AND lease_token IS NOT NULL AND lease_owner IS NOT NULL AND lease_until IS NOT NULL)
        OR (state <> 'leased' AND lease_token IS NULL AND lease_owner IS NULL AND lease_until IS NULL)),
    CHECK ((state = 'completed' AND outcome_body IS NOT NULL AND outcome_fingerprint IS NOT NULL AND outcome_event_id IS NOT NULL)
        OR (state <> 'completed' AND outcome_body IS NULL AND outcome_fingerprint IS NULL AND outcome_event_id IS NULL)),
    CHECK (outcome_body IS NULL OR octet_length(outcome_body) <= 65536),
    CHECK (outcome_fingerprint IS NULL OR outcome_fingerprint ~ '^[0-9a-f]{64}$')
);
CREATE TABLE ocr_service.outbox (
    event_id uuid PRIMARY KEY REFERENCES ocr_service.event_identities(event_id),
    request_id uuid NOT NULL,
    generation bigint NOT NULL,
    body text NOT NULL CHECK (octet_length(body) <= 65536),
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    published_at timestamptz,
    UNIQUE (request_id, generation),
    FOREIGN KEY (request_id, generation) REFERENCES ocr_service.jobs(request_id, generation)
);
CREATE INDEX outbox_pending ON ocr_service.outbox(created_at, event_id) WHERE published_at IS NULL;
CREATE FUNCTION ocr_service.protect_job() RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog AS $$
BEGIN
    IF OLD.request_id <> NEW.request_id OR OLD.generation <> NEW.generation
        OR OLD.request_body <> NEW.request_body OR OLD.fingerprint <> NEW.fingerprint
        OR (OLD.state = 'completed' AND OLD IS DISTINCT FROM NEW) THEN
        RAISE EXCEPTION 'immutable job record' USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END;
$$;
CREATE TRIGGER immutable_job BEFORE UPDATE ON ocr_service.jobs
    FOR EACH ROW EXECUTE FUNCTION ocr_service.protect_job();
CREATE FUNCTION ocr_service.protect_outbox() RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog AS $$
BEGIN
    IF OLD.event_id <> NEW.event_id OR OLD.request_id <> NEW.request_id OR OLD.generation <> NEW.generation
        OR OLD.body <> NEW.body OR OLD.created_at <> NEW.created_at
        OR (OLD.published_at IS NOT NULL AND OLD.published_at IS DISTINCT FROM NEW.published_at) THEN
        RAISE EXCEPTION 'immutable outcome record' USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END;
$$;
CREATE TRIGGER immutable_outbox BEFORE UPDATE ON ocr_service.outbox
    FOR EACH ROW EXECUTE FUNCTION ocr_service.protect_outbox();
REVOKE ALL ON ALL TABLES IN SCHEMA ocr_service FROM PUBLIC;
REVOKE ALL ON ALL FUNCTIONS IN SCHEMA ocr_service FROM PUBLIC;
