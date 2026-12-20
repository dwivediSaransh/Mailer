using System;
using Mailer.Domain.Tenancy;

namespace Mailer.Persistence.PostgreSql;

/// <summary>
/// Persistence row for a scoped server API credential. The row mirrors the domain record:
/// only the SHA-256 hex digest of the raw bearer key is stored, the tenant/app/stream grant is
/// carried by the leading columns of the composite scope, and lifecycle is explicit expiry and
/// revocation timestamps. Rotation inserts a new row for the successor key and stamps the previous
/// row with its revocation time; revoke stamps the row without a successor. The raw key is never
/// persisted, and <c>ApiCredentialVerifier</c> decides Valid/Invalid/Expired/Revoked from this row.
/// </summary>
public sealed class ApiCredentialRecord
{
    public Guid Id { get; set; }

    public TenantId TenantId { get; set; }

    public AppId AppId { get; set; }

    public StreamId StreamId { get; set; }

    public string KeyHash { get; set; } = string.Empty;

    public DateTimeOffset? ExpiresAt { get; set; }

    public DateTimeOffset? RevokedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// Versioned schema for scoped API credentials. Version 001 (tenancy) must already be applied;
/// this version adds the credential rows that reference the tenant's stream scope with a composite
/// foreign key, so a credential can never be attached to a stream owned by another tenant. The
/// create script builds exactly the table described by <see cref="ApiCredentialRecord"/>, which the
/// focused rotation tests assert by applying the on-disk migration and inspecting the catalog.
/// </summary>
public static class CredentialSchemaVersions
{
    /// <summary>The newest applied schema version.</summary>
    public const string Current = "002";

    public const string CredentialsTable = "mailer_api_credentials";

    public const string KeyHashUniqueIndex = "ux_mailer_api_credentials_key_hash";

    public const string ScopeIndex = "ix_mailer_api_credentials_tenant_app_stream";

    /// <summary>Version 002: scoped API credential rows with hashed keys and lifecycle timestamps.</summary>
    public const string CreateV2 = """
        CREATE TABLE mailer_api_credentials (
            id uuid NOT NULL,
            tenant_id text NOT NULL,
            app_id text NOT NULL,
            stream_id text NOT NULL,
            key_hash text NOT NULL,
            expires_at timestamptz NULL,
            revoked_at timestamptz NULL,
            created_at timestamptz NOT NULL,
            CONSTRAINT pk_mailer_api_credentials PRIMARY KEY (id),
            CONSTRAINT ck_mailer_api_credentials_key_hash
                CHECK (length(key_hash) = 64 AND key_hash ~ '^[0-9a-f]{64}$'),
            CONSTRAINT ux_mailer_api_credentials_key_hash UNIQUE (key_hash),
            CONSTRAINT fk_mailer_api_credentials_stream
                FOREIGN KEY (tenant_id, app_id, stream_id)
                REFERENCES mailer_streams (tenant_id, app_id, stream_id) ON DELETE CASCADE
        );

        CREATE INDEX ix_mailer_api_credentials_tenant_app_stream ON mailer_api_credentials (tenant_id, app_id, stream_id);
        """;

    /// <summary>Rolls version 002 back, dropping only the credential rows.</summary>
    public const string DownV2 = """
        DROP TABLE IF EXISTS mailer_api_credentials;
        """;
}