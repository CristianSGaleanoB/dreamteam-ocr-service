CREATE TABLE ocr_service.checkpoint_capacity (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    maximum_bytes bigint NOT NULL CHECK (maximum_bytes > 0),
    maximum_execution_bytes bigint NOT NULL CHECK (maximum_execution_bytes > 0),
    maximum_payload_bytes integer NOT NULL CHECK (maximum_payload_bytes BETWEEN 1 AND 1073741823),
    terminal_retention_seconds integer NOT NULL CHECK (terminal_retention_seconds > 0),
    reserved_bytes bigint NOT NULL DEFAULT 0 CHECK (reserved_bytes >= 0 AND reserved_bytes <= maximum_bytes),
    CHECK (maximum_execution_bytes <= maximum_bytes AND maximum_payload_bytes <= maximum_execution_bytes)
);
CREATE TABLE ocr_service.provider_executions (
    request_id uuid NOT NULL,
    generation bigint NOT NULL,
    binding_json text NOT NULL CHECK (octet_length(binding_json) <= 4096),
    limits_json text NOT NULL CHECK (octet_length(limits_json) <= 4096),
    request_fingerprint text NOT NULL CHECK (request_fingerprint ~ '^[0-9a-f]{64}$'),
    deadline_at timestamptz NOT NULL,
    next_due_at timestamptz NOT NULL,
    phase text NOT NULL CHECK (phase IN ('preparing','prepared','submission_reserved','rejected','submitted',
        'retrieving','result_ready','submission_unknown','failed','terminal')),
    revision bigint NOT NULL DEFAULT 0 CHECK (revision >= 0),
    progress_json text NOT NULL CHECK (octet_length(progress_json) <= 4096),
    reservation_bytes bigint NOT NULL CHECK (reservation_bytes >= 0),
    reservation_limit_bytes bigint NOT NULL CHECK (reservation_limit_bytes > 0),
    used_bytes bigint NOT NULL DEFAULT 0 CHECK (used_bytes >= 0 AND used_bytes <= reservation_bytes),
    payload_limit_bytes integer NOT NULL CHECK (payload_limit_bytes BETWEEN 1 AND 1073741823),
    processing_holder text NOT NULL,
    producer_holder text NOT NULL,
    requires_review boolean NOT NULL DEFAULT false,
    cleanup_eligible boolean NOT NULL DEFAULT false,
    PRIMARY KEY (request_id,generation),
    FOREIGN KEY (request_id,generation) REFERENCES ocr_service.jobs(request_id,generation)
);
CREATE INDEX provider_execution_due ON ocr_service.provider_executions(next_due_at,request_id,generation)
    WHERE phase <> 'terminal';
