CREATE TABLE mailer_domain_challenges (
    id uuid NOT NULL,
    tenant_id text NOT NULL,
    app_id text NOT NULL,
    stream_id text NOT NULL,
    domain text NOT NULL,
    verification_token text NOT NULL,
    status integer NOT NULL,
    created_at timestamptz NOT NULL,
    last_checked_at timestamptz NULL,
    verified_at timestamptz NULL,
    failure_reason text NULL,
    CONSTRAINT pk_mailer_domain_challenges PRIMARY KEY (id),
    CONSTRAINT ck_mailer_domain_challenges_status
        CHECK (status IN (0, 1, 2)),
    CONSTRAINT ck_mailer_domain_challenges_text_bounds CHECK (
        length(domain) BETWEEN 3 AND 253
        AND domain = lower(btrim(domain))
        AND domain !~ '\s'
        AND length(verification_token) BETWEEN 16 AND 128
        AND verification_token = btrim(verification_token)
        AND verification_token !~ '\s'
        AND (failure_reason IS NULL OR length(failure_reason) BETWEEN 1 AND 512)
    ),
    CONSTRAINT fk_mailer_domain_challenges_stream
        FOREIGN KEY (tenant_id, app_id, stream_id)
        REFERENCES mailer_streams (tenant_id, app_id, stream_id) ON DELETE CASCADE
);

-- Exclusive token ownership across all tenants, apps, streams, and domains.
CREATE UNIQUE INDEX ux_mailer_domain_challenges_token
    ON mailer_domain_challenges (verification_token);

CREATE INDEX ix_mailer_domain_challenges_scope_domain
    ON mailer_domain_challenges (tenant_id, app_id, stream_id, domain);
