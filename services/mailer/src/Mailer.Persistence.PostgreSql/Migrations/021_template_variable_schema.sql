ALTER TABLE mailer_templates
    ADD COLUMN variable_schema jsonb NULL,
    ADD CONSTRAINT ck_mailer_templates_variable_schema CHECK (
        CASE
            WHEN variable_schema IS NULL THEN true
            WHEN jsonb_typeof(variable_schema) = 'array' THEN jsonb_array_length(variable_schema) <= 100
            ELSE false
        END
    );
