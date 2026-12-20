using System;
using Mailer.Domain.Tenancy;
using Mailer.Persistence.PostgreSql;
using Mailer.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Npgsql;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for the tenancy EF mapping: composite tenant/app/stream keys, the composite
/// foreign keys from streams to applications and sender identities to streams, the unique indexes
/// those keys and the scope/method rule require, and rejection of cross-tenant attaches on a real
/// disposable PostgreSQL instance. Schema is built from the versioned SQL and compared with the
/// model's own generated schema. No live mail and no production configuration are used.
/// </summary>
public sealed class TenantMappingTests : IAsyncLifetime
{
    private PostgresFixture _fixture = null!;
    private string _database = "";
    private string _adminConnectionString = "";
    private string _databaseConnectionString = "";

    public async Task InitializeAsync()
    {
        _fixture = await PostgresFixture.StartAsync();
        _adminConnectionString = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString)
        {
            Database = "postgres"
        }.ConnectionString;

        _database = $"mailer_tenant_mapping_{Guid.NewGuid():N}";
        _databaseConnectionString = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString)
        {
            Database = _database
        }.ConnectionString;

        await ExecuteAdminAsync($"CREATE DATABASE \"{_database}\";");
        await ApplyVersionedSqlAsync();
    }

    public async Task DisposeAsync()
    {
        await DropDatabaseAsync();
        await _fixture.DisposeAsync();
    }

    private static DateTimeOffset Now => DateTimeOffset.UtcNow;

    [Fact]
    public async Task Mapping_Defines_Composite_Keys_Composite_Foreign_Keys_And_Unique_Indexes()
    {
        using var context = CreateContext();
        IEntityType applications = context.Model.FindEntityType(typeof(ApplicationRecord))!;
        IEntityType streams = context.Model.FindEntityType(typeof(StreamRecord))!;
        IEntityType identities = context.Model.FindEntityType(typeof(SenderIdentityRecord))!;

        Assert.Equal(
            new[] { nameof(ApplicationRecord.TenantId), nameof(ApplicationRecord.AppId) },
            applications.FindPrimaryKey()!.Properties.Select(p => p.Name).ToArray());

        Assert.Equal(
            new[] { nameof(StreamRecord.TenantId), nameof(StreamRecord.AppId), nameof(StreamRecord.StreamId) },
            streams.FindPrimaryKey()!.Properties.Select(p => p.Name).ToArray());

        var streamForeignKey = Assert.Single(streams.GetForeignKeys());
        Assert.Equal(typeof(ApplicationRecord), streamForeignKey.PrincipalEntityType.ClrType);
        Assert.Equal(
            new[] { nameof(StreamRecord.TenantId), nameof(StreamRecord.AppId) },
            streamForeignKey.Properties.Select(p => p.Name).ToArray());
        Assert.Equal(
            new[] { nameof(ApplicationRecord.TenantId), nameof(ApplicationRecord.AppId) },
            streamForeignKey.PrincipalKey.Properties.Select(p => p.Name).ToArray());
        Assert.Equal(DeleteBehavior.Cascade, streamForeignKey.DeleteBehavior);

        var identityForeignKey = Assert.Single(identities.GetForeignKeys());
        Assert.Equal(typeof(StreamRecord), identityForeignKey.PrincipalEntityType.ClrType);
        Assert.Equal(
            new[] { nameof(SenderIdentityRecord.TenantId), nameof(SenderIdentityRecord.AppId), nameof(SenderIdentityRecord.StreamId) },
            identityForeignKey.Properties.Select(p => p.Name).ToArray());
        Assert.Equal(
            new[] { nameof(StreamRecord.TenantId), nameof(StreamRecord.AppId), nameof(StreamRecord.StreamId) },
            identityForeignKey.PrincipalKey.Properties.Select(p => p.Name).ToArray());
        Assert.Equal(DeleteBehavior.Cascade, identityForeignKey.DeleteBehavior);

        var keyNames = identities.FindPrimaryKey()!.Properties.Select(p => p.Name).ToHashSet();
        var scopeIndex = Assert.Single(identities.GetIndexes(), i => i.IsUnique && !i.Properties.All(p => keyNames.Contains(p.Name)));
        Assert.Equal(
            new[]
            {
                nameof(SenderIdentityRecord.TenantId),
                nameof(SenderIdentityRecord.AppId),
                nameof(SenderIdentityRecord.StreamId),
                nameof(SenderIdentityRecord.VerificationMethod)
            },
            scopeIndex.Properties.Select(p => p.Name).ToArray());
        Assert.Equal(TenancyMapping.SenderIdentitiesScopeIndex, scopeIndex.GetDatabaseName());

        var streamsIndex = Assert.Single(streams.GetIndexes(), i => !i.IsUnique);
        Assert.Equal(TenancyMapping.StreamsTenantAppIndex, streamsIndex.GetDatabaseName());
        Assert.Equal(
            new[] { nameof(StreamRecord.TenantId), nameof(StreamRecord.AppId) },
            streamsIndex.Properties.Select(p => p.Name).ToArray());
    }

    [Fact]
    public async Task Versioned_Sql_And_Model_Build_Identical_Constraints()
    {
        var fromVersionedSql = await CaptureSchemaAsync(_databaseConnectionString);

        var modelDatabase = $"mailer_tenant_mapping_model_{Guid.NewGuid():N}";
        var modelConnectionString = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString)
        {
            Database = modelDatabase
        }.ConnectionString;

        try
        {
            await ExecuteAdminAsync($"CREATE DATABASE \"{modelDatabase}\";");
            await using (var context = CreateContext(modelConnectionString))
            {
                await context.Database.EnsureCreatedAsync();
            }

            var fromModel = await CaptureSchemaAsync(modelConnectionString);
            Assert.True(string.Equals(fromModel, fromVersionedSql, StringComparison.Ordinal),
                "MODEL SCHEMA:\n" + fromModel + "\n\nVERSIONED SQL SCHEMA:\n" + fromVersionedSql);
        }
        finally
        {
            await ExecuteAdminAsync($"DROP DATABASE IF EXISTS \"{modelDatabase}\" WITH (FORCE)");
        }
    }

    [Fact]
    public async Task Scope_Row_Can_Be_Written_And_Read_Back_Into_Its_Own_Scope()
    {
        await ResetAsync(seedBaseline: true);

        using (var context = CreateContext())
        {
            context.SenderIdentities.Add(new SenderIdentityRecord
            {
                Id = Guid.NewGuid(),
                TenantId = TenantId.Create("acme"),
                AppId = AppId.Create("billing"),
                StreamId = StreamId.Create("transactional"),
                Verification = SenderVerificationStatus.Verified,
                VerificationMethod = "dkim",
                CreatedAt = Now
            });
            await context.SaveChangesAsync();
        }

        using var readContext = CreateContext();
        var saved = await readContext.SenderIdentities.SingleAsync(identity =>
            identity.TenantId == TenantId.Create("acme") &&
            identity.AppId == AppId.Create("billing") &&
            identity.StreamId == StreamId.Create("transactional"));

        Assert.Equal(SenderVerificationStatus.Verified, saved.Verification);
        Assert.Equal("dkim", saved.VerificationMethod);
        Assert.NotEqual(Guid.Empty, saved.Id);

        var foreignScopeCount = await readContext.SenderIdentities.CountAsync(identity =>
            identity.TenantId == TenantId.Create("globex"));
        Assert.Equal(0, foreignScopeCount);
    }

    [Fact]
    public async Task Duplicate_Scope_Sequence_Is_Rejected_By_The_Unique_Index()
    {
        await ResetAsync(seedBaseline: true);

        await AssertSqlStateAsync(
            () => InsertStreamAsync("acme", "billing", "transactional"),
            "23505");

        await using (var context = CreateContext())
        {
            context.SenderIdentities.Add(new SenderIdentityRecord
            {
                Id = Guid.NewGuid(),
                TenantId = TenantId.Create("acme"),
                AppId = AppId.Create("billing"),
                StreamId = StreamId.Create("transactional"),
                Verification = SenderVerificationStatus.Verified,
                VerificationMethod = "dkim",
                CreatedAt = Now
            });
            await context.SaveChangesAsync();
        }

        await AssertSqlStateAsync(
            () => InsertSenderAsync("acme", "billing", "transactional", "dkim", Guid.NewGuid()),
            "23505");
    }

    [Fact]
    public async Task Cross_Tenant_Stream_Attach_Is_Rejected_By_The_Composite_Foreign_Key()
    {
        await ResetAsync(seedBaseline: true);

        // Remove acme's billing app so only globex owns it; acme must not be able to attach a
        // stream to an app that belongs to another tenant.
        await ExecuteAsync("DELETE FROM mailer_applications WHERE tenant_id = 'acme';");

        await AssertSqlStateAsync(
            () => InsertStreamAsync("acme", "billing", "foreign"),
            "23503");
    }

    [Fact]
    public async Task Cross_Tenant_Sender_Attach_Is_Rejected_By_The_Composite_Foreign_Key()
    {
        await ResetAsync(seedBaseline: true);

        // globex owns billing/reports; an identity under acme cannot attach to that stream.
        await AssertSqlStateAsync(
            () => InsertSenderAsync("acme", "billing", "reports", "dkim", Guid.NewGuid()),
            "23503");
    }

    private MailerDbContext CreateContext() => CreateContext(_databaseConnectionString);

    private MailerDbContext CreateContext(string connectionString) =>
        new(new DbContextOptionsBuilder<MailerDbContext>()
            .UseNpgsql(connectionString)
            .Options);

    private async Task ResetAsync(bool seedBaseline = false)
    {
        await ExecuteAsync(
            "TRUNCATE mailer_sender_identities, mailer_streams, mailer_applications, mailer_tenants CASCADE;");

        if (seedBaseline)
        {
            await SeedBaselineAsync();
        }
    }

    private async Task SeedBaselineAsync()
    {
        await using var context = CreateContext();
        context.Tenants.AddRange(
            new TenantRecord { TenantId = TenantId.Create("acme"), CreatedAt = Now },
            new TenantRecord { TenantId = TenantId.Create("globex"), CreatedAt = Now });
        context.Applications.AddRange(
            new ApplicationRecord { TenantId = TenantId.Create("acme"), AppId = AppId.Create("billing"), CreatedAt = Now },
            new ApplicationRecord { TenantId = TenantId.Create("globex"), AppId = AppId.Create("billing"), CreatedAt = Now });
        context.Streams.AddRange(
            new StreamRecord
            {
                TenantId = TenantId.Create("acme"),
                AppId = AppId.Create("billing"),
                StreamId = StreamId.Create("transactional"),
                CreatedAt = Now
            },
            new StreamRecord
            {
                TenantId = TenantId.Create("globex"),
                AppId = AppId.Create("billing"),
                StreamId = StreamId.Create("transactional"),
                CreatedAt = Now
            },
            new StreamRecord
            {
                TenantId = TenantId.Create("globex"),
                AppId = AppId.Create("billing"),
                StreamId = StreamId.Create("reports"),
                CreatedAt = Now
            });
        await context.SaveChangesAsync();
    }

    private Task InsertStreamAsync(string tenant, string app, string stream) =>
        ExecuteAsync(
            $"INSERT INTO mailer_streams (tenant_id, app_id, stream_id, created_at) " +
            $"VALUES ('{tenant}', '{app}', '{stream}', now());");

    private Task InsertSenderAsync(string tenant, string app, string stream, string method, Guid id) =>
        ExecuteAsync(
            $"INSERT INTO mailer_sender_identities " +
            $"(id, tenant_id, app_id, stream_id, verification_status, verification_method, created_at) " +
            $"VALUES ('{id}', '{tenant}', '{app}', '{stream}', 1, '{method}', now());");

    private async Task<int> ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_databaseConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteNonQueryAsync();
    }

    private Task ExecuteAdminAsync(string sql) => ExecuteOnAsync(_adminConnectionString, sql);

    private async Task ApplyVersionedSqlAsync() =>
        await ExecuteOnAsync(_databaseConnectionString, TenantSchemaVersions.CreateV1);

    private async Task DropDatabaseAsync()
    {
        if (string.IsNullOrEmpty(_database))
        {
            return;
        }

        await ExecuteAdminAsync($"DROP DATABASE IF EXISTS \"{_database}\" WITH (FORCE)");
    }

    private async Task ExecuteOnAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task AssertSqlStateAsync(Func<Task> action, string expectedSqlState)
    {
        var exception = await Assert.ThrowsAnyAsync<Exception>(async () => await action());
        var postgres = exception as PostgresException;
        if (postgres is null)
        {
            postgres = Assert.IsType<DbUpdateException>(exception).InnerException as PostgresException;
        }

        Assert.NotNull(postgres);
        Assert.Equal(expectedSqlState, postgres!.SqlState);
    }

    private async Task<string> CaptureSchemaAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();

        var lines = new List<string>();

        await using (var constraints = new NpgsqlCommand(
            """
            SELECT con.contype::text || ':' || con.conrelid::regclass::text || ':' ||
                   COALESCE((SELECT string_agg(a.attname, ',' ORDER BY k.ord)
                             FROM unnest(con.conkey) WITH ORDINALITY AS k(attnum, ord)
                             JOIN pg_attribute a ON a.attrelid = con.conrelid AND a.attnum = k.attnum), '') || ':' ||
                   COALESCE(con.confrelid::regclass::text, '') || ':' ||
                   COALESCE((SELECT string_agg(a.attname, ',' ORDER BY k.ord)
                             FROM unnest(con.confkey) WITH ORDINALITY AS k(attnum, ord)
                             JOIN pg_attribute a ON a.attrelid = con.confrelid AND a.attnum = k.attnum), '') || ':' ||
                   COALESCE(con.confdeltype::text, '')
            FROM pg_constraint con
            WHERE con.contype IN ('p', 'f') -- unique constraints are captured as their unique index
              AND con.conrelid IN ('public.mailer_tenants'::regclass,
                                   'public.mailer_applications'::regclass,
                                   'public.mailer_streams'::regclass,
                                   'public.mailer_sender_identities'::regclass)
            """,
            connection))
        {
            await using var reader = await constraints.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                lines.Add(reader.GetString(0));
            }
        }

        await using (var indexes = new NpgsqlCommand(
            """
            SELECT ic.relname || ':' || tc.relname || ':' || pg_get_indexdef(ix.indexrelid)
            FROM pg_index ix
            JOIN pg_class ic ON ic.oid = ix.indexrelid
            JOIN pg_class tc ON tc.oid = ix.indrelid
            WHERE tc.relname IN ('mailer_tenants', 'mailer_applications', 'mailer_streams',
                                 'mailer_sender_identities')
              -- Primary keys are compared through pg_constraint; their index names are
              -- provider-generated and would only add noise.
              AND NOT EXISTS (SELECT 1 FROM pg_constraint c
                              WHERE c.contype = 'p' AND c.conindid = ix.indexrelid)
            ORDER BY ic.relname
            """,
            connection))
        {
            await using var reader = await indexes.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                lines.Add(reader.GetString(0));
            }
        }

        return string.Join("\n", lines.OrderBy(line => line, StringComparer.Ordinal));
    }
}