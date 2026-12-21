-- Apply after 003_intake. 006 is reserved by the independent template story.
-- Legacy in-progress rows without a token remain quarantined and cannot complete.
ALTER TABLE mailer_outbox
  ADD COLUMN IF NOT EXISTS lease_id uuid,
  ADD COLUMN IF NOT EXISTS lease_owner text;
