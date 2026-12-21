CREATE TABLE mailer_attempt_leases (
    attempt_id uuid NOT NULL,
    fence bigint NOT NULL,
    lease_owner text NOT NULL,
    claimed_at timestamptz NOT NULL,
    lease_expires_at timestamptz NOT NULL,
    state smallint NOT NULL,
    completed_at timestamptz NULL,
    terminal_outcome smallint NULL,
    CONSTRAINT pk_mailer_attempt_leases PRIMARY KEY (attempt_id),
    CONSTRAINT ck_mailer_attempt_leases_fence CHECK (fence > 0),
    CONSTRAINT ck_mailer_attempt_leases_owner
        CHECK (length(lease_owner) BETWEEN 1 AND 255 AND lease_owner = btrim(lease_owner) AND lease_owner !~ '\s'),
    CONSTRAINT ck_mailer_attempt_leases_timestamps CHECK (lease_expires_at > claimed_at),
    CONSTRAINT ck_mailer_attempt_leases_state CHECK (state IN (0, 1)),
    CONSTRAINT ck_mailer_attempt_leases_terminal_outcome CHECK (terminal_outcome IN (0, 1, 2)),
    CONSTRAINT ck_mailer_attempt_leases_terminal
        CHECK ((state = 1) = (completed_at IS NOT NULL) AND (state = 1) = (terminal_outcome IS NOT NULL))
);

CREATE INDEX ix_mailer_attempt_leases_owner ON mailer_attempt_leases (lease_owner, lease_expires_at);

CREATE INDEX ix_mailer_attempt_leases_claimable ON mailer_attempt_leases (lease_expires_at) WHERE state = 0;