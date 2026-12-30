CREATE TABLE mailer_billing_invoices (
    id uuid PRIMARY KEY,
    tenant_id text NOT NULL,
    app_id text NOT NULL,
    stream_id text NOT NULL,
    window_start timestamptz NOT NULL,
    window_end timestamptz NOT NULL,
    billed_units integer NOT NULL CHECK (billed_units >= 0),
    gross_micros bigint NOT NULL CHECK (gross_micros >= 0),
    recorded_at timestamptz NOT NULL,
    CHECK (window_end > window_start),
    UNIQUE (tenant_id, app_id, stream_id, window_start, window_end),
    FOREIGN KEY (tenant_id, app_id, stream_id)
        REFERENCES mailer_streams (tenant_id, app_id, stream_id)
);

CREATE TABLE mailer_billing_invoice_lines (
    invoice_id uuid NOT NULL REFERENCES mailer_billing_invoices (id),
    usage_fact_id uuid PRIMARY KEY,
    price_version text NOT NULL CHECK (length(btrim(price_version)) BETWEEN 1 AND 128),
    unit_micros bigint NOT NULL CHECK (unit_micros >= 0)
);

CREATE INDEX ix_mailer_billing_invoice_lines_invoice ON mailer_billing_invoice_lines (invoice_id);

CREATE TABLE mailer_billing_refunds (
    id uuid PRIMARY KEY,
    invoice_id uuid NOT NULL REFERENCES mailer_billing_invoices (id),
    amount_micros bigint NOT NULL CHECK (amount_micros > 0),
    actor text NOT NULL CHECK (length(btrim(actor)) BETWEEN 1 AND 128),
    reason text NOT NULL CHECK (length(btrim(reason)) BETWEEN 1 AND 512),
    recorded_at timestamptz NOT NULL
);

CREATE INDEX ix_mailer_billing_refunds_invoice ON mailer_billing_refunds (invoice_id);
