CREATE UNIQUE INDEX ux_mailer_sender_identities_scope_id
    ON mailer_sender_identities (tenant_id, app_id, stream_id, id);

CREATE TABLE mailer_route_versions (
    route_version_id text COLLATE "C" PRIMARY KEY,
    tenant_id text NOT NULL,
    app_id text NOT NULL,
    stream_id text NOT NULL,
    sender_id uuid NOT NULL,
    sender_verification_status integer NOT NULL,
    sender_verification_method text NOT NULL,
    transport_key text NOT NULL,
    instance_id text NOT NULL,
    secret_ref text NOT NULL,
    options_ref text NOT NULL,
    max_recipients integer NOT NULL,
    max_payload_bytes integer NOT NULL,
    verification_state integer NOT NULL,
    is_enabled boolean NOT NULL,
    CONSTRAINT fk_mailer_route_versions_scoped_sender
        FOREIGN KEY (tenant_id, app_id, stream_id, sender_id)
        REFERENCES mailer_sender_identities (tenant_id, app_id, stream_id, id),
    CONSTRAINT ck_mailer_route_versions_sender_verification CHECK (
        sender_verification_status IN (0, 1) AND
        sender_verification_method COLLATE "C" ~ '^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$'
    ),
    CONSTRAINT ck_mailer_route_versions_references CHECK (
        route_version_id ~ '^[A-Za-z0-9]([A-Za-z0-9_.-]{0,126}[A-Za-z0-9])?$' AND
        transport_key COLLATE "C" ~ '^[A-Za-z0-9][A-Za-z0-9_.:/-]{0,127}$' AND
        instance_id COLLATE "C" ~ '^[A-Za-z0-9][A-Za-z0-9_.:/-]{0,127}$' AND
        secret_ref COLLATE "C" ~ '^[A-Za-z0-9][A-Za-z0-9_.:/-]{0,127}$' AND
        options_ref COLLATE "C" ~ '^[A-Za-z0-9][A-Za-z0-9_.:/-]{0,127}$' AND
        secret_ref <> options_ref
    ),
    CONSTRAINT ck_mailer_route_versions_limits CHECK (
        max_recipients BETWEEN 1 AND 1000 AND max_payload_bytes BETWEEN 1 AND 26214400
    ),
    CONSTRAINT ck_mailer_route_versions_verification_state CHECK (verification_state IN (0, 1, 2))
);

CREATE INDEX ix_mailer_route_versions_scoped_sender
    ON mailer_route_versions (tenant_id, app_id, stream_id, sender_id);

CREATE FUNCTION mailer_route_versions_forbid_mutation()
RETURNS trigger
LANGUAGE plpgsql
AS $$
BEGIN
    RAISE EXCEPTION 'route versions are immutable' USING ERRCODE = 'restrict_violation';
END;
$$;

CREATE TRIGGER trg_mailer_route_versions_immutable
BEFORE UPDATE OR DELETE ON mailer_route_versions
FOR EACH ROW EXECUTE FUNCTION mailer_route_versions_forbid_mutation();
