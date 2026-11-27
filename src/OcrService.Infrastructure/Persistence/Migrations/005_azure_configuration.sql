CREATE TABLE ocr_service.azure_configuration (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    revision bigint NOT NULL DEFAULT 0 CHECK (revision >= 0),
    policy_digest text,
    authorized boolean NOT NULL DEFAULT false
);
INSERT INTO ocr_service.azure_configuration(singleton) VALUES (true);
CREATE TABLE ocr_service.azure_policies (
    digest text PRIMARY KEY CHECK (digest ~ '^[a-f0-9]{64}$'),
    protected_configuration text NOT NULL,
    created_at timestamptz NOT NULL DEFAULT clock_timestamp()
);
CREATE TABLE ocr_service.azure_configuration_operations (
    operation_id uuid PRIMARY KEY,
    protected_operation text NOT NULL,
    actor text NOT NULL,
    correlation_id uuid NOT NULL,
    created_at timestamptz NOT NULL DEFAULT clock_timestamp()
);
ALTER TABLE ocr_service.azure_configuration ADD CONSTRAINT azure_configuration_policy
    FOREIGN KEY (policy_digest) REFERENCES ocr_service.azure_policies(digest);
REVOKE ALL ON ocr_service.azure_configuration, ocr_service.azure_policies,
    ocr_service.azure_configuration_operations FROM PUBLIC;
