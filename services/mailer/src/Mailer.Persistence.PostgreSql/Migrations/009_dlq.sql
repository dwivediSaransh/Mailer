-- Dead letters are safe, content-free records of a failed handoff: ids, a bounded reason and the
-- optional resolution only. They are immutable apart from the resolution and the first replay
-- authorization.
CREATE TABLE mailer_dead_letters (
    id uuid NOT NULL,
    message_id uuid NOT NULL,
    attempt_id uuid NOT NULL,
    attempt_number integer NOT NULL,
    reason_code text NOT NULL,
    reason text NOT NULL,
    resolution text NULL,
    created_at timestamptz NOT NULL,
    replay_expires_at timestamptz NULL,
    replay_requested_by text NULL,
    replay_requested_at timestamptz NULL,
    replay_reason text NULL,
    CONSTRAINT pk_mailer_dead_letters PRIMARY KEY (id),
    CONSTRAINT ck_mailer_dead_letters_attempt_number CHECK (attempt_number >= 1),
    CONSTRAINT ck_mailer_dead_letters_reason_code CHECK (
        reason_code IN (
            'TransientPreacceptanceFailure',
            'PermanentNonAcceptance',
            'PolicyBlocked',
            'UnknownOutcome',
            'UnmatchedAttempt'
        )
    ),
    CONSTRAINT ck_mailer_dead_letters_reason CHECK (length(reason) BETWEEN 1 AND 512),
    CONSTRAINT ck_mailer_dead_letters_resolution CHECK (
        resolution IS NULL OR (btrim(resolution) <> '' AND length(resolution) BETWEEN 1 AND 512)
    ),
    CONSTRAINT ck_mailer_dead_letters_expiry CHECK (
        replay_expires_at IS NULL OR replay_expires_at > created_at
    ),
    CONSTRAINT ck_mailer_dead_letters_actor CHECK (
        replay_requested_by IS NULL OR length(replay_requested_by) BETWEEN 1 AND 255
    ),
    CONSTRAINT ck_mailer_dead_letters_replay_authorization CHECK (
        (replay_requested_by IS NULL AND replay_requested_at IS NULL AND replay_reason IS NULL)
        OR (replay_requested_by IS NOT NULL
            AND replay_requested_at IS NOT NULL
            AND replay_reason IS NOT NULL
            AND replay_expires_at IS NOT NULL
            AND replay_requested_at >= created_at
            AND replay_requested_at < replay_expires_at
            AND length(replay_reason) BETWEEN 1 AND 512)
    )
);

-- One dead letter per message attempt: a duplicate insert is a no-op and a different record for the
-- same attempt can never replace it.
CREATE UNIQUE INDEX ux_mailer_dead_letters_message_attempt
    ON mailer_dead_letters (message_id, attempt_id);

-- The replayable set: rows still waiting for an authorization, ordered by their window.
CREATE INDEX ix_mailer_dead_letters_replay_window
    ON mailer_dead_letters (replay_expires_at)
    WHERE replay_requested_by IS NULL;

CREATE INDEX ix_mailer_dead_letters_created_at
    ON mailer_dead_letters (created_at);