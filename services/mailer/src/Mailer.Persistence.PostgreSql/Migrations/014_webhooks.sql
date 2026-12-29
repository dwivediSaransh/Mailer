-- Outbound webhook delivery state (idempotent delivery IDs, capped retries, dead-lettering)
-- and append-only replay audit log.
CREATE TABLE mailer_webhook_deliveries (
    delivery_id uuid NOT NULL,
    tenant_id text NOT NULL,
    endpoint_id text NOT NULL,
    event_id text NOT NULL,
    destination_host text NOT NULL,
    status text NOT NULL,
    attempt_count integer NOT NULL DEFAULT 0,
    max_attempts integer NOT NULL,
    last_outcome text NULL,
    last_status_code integer NULL,
    last_error text NULL,
    next_attempt_at timestamptz NULL,
    dead_letter_reason_code text NULL,
    dead_lettered_at timestamptz NULL,
    replay_expires_at timestamptz NULL,
    delivered_at timestamptz NULL,
    created_at timestamptz NOT NULL,
    updated_at timestamptz NOT NULL,
    CONSTRAINT pk_mailer_webhook_deliveries PRIMARY KEY (delivery_id),
    CONSTRAINT ck_mailer_webhook_deliveries_tenant CHECK (btrim(tenant_id) <> '' AND length(tenant_id) <= 128),
    CONSTRAINT ck_mailer_webhook_deliveries_endpoint CHECK (btrim(endpoint_id) <> '' AND length(endpoint_id) <= 128),
    CONSTRAINT ck_mailer_webhook_deliveries_event CHECK (btrim(event_id) <> '' AND length(event_id) <= 128),
    CONSTRAINT ck_mailer_webhook_deliveries_host CHECK (btrim(destination_host) <> '' AND length(destination_host) <= 255),
    CONSTRAINT ck_mailer_webhook_deliveries_status CHECK (
        status IN ('Pending', 'RetryScheduled', 'Delivered', 'DeadLettered')
    ),
    CONSTRAINT ck_mailer_webhook_deliveries_attempt_count CHECK (attempt_count >= 0),
    CONSTRAINT ck_mailer_webhook_deliveries_max_attempts CHECK (max_attempts >= 1),
    CONSTRAINT ck_mailer_webhook_deliveries_last_outcome CHECK (
        last_outcome IS NULL OR last_outcome IN ('Delivered', 'TransientFailure', 'PermanentFailure', 'SsrfBlocked')
    ),
    CONSTRAINT ck_mailer_webhook_deliveries_last_error CHECK (
        last_error IS NULL OR (btrim(last_error) <> '' AND length(last_error) BETWEEN 1 AND 512)
    ),
    CONSTRAINT ck_mailer_webhook_deliveries_dlq_reason CHECK (
        dead_letter_reason_code IS NULL OR dead_letter_reason_code IN (
            'RetryBudgetExhausted',
            'DeliveryWindowExpired',
            'PermanentRejection',
            'SsrfBlocked'
        )
    ),
    CONSTRAINT ck_mailer_webhook_deliveries_state_shape CHECK (
        (status = 'Pending'
            AND next_attempt_at IS NULL
            AND dead_letter_reason_code IS NULL
            AND dead_lettered_at IS NULL
            AND delivered_at IS NULL)
        OR (status = 'RetryScheduled'
            AND attempt_count >= 1
            AND next_attempt_at IS NOT NULL
            AND dead_letter_reason_code IS NULL
            AND dead_lettered_at IS NULL
            AND delivered_at IS NULL)
        OR (status = 'Delivered'
            AND attempt_count >= 1
            AND next_attempt_at IS NULL
            AND dead_letter_reason_code IS NULL
            AND dead_lettered_at IS NULL
            AND delivered_at IS NOT NULL)
        OR (status = 'DeadLettered'
            AND attempt_count >= 1
            AND next_attempt_at IS NULL
            AND dead_letter_reason_code IS NOT NULL
            AND dead_lettered_at IS NOT NULL
            AND delivered_at IS NULL)
    )
);

-- Idempotent delivery key: one delivery row per (tenant, endpoint, event).
CREATE UNIQUE INDEX ux_mailer_webhook_deliveries_key
    ON mailer_webhook_deliveries (tenant_id, endpoint_id, event_id);

CREATE INDEX ix_mailer_webhook_deliveries_retry_due
    ON mailer_webhook_deliveries (next_attempt_at)
    WHERE status = 'RetryScheduled';

-- Append-only audit log of every webhook dead-letter replay decision (authorized or rejected).
CREATE TABLE mailer_webhook_replay_audit (
    audit_id uuid NOT NULL,
    delivery_id uuid NOT NULL,
    tenant_id text NOT NULL,
    actor text NOT NULL,
    reason text NOT NULL,
    decision text NOT NULL,
    decision_detail text NOT NULL,
    requested_at timestamptz NOT NULL,
    replay_expires_at timestamptz NULL,
    CONSTRAINT pk_mailer_webhook_replay_audit PRIMARY KEY (audit_id),
    CONSTRAINT fk_mailer_webhook_replay_audit_delivery
        FOREIGN KEY (delivery_id) REFERENCES mailer_webhook_deliveries (delivery_id),
    CONSTRAINT ck_mailer_webhook_replay_audit_actor CHECK (btrim(actor) <> '' AND length(actor) <= 255),
    CONSTRAINT ck_mailer_webhook_replay_audit_reason CHECK (btrim(reason) <> '' AND length(reason) <= 512),
    CONSTRAINT ck_mailer_webhook_replay_audit_decision CHECK (decision IN ('Authorized', 'Rejected')),
    CONSTRAINT ck_mailer_webhook_replay_audit_detail CHECK (btrim(decision_detail) <> '' AND length(decision_detail) <= 512)
);

CREATE INDEX ix_mailer_webhook_replay_audit_delivery
    ON mailer_webhook_replay_audit (delivery_id, requested_at);
