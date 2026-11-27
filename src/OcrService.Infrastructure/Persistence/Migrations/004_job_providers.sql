CREATE VIEW ocr_service.job_providers AS
SELECT j.request_id, j.generation, j.state, j.revision, j.created_at, j.updated_at,
    document.body ->> 'correlation_id' AS correlation_id,
    CASE WHEN document.body ->> 'event_type' = 'DocumentReceived'
        AND jsonb_typeof(document.body -> 'snapshot') = 'object' THEN
        CASE
            WHEN document.body ->> 'schema_id' = 'urn:sd6:ocr:g5:v6'
                AND document.body #>> '{snapshot,execution_policy,provider_id}' = 'azure-document-intelligence'
                THEN 'azure-document-intelligence'
            WHEN document.body ->> 'schema_id' IN (
                'urn:sd6:ocr:g5:v2', 'urn:sd6:ocr:g4:v1', 'urn:sd6:ocr:g5:v3',
                'urn:sd6:ocr:g5:v4', 'urn:sd6:ocr:g5:v5')
                AND NOT (document.body -> 'snapshot' ? 'execution_policy')
                THEN 'local'
        END
    END AS provider
FROM ocr_service.jobs j
CROSS JOIN LATERAL (
    SELECT CASE WHEN pg_input_is_valid(j.request_body, 'jsonb')
        AND j.request_body IS JSON OBJECT WITH UNIQUE KEYS THEN j.request_body::jsonb END AS body
) document;
REVOKE ALL ON ocr_service.job_providers FROM PUBLIC;
