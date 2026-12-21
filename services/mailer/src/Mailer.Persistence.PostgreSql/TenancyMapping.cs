using System;
using Microsoft.EntityFrameworkCore;
using Mailer.Domain.Tenancy;

namespace Mailer.Persistence.PostgreSql;

/// <summary>
/// Persistence row for a tenant. The tenant id is the tenant scope's first component and the
/// primary key; every other tenancy table carries it as the leading part of its composite key so
/// no row can be written without its owning tenant.
/// </summary>
public sealed class TenantRecord
{
    public TenantId TenantId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// Persistence row for an application inside a tenant. The key is composite (tenant, app) so an
/// application can never be repointed at another tenant, and the composite key is the unique
/// index that child scopes reference with a composite foreign key.
/// </summary>
public sealed class ApplicationRecord
{
    public TenantRecord Tenant { get; set; } = null!;

    public TenantId TenantId { get; set; }

    public AppId AppId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// Persistence row for a stream inside an application. The key is composite
/// (tenant, app, stream); the first two components form the composite foreign key to
/// <see cref="ApplicationRecord"/>, so a stream cannot be attached to an app owned by another tenant.
/// </summary>
public sealed class StreamRecord
{
    public ApplicationRecord Application { get; set; } = null!;

    public TenantId TenantId { get; set; }

    public AppId AppId { get; set; }

    public StreamId StreamId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// Persistence row for a sender identity bound to exactly one stream scope. The row carries the
/// full scope as a composite foreign key to <see cref="StreamRecord"/> plus the explicit
/// verification state and method from the domain record.
/// </summary>
public sealed class SenderIdentityRecord
{
    public StreamRecord Stream { get; set; } = null!;

    public Guid Id { get; set; }

    public TenantId TenantId { get; set; }

    public AppId AppId { get; set; }

    public StreamId StreamId { get; set; }

    public SenderVerificationStatus Verification { get; set; }

