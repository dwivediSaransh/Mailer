CREATE TABLE mailer_api_credentials (
    id uuid NOT NULL,
    tenant_id text NOT NULL,
    app_id text NOT NULL,
    stream_id text NOT NULL,
    key_hash text NOT NULL,
    expires_at timestamptz NULL,
    revoked_at timestamptz NULL,
    created_at timestamptz NOT NULL,
    CONSTRAINT pk_mailer_api_credentials PRIMARY KEY (id),
    CONSTRAINT ck_mailer_api_credentials_key_hash
        CHECK (length(key_hash) = 64 AND key_hash ~ '^[0-9a-f]{64}$'),
    CONSTRAINT ux_mailer_api_credentials_key_hash UNIQUE (key_hash),
    CONSTRAINT fk_mailer_api_credentials_stream
        FOREIGN KEY (tenant_id, app_id, stream_id)
        REFERENCES mailer_streams (tenant_id, app_id, stream_id) ON DELETE CASCADE
);

CREATE INDEX ix_mailer_api_credentials_tenant_app_stream ON mailer_api_credentials (tenant_id, app_id, stream_id);