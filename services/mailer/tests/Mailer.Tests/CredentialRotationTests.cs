using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Mailer.Application.Security;
using Mailer.Domain.Security;
using Mailer.Domain.Tenancy;
using Mailer.Persistence.PostgreSql;
using Mailer.Tests.Fixtures;
using Npgsql;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for persisted credential rotation and revocation: the versioned 002 schema,
/// SHA-256 digest storage with no raw key, rotation invalidating the predecessor while activating
/// a successor, plain revocation, expiry, duplicate-key rejection and tenant isolation enforced by
/// the composite scope and foreign key. Runs against a disposable PostgreSQL instance; no live mail.
/// </summary>
public sealed class CredentialRotationTests : IAsyncLifetime
{
    private const string CreateFileName = "002_credentials.sql";

    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset RotationRevokedAt = Now.AddMinutes(1);
    private static readonly DateTimeOffset RotationCreatedAt = Now.AddMinutes(2);
    private static readonly DateTimeOffset RotationCheckedAt = Now.AddMinutes(3);

    private PostgresFixture _fixture = null!;
    private string _database = "";
    private string _connectionString = "";

    public async Task InitializeAsync()
    {
        _fixture = await PostgresFixture.StartAsync();
        _database = $"mailer_credential_rotation_{Guid.NewGuid():N}";
        _connectionString = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString)
        {
            Database = _database
        }.ConnectionString;

