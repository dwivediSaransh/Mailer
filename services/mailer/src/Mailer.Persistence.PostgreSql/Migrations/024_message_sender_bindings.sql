CREATE TABLE mailer_message_sender_bindings (
    message_id uuid PRIMARY KEY,
    tenant_id text NOT NULL,
    app_id text NOT NULL,
    stream_id text NOT NULL,
    sender_id uuid NOT NULL,
    CONSTRAINT fk_mailer_message_sender_bindings_message
        FOREIGN KEY (tenant_id, app_id, stream_id, message_id)
        REFERENCES mailer_messages (tenant_id, app_id, stream_id, id) ON DELETE CASCADE,
    CONSTRAINT fk_mailer_message_sender_bindings_sender
        FOREIGN KEY (tenant_id, app_id, stream_id, sender_id)
        REFERENCES mailer_sender_identities (tenant_id, app_id, stream_id, id)
);

CREATE INDEX ix_mailer_message_sender_bindings_sender
    ON mailer_message_sender_bindings (tenant_id, app_id, stream_id, sender_id);

CREATE FUNCTION mailer_message_sender_bindings_forbid_update()
RETURNS trigger
LANGUAGE plpgsql
AS $$
BEGIN
    RAISE EXCEPTION 'message sender bindings are immutable' USING ERRCODE = 'restrict_violation';
END;
$$;

CREATE TRIGGER trg_mailer_message_sender_bindings_immutable
BEFORE UPDATE ON mailer_message_sender_bindings
FOR EACH ROW EXECUTE FUNCTION mailer_message_sender_bindings_forbid_update();
