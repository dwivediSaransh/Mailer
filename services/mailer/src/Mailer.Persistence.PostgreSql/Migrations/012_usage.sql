CREATE TABLE mailer_usage_facts (
    id uuid NOT NULL,
    tenant_id text NOT NULL,
    app_id text NOT NULL,
    stream_id text NOT NULL,
    source_namespace text NOT NULL,
    source_event_id text NOT NULL,
    recipient_key text NOT NULL,
    category text NOT NULL,
    payload_digest text NOT NULL,
    occurred_at timestamptz NOT NULL,
    recorded_at timestamptz NOT NULL,
    CONSTRAINT pk_mailer_usage_facts PRIMARY KEY (id),
    CONSTRAINT ck_mailer_usage_facts_category
        CHECK (category IN ('accepted', 'rejected', 'suppressed')),
    CONSTRAINT ck_mailer_usage_facts_text_bounds CHECK (
        length(source_namespace) BETWEEN 1 AND 100
        AND source_namespace = btrim(source_namespace)
        AND source_namespace !~ '\s'
        AND length(source_event_id) BETWEEN 1 AND 200
        AND source_event_id = btrim(source_event_id)
        AND source_event_id !~ '\s'
        AND length(recipient_key) BETWEEN 1 AND 200
        AND recipient_key = btrim(recipient_key)
        AND recipient_key !~ '\s'
        AND recipient_key !~ '@'
        AND length(payload_digest) BETWEEN 1 AND 128
        AND payload_digest = btrim(payload_digest)
        AND payload_digest !~ '\s'
    ),
    CONSTRAINT fk_mailer_usage_facts_stream
        FOREIGN KEY (tenant_id, app_id, stream_id)
        REFERENCES mailer_streams (tenant_id, app_id, stream_id) ON DELETE CASCADE
);

-- Immutable metering identity: category is an attribute, not part of the uniqueness key,
-- so the same source event and recipient can never be metered twice.
CREATE UNIQUE INDEX ux_mailer_usage_facts_identity
    ON mailer_usage_facts (tenant_id, app_id, stream_id, source_namespace, source_event_id, recipient_key);

CREATE INDEX ix_mailer_usage_facts_scope_occurred
    ON mailer_usage_facts (tenant_id, app_id, stream_id, occurred_at);

CREATE INDEX ix_mailer_usage_facts_scope_category_recipient
    ON mailer_usage_facts (tenant_id, app_id, stream_id, category, recipient_key);