CREATE TABLE ocr_service.provider_payloads (
    request_id uuid NOT NULL,
    generation bigint NOT NULL,
    kind text NOT NULL CHECK (kind IN ('prepared_input','prepared_evidence','result_text','result_evidence','result_pdf')),
    digest text NOT NULL CHECK (digest ~ '^[0-9a-f]{64}$'),
    byte_length integer NOT NULL CHECK (byte_length >= 0),
    content bytea NOT NULL CHECK (octet_length(content)=byte_length),
    PRIMARY KEY (request_id,generation,kind),
    FOREIGN KEY (request_id,generation) REFERENCES ocr_service.provider_executions(request_id,generation)
);
CREATE FUNCTION ocr_service.protect_provider_execution() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE delta bigint;
BEGIN
    IF TG_OP='INSERT' THEN
        IF NEW.reservation_bytes <> NEW.reservation_limit_bytes OR NEW.used_bytes <> 0 THEN
            RAISE EXCEPTION 'invalid initial reservation' USING ERRCODE='23514';
        END IF;
        UPDATE ocr_service.checkpoint_capacity SET reserved_bytes=reserved_bytes+NEW.reservation_bytes
            WHERE singleton AND maximum_bytes-reserved_bytes >= NEW.reservation_bytes
              AND NEW.reservation_bytes <= maximum_execution_bytes AND NEW.payload_limit_bytes <= maximum_payload_bytes;
        IF NOT FOUND THEN RAISE EXCEPTION 'checkpoint capacity unavailable' USING ERRCODE='P5401'; END IF;
    ELSE
        IF (OLD.request_id,OLD.generation,OLD.binding_json,OLD.limits_json,OLD.request_fingerprint,OLD.deadline_at,
            OLD.reservation_limit_bytes,OLD.payload_limit_bytes,OLD.processing_holder,OLD.producer_holder)
           IS DISTINCT FROM
           (NEW.request_id,NEW.generation,NEW.binding_json,NEW.limits_json,NEW.request_fingerprint,NEW.deadline_at,
            NEW.reservation_limit_bytes,NEW.payload_limit_bytes,NEW.processing_holder,NEW.producer_holder)
           OR OLD.requires_review AND NOT NEW.requires_review THEN
            RAISE EXCEPTION 'immutable provider identity' USING ERRCODE='23514';
        END IF;
        NEW.requires_review := OLD.requires_review OR NEW.phase='submission_unknown';
        IF NEW.cleanup_eligible AND NOT OLD.cleanup_eligible THEN
            IF NEW.requires_review OR NEW.phase NOT IN ('result_ready','failed') OR NOT EXISTS(
                SELECT 1 FROM ocr_service.jobs j CROSS JOIN ocr_service.checkpoint_capacity c WHERE c.singleton
                    AND j.request_id=NEW.request_id AND j.generation=NEW.generation AND j.state='completed'
                    AND j.updated_at+make_interval(secs => c.terminal_retention_seconds) <= clock_timestamp()) THEN
                RAISE EXCEPTION 'checkpoint cleanup is not eligible' USING ERRCODE='23514';
            END IF;
        END IF;
        IF OLD.cleanup_eligible AND NOT NEW.cleanup_eligible THEN
            RAISE EXCEPTION 'immutable cleanup disposition' USING ERRCODE='23514';
        END IF;
        delta := NEW.reservation_bytes-OLD.reservation_bytes;
        IF delta <> 0 THEN
            IF delta > 0 OR NEW.reservation_bytes <> 0 OR NEW.used_bytes <> 0 OR NOT OLD.cleanup_eligible THEN
                RAISE EXCEPTION 'invalid reservation release' USING ERRCODE='23514';
            END IF;
            UPDATE ocr_service.checkpoint_capacity SET reserved_bytes=reserved_bytes+delta
                WHERE singleton AND reserved_bytes >= -delta;
            IF NOT FOUND THEN RAISE EXCEPTION 'checkpoint accounting mismatch' USING ERRCODE='23514'; END IF;
        END IF;
    END IF;
    RETURN NEW;
END;
$$;
CREATE TRIGGER provider_execution_guard BEFORE INSERT OR UPDATE ON ocr_service.provider_executions
    FOR EACH ROW EXECUTE FUNCTION ocr_service.protect_provider_execution();
CREATE FUNCTION ocr_service.protect_provider_payload() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $$
BEGIN
    IF TG_OP='UPDATE' THEN RAISE EXCEPTION 'immutable checkpoint content' USING ERRCODE='23514'; END IF;
    IF TG_OP='INSERT' THEN
        UPDATE ocr_service.provider_executions e SET used_bytes=used_bytes+NEW.byte_length
            WHERE e.request_id=NEW.request_id AND e.generation=NEW.generation
              AND NOT e.cleanup_eligible AND NOT e.requires_review AND e.phase NOT IN ('terminal','failed','submission_unknown')
              AND NEW.byte_length <= e.payload_limit_bytes AND e.reservation_bytes-e.used_bytes >= NEW.byte_length;
        IF NOT FOUND THEN RAISE EXCEPTION 'checkpoint reservation exceeded' USING ERRCODE='23514'; END IF;
        RETURN NEW;
    END IF;
    UPDATE ocr_service.provider_executions e SET used_bytes=used_bytes-OLD.byte_length
        WHERE e.request_id=OLD.request_id AND e.generation=OLD.generation AND e.cleanup_eligible
          AND NOT e.requires_review AND e.used_bytes >= OLD.byte_length
          AND EXISTS(SELECT 1 FROM ocr_service.jobs j WHERE j.request_id=e.request_id AND j.generation=e.generation AND j.state='completed');
    IF NOT FOUND THEN RAISE EXCEPTION 'checkpoint cleanup is not eligible' USING ERRCODE='23514'; END IF;
    RETURN OLD;
END;
$$;
CREATE TRIGGER provider_payload_guard BEFORE INSERT OR UPDATE OR DELETE ON ocr_service.provider_payloads
    FOR EACH ROW EXECUTE FUNCTION ocr_service.protect_provider_payload();
REVOKE ALL ON ocr_service.checkpoint_capacity,ocr_service.provider_executions,ocr_service.provider_payloads FROM PUBLIC;
REVOKE ALL ON FUNCTION ocr_service.protect_provider_execution(),ocr_service.protect_provider_payload() FROM PUBLIC;
