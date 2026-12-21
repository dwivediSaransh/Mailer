CREATE TABLE mailer_templates (
    id uuid NOT NULL,
    tenant_id text NOT NULL,
    app_id text NOT NULL,
    stream_id text NOT NULL,
    template_id text NOT NULL,
    version integer NOT NULL,
    content text NOT NULL,
    content_hash text NOT NULL,
    state integer NOT NULL,
    approved_by text NULL,
    created_at timestamptz NOT NULL,
    published_at timestamptz NULL,
    CONSTRAINT pk_mailer_templates PRIMARY KEY (id),
    CONSTRAINT ux_mailer_templates_scope_version UNIQUE (tenant_id, app_id, stream_id, template_id, version),
    CONSTRAINT ck_mailer_templates_content_hash CHECK (length(content_hash) = 64 AND content_hash ~ '^[0-9a-f]{64}$'),
    CONSTRAINT ck_mailer_templates_version CHECK (version > 0),
    CONSTRAINT ck_mailer_templates_state CHECK (state IN (0, 1)),
    CONSTRAINT ck_mailer_templates_published CHECK (
        (state = 0 AND approved_by IS NULL AND published_at IS NULL)
        OR (state = 1 AND approved_by IS NOT NULL AND published_at IS NOT NULL)
    ),
    CONSTRAINT ck_mailer_templates_timestamps CHECK (published_at IS NULL OR published_at > created_at),
    CONSTRAINT fk_mailer_templates_stream
        FOREIGN KEY (tenant_id, app_id, stream_id)
        REFERENCES mailer_streams (tenant_id, app_id, stream_id) ON DELETE CASCADE
);

CREATE OR REPLACE FUNCTION mailer_templates_forbid_immutable_change()
RETURNS trigger
LANGUAGE plpgsql
AS $$
BEGIN
    IF OLD.state = 1 THEN
        RAISE EXCEPTION 'published template versions are immutable (template_id=%, version=%)', OLD.template_id, OLD.version
            USING ERRCODE = 'restrict_violation';
    END IF;

    RETURN NEW;
END;
$$;

CREATE TRIGGER trg_mailer_templates_immutable
BEFORE UPDATE OR DELETE ON mailer_templates
FOR EACH ROW EXECUTE FUNCTION mailer_templates_forbid_immutable_change();