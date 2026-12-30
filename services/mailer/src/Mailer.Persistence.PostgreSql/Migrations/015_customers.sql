-- Customer projects, explicit role assignments, and invite-only onboarding gate state.
CREATE TABLE mailer_customer_projects (
    id uuid NOT NULL,
    tenant_id text NOT NULL,
    project_id text NOT NULL,
    display_name text NOT NULL,
    onboarding_mode text NOT NULL,
    project_state text NOT NULL,
    external_activation_enabled boolean NOT NULL DEFAULT false,
    external_activation_approval_ref text NULL,
    external_activated_by text NULL,
    external_activated_at timestamptz NULL,
    created_by text NOT NULL,
    created_at timestamptz NOT NULL,
    activated_at timestamptz NULL,
    suspended_at timestamptz NULL,
    archived_at timestamptz NULL,
    CONSTRAINT pk_mailer_customer_projects PRIMARY KEY (id),
    CONSTRAINT uq_mailer_customer_projects_identity_scope UNIQUE (id, tenant_id, project_id),
    CONSTRAINT ck_mailer_customer_projects_mode CHECK (onboarding_mode = 'InviteOnly'),
    CONSTRAINT ck_mailer_customer_projects_state CHECK (
        project_state IN ('Inactive', 'Active', 'Suspended', 'Archived')
    ),
    CONSTRAINT ck_mailer_customer_projects_external_gate CHECK (
        (external_activation_enabled = false
            AND external_activation_approval_ref IS NULL
            AND external_activated_by IS NULL
            AND external_activated_at IS NULL)
        OR (external_activation_enabled = true
            AND project_state = 'Active'
            AND external_activation_approval_ref IS NOT NULL
            AND external_activated_by IS NOT NULL
            AND external_activated_at IS NOT NULL)
    ),
    CONSTRAINT ck_mailer_customer_projects_text_bounds CHECK (
        btrim(tenant_id) <> '' AND length(tenant_id) <= 128
        AND btrim(project_id) <> '' AND length(project_id) <= 128
        AND btrim(display_name) <> '' AND length(display_name) <= 128
        AND btrim(created_by) <> '' AND length(created_by) <= 128
    )
);

CREATE UNIQUE INDEX ux_mailer_customer_projects_scope
    ON mailer_customer_projects (tenant_id, project_id);

CREATE TABLE mailer_customer_roles (
    id uuid NOT NULL,
    customer_project_id uuid NOT NULL,
    tenant_id text NOT NULL,
    project_id text NOT NULL,
    member_id text NOT NULL,
    role text NOT NULL,
    status text NOT NULL,
    invited_by text NOT NULL,
    invited_at timestamptz NOT NULL,
    accepted_at timestamptz NULL,
    revoked_by text NULL,
    revoked_at timestamptz NULL,
    CONSTRAINT pk_mailer_customer_roles PRIMARY KEY (id),
    CONSTRAINT fk_mailer_customer_roles_project
        FOREIGN KEY (customer_project_id, tenant_id, project_id)
        REFERENCES mailer_customer_projects (id, tenant_id, project_id) ON DELETE CASCADE,
    CONSTRAINT ck_mailer_customer_roles_role CHECK (
        role IN ('Owner', 'Admin', 'Developer', 'Viewer')
    ),
    CONSTRAINT ck_mailer_customer_roles_status CHECK (
        status IN ('Invited', 'Active', 'Revoked')
    ),
    CONSTRAINT ck_mailer_customer_roles_shape CHECK (
        (status = 'Invited' AND accepted_at IS NULL AND revoked_by IS NULL AND revoked_at IS NULL)
        OR (status = 'Active' AND accepted_at IS NOT NULL AND revoked_by IS NULL AND revoked_at IS NULL)
        OR (status = 'Revoked' AND revoked_by IS NOT NULL AND revoked_at IS NOT NULL)
    )
);

