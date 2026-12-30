CREATE UNIQUE INDEX ux_mailer_outbox_dispatch_identity
    ON mailer_outbox (id, message_id, recipient_id);

CREATE UNIQUE INDEX ux_mailer_message_sender_bindings_exact
    ON mailer_message_sender_bindings (tenant_id, app_id, stream_id, message_id, sender_id);

CREATE UNIQUE INDEX ux_mailer_route_versions_exact
    ON mailer_route_versions (tenant_id, app_id, stream_id, sender_id, route_version_id);

CREATE TABLE mailer_outbox_route_assignments (
    dispatch_id uuid PRIMARY KEY,
    message_id uuid NOT NULL,
    recipient_id uuid NOT NULL,
    tenant_id text NOT NULL,
    app_id text NOT NULL,
    stream_id text NOT NULL,
    sender_id uuid NOT NULL,
    route_version_id text COLLATE "C" NOT NULL,
    CONSTRAINT fk_mailer_outbox_route_assignments_dispatch
        FOREIGN KEY (dispatch_id, message_id, recipient_id)
        REFERENCES mailer_outbox (id, message_id, recipient_id) ON DELETE CASCADE,
    CONSTRAINT fk_mailer_outbox_route_assignments_sender_binding
        FOREIGN KEY (tenant_id, app_id, stream_id, message_id, sender_id)
        REFERENCES mailer_message_sender_bindings (tenant_id, app_id, stream_id, message_id, sender_id),
    CONSTRAINT fk_mailer_outbox_route_assignments_version
        FOREIGN KEY (tenant_id, app_id, stream_id, sender_id, route_version_id)
        REFERENCES mailer_route_versions (tenant_id, app_id, stream_id, sender_id, route_version_id)
);

CREATE INDEX ix_mailer_outbox_route_assignments_sender_binding
    ON mailer_outbox_route_assignments (tenant_id, app_id, stream_id, message_id, sender_id);

CREATE INDEX ix_mailer_outbox_route_assignments_version
    ON mailer_outbox_route_assignments (tenant_id, app_id, stream_id, sender_id, route_version_id);

CREATE FUNCTION mailer_outbox_route_assignments_forbid_mutation()
RETURNS trigger
LANGUAGE plpgsql
AS $$
BEGIN
    IF TG_OP = 'DELETE' AND NOT EXISTS (SELECT 1 FROM mailer_outbox WHERE id = OLD.dispatch_id) THEN
        RETURN OLD;
    END IF;
    RAISE EXCEPTION 'outbox route assignments are immutable' USING ERRCODE = 'restrict_violation';
END;
$$;

CREATE TRIGGER trg_mailer_outbox_route_assignments_immutable
BEFORE UPDATE OR DELETE ON mailer_outbox_route_assignments
FOR EACH ROW EXECUTE FUNCTION mailer_outbox_route_assignments_forbid_mutation();
