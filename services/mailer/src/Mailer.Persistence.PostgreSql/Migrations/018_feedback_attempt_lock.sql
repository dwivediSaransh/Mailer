DO $$
DECLARE
    v_schema text := pg_catalog.current_schema();
BEGIN
    IF v_schema IS NULL OR v_schema = 'pg_catalog' OR v_schema = 'pg_temp' THEN
        RAISE EXCEPTION 'Cannot install mailer_lock_feedback_attempt into schema %', v_schema;
    END IF;

    EXECUTE format(
        $fn$
        CREATE OR REPLACE FUNCTION %1$I.mailer_lock_feedback_attempt(p_attempt_id uuid)
        RETURNS TABLE (state smallint, terminal_outcome smallint)
        LANGUAGE sql
        SECURITY DEFINER
        SET search_path = pg_catalog, pg_temp
        AS $body$
            SELECT l.state, l.terminal_outcome
            FROM %1$I.mailer_attempt_leases AS l
            WHERE l.attempt_id = p_attempt_id
            FOR UPDATE;
        $body$;
        $fn$,
        v_schema
    );

    EXECUTE format(
        'REVOKE ALL ON FUNCTION %I.mailer_lock_feedback_attempt(uuid) FROM PUBLIC;',
        v_schema
    );
END
$$;
