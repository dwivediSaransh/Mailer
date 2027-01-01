ALTER TABLE mailer_attempt_leases
    ADD COLUMN IF NOT EXISTS submit_fenced_at timestamptz NULL;

CREATE INDEX IF NOT EXISTS ix_mailer_attempt_leases_submit_fenced
    ON mailer_attempt_leases (lease_expires_at)
    WHERE state = 0 AND submit_fenced_at IS NOT NULL;

CREATE FUNCTION mailer_attempt_leases_forbid_submit_fence_clear()
RETURNS trigger
LANGUAGE plpgsql
AS $$
BEGIN
    IF OLD.submit_fenced_at IS NOT NULL AND NEW.submit_fenced_at IS DISTINCT FROM OLD.submit_fenced_at THEN
        RAISE EXCEPTION 'attempt submit_fenced_at is forward-only and immutable once set'
            USING ERRCODE = 'restrict_violation';
    END IF;
    RETURN NEW;
END;
$$;

CREATE TRIGGER trg_mailer_attempt_leases_submit_fence_forward_only
BEFORE UPDATE ON mailer_attempt_leases
FOR EACH ROW EXECUTE FUNCTION mailer_attempt_leases_forbid_submit_fence_clear();
