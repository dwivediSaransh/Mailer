CREATE TABLE mailer_consents (
    id uuid NOT NULL,
    tenant_id text NOT NULL,
    app_id text NOT NULL,
    stream_id text NOT NULL,
    recipient text NOT NULL,
    purpose text NOT NULL,
    version integer NOT NULL,
    status text NOT NULL,
    source_kind text NOT NULL,
    source_reference text NOT NULL,
    recorded_at timestamptz NOT NULL,
    withdrawn_at timestamptz NULL,
    withdrawal_source text NULL,
    withdrawal_reason text NULL,
    CONSTRAINT pk_mailer_consents PRIMARY KEY (id),
    CONSTRAINT ck_mailer_consents_version CHECK (version >= 1),
    CONSTRAINT ck_mailer_consents_status CHECK (status IN ('denied', 'granted', 'withdrawn')),
    CONSTRAINT ck_mailer_consents_source_kind CHECK (
        source_kind IN ('explicit_opt_in', 'double_opt_in', 'preference_center', 'api_opt_in')
    ),
    CONSTRAINT ck_mailer_consents_recipient CHECK (
        length(recipient) BETWEEN 1 AND 254
        AND recipient = btrim(recipient)
        AND recipient !~ '\s'
        AND recipient ~ '@'
    ),
    CONSTRAINT ck_mailer_consents_purpose CHECK (
        length(purpose) BETWEEN 1 AND 100
        AND purpose = btrim(purpose)
    ),
    CONSTRAINT ck_mailer_consents_source_reference CHECK (
        length(source_reference) BETWEEN 1 AND 200
        AND source_reference = btrim(source_reference)
    ),
    CONSTRAINT ck_mailer_consents_withdrawal_consistency CHECK (
        (status = 'withdrawn'
            AND withdrawn_at IS NOT NULL
            AND withdrawn_at >= recorded_at
            AND withdrawal_source IS NOT NULL
            AND length(withdrawal_source) BETWEEN 1 AND 200
            AND withdrawal_source = btrim(withdrawal_source)
            AND (withdrawal_reason IS NULL OR (length(withdrawal_reason) BETWEEN 1 AND 500 AND withdrawal_reason = btrim(withdrawal_reason))))
        OR (status <> 'withdrawn'
            AND withdrawn_at IS NULL
            AND withdrawal_source IS NULL
            AND withdrawal_reason IS NULL)
    ),
    CONSTRAINT fk_mailer_consents_stream
        FOREIGN KEY (tenant_id, app_id, stream_id)
        REFERENCES mailer_streams (tenant_id, app_id, stream_id) ON DELETE CASCADE
);

-- Append-only monotonic version history per scope, recipient, and purpose.
CREATE UNIQUE INDEX ux_mailer_consents_scope_recipient_purpose_version
    ON mailer_consents (tenant_id, app_id, stream_id, recipient, purpose, version);

CREATE INDEX ix_mailer_consents_scope_recipient_latest
    ON mailer_consents (tenant_id, app_id, stream_id, recipient, purpose, version DESC);

CREATE TABLE mailer_preference_versions (
    id uuid NOT NULL,
    previous_version_id uuid NULL,
    tenant_id text NOT NULL,
    app_id text NOT NULL,
    stream_id text NOT NULL,
    recipient text NOT NULL,
    version integer NOT NULL,
    source_kind text NOT NULL,
    source_reference text NOT NULL,
    categories_json jsonb NOT NULL,
    recorded_at timestamptz NOT NULL,
    withdrawn_at timestamptz NULL,
    withdrawal_source text NULL,
    withdrawal_reason text NULL,
    CONSTRAINT pk_mailer_preference_versions PRIMARY KEY (id),
    CONSTRAINT ck_mailer_preference_versions_version CHECK (version >= 1),
    CONSTRAINT ck_mailer_preference_versions_chain CHECK (
        (version = 1 AND previous_version_id IS NULL)
        OR (version > 1 AND previous_version_id IS NOT NULL)
    ),
    CONSTRAINT ck_mailer_preference_versions_source_kind CHECK (
        source_kind IN ('explicit_opt_in', 'double_opt_in', 'preference_center', 'api_opt_in')
    ),
    CONSTRAINT ck_mailer_preference_versions_recipient CHECK (
        length(recipient) BETWEEN 1 AND 254
        AND recipient = btrim(recipient)
        AND recipient !~ '\s'
        AND recipient ~ '@'
    ),
    CONSTRAINT ck_mailer_preference_versions_source_reference CHECK (
        length(source_reference) BETWEEN 1 AND 200
        AND source_reference = btrim(source_reference)
    ),
    CONSTRAINT ck_mailer_preference_versions_withdrawal_consistency CHECK (
        (withdrawn_at IS NOT NULL
            AND withdrawn_at >= recorded_at
            AND withdrawal_source IS NOT NULL
            AND length(withdrawal_source) BETWEEN 1 AND 200
            AND withdrawal_source = btrim(withdrawal_source)
            AND (withdrawal_reason IS NULL OR (length(withdrawal_reason) BETWEEN 1 AND 500 AND withdrawal_reason = btrim(withdrawal_reason))))
        OR (withdrawn_at IS NULL
            AND withdrawal_source IS NULL
            AND withdrawal_reason IS NULL)
    ),
    CONSTRAINT fk_mailer_preference_versions_previous
        FOREIGN KEY (previous_version_id)
        REFERENCES mailer_preference_versions (id) ON DELETE RESTRICT,
    CONSTRAINT fk_mailer_preference_versions_stream
        FOREIGN KEY (tenant_id, app_id, stream_id)
        REFERENCES mailer_streams (tenant_id, app_id, stream_id) ON DELETE CASCADE
);

CREATE UNIQUE INDEX ux_mailer_preference_versions_scope_recipient_version
    ON mailer_preference_versions (tenant_id, app_id, stream_id, recipient, version);

CREATE INDEX ix_mailer_preference_versions_scope_recipient_latest
    ON mailer_preference_versions (tenant_id, app_id, stream_id, recipient, version DESC);