        await ExecuteAdminAsync($"CREATE DATABASE \"{_database}\";");
        await ApplyAsync(ReadMigration("001_tenancy.sql"));
        await ApplyAsync(ReadMigration(CreateFileName));
        await SeedBaselineAsync();
    }

    public async Task DisposeAsync()
    {
        try
        {
            await ExecuteAdminAsync($"DROP DATABASE IF EXISTS \"{_database}\" WITH (FORCE)");
        }
        catch (PostgresException)
        {
            // The disposable database may already be gone; cleanup must not mask a result.
        }

        await _fixture.DisposeAsync();
    }

    [Fact]
    public async Task Migration_Sql_Matches_Versioned_Sql_And_Schema_Enforces_Scoped_Hash_Constraints()
    {
        Assert.Equal("002", CredentialSchemaVersions.Current);
        Assert.Equal(Normalize(CredentialSchemaVersions.CreateV2), Normalize(ReadMigration(CreateFileName)));
        Assert.Contains("DROP TABLE IF EXISTS mailer_api_credentials", CredentialSchemaVersions.DownV2, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("CREATE TABLE", CredentialSchemaVersions.DownV2, StringComparison.OrdinalIgnoreCase);

        var catalog = await QueryAsync("""
            SELECT conrelid::regclass::text || ':' || conname || ':' || contype::text || ':' || pg_get_constraintdef(oid)
            FROM pg_constraint
            WHERE conrelid = 'mailer_api_credentials'::regclass
            """);

        Assert.Contains(catalog, row => row.Contains("pk_mailer_api_credentials")
            && row.Contains("PRIMARY KEY (id)"));
        Assert.Contains(catalog, row => row.Contains("ck_mailer_api_credentials_key_hash"));
        Assert.Contains(catalog, row => row.Contains("ux_mailer_api_credentials_key_hash"));
        Assert.Contains(catalog, row => row.Contains("fk_mailer_api_credentials_stream")
            && row.Contains("FOREIGN KEY (tenant_id, app_id, stream_id)")
            && row.Contains("REFERENCES mailer_streams")
            && row.Contains("ON DELETE CASCADE"));

        var indexes = await QueryAsync("""
            SELECT indexname || ':' || indexdef
            FROM pg_indexes
            WHERE schemaname = 'public' AND tablename = 'mailer_api_credentials'
            """);
        Assert.Contains(indexes, row => row.Contains("ix_mailer_api_credentials_tenant_app_stream")
            && row.Contains("btree (tenant_id, app_id, stream_id)"));
        Assert.Contains(indexes, row => row.Contains("ux_mailer_api_credentials_key_hash")
            && row.Contains("btree (key_hash)"));

        var columns = await QueryAsync("""
            SELECT column_name || ':' || data_type
            FROM information_schema.columns
            WHERE table_schema = 'public' AND table_name = 'mailer_api_credentials'
            ORDER BY ordinal_position
            """);
        Assert.Contains(columns, row => row.StartsWith("key_hash:text", StringComparison.Ordinal));
        Assert.DoesNotContain(columns, row =>
            row.StartsWith("raw_key", StringComparison.Ordinal)
            || row.Contains("password", StringComparison.Ordinal)
            || row.Contains("secret", StringComparison.Ordinal));

        // The rollback removes only the credential rows and the create script is repeatable.
        await ApplyAsync(CredentialSchemaVersions.DownV2);
        Assert.Equal(0, await ScalarAsync<long>(
            "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name = 'mailer_api_credentials'"));
        await ApplyAsync(ReadMigration(CreateFileName));
        Assert.Equal(1, await ScalarAsync<long>(
            "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name = 'mailer_api_credentials'"));
    }

    [Fact]
    public async Task Scoped_Hash_Record_Stores_Only_The_Digest_And_Verifies_Its_Scope()
    {
        var scope = CreateScope("acme", "billing", "transactional");
        const string rawKey = "rotation-scope-key-001";

        await InsertCredentialAsync(scope, rawKey);

        var stored = await ReadCredentialByKeyHashAsync(ApiCredential.ComputeKeyHash(rawKey));
        Assert.NotNull(stored);
        Assert.Equal(ApiCredential.ComputeKeyHash(rawKey), stored!.KeyHash);
        Assert.NotEqual(rawKey, stored.KeyHash);
        Assert.Matches("^[0-9a-f]{64}$", stored.KeyHash);
        Assert.Null(stored.RevokedAt);
        Assert.Null(stored.ExpiresAt);
        Assert.Equal(scope, stored.Scope);

        var credential = ToDomain(stored, rawKey);
        var verifier = new ApiCredentialVerifier();

        Assert.True(verifier.Verify(credential, rawKey, Now).IsValid);
        Assert.Equal(scope, verifier.Verify(credential, rawKey, Now).Scope);
        Assert.Equal(ApiCredentialStatus.Invalid, verifier.Verify(credential, rawKey + "x", Now).Status);

        // The same key cannot be installed twice under a different scope.
        var otherScope = CreateScope("globex", "billing", "transactional");
        await AssertSqlStateAsync(() => InsertCredentialAsync(otherScope, rawKey), "23505");
    }

    [Fact]
    public async Task Rotation_Invalidates_Old_Key_And_Activates_Successor()
    {
        var scope = CreateScope("acme", "billing", "transactional");
        const string oldKey = "rotation-old-key";
        const string newKey = "rotation-new-key";

        await InsertCredentialAsync(scope, oldKey);
        Assert.True(new ApiCredentialVerifier().Verify(await LoadCredentialAsync(scope, oldKey), oldKey, Now).IsValid);

        // Rotation revokes the predecessor (row retained as history) and inserts a successor row.
        await RevokeAsync(oldKey, RotationRevokedAt);
        await InsertCredentialAsync(scope, newKey, createdAt: RotationCreatedAt);

        var oldCredential = await LoadCredentialAsync(scope, oldKey);
        var newCredential = await LoadCredentialAsync(scope, newKey);

        Assert.Equal(ApiCredentialStatus.Revoked, new ApiCredentialVerifier().Verify(oldCredential, oldKey, RotationCheckedAt).Status);
        Assert.True(new ApiCredentialVerifier().Verify(newCredential, newKey, RotationCheckedAt).IsValid);
        Assert.Equal(scope, new ApiCredentialVerifier().Verify(newCredential, newKey, RotationCheckedAt).Scope);
        Assert.Equal(RotationRevokedAt, oldCredential.RevokedAt);
        var newStored = Assert.IsType<StoredCredential>(await ReadCredentialByKeyHashAsync(newCredential.KeyHash));
        Assert.Equal(RotationCreatedAt, newStored.CreatedAt);
        Assert.NotEqual(oldCredential.KeyHash, newCredential.KeyHash);
        Assert.Equal(1, await CountActiveAsync(scope, RotationCheckedAt));
        Assert.Equal(1, await CountRowsForKeyHashAsync(oldCredential.KeyHash));
    }

    [Fact]
    public async Task Revoke_Invalidates_Key_Without_Rotation_And_Expiry_Is_Distinguished()
    {
        var scope = CreateScope("globex", "billing", "reports");
        const string revokedKey = "revoked-key-no-rotation";
        const string expiredKey = "expired-key";

        await InsertCredentialAsync(scope, revokedKey);
        await RevokeAsync(revokedKey, Now.AddMinutes(-1));
        var revoked = await LoadCredentialAsync(scope, revokedKey);
        Assert.Equal(ApiCredentialStatus.Revoked, new ApiCredentialVerifier().Verify(revoked, revokedKey, Now).Status);
        Assert.Null(revoked.ExpiresAt);

        await InsertCredentialAsync(scope, expiredKey, expiresAt: Now.AddMinutes(-1));
        var expired = await LoadCredentialAsync(scope, expiredKey);
        Assert.Equal(ApiCredentialStatus.Expired, new ApiCredentialVerifier().Verify(expired, expiredKey, Now).Status);

        // A key that is both expired and revoked reports Revoked (lifecycle order in the verifier).
        await RevokeAsync(expiredKey, Now.AddMinutes(-2));
        var both = await LoadCredentialAsync(scope, expiredKey);
        Assert.Equal(ApiCredentialStatus.Revoked, new ApiCredentialVerifier().Verify(both, expiredKey, Now).Status);
    }

    [Fact]
    public async Task Tenant_Isolation_Scoped_Queries_And_Foreign_Attach_Are_Enforced()
    {
        var acme = CreateScope("acme", "billing", "transactional");
        var globex = CreateScope("globex", "billing", "transactional");
        const string acmeKey = "acme-isolation-key";
        const string globexKey = "globex-isolation-key";

        await InsertCredentialAsync(acme, acmeKey);
        await InsertCredentialAsync(globex, globexKey);

        var acmeCredential = await LoadCredentialAsync(acme, acmeKey);
        var globexCredential = await LoadCredentialAsync(globex, globexKey);
        Assert.Equal(acme, acmeCredential.Scope);
        Assert.Equal(globex, globexCredential.Scope);
        Assert.Equal(acme, new ApiCredentialVerifier().Verify(acmeCredential, acmeKey, Now).Scope);
        Assert.Equal(globex, new ApiCredentialVerifier().Verify(globexCredential, globexKey, Now).Scope);

        // A scoped read for one tenant returns only that tenant's row, even though both tenants
        // use the same app/stream names.
        Assert.Equal(1, await CountActiveAsync(globex, Now));
        Assert.Equal(1, await CountActiveAsync(acme, Now));
        Assert.Equal(0, await CountActiveAsync(CreateScope("acme", "billing", "reports"), Now));

        // A credential row cannot be attached to a stream owned by another tenant: the composite
        // foreign key rejects acme/billing/reports, which exists only under globex.
        await AssertSqlStateAsync(
            () => InsertRowAsync("acme", "billing", "reports", "foreign-scope-key"),
            "23503");
    }

    private static Scope CreateScope(string tenant, string app, string stream) =>
        Scope.Create(TenantId.Create(tenant), AppId.Create(app), StreamId.Create(stream));

    private static ApiCredential ToDomain(StoredCredential stored, string rawKey)
    {
        var credential = ApiCredential.Create(stored.Id, stored.Scope, rawKey, stored.ExpiresAt, stored.RevokedAt);
        Assert.Equal(stored.KeyHash, credential.KeyHash);
        return credential;
    }

    private async Task SeedBaselineAsync()
    {
        foreach (var tenant in new[] { "acme", "globex" })
        {
            await ExecuteAsync($"INSERT INTO mailer_tenants (tenant_id, created_at) VALUES ('{tenant}', now());");
            await ExecuteAsync(
                $"INSERT INTO mailer_applications (tenant_id, app_id, created_at) VALUES ('{tenant}', 'billing', now());");
            await ExecuteAsync(
                $"INSERT INTO mailer_streams (tenant_id, app_id, stream_id, created_at) " +
                $"VALUES ('{tenant}', 'billing', 'transactional', now());");
        }

        // reports exists only under globex, so acme cannot attach a credential to it.
        await ExecuteAsync(
            "INSERT INTO mailer_streams (tenant_id, app_id, stream_id, created_at) " +
            "VALUES ('globex', 'billing', 'reports', now());");
    }

    private async Task<Guid> InsertCredentialAsync(
        Scope scope,
        string rawKey,
        DateTimeOffset? expiresAt = null,
        DateTimeOffset? revokedAt = null,
        DateTimeOffset? createdAt = null)
        => await InsertRowAsync(scope.Tenant.Value, scope.App.Value, scope.Stream.Value, rawKey, expiresAt, revokedAt, createdAt);

    private async Task<Guid> InsertRowAsync(
        string tenant,
        string app,
        string stream,
        string rawKey,
        DateTimeOffset? expiresAt = null,
        DateTimeOffset? revokedAt = null,
        DateTimeOffset? createdAt = null)
    {
        var id = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO mailer_api_credentials
                (id, tenant_id, app_id, stream_id, key_hash, expires_at, revoked_at, created_at)
            VALUES (@id, @tenant, @app, @stream, @hash, @expires, @revoked, @created)
            """,
            connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("tenant", tenant);
        command.Parameters.AddWithValue("app", app);
        command.Parameters.AddWithValue("stream", stream);
        command.Parameters.AddWithValue("hash", ApiCredential.ComputeKeyHash(rawKey));
        command.Parameters.AddWithValue("expires", (object?)expiresAt ?? DBNull.Value);
        command.Parameters.AddWithValue("revoked", (object?)revokedAt ?? DBNull.Value);
        command.Parameters.AddWithValue("created", createdAt ?? Now);
        await command.ExecuteNonQueryAsync();
        return id;
    }

    private async Task RevokeAsync(string rawKey, DateTimeOffset revokedAt)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "UPDATE mailer_api_credentials SET revoked_at = @revoked WHERE key_hash = @hash",
            connection);
        command.Parameters.AddWithValue("revoked", revokedAt);
        command.Parameters.AddWithValue("hash", ApiCredential.ComputeKeyHash(rawKey));
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private async Task<StoredCredential?> ReadCredentialByKeyHashAsync(string keyHash)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT id, tenant_id, app_id, stream_id, key_hash, expires_at, revoked_at, created_at
            FROM mailer_api_credentials
            WHERE key_hash = @hash
            """,
            connection);
        command.Parameters.AddWithValue("hash", keyHash);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return null;
        }

        return new StoredCredential(
            reader.GetGuid(0),
            CreateScope(reader.GetString(1), reader.GetString(2), reader.GetString(3)),
            reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5),
            reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6),
            reader.GetFieldValue<DateTimeOffset>(7));
    }

    private async Task<ApiCredential> LoadCredentialAsync(Scope scope, string rawKey)
    {
        var stored = await ReadCredentialByKeyHashAsync(ApiCredential.ComputeKeyHash(rawKey));
        Assert.NotNull(stored);
        Assert.Equal(scope, stored!.Scope);
        return ToDomain(stored, rawKey);
    }

    private async Task<int> CountActiveAsync(Scope scope, DateTimeOffset now)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT count(*)::int
            FROM mailer_api_credentials
            WHERE tenant_id = @tenant AND app_id = @app AND stream_id = @stream
              AND (revoked_at IS NULL OR revoked_at > @now)
              AND (expires_at IS NULL OR expires_at > @now)
            """,
            connection);
        command.Parameters.AddWithValue("tenant", scope.Tenant.Value);
        command.Parameters.AddWithValue("app", scope.App.Value);
        command.Parameters.AddWithValue("stream", scope.Stream.Value);
        command.Parameters.AddWithValue("now", now);
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private async Task<int> CountRowsForKeyHashAsync(string keyHash)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT count(*)::int FROM mailer_api_credentials WHERE key_hash = @hash",
            connection);
        command.Parameters.AddWithValue("hash", keyHash);
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private Task ExecuteAsync(string sql) => ApplyAsync(sql);

    private async Task ApplyAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private Task ExecuteAdminAsync(string sql)
    {
        var connectionString = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString)
        {
            Database = "postgres"
        }.ConnectionString;

        return ApplyOnAsync(connectionString, sql);
    }

    private static async Task ApplyOnAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<string[]> QueryAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync();

        var rows = new List<string>();
        while (await reader.ReadAsync())
        {
            rows.Add(string.Join(':', Enumerable.Range(0, reader.FieldCount).Select(i => reader.GetValue(i)?.ToString() ?? "")));
        }

        return rows.ToArray();
    }

    private async Task<T?> ScalarAsync<T>(string sql)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        var value = await command.ExecuteScalarAsync();
        return value is T typed ? typed : default;
    }

    private async Task AssertSqlStateAsync(Func<Task> action, string expectedSqlState)
    {
        var exception = await Assert.ThrowsAnyAsync<Exception>(async () => await action());
        var postgres = exception as PostgresException
            ?? Assert.IsType<NpgsqlException>(exception).InnerException as PostgresException;

        Assert.NotNull(postgres);
        Assert.Equal(expectedSqlState, postgres!.SqlState);
    }

    private static string Normalize(string sql) => sql.Replace("\r\n", "\n").TrimEnd();

    private static string ReadMigration(string fileName)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(
                directory.FullName,
                "services/mailer/src/Mailer.Persistence.PostgreSql/Migrations");
            var path = Path.Combine(candidate, fileName);
            if (File.Exists(path))
            {
                return File.ReadAllText(path);
            }
        }

        throw new InvalidOperationException($"Could not locate {fileName} above the test output.");
    }

    private sealed record StoredCredential(
        Guid Id,
        Scope Scope,
        string KeyHash,
        DateTimeOffset? ExpiresAt,
        DateTimeOffset? RevokedAt,
        DateTimeOffset CreatedAt);
}