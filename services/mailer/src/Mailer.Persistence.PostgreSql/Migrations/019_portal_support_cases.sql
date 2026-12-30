CREATE TABLE mailer_portal_support_cases (
    id uuid NOT NULL,
    tenant_id text NOT NULL,
    app_id text NOT NULL,
    assigned_actor_id text NULL,
    state smallint NOT NULL,
    diagnosis smallint NOT NULL,
    CONSTRAINT pk_mailer_portal_support_cases PRIMARY KEY (id),
    CONSTRAINT uq_mailer_portal_support_cases_scope UNIQUE (id, tenant_id, app_id),
    CONSTRAINT fk_mailer_portal_support_cases_app FOREIGN KEY (tenant_id, app_id)
        REFERENCES mailer_applications (tenant_id, app_id),
    CONSTRAINT ck_mailer_portal_support_cases_actor CHECK (
        assigned_actor_id IS NULL OR
        (length(assigned_actor_id) BETWEEN 1 AND 200 AND assigned_actor_id = btrim(assigned_actor_id))
    ),
    CONSTRAINT ck_mailer_portal_support_cases_state CHECK (state IN (1, 2, 3)),
    CONSTRAINT ck_mailer_portal_support_cases_diagnosis CHECK (diagnosis IN (1, 2, 3, 4))
);

CREATE TABLE mailer_portal_support_access (
    id uuid NOT NULL,
    case_id uuid NOT NULL,
    tenant_id text NOT NULL,
    app_id text NOT NULL,
    actor_id text NOT NULL,
    accessed_at timestamptz NOT NULL DEFAULT pg_catalog.statement_timestamp(),
    CONSTRAINT pk_mailer_portal_support_access PRIMARY KEY (id),
    CONSTRAINT fk_mailer_portal_support_access_case FOREIGN KEY (case_id, tenant_id, app_id)
        REFERENCES mailer_portal_support_cases (id, tenant_id, app_id),
    CONSTRAINT ck_mailer_portal_support_access_actor CHECK (
        length(actor_id) BETWEEN 1 AND 200 AND actor_id = btrim(actor_id)
    )
);

CREATE INDEX ix_mailer_portal_support_access_case
    ON mailer_portal_support_access (case_id, tenant_id, app_id, accessed_at);

-- The application can be granted the routine without case update or audit table permissions.
DO $$
DECLARE
    v_schema text := pg_catalog.current_schema();
BEGIN
    IF v_schema IS NULL OR v_schema = 'pg_catalog' OR v_schema = 'pg_temp' THEN
        RAISE EXCEPTION 'Cannot install the Mailer support reader into schema %', v_schema;
    END IF;

    EXECUTE format(
        $fn$
        CREATE FUNCTION %1$I.mailer_read_portal_support_case(
            p_case_id uuid, p_tenant_id text, p_app_id text, p_actor_id text, p_audit_id uuid)
        RETURNS TABLE (case_id uuid, state smallint, diagnosis smallint)
        LANGUAGE sql
        SECURITY DEFINER
        SET search_path = pg_catalog, pg_temp
        AS $body$
            WITH matched AS MATERIALIZED (
                SELECT c.id, c.tenant_id, c.app_id, c.state, c.diagnosis
                FROM %1$I.mailer_portal_support_cases AS c
                WHERE c.id = p_case_id AND c.tenant_id = p_tenant_id AND c.app_id = p_app_id
                  AND c.assigned_actor_id = p_actor_id
                FOR SHARE OF c
            ),
            audited AS (
                INSERT INTO %1$I.mailer_portal_support_access AS a (id, case_id, tenant_id, app_id, actor_id)
                SELECT p_audit_id, m.id, m.tenant_id, m.app_id, p_actor_id FROM matched AS m
                RETURNING a.case_id
            )
            SELECT m.id, m.state, m.diagnosis
            FROM matched AS m JOIN audited AS a ON a.case_id = m.id;
        $body$;
        $fn$,
        v_schema
    );

    EXECUTE format(
        'REVOKE ALL ON FUNCTION %I.mailer_read_portal_support_case(uuid, text, text, text, uuid) FROM PUBLIC;',
        v_schema
    );
END
$$;
