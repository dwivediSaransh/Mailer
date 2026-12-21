CREATE TABLE mailer_delivery_events (
    id uuid NOT NULL,
    event_id text NOT NULL,
    schema_version text NOT NULL,
    tenant_id text NOT NULL,
    message_id uuid NOT NULL,
    recipient_id uuid NOT NULL,
    attempt_id uuid NULL,
    route_version_id text NOT NULL,
    event_type integer NOT NULL,
    occurred_at timestamptz NOT NULL,
    observed_at timestamptz NOT NULL,
    provenance_class integer NOT NULL,
    source_namespace text NOT NULL,
    source_event_id text NOT NULL,
    quarantined boolean NOT NULL,
    quarantine_reason text NULL,
    raw_event_ref text NULL,
    created_at timestamptz NOT NULL,
    CONSTRAINT pk_mailer_delivery_events PRIMARY KEY (id),
    CONSTRAINT ck_mailer_delivery_events_event_type CHECK (event_type BETWEEN 0 AND 10),
    CONSTRAINT ck_mailer_delivery_events_provenance CHECK (provenance_class IN (0, 1)),
    CONSTRAINT ck_mailer_delivery_events_timestamps CHECK (occurred_at <= observed_at),
    CONSTRAINT ck_mailer_delivery_events_quarantine CHECK (
        (quarantined AND quarantine_reason IS NOT NULL AND length(quarantine_reason) BETWEEN 1 AND 200 AND attempt_id IS NULL)
        OR (NOT quarantined AND quarantine_reason IS NULL)
    ),
    CONSTRAINT ck_mailer_delivery_events_submission_attempt CHECK (
        quarantined OR event_type NOT IN (2, 3, 4, 5, 6) OR attempt_id IS NOT NULL
    ),
    CONSTRAINT ck_mailer_delivery_events_remote_provenance CHECK (
        (event_type BETWEEN 7 AND 10) = (provenance_class = 1)
    ),
    CONSTRAINT ck_mailer_delivery_events_text_lengths CHECK (
        length(event_id) BETWEEN 1 AND 100
        AND length(route_version_id) BETWEEN 1 AND 100
        AND length(source_namespace) BETWEEN 1 AND 100
        AND length(source_event_id) BETWEEN 1 AND 200
        AND (quarantine_reason IS NULL OR length(quarantine_reason) BETWEEN 1 AND 200)
        AND (raw_event_ref IS NULL OR length(raw_event_ref) BETWEEN 1 AND 500)
    ),
    CONSTRAINT fk_mailer_delivery_events_tenant
        FOREIGN KEY (tenant_id) REFERENCES mailer_tenants (tenant_id) ON DELETE RESTRICT,
    CONSTRAINT fk_mailer_delivery_events_message
        FOREIGN KEY (message_id) REFERENCES mailer_messages (id) ON DELETE RESTRICT,
    CONSTRAINT fk_mailer_delivery_events_recipient
        FOREIGN KEY (message_id, recipient_id)
        REFERENCES mailer_recipients (message_id, id) ON DELETE RESTRICT
);

CREATE UNIQUE INDEX ux_mailer_delivery_events_dedupe_applied
    ON mailer_delivery_events (source_namespace, source_event_id, attempt_id)
    WHERE quarantined = false;

CREATE UNIQUE INDEX ux_mailer_delivery_events_dedupe_quarantined
    ON mailer_delivery_events (source_namespace, source_event_id)
    WHERE quarantined = true;

CREATE INDEX ix_mailer_delivery_events_scope
    ON mailer_delivery_events (tenant_id, occurred_at);

CREATE INDEX ix_mailer_delivery_events_message
    ON mailer_delivery_events (message_id, occurred_at);

CREATE INDEX ix_mailer_delivery_events_recipient
    ON mailer_delivery_events (message_id, recipient_id);

CREATE OR REPLACE FUNCTION mailer_delivery_events_forbid_change()
RETURNS trigger
LANGUAGE plpgsql
AS $$
BEGIN
    RAISE EXCEPTION 'delivery events are append-only (event_id=%)', OLD.event_id
        USING ERRCODE = 'restrict_violation';
END;
$$;

CREATE TRIGGER trg_mailer_delivery_events_immutable
BEFORE UPDATE OR DELETE ON mailer_delivery_events
FOR EACH ROW EXECUTE FUNCTION mailer_delivery_events_forbid_change();