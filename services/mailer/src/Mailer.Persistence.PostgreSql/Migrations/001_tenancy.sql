CREATE TABLE mailer_tenants (
    tenant_id text NOT NULL,
    created_at timestamptz NOT NULL,
    CONSTRAINT pk_mailer_tenants PRIMARY KEY (tenant_id)
);

CREATE TABLE mailer_applications (
    tenant_id text NOT NULL,
    app_id text NOT NULL,
    created_at timestamptz NOT NULL,
    CONSTRAINT pk_mailer_applications PRIMARY KEY (tenant_id, app_id),
    CONSTRAINT fk_mailer_applications_tenant
        FOREIGN KEY (tenant_id) REFERENCES mailer_tenants (tenant_id) ON DELETE CASCADE
);

CREATE TABLE mailer_streams (
    tenant_id text NOT NULL,
    app_id text NOT NULL,
    stream_id text NOT NULL,
    created_at timestamptz NOT NULL,
    CONSTRAINT pk_mailer_streams PRIMARY KEY (tenant_id, app_id, stream_id),
    CONSTRAINT fk_mailer_streams_application
        FOREIGN KEY (tenant_id, app_id)
        REFERENCES mailer_applications (tenant_id, app_id) ON DELETE CASCADE
);

CREATE TABLE mailer_sender_identities (
    id uuid NOT NULL,
    tenant_id text NOT NULL,
    app_id text NOT NULL,
    stream_id text NOT NULL,
    verification_status integer NOT NULL,
    verification_method text NOT NULL,
    created_at timestamptz NOT NULL,
    CONSTRAINT pk_mailer_sender_identities PRIMARY KEY (id),
    CONSTRAINT ux_mailer_sender_identities_scope_verification
        UNIQUE (tenant_id, app_id, stream_id, verification_method),
    CONSTRAINT fk_mailer_sender_identities_stream
        FOREIGN KEY (tenant_id, app_id, stream_id)
        REFERENCES mailer_streams (tenant_id, app_id, stream_id) ON DELETE CASCADE
);

CREATE INDEX ix_mailer_applications_tenant_id ON mailer_applications (tenant_id);
CREATE INDEX ix_mailer_streams_tenant_app ON mailer_streams (tenant_id, app_id);