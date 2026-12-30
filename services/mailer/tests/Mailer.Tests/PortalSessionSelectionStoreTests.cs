using System;
using System.Threading.Tasks;
using Mailer.Domain.Tenancy;
using Mailer.Persistence.PostgreSql;
using Npgsql;
using Xunit;

namespace Mailer.Tests;

public sealed class PortalSessionSelectionStoreTests(IntakeMigrationFixture database)
    : IClassFixture<IntakeMigrationFixture>, IAsyncLifetime
{
    private const string Issuer = "https://identity.example.invalid";
    private static readonly Guid MemberId = Guid.Parse("34000000-0000-4000-8000-000000000001");
    private static readonly Guid OperatorId = Guid.Parse("34000000-0000-4000-8000-000000000002");

    public async Task InitializeAsync()
    {
        await database.ResetAsync();
        if (!await database.ScalarAsync<bool>("SELECT to_regclass('mailer_portal_session_selections') IS NOT NULL;"))
            await database.ExecuteAsync(database.ReadMigration("020_portal_session_selections.sql"));

        await database.ExecuteAsync("""
            INSERT INTO mailer_portal_session_selections
                (id, identity_issuer, identity_subject, actor_id, tenant_id, app_id, stream_id, is_support_operator,
                 can_read_project_log, valid_from, expires_at, revoked_at)
            VALUES
                ('34000000-0000-4000-8000-000000000001', 'https://identity.example.invalid', 'member-a',
                 'fixture-member', 'acme', 'billing', 'transactional', false, true,
                 now() - interval '5 minutes', now() + interval '30 minutes', NULL),
                ('34000000-0000-4000-8000-000000000002', 'https://identity.example.invalid', 'operator-b',
                 'fixture-operator', 'globex', 'billing', 'reports', true, false,
                 now() - interval '5 minutes', now() + interval '30 minutes', NULL),
                ('34000000-0000-4000-8000-000000000003', 'https://identity.example.invalid', 'member-a',
                 'fixture-member', 'acme', 'billing', 'transactional', false, false,
                 now() - interval '30 minutes', now() - interval '1 minute', NULL),
                ('34000000-0000-4000-8000-000000000004', 'https://identity.example.invalid', 'member-a',
                 'fixture-member', 'acme', 'billing', 'transactional', false, false,
                 now() + interval '5 minutes', now() + interval '30 minutes', NULL);
            """);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task ReadRequiresExactCurrentAuthenticatedIdentityAndSelectionHandle()
    {
        await using var context = OpenReadContext();
        var store = new PortalSessionSelectionStore(context);

        Assert.Null(await store.ReadCurrentAsync(Guid.Empty, Issuer, "member-a"));
        Assert.Null(await store.ReadCurrentAsync(Guid.NewGuid(), Issuer, "member-a"));
        Assert.Null(await store.ReadCurrentAsync(MemberId, "https://IDENTITY.example.invalid", "member-a"));
        Assert.Null(await store.ReadCurrentAsync(MemberId, Issuer, "Member-a"));
        Assert.Null(await store.ReadCurrentAsync(OperatorId, Issuer, "member-a"));
        Assert.Null(await store.ReadCurrentAsync(MemberId, Issuer, "member-a "));

        var member = Assert.IsType<PortalSessionSelection>(await store.ReadCurrentAsync(MemberId, Issuer, "member-a"));
        Assert.Equal(Scope.Create(TenantId.Create("acme"), AppId.Create("billing"), StreamId.Create("transactional")),
            member.Scope);
        Assert.Equal("fixture-member", member.ActorId);
        Assert.False(member.IsSupportOperator);
        Assert.True(member.CanReadProjectLog);

        var support = Assert.IsType<PortalSessionSelection>(await store.ReadCurrentAsync(OperatorId, Issuer, "operator-b"));
        Assert.Equal(Scope.Create(TenantId.Create("globex"), AppId.Create("billing"), StreamId.Create("reports")),
            support.Scope);
        Assert.Equal("fixture-operator", support.ActorId);
        Assert.True(support.IsSupportOperator);
        Assert.False(support.CanReadProjectLog);
    }

    [Fact]
    public async Task ExpiredFutureAndRevokedSelectionsAreInvisible()
    {
        await using var context = OpenReadContext();
        var store = new PortalSessionSelectionStore(context);

        Assert.Null(await store.ReadCurrentAsync(
            Guid.Parse("34000000-0000-4000-8000-000000000003"), Issuer, "member-a"));
        Assert.Null(await store.ReadCurrentAsync(
            Guid.Parse("34000000-0000-4000-8000-000000000004"), Issuer, "member-a"));
        Assert.NotNull(await store.ReadCurrentAsync(MemberId, Issuer, "member-a"));
        await database.ExecuteAsync("""
            UPDATE mailer_portal_session_selections SET revoked_at = now()
            WHERE id = '34000000-0000-4000-8000-000000000001';
            """);
        Assert.Null(await store.ReadCurrentAsync(MemberId, Issuer, "member-a"));
    }

    [Fact]
    public async Task MigrationRejectsAnUnknownStreamAndMixedSupportPermissions()
    {
        await database.AssertSqlStateAsync(() => database.ExecuteAsync("""
            UPDATE mailer_portal_session_selections SET stream_id = 'unknown'
            WHERE id = '34000000-0000-4000-8000-000000000001';
            """), PostgresErrorCodes.ForeignKeyViolation);
        await database.AssertSqlStateAsync(() => database.ExecuteAsync("""
            UPDATE mailer_portal_session_selections SET can_read_project_log = true
            WHERE id = '34000000-0000-4000-8000-000000000002';
            """), PostgresErrorCodes.CheckViolation);
        await database.AssertSqlStateAsync(() => database.ExecuteAsync("""
            UPDATE mailer_portal_session_selections SET valid_from = expires_at
            WHERE id = '34000000-0000-4000-8000-000000000001';
            """), PostgresErrorCodes.CheckViolation);
    }

    private MailerDbContext OpenReadContext() => database.CreateContext(new NpgsqlConnectionStringBuilder(database.ConnectionString)
    {
        Options = "-c default_transaction_read_only=on",
    }.ConnectionString);
}
