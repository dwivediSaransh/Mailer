CREATE TABLE mailer_portal_session_selections (
    id uuid NOT NULL,
    identity_issuer text COLLATE "C" NOT NULL,
    identity_subject text COLLATE "C" NOT NULL,
    actor_id text NOT NULL,
    tenant_id text NOT NULL,
    app_id text NOT NULL,
    stream_id text NOT NULL,
    is_support_operator boolean NOT NULL,
    can_read_project_log boolean NOT NULL DEFAULT false,
    valid_from timestamptz NOT NULL,
    expires_at timestamptz NOT NULL,
    revoked_at timestamptz NULL,
    CONSTRAINT pk_mailer_portal_session_selections PRIMARY KEY (id),
    CONSTRAINT fk_mailer_portal_session_selections_stream FOREIGN KEY (tenant_id, app_id, stream_id)
        REFERENCES mailer_streams (tenant_id, app_id, stream_id) ON DELETE CASCADE,
    CONSTRAINT ck_mailer_portal_session_selections_identifier CHECK (
        id <> '00000000-0000-0000-0000-000000000000'
        AND identity_issuer = btrim(identity_issuer) AND length(identity_issuer) BETWEEN 1 AND 256
        AND identity_subject = btrim(identity_subject) AND length(identity_subject) BETWEEN 1 AND 256
        AND actor_id = btrim(actor_id) AND length(actor_id) BETWEEN 1 AND 128
    ),
    CONSTRAINT ck_mailer_portal_session_selections_window CHECK (valid_from < expires_at),
    CONSTRAINT ck_mailer_portal_session_selections_capabilities CHECK (
        NOT is_support_operator OR NOT can_read_project_log
    )
);
