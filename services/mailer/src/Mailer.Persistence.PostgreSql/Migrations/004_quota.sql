CREATE TABLE mailer_quota_counters (
    tenant_id text NOT NULL,
    app_id text NOT NULL,
    stream_id text NOT NULL,
    quota_limit integer NOT NULL,
    used_units integer NOT NULL,
    updated_at timestamptz NOT NULL,
    CONSTRAINT pk_mailer_quota_counters PRIMARY KEY (tenant_id, app_id, stream_id),
    CONSTRAINT ck_mailer_quota_counter_limit CHECK (quota_limit > 0),
    CONSTRAINT ck_mailer_quota_counter_used CHECK (used_units >= 0 AND used_units <= quota_limit),
    CONSTRAINT fk_mailer_quota_counter_stream
        FOREIGN KEY (tenant_id, app_id, stream_id)
        REFERENCES mailer_streams (tenant_id, app_id, stream_id) ON DELETE CASCADE
);

CREATE TABLE mailer_quota_reservations (
    id uuid NOT NULL,
    tenant_id text NOT NULL,
    app_id text NOT NULL,
    stream_id text NOT NULL,
    reservation_key text NOT NULL,
    units integer NOT NULL,
    created_at timestamptz NOT NULL,
    CONSTRAINT pk_mailer_quota_reservations PRIMARY KEY (id),
    CONSTRAINT ck_mailer_quota_reservation_units CHECK (units > 0),
    CONSTRAINT ck_mailer_quota_reservation_key
        CHECK (length(reservation_key) BETWEEN 1 AND 255 AND reservation_key = btrim(reservation_key) AND reservation_key !~ '\s'),
    CONSTRAINT fk_mailer_quota_reservation_stream
        FOREIGN KEY (tenant_id, app_id, stream_id)
        REFERENCES mailer_streams (tenant_id, app_id, stream_id) ON DELETE CASCADE,
    CONSTRAINT ux_mailer_quota_reservation_scope_key UNIQUE (tenant_id, app_id, stream_id, reservation_key)
);

CREATE INDEX ix_mailer_quota_reservations_scope
    ON mailer_quota_reservations (tenant_id, app_id, stream_id, created_at);