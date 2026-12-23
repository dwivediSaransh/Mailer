CREATE TABLE mailer_suppressions (
    id uuid NOT NULL,
    scope_kind text NOT NULL,
    tenant_id text NULL,
    app_id text NULL,
    stream_id text NULL,
    recipient text NOT NULL,
    reason text NOT NULL,
    source_namespace text NULL,
    source_event_id text NULL,
    created_at timestamptz NOT NULL,
    CONSTRAINT pk_mailer_suppressions PRIMARY KEY (id),
    CONSTRAINT ck_mailer_suppressions_scope_kind CHECK (scope_kind IN ('global', 'tenant', 'app', 'stream')),
    CONSTRAINT ck_mailer_suppressions_reason CHECK (reason IN ('invalid_recipient', 'complaint')),
    CONSTRAINT ck_mailer_suppressions_recipient
        CHECK (length(recipient) BETWEEN 1 AND 254 AND recipient = btrim(recipient)
            AND recipient !~ '\s' AND recipient ~ '@'),
    CONSTRAINT ck_mailer_suppressions_scope CHECK (
        (scope_kind = 'global' AND tenant_id IS NULL AND app_id IS NULL AND stream_id IS NULL)
        OR (scope_kind = 'tenant' AND tenant_id IS NOT NULL AND app_id IS NULL AND stream_id IS NULL)
        OR (scope_kind = 'app' AND tenant_id IS NOT NULL AND app_id IS NOT NULL AND stream_id IS NULL)
        OR (scope_kind = 'stream' AND tenant_id IS NOT NULL AND app_id IS NOT NULL AND stream_id IS NOT NULL)
    ),
    CONSTRAINT ck_mailer_suppressions_source CHECK (
        (source_namespace IS NULL AND source_event_id IS NULL)
        OR (source_namespace IS NOT NULL AND source_event_id IS NOT NULL
            AND length(source_namespace) BETWEEN 1 AND 100
            AND length(source_event_id) BETWEEN 1 AND 200)
    ),
    CONSTRAINT fk_mailer_suppressions_tenant
        FOREIGN KEY (tenant_id) REFERENCES mailer_tenants (tenant_id) ON DELETE CASCADE,
    CONSTRAINT fk_mailer_suppressions_stream
        FOREIGN KEY (tenant_id, app_id, stream_id)
        REFERENCES mailer_streams (tenant_id, app_id, stream_id) ON DELETE CASCADE
);

-- A verified feedback event is durable exactly once; a retried webhook is a no-op.
CREATE UNIQUE INDEX ux_mailer_suppressions_source_dedupe
    ON mailer_suppressions (source_namespace, source_event_id)
    WHERE source_event_id IS NOT NULL;

-- The hot path: recipient plus the scope components consulted by a lookup.
CREATE INDEX ix_mailer_suppressions_recipient_scope
    ON mailer_suppressions (recipient, scope_kind, tenant_id, app_id, stream_id);

CREATE INDEX ix_mailer_suppressions_created_at
    ON mailer_suppressions (created_at);