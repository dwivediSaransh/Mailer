CREATE UNIQUE INDEX ux_mailer_messages_scope_id
    ON mailer_messages (tenant_id, app_id, stream_id, id);

-- Enforce the binding on new writes and key changes without discarding preexisting
-- inconsistent records. Scoped reads also join the owning message.
ALTER TABLE mailer_rendered_payloads
    ADD CONSTRAINT fk_mailer_rendered_payloads_scoped_message
    FOREIGN KEY (tenant_id, app_id, stream_id, message_id)
    REFERENCES mailer_messages (tenant_id, app_id, stream_id, id)
    ON DELETE CASCADE NOT VALID;
