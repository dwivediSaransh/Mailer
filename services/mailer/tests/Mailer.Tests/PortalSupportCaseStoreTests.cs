using System;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Domain.Tenancy;
using Mailer.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Mailer.Tests;

public sealed class PortalSupportCaseStoreTests(IntakeMigrationFixture database)
    : IClassFixture<IntakeMigrationFixture>, IAsyncLifetime
{
    private static readonly Guid CaseId = Guid.Parse("31000000-0000-4000-8000-000000000001");
    private static readonly TenantId Tenant = TenantId.Create("acme");
    private static readonly AppId App = AppId.Create("billing");

    public async Task InitializeAsync()
    {
        await database.ResetAsync();
        if (!await database.ScalarAsync<bool>("SELECT to_regclass('mailer_portal_support_cases') IS NOT NULL;"))
            await database.ExecuteAsync(database.ReadMigration("019_portal_support_cases.sql"));

        await database.ExecuteAsync("""
            INSERT INTO mailer_portal_support_cases (id, tenant_id, app_id, assigned_actor_id, state, diagnosis)
            VALUES ('31000000-0000-4000-8000-000000000001', 'acme', 'billing', 'operator-a', 2, 3);
            """);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task MatchingReadsCommitSeparateAuditsAndMissesLeaveNoEvidence()
    {
        await using var context = database.CreateContext();
        var store = new PortalSupportCaseStore(context);
        Assert.Null(await store.ReadAndAuditAsync(Guid.NewGuid(), "operator-a", Tenant, App));
        Assert.Null(await store.ReadAndAuditAsync(CaseId, "operator-a", TenantId.Create("globex"), App));
        Assert.Null(await store.ReadAndAuditAsync(CaseId, "operator-a", Tenant, AppId.Create("alerts")));
        Assert.Null(await store.ReadAndAuditAsync(CaseId, "operator-b", Tenant, App));
        Assert.Equal(0, await AuditCountAsync());

        var expected = new PortalSupportCaseRow(CaseId, Tenant, App, 2, 3);
        Assert.Equal(expected, await store.ReadAndAuditAsync(CaseId, "operator-a", Tenant, App));
        Assert.Equal(expected, await store.ReadAndAuditAsync(CaseId, "operator-a", Tenant, App));
        Assert.Equal(2, await AuditCountAsync());
        Assert.Equal(2, await database.ScalarAsync<long>("""
            SELECT COUNT(*) FROM mailer_portal_support_access
            WHERE case_id = '31000000-0000-4000-8000-000000000001'
              AND tenant_id = 'acme' AND app_id = 'billing' AND actor_id = 'operator-a'
              AND accessed_at <= statement_timestamp();
            """));

        await database.ExecuteAsync("UPDATE mailer_portal_support_cases SET assigned_actor_id = NULL;");
        Assert.Null(await store.ReadAndAuditAsync(CaseId, "operator-a", Tenant, App));
        Assert.Equal(2, await AuditCountAsync());
    }

    [Fact]
    public async Task AuditWriteFailureReturnsNoProjectionAndDoesNotPersist()
    {
        await database.ExecuteAsync("""
            ALTER TABLE mailer_portal_support_access
            ADD CONSTRAINT ck_fixture_reject_audit CHECK (false);
            """);

        try
        {
            await using var context = database.CreateContext();
            var store = new PortalSupportCaseStore(context);
            var error = await Assert.ThrowsAsync<PostgresException>(() =>
                store.ReadAndAuditAsync(CaseId, "operator-a", Tenant, App));
            Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
            Assert.Equal(0, await AuditCountAsync());
        }
        finally
        {
            await database.ExecuteAsync("ALTER TABLE mailer_portal_support_access DROP CONSTRAINT ck_fixture_reject_audit;");
        }
    }

    [Fact]
    public async Task ReadWaitsForAConcurrentReassignmentAndChecksTheNewAssignment()
    {
        await using var writer = new NpgsqlConnection(database.ConnectionString);
        await writer.OpenAsync();
        await using var transaction = await writer.BeginTransactionAsync();
        await using (var update = new NpgsqlCommand(
            "UPDATE mailer_portal_support_cases SET assigned_actor_id = 'operator-b';", writer, transaction))
            await update.ExecuteNonQueryAsync();

        var connectionString = new NpgsqlConnectionStringBuilder(database.ConnectionString)
        {
            ApplicationName = "mailer-portal-support-reassignment-test",
        }.ConnectionString;
        await using var context = database.CreateContext(connectionString);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var store = new PortalSupportCaseStore(context);
        var read = store.ReadAndAuditAsync(CaseId, "operator-a", Tenant, App, timeout.Token);
        while (!await database.ScalarAsync<bool>("""
            SELECT EXISTS (SELECT 1 FROM pg_stat_activity
            WHERE datname = current_database() AND application_name = 'mailer-portal-support-reassignment-test'
              AND wait_event_type = 'Lock');
            """))
        {
            Assert.False(read.IsCompleted, "The case read must wait for the reassignment transaction.");
            await Task.Delay(25, timeout.Token);
        }

        await transaction.CommitAsync(timeout.Token);
        Assert.Null(await read);
        Assert.Equal(0, await AuditCountAsync());
        Assert.NotNull(await store.ReadAndAuditAsync(CaseId, "operator-b", Tenant, App, timeout.Token));
        Assert.Equal(1, await AuditCountAsync());
    }

    [Fact]
    public async Task ExecuteOnlyPrincipalCannotChangeCasesOrAudits()
    {
        var role = $"mailer_portal_support_{Guid.NewGuid():N}";
        await database.ExecuteAsync($"CREATE ROLE {role} NOLOGIN;");
        try
        {
            await using var runtime = new NpgsqlConnection(database.ConnectionString);
            await runtime.OpenAsync();
            await using var command = runtime.CreateCommand();
            command.CommandText = $"SET ROLE {role};";
            await command.ExecuteNonQueryAsync();

            var options = new DbContextOptionsBuilder<MailerDbContext>().UseNpgsql(runtime).Options;
            await using var context = new MailerDbContext(options);
            var store = new PortalSupportCaseStore(context);
            var denied = await Assert.ThrowsAsync<PostgresException>(() =>
                store.ReadAndAuditAsync(CaseId, "operator-a", Tenant, App));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
            await database.ExecuteAsync($"""
                GRANT EXECUTE ON FUNCTION mailer_read_portal_support_case(uuid, text, text, text, uuid) TO {role};
                """);
            Assert.NotNull(await store.ReadAndAuditAsync(CaseId, "operator-a", Tenant, App));

            command.CommandText = "UPDATE mailer_portal_support_cases SET assigned_actor_id = 'operator-b';";
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,
                (await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync())).SqlState);
            command.CommandText = "DELETE FROM mailer_portal_support_access;";
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,
                (await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync())).SqlState);
            Assert.Equal(1, await AuditCountAsync());
        }
        finally
        {
            await database.ExecuteAsync($"""
                REVOKE EXECUTE ON FUNCTION mailer_read_portal_support_case(uuid, text, text, text, uuid) FROM {role};
                DROP ROLE {role};
                """);
        }
    }

    [Fact]
    public async Task UnsupportedStateOrDiagnosisCannotBePersisted()
    {
        await database.AssertSqlStateAsync(
            () => database.ExecuteAsync("UPDATE mailer_portal_support_cases SET state = 99;"),
            PostgresErrorCodes.CheckViolation);
        await database.AssertSqlStateAsync(
            () => database.ExecuteAsync("UPDATE mailer_portal_support_cases SET diagnosis = 99;"),
            PostgresErrorCodes.CheckViolation);
    }

    private Task<long> AuditCountAsync() =>
        database.ScalarAsync<long>("SELECT COUNT(*) FROM mailer_portal_support_access;");
}
