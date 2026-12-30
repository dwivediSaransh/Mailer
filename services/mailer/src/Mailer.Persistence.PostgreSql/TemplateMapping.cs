using System;
using Mailer.Domain.Templates;
using Mailer.Domain.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace Mailer.Persistence.PostgreSql;

/// <summary>
/// Persistence row for one template version inside one tenancy scope. The key is the scope plus
/// the logical template id plus the positive version number, so a version can never be written in
/// another tenant or app/stream, and two versions of one logical template never share a number.
/// Content and hash are stored together; the row is a draft (state 0, no approver) until it is
/// published, and a published row is immutable through the database trigger named in the schema.
/// </summary>
public sealed class TemplateVersionRow
{
    public Guid Id { get; set; }

    public TenantId TenantId { get; set; }

    public AppId AppId { get; set; }

    public StreamId StreamId { get; set; }

    public string TemplateId { get; set; } = string.Empty;

    public int Version { get; set; }

    public string Content { get; set; } = string.Empty;

    public string ContentHash { get; set; } = string.Empty;
    public string? VariableSchemaJson { get; set; }

    public TemplateVersionState State { get; set; }

    public string? ApprovedBy { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? PublishedAt { get; set; }

    public StreamRecord Stream { get; set; } = null!;

    /// <summary>
    /// Rehydrates the immutable domain version from the row. The content hash is recomputed by the
    /// domain and compared with the stored digest, so a drifted row cannot be presented as the same
    /// version; a published row is rebuilt through <see cref="TemplateVersion.Publish"/>, which pins
    /// the approving scope to the owning scope.
    /// </summary>
    /// <exception cref="InvalidOperationException">The stored hash, approver or publication timestamp is missing or inconsistent.</exception>
    public TemplateVersion ToTemplateVersion()
    {
        var scope = Scope.Create(TenantId, AppId, StreamId);
        var definition = TemplateDefinition.Create(TemplateId, scope, CreatedAt);
        var draft = TemplateVersion.CreateDraft(definition, Version, Content, CreatedAt);

        if (!string.Equals(draft.ContentHash, ContentHash, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Persisted template version '{TemplateId}' v{Version} content hash does not match its content.");
        }

        if (State == TemplateVersionState.Draft)
        {
            return draft;
        }

        var approvedBy = ApprovedBy ?? throw new InvalidOperationException(
            $"Published template version '{TemplateId}' v{Version} has no approver.");
        var publishedAt = PublishedAt ?? throw new InvalidOperationException(
            $"Published template version '{TemplateId}' v{Version} has no publication timestamp.");

        return TemplateVersion.Publish(draft, approvedBy, scope, publishedAt);
    }
}

/// <summary>
/// Maps the template version rows to PostgreSql tables and asserts the uniqueness and scope
/// foreign key the store relies on. The forward SQL migrations install the database constraints
/// and published-row trigger.
/// </summary>
public static class TemplateMapping
{
    public const string TemplatesTable = "mailer_templates";

    public const string ScopeVersionUniqueIndex = "ux_mailer_templates_scope_version";

    public const string ImmutableTrigger = "trg_mailer_templates_immutable";

    public static ModelBuilder Apply(ModelBuilder builder)
    {
        builder.Entity<TemplateVersionRow>(entity =>
        {
            entity.ToTable(TemplatesTable);
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id").HasColumnType("uuid");
            entity.Property(e => e.TenantId)
                .HasColumnName("tenant_id")
                .HasColumnType("text")
                .HasMaxLength(TenantId.MaxLength)
                .HasConversion(value => value.Value, value => TenantId.Create(value));
            entity.Property(e => e.AppId)
                .HasColumnName("app_id")
                .HasColumnType("text")
                .HasMaxLength(TenantId.MaxLength)
                .HasConversion(value => value.Value, value => AppId.Create(value));
            entity.Property(e => e.StreamId)
                .HasColumnName("stream_id")
                .HasColumnType("text")
                .HasMaxLength(TenantId.MaxLength)
                .HasConversion(value => value.Value, value => StreamId.Create(value));
            entity.Property(e => e.TemplateId)
                .HasColumnName("template_id")
                .HasColumnType("text")
                .HasMaxLength(TemplateDefinition.MaxIdLength)
                .IsRequired();
            entity.Property(e => e.Version).HasColumnName("version").HasColumnType("integer");
            entity.Property(e => e.Content).HasColumnName("content").HasColumnType("text").IsRequired();
            entity.Property(e => e.ContentHash)
                .HasColumnName("content_hash")
                .HasColumnType("text")
                .HasMaxLength(64)
                .IsRequired();
            entity.Property(e => e.VariableSchemaJson)
                .HasColumnName("variable_schema")
                .HasColumnType("jsonb");
            entity.Property(e => e.State)
                .HasColumnName("state")
                .HasColumnType("integer")
                .HasConversion<int>();
            entity.Property(e => e.ApprovedBy)
                .HasColumnName("approved_by")
                .HasColumnType("text")
                .HasMaxLength(256);
            entity.Property(e => e.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
            entity.Property(e => e.PublishedAt).HasColumnName("published_at").HasColumnType("timestamptz");

            // Composite scope foreign key: a version can only belong to a stream that exists in
            // the same tenant and application, and deleting the stream removes its versions.
            entity.HasOne(e => e.Stream)
                .WithMany()
                .HasForeignKey(e => new { e.TenantId, e.AppId, e.StreamId })
                .HasPrincipalKey(e => new { e.TenantId, e.AppId, e.StreamId })
                .HasConstraintName("fk_mailer_templates_stream")
                .OnDelete(DeleteBehavior.Cascade);

            // One row per logical version per scope; the unique index is the store's arbitration.
            entity.HasIndex(e => new { e.TenantId, e.AppId, e.StreamId, e.TemplateId, e.Version })
                .IsUnique()
                .HasDatabaseName(ScopeVersionUniqueIndex);

        });

        return builder;
    }
}

/// <summary>
/// Versioned schema for the template tables. Version 006 adds the immutable template versions that
/// reference the tenant's stream scope with a composite foreign key; the create script builds
/// exactly the model in <see cref="TemplateMapping"/>, which the focused tests apply and compare.
/// </summary>
public static class TemplateSchemaVersions
{
    /// <summary>The newest template schema migration.</summary>
    public const string Current = "021";

    /// <summary>Version 006: one immutable row per logical template version per scope, with the unique scoped key and the published-row trigger.</summary>
    public const string CreateV006 = """
        CREATE TABLE mailer_templates (
            id uuid NOT NULL,
            tenant_id text NOT NULL,
            app_id text NOT NULL,
            stream_id text NOT NULL,
            template_id text NOT NULL,
            version integer NOT NULL,
            content text NOT NULL,
            content_hash text NOT NULL,
            state integer NOT NULL,
            approved_by text NULL,
            created_at timestamptz NOT NULL,
            published_at timestamptz NULL,
            CONSTRAINT pk_mailer_templates PRIMARY KEY (id),
            CONSTRAINT ux_mailer_templates_scope_version UNIQUE (tenant_id, app_id, stream_id, template_id, version),
            CONSTRAINT ck_mailer_templates_content_hash CHECK (length(content_hash) = 64 AND content_hash ~ '^[0-9a-f]{64}$'),
            CONSTRAINT ck_mailer_templates_version CHECK (version > 0),
            CONSTRAINT ck_mailer_templates_state CHECK (state IN (0, 1)),
            CONSTRAINT ck_mailer_templates_published CHECK (
                (state = 0 AND approved_by IS NULL AND published_at IS NULL)
                OR (state = 1 AND approved_by IS NOT NULL AND published_at IS NOT NULL)
            ),
            CONSTRAINT ck_mailer_templates_timestamps CHECK (published_at IS NULL OR published_at > created_at),
            CONSTRAINT fk_mailer_templates_stream
                FOREIGN KEY (tenant_id, app_id, stream_id)
                REFERENCES mailer_streams (tenant_id, app_id, stream_id) ON DELETE CASCADE
        );

                CREATE OR REPLACE FUNCTION mailer_templates_forbid_immutable_change()
        RETURNS trigger
        LANGUAGE plpgsql
        AS $$
        BEGIN
            IF OLD.state = 1 THEN
                RAISE EXCEPTION 'published template versions are immutable (template_id=%, version=%)', OLD.template_id, OLD.version
                    USING ERRCODE = 'restrict_violation';
            END IF;

            RETURN NEW;
        END;
        $$;

        CREATE TRIGGER trg_mailer_templates_immutable
        BEFORE UPDATE OR DELETE ON mailer_templates
        FOR EACH ROW EXECUTE FUNCTION mailer_templates_forbid_immutable_change();
        """;

    /// <summary>Rolls version 006 back, dropping only the template rows and the trigger helper.</summary>
    public const string DownV006 = """
        DROP TABLE IF EXISTS mailer_templates;
        DROP FUNCTION IF EXISTS mailer_templates_forbid_immutable_change();
        """;
}
