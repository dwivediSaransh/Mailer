CREATE TABLE mailer_suppression_import_dedupe (
    id uuid NOT NULL,
    suppression_id uuid NOT NULL,
    scope_kind text NOT NULL,
    tenant_id text NULL,
    app_id text NULL,
    stream_id text NULL,
    recipient_hash text NOT NULL,
    dedupe_hash text NOT NULL,
    source_namespace text NULL,
    source_event_id text NULL,
    created_at timestamptz NOT NULL,
    CONSTRAINT pk_mailer_suppression_import_dedupe PRIMARY KEY (id),
    CONSTRAINT fk_mailer_suppression_import_dedupe_suppression
        FOREIGN KEY (suppression_id) REFERENCES mailer_suppressions (id) ON DELETE CASCADE,
    CONSTRAINT ck_mailer_suppression_import_dedupe_scope_kind
        CHECK (scope_kind IN ('global', 'tenant', 'app', 'stream')),
    CONSTRAINT ck_mailer_suppression_import_dedupe_scope CHECK (
        (scope_kind = 'global' AND tenant_id IS NULL AND app_id IS NULL AND stream_id IS NULL)
        OR (scope_kind = 'tenant' AND tenant_id IS NOT NULL AND app_id IS NULL AND stream_id IS NULL)
        OR (scope_kind = 'app' AND tenant_id IS NOT NULL AND app_id IS NOT NULL AND stream_id IS NULL)
        OR (scope_kind = 'stream' AND tenant_id IS NOT NULL AND app_id IS NOT NULL AND stream_id IS NOT NULL)
    ),
    CONSTRAINT ck_mailer_suppression_import_dedupe_hashes CHECK (
        length(recipient_hash) = 64 AND recipient_hash ~ '^[0-9a-f]{64}$'
        AND length(dedupe_hash) = 64 AND dedupe_hash ~ '^[0-9a-f]{64}$'
    ),
    CONSTRAINT ck_mailer_suppression_import_dedupe_source CHECK (
        (source_namespace IS NULL AND source_event_id IS NULL)
        OR (source_namespace IS NOT NULL AND source_event_id IS NOT NULL
            AND length(source_namespace) BETWEEN 1 AND 100
            AND length(source_event_id) BETWEEN 1 AND 200)
    ),
    CONSTRAINT fk_mailer_suppression_import_dedupe_tenant
        FOREIGN KEY (tenant_id) REFERENCES mailer_tenants (tenant_id) ON DELETE CASCADE,
    CONSTRAINT fk_mailer_suppression_import_dedupe_stream
        FOREIGN KEY (tenant_id, app_id, stream_id)
        REFERENCES mailer_streams (tenant_id, app_id, stream_id) ON DELETE CASCADE
);

CREATE UNIQUE INDEX ux_mailer_suppression_import_dedupe_hash
    ON mailer_suppression_import_dedupe (dedupe_hash);

CREATE INDEX ix_mailer_suppression_import_dedupe_suppression_id
    ON mailer_suppression_import_dedupe (suppression_id);

CREATE TABLE mailer_suppression_deletion_audits (
    id uuid NOT NULL,
    suppression_id uuid NOT NULL,
    scope_kind text NOT NULL,
    tenant_id text NOT NULL,
    app_id text NULL,
    stream_id text NULL,
    caller_tenant_id text NOT NULL,
    caller_app_id text NOT NULL,
    caller_stream_id text NOT NULL,
    recipient_hash text NOT NULL,
    reason text NOT NULL,
    actor_id text NOT NULL,
    deletion_reason text NOT NULL,
    deleted_at timestamptz NOT NULL,
    CONSTRAINT pk_mailer_suppression_deletion_audits PRIMARY KEY (id),
    CONSTRAINT ck_mailer_suppression_deletion_audits_retains_protected
        CHECK (scope_kind IN ('tenant', 'app', 'stream') AND reason = 'invalid_recipient'),
    CONSTRAINT ck_mailer_suppression_deletion_audits_scope CHECK (
        (scope_kind = 'tenant' AND app_id IS NULL AND stream_id IS NULL)
        OR (scope_kind = 'app' AND app_id IS NOT NULL AND stream_id IS NULL)
        OR (scope_kind = 'stream' AND app_id IS NOT NULL AND stream_id IS NOT NULL)
    ),
    CONSTRAINT ck_mailer_suppression_deletion_audits_recipient_hash
        CHECK (length(recipient_hash) = 64 AND recipient_hash ~ '^[0-9a-f]{64}$'),
    CONSTRAINT ck_mailer_suppression_deletion_audits_actor_reason CHECK (
        length(actor_id) BETWEEN 1 AND 200 AND actor_id = btrim(actor_id)
        AND length(deletion_reason) BETWEEN 5 AND 500 AND deletion_reason = btrim(deletion_reason)
    ),
    CONSTRAINT fk_mailer_suppression_deletion_audits_caller_stream
        FOREIGN KEY (caller_tenant_id, caller_app_id, caller_stream_id)
        REFERENCES mailer_streams (tenant_id, app_id, stream_id) ON DELETE CASCADE
);

CREATE UNIQUE INDEX ux_mailer_suppression_deletion_audits_suppression_id
    ON mailer_suppression_deletion_audits (suppression_id);

CREATE INDEX ix_mailer_suppression_deletion_audits_caller_scope_deleted_at
    ON mailer_suppression_deletion_audits (caller_tenant_id, caller_app_id, caller_stream_id, deleted_at);
