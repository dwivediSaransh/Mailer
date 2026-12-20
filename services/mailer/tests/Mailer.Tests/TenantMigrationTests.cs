using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Mailer.Persistence.PostgreSql;
using Mailer.Tests.Fixtures;
using Npgsql;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for the tenant baseline migration files: apply 001_tenancy.sql and its
/// rollback 001_tenancy_down.sql on a disposable PostgreSQL instance, reject inserts that
/// violate the composite foreign keys, and assert the on-disk SQL stays in sync with the
/// versioned SQL used by the EF mapping. The test never opens a production connection.
/// </summary>
public sealed class TenantMigrationTests : IAsyncLifetime
{
    private const string CreateFileName = "001_tenancy.sql";
    private const string DownFileName = "001_tenancy_down.sql";
    private const string BaselineTables = "'mailer_tenants', 'mailer_applications', 'mailer_streams', 'mailer_sender_identities'";

    private PostgresFixture _fixture = null!;
    private string _database = "";
    private string _connectionString = "";

    public async Task InitializeAsync()
    {
        _fixture = await PostgresFixture.StartAsync();
        _database = $"mailer_migration_{Guid.NewGuid():N}";
        _connectionString = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString)
        {
            Database = _database
        }.ConnectionString;

        await ExecuteAdminAsync($"CREATE DATABASE \"{_database}\";");
        await ApplyAsync(ReadMigration(CreateFileName));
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
    public async Task Migration_Sql_Matches_Versioned_Ef_Sql_And_Down_Drops_Every_Tenant_Table()
    {
        var migrations = FindMigrationsDirectory();
        var createPath = Path.Combine(migrations, CreateFileName);
        var downPath = Path.Combine(migrations, DownFileName);

        Assert.Equal(Normalize(TenantSchemaVersions.CreateV1), Normalize(File.ReadAllText(createPath)));

        var down = Normalize(File.ReadAllText(downPath));
        Assert.Equal(4, Regex.Matches(down, @"DROP\s+TABLE", RegexOptions.IgnoreCase).Count);
        Assert.DoesNotContain("CREATE TABLE", down, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("mailer_sender_identities", down);
        Assert.Contains("mailer_streams", down);
        Assert.Contains("mailer_applications", down);
        Assert.Contains("mailer_tenants", down);
    }

    [Fact]
    public async Task Applied_Migration_Creates_Composite_Keys_Foreign_Keys_And_Unique_Indexes()
    {
        var catalog = await QueryAsync(
            """
            SELECT conrelid::regclass::text || ':' || conname || ':' || contype::text || ':' || pg_get_constraintdef(oid)
            FROM pg_constraint
            WHERE conrelid IN ('mailer_tenants'::regclass, 'mailer_applications'::regclass,
                              'mailer_streams'::regclass, 'mailer_sender_identities'::regclass)
            """);

        Assert.Contains(catalog, row => row.Contains("mailer_tenants:pk_mailer_tenants:p:PRIMARY KEY (tenant_id)", StringComparison.Ordinal));
        Assert.Contains(catalog, row => row.Contains("mailer_applications:pk_mailer_applications:p:PRIMARY KEY (tenant_id, app_id)", StringComparison.Ordinal));
        Assert.Contains(catalog, row => row.Contains("mailer_streams:pk_mailer_streams:p:PRIMARY KEY (tenant_id, app_id, stream_id)", StringComparison.Ordinal));
        Assert.Contains(catalog, row => row.Contains("mailer_sender_identities:pk_mailer_sender_identities:p:PRIMARY KEY (id)", StringComparison.Ordinal));

        Assert.Contains(catalog, row => row.Contains("fk_mailer_applications_tenant", StringComparison.Ordinal)
            && row.Contains("REFERENCES mailer_tenants", StringComparison.Ordinal)
            && row.Contains("ON DELETE CASCADE", StringComparison.Ordinal));
        Assert.Contains(catalog, row => row.Contains("fk_mailer_streams_application", StringComparison.Ordinal)
            && row.Contains("REFERENCES mailer_applications", StringComparison.Ordinal)
            && row.Contains("ON DELETE CASCADE", StringComparison.Ordinal));
        Assert.Contains(catalog, row => row.Contains("fk_mailer_sender_identities_stream", StringComparison.Ordinal)
            && row.Contains("REFERENCES mailer_streams", StringComparison.Ordinal)
            && row.Contains("ON DELETE CASCADE", StringComparison.Ordinal));

        var indexes = await QueryAsync(
            """
            SELECT indexname || ':' || indexdef
            FROM pg_indexes
            WHERE schemaname = 'public'
              AND tablename IN ('mailer_tenants', 'mailer_applications', 'mailer_streams',
                               'mailer_sender_identities')
            """);

        Assert.Contains(indexes, row => row.Contains("ux_mailer_sender_identities_scope_verification", StringComparison.Ordinal));
        Assert.Contains(indexes, row => row.Contains("btree (tenant_id, app_id, stream_id, verification_method)", StringComparison.Ordinal));
        Assert.Contains(indexes, row => row.Contains("ix_mailer_applications_tenant_id", StringComparison.Ordinal));
        Assert.Contains(indexes, row => row.Contains("ix_mailer_streams_tenant_app", StringComparison.Ordinal));

        Assert.Equal(4, await ScalarAsync<long>(
            $"SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name IN ({BaselineTables})"));
    }

    [Fact]
    public async Task Valid_Tenant_Scope_Is_Able_To_Be_Written_End_To_End()
    {
        await ExecuteAsync(
            """
            INSERT INTO mailer_tenants (tenant_id, created_at) VALUES ('acme', now());
            INSERT INTO mailer_applications (tenant_id, app_id, created_at) VALUES ('acme', 'billing', now());
            INSERT INTO mailer_streams (tenant_id, app_id, stream_id, created_at)
                VALUES ('acme', 'billing', 'transactional', now());
            INSERT INTO mailer_sender_identities
                (id, tenant_id, app_id, stream_id, verification_status, verification_method, created_at)
            VALUES ('11111111-1111-1111-1111-111111111111', 'acme', 'billing', 'transactional', 1, 'dkim', now());
            """);

        Assert.Equal(1, await ScalarAsync<long>(
            "SELECT count(*) FROM mailer_sender_identities " +
            "WHERE tenant_id = 'acme' AND app_id = 'billing' AND stream_id = 'transactional' AND verification_method = 'dkim'"));
    }

    [Fact]
    public async Task Invalid_Composite_Foreign_Keys_Are_Rejected()
    {
        // Application whose tenant does not exist.
        await AssertSqlStateAsync(
            () => ExecuteAsync(
                "INSERT INTO mailer_applications (tenant_id, app_id, created_at) VALUES ('ghost', 'billing', now());"),
            "23503");

        // Stream whose tenant/app does not exist.
        await AssertSqlStateAsync(
            () => ExecuteAsync(
                "INSERT INTO mailer_streams (tenant_id, app_id, stream_id, created_at) " +
                "VALUES ('ghost', 'billing', 'transactional', now());"),
            "23503");

        // Sender identity whose stream does not exist.
        await AssertSqlStateAsync(
            () => ExecuteAsync(
                "INSERT INTO mailer_sender_identities " +
                "(id, tenant_id, app_id, stream_id, verification_status, verification_method, created_at) " +
                "VALUES ('22222222-2222-2222-2222-222222222222', 'ghost', 'billing', 'transactional', 1, 'dkim', now());"),
            "23503");

        // Cross-tenant attach: globex owns billing/transactional, acme must not reuse it.
        await ExecuteAsync(
            """
            INSERT INTO mailer_tenants (tenant_id, created_at) VALUES ('globex', now());
            INSERT INTO mailer_applications (tenant_id, app_id, created_at) VALUES ('globex', 'billing', now());
            INSERT INTO mailer_streams (tenant_id, app_id, stream_id, created_at)
                VALUES ('globex', 'billing', 'transactional', now());
            """);

        await AssertSqlStateAsync(
            () => ExecuteAsync(
                "INSERT INTO mailer_streams (tenant_id, app_id, stream_id, created_at) " +
                "VALUES ('acme', 'billing', 'transactional', now());"),
            "23503");

        await AssertSqlStateAsync(
            () => ExecuteAsync(
                "INSERT INTO mailer_sender_identities " +
                "(id, tenant_id, app_id, stream_id, verification_status, verification_method, created_at) " +
                "VALUES ('33333333-3333-3333-3333-333333333333', 'acme', 'billing', 'transactional', 1, 'dkim', now());"),
            "23503");
    }

    [Fact]
    public async Task Down_Migration_Rolls_Back_The_Baseline_Schema_And_The_Create_Is_Repeatable()
    {
        Assert.Equal(4, await ScalarAsync<long>(
            $"SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name IN ({BaselineTables})"));

        await ApplyAsync(ReadMigration(DownFileName));

        Assert.Equal(0, await ScalarAsync<long>(
            $"SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name IN ({BaselineTables})"));

        await AssertSqlStateAsync(
            () => ExecuteAsync("SELECT 1 FROM mailer_tenants LIMIT 1;"),
            "42P01");

        // A clean rollback leaves the create script applicable again.
        await ApplyAsync(ReadMigration(CreateFileName));

        Assert.Equal(4, await ScalarAsync<long>(
            $"SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name IN ({BaselineTables})"));
    }

    private static string Normalize(string sql) => sql.Replace("\r\n", "\n").TrimEnd();

    private static string FindMigrationsDirectory()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(
                directory.FullName,
                "services/mailer/src/Mailer.Persistence.PostgreSql/Migrations");
            if (File.Exists(Path.Combine(candidate, CreateFileName)))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException(
            $"Could not locate {CreateFileName} above the test output; run the tests from the Mailer checkout.");
    }

    private string ReadMigration(string fileName) => File.ReadAllText(Path.Combine(FindMigrationsDirectory(), fileName));

    private async Task ApplyAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private Task ExecuteAsync(string sql) => ApplyAsync(sql);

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
}