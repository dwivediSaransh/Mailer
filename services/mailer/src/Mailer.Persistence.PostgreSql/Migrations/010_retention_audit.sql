-- Encrypted rendered payloads and append-only, redacted retention deletion audit.
-- Only encrypted rendered payloads may be expired; message headers, recipients, outbox,
-- idempotency keys, delivery events, suppressions, and audit facts are preserved.

CREATE TABLE mailer_rendered_payloads (
    message_id uuid NOT NULL,
    tenant_id text NOT NULL,
    app_id text NOT NULL,
    stream_id text NOT NULL,
    encrypted_payload bytea NOT NULL,
    key_id text NOT NULL,
    rendered_at timestamptz NOT NULL,
    is_held boolean NOT NULL DEFAULT false,
    hold_reason text NULL,
    created_at timestamptz NOT NULL,
    CONSTRAINT pk_mailer_rendered_payloads PRIMARY KEY (message_id),
    CONSTRAINT ck_mailer_rendered_payloads_payload_nonempty
        CHECK (octet_length(encrypted_payload) > 0),
    CONSTRAINT ck_mailer_rendered_payloads_key_id
        CHECK (length(key_id) BETWEEN 1 AND 128 AND key_id = btrim(key_id) AND key_id !~ '\s'),
    CONSTRAINT ck_mailer_rendered_payloads_hold
        CHECK (
            (is_held AND hold_reason IS NOT NULL AND length(btrim(hold_reason)) BETWEEN 1 AND 255)
            OR (NOT is_held AND hold_reason IS NULL)
        ),
    CONSTRAINT fk_mailer_rendered_payloads_message
        FOREIGN KEY (message_id) REFERENCES mailer_messages (id) ON DELETE CASCADE,
    CONSTRAINT fk_mailer_rendered_payloads_stream
        FOREIGN KEY (tenant_id, app_id, stream_id)
        REFERENCES mailer_streams (tenant_id, app_id, stream_id) ON DELETE CASCADE
);

CREATE INDEX ix_mailer_rendered_payloads_scope_rendered
    ON mailer_rendered_payloads (tenant_id, app_id, stream_id, rendered_at);

CREATE TABLE mailer_retention_audit (
    id uuid NOT NULL,
    message_id uuid NOT NULL,
    tenant_id text NOT NULL,
    app_id text NOT NULL,
    stream_id text NOT NULL,
    action text NOT NULL,
    reason text NOT NULL,
    anchor_at timestamptz NULL,
    cutoff_at timestamptz NOT NULL,
    recorded_at timestamptz NOT NULL,
    CONSTRAINT pk_mailer_retention_audit PRIMARY KEY (id),
    CONSTRAINT ck_mailer_retention_audit_action
        CHECK (action IN ('payload_expired')),
    CONSTRAINT ck_mailer_retention_audit_reason
        CHECK (length(btrim(reason)) BETWEEN 1 AND 512),
    CONSTRAINT fk_mailer_retention_audit_message
        FOREIGN KEY (message_id) REFERENCES mailer_messages (id) ON DELETE RESTRICT,
    CONSTRAINT fk_mailer_retention_audit_stream
        FOREIGN KEY (tenant_id, app_id, stream_id)
        REFERENCES mailer_streams (tenant_id, app_id, stream_id) ON DELETE RESTRICT
);

CREATE UNIQUE INDEX ux_mailer_retention_audit_message_expired
    ON mailer_retention_audit (message_id)
    WHERE action = 'payload_expired';

CREATE INDEX ix_mailer_retention_audit_scope_recorded
    ON mailer_retention_audit (tenant_id, app_id, stream_id, recorded_at);

CREATE OR REPLACE FUNCTION mailer_retention_audit_forbid_change()
RETURNS trigger
LANGUAGE plpgsql
AS $$
BEGIN
    RAISE EXCEPTION 'retention audit records are append-only (id=%)', OLD.id
        USING ERRCODE = 'restrict_violation';
END;
$$;

CREATE TRIGGER trg_mailer_retention_audit_immutable
BEFORE UPDATE OR DELETE ON mailer_retention_audit
FOR EACH ROW EXECUTE FUNCTION mailer_retention_audit_forbid_change();