    public string VerificationMethod { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// Maps the tenancy persistence rows to PostgreSql tables: composite keys for tenant/app/stream,
/// composite foreign keys from streams to applications and sender identities to streams, the unique
/// indexes those foreign keys require, and the identifier/timestamp column types. Nothing here
/// relies on runtime conventions, so the generated schema equals the versioned SQL below.
/// </summary>
public static class TenancyMapping
{
    public const string TenantsTable = "mailer_tenants";

    public const string ApplicationsTable = "mailer_applications";

    public const string StreamsTable = "mailer_streams";

    public const string SenderIdentitiesTable = "mailer_sender_identities";

    public const string StreamsTenantAppIndex = "ix_mailer_streams_tenant_app";

    public const string SenderIdentitiesScopeIndex = "ux_mailer_sender_identities_scope_verification";

    /// <summary>
    /// Applies the tenancy model to the supplied builder.
    /// </summary>
    public static ModelBuilder Apply(ModelBuilder builder)
    {
        builder.Entity<TenantRecord>(entity =>
        {
            entity.ToTable(TenantsTable);
            entity.HasKey(e => e.TenantId);
            entity.Property(e => e.TenantId)
                .HasColumnName("tenant_id")
                .HasColumnType("text")
                .HasMaxLength(TenantId.MaxLength)
                .HasConversion(value => value.Value, value => TenantId.Create(value));
            entity.Property(e => e.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
        });

        builder.Entity<ApplicationRecord>(entity =>
        {
            entity.ToTable(ApplicationsTable);
            entity.HasKey(e => new { e.TenantId, e.AppId });
            entity.HasOne(e => e.Tenant)
                .WithMany()
                .HasForeignKey(e => e.TenantId)
                .HasPrincipalKey(e => e.TenantId)
                .OnDelete(DeleteBehavior.Cascade);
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
            entity.Property(e => e.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");

            // The composite key is the unique index the stream composite foreign key references.
            entity.HasIndex(e => e.TenantId).HasDatabaseName("ix_mailer_applications_tenant_id");
        });

        builder.Entity<StreamRecord>(entity =>
        {
            entity.ToTable(StreamsTable);
            entity.HasKey(e => new { e.TenantId, e.AppId, e.StreamId });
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
            entity.Property(e => e.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");

            // Composite tenant/app foreign key: a stream can only attach to an app that exists
            // inside the same tenant, and deleting the app removes its streams.
            entity.HasOne(e => e.Application)
                .WithMany()
                .HasForeignKey(e => new { e.TenantId, e.AppId })
                .HasPrincipalKey(e => new { e.TenantId, e.AppId })
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(e => new { e.TenantId, e.AppId })
                .HasDatabaseName(StreamsTenantAppIndex);
        });

        builder.Entity<SenderIdentityRecord>(entity =>
        {
            entity.ToTable(SenderIdentitiesTable);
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
            entity.Property(e => e.Verification)
                .HasColumnName("verification_status")
                .HasColumnType("integer")
                .HasConversion<int>();
            entity.Property(e => e.VerificationMethod)
                .HasColumnName("verification_method")
                .HasColumnType("text")
                .HasMaxLength(SenderIdentity.MaxVerificationMethodLength)
                .IsRequired();
            entity.Property(e => e.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");

            // Composite scope foreign key: an identity can only attach to a stream that exists
            // in the same tenant and app, and deleting the stream removes its identities.
            entity.HasOne(e => e.Stream)
                .WithMany()
                .HasForeignKey(e => new { e.TenantId, e.AppId, e.StreamId })
                .HasPrincipalKey(e => new { e.TenantId, e.AppId, e.StreamId })
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(e => new { e.TenantId, e.AppId, e.StreamId, e.VerificationMethod })
                .IsUnique()
                .HasDatabaseName(SenderIdentitiesScopeIndex);
        });

        return builder;
    }
}

/// <summary>
/// Versioned SQL for the tenancy schema. Versions apply in ascending order and are never edited
/// once shipped; the create script must build exactly the model in <see cref="TenancyMapping"/>,
/// which <c>TenantMappingTests</c> asserts by comparing the real constraints of both databases.
/// </summary>
public static class TenantSchemaVersions
{
    /// <summary>The newest applied schema version.</summary>
    public const string Current = "001";

    /// <summary>Version 001: baseline tenant, application, stream and sender identity tables.</summary>
    public const string CreateV1 = """
        CREATE TABLE mailer_tenants (
            tenant_id text NOT NULL,
            created_at timestamptz NOT NULL,
            CONSTRAINT pk_mailer_tenants PRIMARY KEY (tenant_id)
        );

        CREATE TABLE mailer_applications (
            tenant_id text NOT NULL,
            app_id text NOT NULL,
            created_at timestamptz NOT NULL,
            CONSTRAINT pk_mailer_applications PRIMARY KEY (tenant_id, app_id),
            CONSTRAINT fk_mailer_applications_tenant
                FOREIGN KEY (tenant_id) REFERENCES mailer_tenants (tenant_id) ON DELETE CASCADE
        );

        CREATE TABLE mailer_streams (
            tenant_id text NOT NULL,
            app_id text NOT NULL,
            stream_id text NOT NULL,
            created_at timestamptz NOT NULL,
            CONSTRAINT pk_mailer_streams PRIMARY KEY (tenant_id, app_id, stream_id),
            CONSTRAINT fk_mailer_streams_application
                FOREIGN KEY (tenant_id, app_id)
                REFERENCES mailer_applications (tenant_id, app_id) ON DELETE CASCADE
        );

        CREATE TABLE mailer_sender_identities (
            id uuid NOT NULL,
            tenant_id text NOT NULL,
            app_id text NOT NULL,
            stream_id text NOT NULL,
            verification_status integer NOT NULL,
            verification_method text NOT NULL,
            created_at timestamptz NOT NULL,
            CONSTRAINT pk_mailer_sender_identities PRIMARY KEY (id),
            CONSTRAINT ux_mailer_sender_identities_scope_verification
                UNIQUE (tenant_id, app_id, stream_id, verification_method),
            CONSTRAINT fk_mailer_sender_identities_stream
                FOREIGN KEY (tenant_id, app_id, stream_id)
                REFERENCES mailer_streams (tenant_id, app_id, stream_id) ON DELETE CASCADE
        );

        CREATE INDEX ix_mailer_applications_tenant_id ON mailer_applications (tenant_id);
        CREATE INDEX ix_mailer_streams_tenant_app ON mailer_streams (tenant_id, app_id);
        """;
}