CREATE INDEX ix_mailer_customer_roles_project
    ON mailer_customer_roles (customer_project_id);

CREATE TABLE mailer_customer_onboarding (
    customer_project_id uuid NOT NULL,
    tenant_id text NOT NULL,
    project_id text NOT NULL,
    stage text NOT NULL,
    domain_name text NULL,
    domain_status text NOT NULL,
    domain_control_status text NOT NULL,
    domain_control_challenge_id uuid NULL,
    intended_use text NULL,
    intended_use_status text NOT NULL,
    technical_contact_email text NULL,
    abuse_contact_email text NULL,
    contacts_status text NOT NULL,
    risk_class text NOT NULL,
    risk_status text NOT NULL,
    terms_version text NULL,
    terms_status text NOT NULL,
    denial_reason text NULL,
    updated_by text NOT NULL,
    updated_at timestamptz NOT NULL,
    CONSTRAINT pk_mailer_customer_onboarding PRIMARY KEY (customer_project_id),
    CONSTRAINT fk_mailer_customer_onboarding_project
        FOREIGN KEY (customer_project_id, tenant_id, project_id)
        REFERENCES mailer_customer_projects (id, tenant_id, project_id) ON DELETE CASCADE,
    CONSTRAINT ck_mailer_customer_onboarding_stage CHECK (
        stage IN ('Draft', 'ReadyForReview', 'Activated', 'Denied', 'Suspended')
    ),
    CONSTRAINT ck_mailer_customer_onboarding_domain_status CHECK (
        domain_status IN ('Pending', 'Approved', 'Rejected')
    ),
    CONSTRAINT ck_mailer_customer_onboarding_domain_control_status CHECK (
        domain_control_status IN ('Pending', 'Approved', 'Rejected')
    ),
    CONSTRAINT ck_mailer_customer_onboarding_approved_challenge CHECK (
        domain_control_status <> 'Approved'
        OR (
            domain_name IS NOT NULL
            AND domain_control_challenge_id IS NOT NULL
            AND domain_control_challenge_id <> '00000000-0000-0000-0000-000000000000'::uuid
        )
    ),
    CONSTRAINT ck_mailer_customer_onboarding_intended_use_status CHECK (
        intended_use_status IN ('Pending', 'Approved', 'Rejected')
    ),
    CONSTRAINT ck_mailer_customer_onboarding_contacts_status CHECK (
        contacts_status IN ('Pending', 'Approved', 'Rejected')
    ),
    CONSTRAINT ck_mailer_customer_onboarding_risk_class CHECK (
        risk_class IN ('Unspecified', 'Low', 'Standard', 'Elevated', 'Prohibited')
    ),
    CONSTRAINT ck_mailer_customer_onboarding_risk_status CHECK (
        risk_status IN ('Pending', 'Approved', 'Rejected')
    ),
    CONSTRAINT ck_mailer_customer_onboarding_terms_status CHECK (
        terms_status IN ('Pending', 'Approved', 'Rejected')
    ),
    -- Unapproved or incomplete onboarding cannot be persisted in Activated state.
    CONSTRAINT ck_mailer_customer_onboarding_activated_gates CHECK (
        stage <> 'Activated'
        OR (
            domain_status = 'Approved'
            AND domain_name IS NOT NULL
            AND domain_control_status = 'Approved'
            AND intended_use_status = 'Approved'
            AND intended_use IS NOT NULL
            AND contacts_status = 'Approved'
            AND technical_contact_email IS NOT NULL
            AND abuse_contact_email IS NOT NULL
            AND risk_status = 'Approved'
            AND risk_class IN ('Low', 'Standard', 'Elevated')
            AND terms_status = 'Approved'
            AND terms_version IS NOT NULL
        )
    )
);

CREATE UNIQUE INDEX ux_mailer_customer_onboarding_scope
    ON mailer_customer_onboarding (tenant_id, project_id);
