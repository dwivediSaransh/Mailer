CREATE TABLE mailer_messages (
    id uuid NOT NULL,
    tenant_id text NOT NULL,
    app_id text NOT NULL,
    stream_id text NOT NULL,
    template_id text NOT NULL,
    template_version integer NOT NULL,
    content_hash text NOT NULL,
    variables text NOT NULL,
    expires_at timestamptz NOT NULL,
    created_at timestamptz NOT NULL,
    CONSTRAINT pk_mailer_messages PRIMARY KEY (id),
    CONSTRAINT ck_mailer_messages_content_hash
        CHECK (length(content_hash) = 64 AND content_hash ~ '^[0-9a-f]{64}$'),
    CONSTRAINT ck_mailer_messages_template_version CHECK (template_version > 0),
    CONSTRAINT ck_mailer_messages_timestamps CHECK (expires_at > created_at),
    CONSTRAINT fk_mailer_messages_stream
        FOREIGN KEY (tenant_id, app_id, stream_id)
        REFERENCES mailer_streams (tenant_id, app_id, stream_id) ON DELETE CASCADE
);

CREATE INDEX ix_mailer_messages_scope ON mailer_messages (tenant_id, app_id, stream_id);

CREATE TABLE mailer_recipients (
    id uuid NOT NULL,
    message_id uuid NOT NULL,
    sequence integer NOT NULL,
    address text NOT NULL,
    created_at timestamptz NOT NULL,
    CONSTRAINT pk_mailer_recipients PRIMARY KEY (id),
    CONSTRAINT ck_mailer_recipients_sequence CHECK (sequence >= 0),
    CONSTRAINT ck_mailer_recipients_address
        CHECK (length(address) BETWEEN 1 AND 254 AND address = btrim(address) AND address !~ '\s'),
    CONSTRAINT ux_mailer_recipients_message_recipient UNIQUE (message_id, id),
    CONSTRAINT fk_mailer_recipients_message
        FOREIGN KEY (message_id) REFERENCES mailer_messages (id) ON DELETE CASCADE
);

CREATE UNIQUE INDEX ux_mailer_recipients_message_sequence
    ON mailer_recipients (message_id, sequence);

CREATE TABLE mailer_outbox (
    id uuid NOT NULL,
    message_id uuid NOT NULL,
    recipient_id uuid NOT NULL,
    sequence integer NOT NULL,
    available_at timestamptz NOT NULL,
    created_at timestamptz NOT NULL,
    state integer NOT NULL,
    CONSTRAINT pk_mailer_outbox PRIMARY KEY (id),
    CONSTRAINT ck_mailer_outbox_sequence CHECK (sequence >= 0),
    CONSTRAINT ck_mailer_outbox_timestamps CHECK (available_at >= created_at),
    CONSTRAINT ck_mailer_outbox_state CHECK (state IN (0, 1, 2, 3, 4)),
    CONSTRAINT fk_mailer_outbox_recipient
        FOREIGN KEY (message_id, recipient_id)
        REFERENCES mailer_recipients (message_id, id) ON DELETE CASCADE,
    CONSTRAINT fk_mailer_outbox_message
        FOREIGN KEY (message_id) REFERENCES mailer_messages (id) ON DELETE CASCADE
);

CREATE INDEX ix_mailer_outbox_recipient ON mailer_outbox (message_id, recipient_id);

CREATE INDEX ix_mailer_outbox_claim ON mailer_outbox (state, available_at) WHERE state = 0;

CREATE TABLE mailer_idempotency (
    id uuid NOT NULL,
    tenant_id text NOT NULL,
    app_id text NOT NULL,
    stream_id text NOT NULL,
    idempotency_key text NOT NULL,
    message_id uuid NOT NULL,
    content_hash text NOT NULL,
    expires_at timestamptz NOT NULL,
    created_at timestamptz NOT NULL,
    CONSTRAINT pk_mailer_idempotency PRIMARY KEY (id),
    CONSTRAINT ck_mailer_idempotency_key
        CHECK (length(idempotency_key) BETWEEN 1 AND 255 AND idempotency_key = btrim(idempotency_key) AND idempotency_key !~ '\s'),
    CONSTRAINT ck_mailer_idempotency_content_hash
        CHECK (length(content_hash) = 64 AND content_hash ~ '^[0-9a-f]{64}$'),
    CONSTRAINT ck_mailer_idempotency_timestamps CHECK (expires_at > created_at),
    CONSTRAINT fk_mailer_idempotency_stream
        FOREIGN KEY (tenant_id, app_id, stream_id)
        REFERENCES mailer_streams (tenant_id, app_id, stream_id) ON DELETE CASCADE,
    CONSTRAINT fk_mailer_idempotency_message
        FOREIGN KEY (message_id) REFERENCES mailer_messages (id) ON DELETE CASCADE
);

CREATE UNIQUE INDEX ux_mailer_idempotency_scope_key
    ON mailer_idempotency (tenant_id, app_id, stream_id, idempotency_key);

CREATE INDEX ix_mailer_idempotency_message ON mailer_idempotency (message_id);