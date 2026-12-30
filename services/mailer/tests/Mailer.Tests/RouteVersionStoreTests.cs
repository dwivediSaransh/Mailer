using System;
using System.Threading.Tasks;
using Mailer.Domain.Routing;
using Mailer.Domain.Tenancy;
using Mailer.Persistence.PostgreSql;
using Npgsql;
using Xunit;

namespace Mailer.Tests;

public sealed class RouteVersionStoreTests(IntakeMigrationFixture fixture) : IClassFixture<IntakeMigrationFixture>, IAsyncLifetime
{
    private static readonly Guid SenderId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid OtherSenderId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid ForeignSenderId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Scope Owner = Scope.Create(TenantId.Create("acme"), AppId.Create("billing"), StreamId.Create("transactional"));
    private static readonly Scope ForeignTenant = Scope.Create(TenantId.Create("globex"), Owner.App, Owner.Stream);
    private static readonly Scope ForeignApp = Scope.Create(Owner.Tenant, AppId.Create("reports"), Owner.Stream);
    private static readonly Scope ForeignStream = Scope.Create(Owner.Tenant, Owner.App, StreamId.Create("reports"));

    public async Task InitializeAsync()
    {
        if (!await fixture.ScalarAsync<bool>("SELECT to_regclass('mailer_route_versions') IS NOT NULL"))
        {
            await fixture.ExecuteAsync(fixture.ReadMigration("022_route_versions.sql"));
        }

        await fixture.ResetAsync();
        await fixture.ExecuteAsync($"""
            INSERT INTO mailer_sender_identities
                (id, tenant_id, app_id, stream_id, verification_status, verification_method, created_at)
            VALUES
                ('{OtherSenderId}', 'acme', 'billing', 'transactional', 1, 'manual', now()),
                ('{ForeignSenderId}', 'globex', 'billing', 'transactional', 1, 'dkim', now());
            """);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task ExactScopeVersionAndSenderReturnAllPinnedValues()
    {
        await using var context = fixture.CreateContext();
        var store = new RouteVersionStore(context);
        var route = CreateRoute();
        Assert.True(await store.TryInsertAsync(route, SenderId));
        Assert.Equal(route, await store.FindUsableAsync(Owner, SenderId, route.Id));

        foreach (var scope in new[] { ForeignTenant, ForeignApp, ForeignStream, default })
        {
            Assert.Null(await store.FindUsableAsync(scope, SenderId, route.Id));
        }

        Assert.Null(await store.FindUsableAsync(ForeignTenant, ForeignSenderId, route.Id));
        Assert.Null(await store.FindUsableAsync(Owner, OtherSenderId, route.Id));
        Assert.Null(await store.FindUsableAsync(Owner, Guid.Empty, route.Id));
        Assert.Null(await store.FindUsableAsync(Owner, SenderId, default));
        Assert.Null(await store.FindUsableAsync(Owner, SenderId, RouteVersionId.Create("missing-version")));
    }

    [Fact]
    public async Task CompetingWritersCannotRepointTheSameVersion()
    {
        await using var firstContext = fixture.CreateContext();
        await using var secondContext = fixture.CreateContext();
        var first = new RouteVersionStore(firstContext);
        var second = new RouteVersionStore(secondContext);
        var routes = new[] { CreateRoute(instance: "adapter-a"), CreateRoute(instance: "adapter-b") };

        var results = await Task.WhenAll(first.TryInsertAsync(routes[0], SenderId), second.TryInsertAsync(routes[1], SenderId));
        Assert.Single(results, inserted => inserted);
        var winner = routes[Array.IndexOf(results, true)];
        Assert.False(await first.TryInsertAsync(winner, SenderId));
        Assert.Equal(winner, await first.FindUsableAsync(Owner, SenderId, winner.Id));
        Assert.Equal(1, await fixture.ScalarAsync<int>("SELECT count(*)::int FROM mailer_route_versions"));
    }

    [Fact]
    public async Task InsertRejectsForeignOrStaleSenderBindings()
    {
        await using var context = fixture.CreateContext();
        var store = new RouteVersionStore(context);
        Assert.False(await store.TryInsertAsync(CreateRoute(), Guid.Empty));
        Assert.False(await store.TryInsertAsync(CreateRoute(), ForeignSenderId));
        Assert.False(await store.TryInsertAsync(CreateRoute(), OtherSenderId));
        var foreignIdentity = SenderIdentity.Create(ForeignTenant, SenderVerificationStatus.Verified, "dkim");
        Assert.False(await store.TryInsertAsync(CreateRoute(sender: foreignIdentity), SenderId));
        Assert.Equal(0, await fixture.ScalarAsync<int>("SELECT count(*)::int FROM mailer_route_versions"));
    }

    [Theory]
    [InlineData("verification_status = 0")]
    [InlineData("verification_method = 'rotated'")]
    public async Task SenderChangesInvalidateThePinnedBindingWithoutOverwritingIt(string change)
    {
        await using var context = fixture.CreateContext();
        var store = new RouteVersionStore(context);
        var route = CreateRoute();
        Assert.True(await store.TryInsertAsync(route, SenderId));
        Assert.NotNull(await store.FindUsableAsync(Owner, SenderId, route.Id));

        await fixture.ExecuteAsync($"UPDATE mailer_sender_identities SET {change} WHERE id = '{SenderId}'");
        Assert.Null(await store.FindUsableAsync(Owner, SenderId, route.Id));
        Assert.False(await store.TryInsertAsync(CreateRoute("new-version"), SenderId));
        Assert.Equal(1, await fixture.ScalarAsync<int>("SELECT count(*)::int FROM mailer_route_versions"));
    }

    [Theory]
    [InlineData(RouteVerificationState.Verified, false)]
    [InlineData(RouteVerificationState.Unverified, true)]
    [InlineData(RouteVerificationState.Suspended, true)]
    public async Task IneligibleRouteVersionsAreRecordedButNeverReturned(RouteVerificationState verification, bool enabled)
    {
        await using var context = fixture.CreateContext();
        var store = new RouteVersionStore(context);
        var route = CreateRoute(verification: verification, enabled: enabled);
        Assert.True(await store.TryInsertAsync(route, SenderId));
        Assert.Null(await store.FindUsableAsync(Owner, SenderId, route.Id));
    }

    [Fact]
    public async Task ARoutePinnedToAnUnverifiedSenderDoesNotBecomeUsableWhenTheSenderIsVerified()
    {
        await fixture.ExecuteAsync($"UPDATE mailer_sender_identities SET verification_status = 0 WHERE id = '{SenderId}'");
        await using var context = fixture.CreateContext();
        var store = new RouteVersionStore(context);
        var route = CreateRoute(sender: SenderIdentity.Create(Owner, SenderVerificationStatus.Unverified, "dkim"));
        Assert.True(await store.TryInsertAsync(route, SenderId));
        Assert.Null(await store.FindUsableAsync(Owner, SenderId, route.Id));
        await fixture.ExecuteAsync($"UPDATE mailer_sender_identities SET verification_status = 1 WHERE id = '{SenderId}'");
        Assert.Null(await store.FindUsableAsync(Owner, SenderId, route.Id));
    }

    [Fact]
    public async Task DatabaseRejectsCrossScopeForeignKeysInvalidBoundsAndEdits()
    {
        await fixture.AssertSqlStateAsync(() => fixture.ExecuteAsync(DirectInsert(ForeignSenderId, 1)),
            PostgresErrorCodes.ForeignKeyViolation);
        await fixture.AssertSqlStateAsync(() => fixture.ExecuteAsync(DirectInsert(SenderId, 0)),
            PostgresErrorCodes.CheckViolation);
        await fixture.AssertSqlStateAsync(() => fixture.ExecuteAsync(DirectInsert(SenderId, RouteLimits.MaxAllowedRecipients + 1)),
            PostgresErrorCodes.CheckViolation);

        await fixture.ExecuteAsync(DirectInsert(SenderId, 1));
        await fixture.AssertSqlStateAsync(() =>
            fixture.ExecuteAsync("UPDATE mailer_route_versions SET is_enabled = false WHERE route_version_id = 'direct-route'"),
            PostgresErrorCodes.RestrictViolation);
        await fixture.AssertSqlStateAsync(() =>
            fixture.ExecuteAsync("DELETE FROM mailer_route_versions WHERE route_version_id = 'direct-route'"),
            PostgresErrorCodes.RestrictViolation);
        await fixture.AssertSqlStateAsync(() =>
            fixture.ExecuteAsync($"DELETE FROM mailer_sender_identities WHERE id = '{SenderId}'"),
            PostgresErrorCodes.ForeignKeyViolation);
        Assert.Equal(1, await fixture.ScalarAsync<int>("SELECT count(*)::int FROM mailer_route_versions WHERE is_enabled"));
    }

    private static RouteVersion CreateRoute(
        string id = "route-v1", string instance = "local-instance", SenderIdentity? sender = null,
        RouteVerificationState verification = RouteVerificationState.Verified, bool enabled = true) =>
        RouteVersion.Create(RouteVersionId.Create(id), Owner,
            sender ?? SenderIdentity.Create(Owner, SenderVerificationStatus.Verified, "dkim"),
            "fake", instance, "local/credential-reference", "local/options",
            RouteLimits.Create(3, 8192), verification, enabled);

    private static string DirectInsert(Guid senderId, int recipients) => $"""
        INSERT INTO mailer_route_versions (
            route_version_id, tenant_id, app_id, stream_id, sender_id,
            sender_verification_status, sender_verification_method, transport_key, instance_id, secret_ref, options_ref,
            max_recipients, max_payload_bytes, verification_state, is_enabled)
        VALUES ('direct-route', 'acme', 'billing', 'transactional', '{senderId}', 1, 'dkim',
            'fake', 'local-instance', 'local/credential-reference', 'local/options', {recipients}, 8192, 1, true);
        """;
}
