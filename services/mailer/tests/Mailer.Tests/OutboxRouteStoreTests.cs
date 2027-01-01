using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Domain.Messages;
using Mailer.Domain.Routing;
using Mailer.Domain.Tenancy;
using Mailer.Persistence.PostgreSql;
using Npgsql;
using Xunit;

namespace Mailer.Tests;

public sealed class OutboxRouteStoreTests(IntakeMigrationFixture fixture) : IClassFixture<IntakeMigrationFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 18, 20, 0, TimeSpan.Zero);
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(30);
    private static readonly Scope Owner = Scope.Create(TenantId.Create("acme"), AppId.Create("billing"), StreamId.Create("transactional"));
    private static readonly Scope Foreign = Scope.Create(TenantId.Create("globex"), Owner.App, Owner.Stream);
    private static readonly Guid SenderId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid OtherSenderId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid ForeignSenderId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly RouteVersionId Route = RouteVersionId.Create("pinned-route");
    private static readonly RouteVersionId Replacement = RouteVersionId.Create("replacement-route");

    public async Task InitializeAsync()
    {
        if (!await fixture.ScalarAsync<bool>("SELECT to_regclass('mailer_outbox_route_assignments') IS NOT NULL"))
        {
            foreach (string migration in new[]
            {
                "007_outbox_claim_fence.sql", "010_retention_audit.sql", "022_route_versions.sql",
                "023_rendered_payload_message_scope.sql", "024_message_sender_bindings.sql", "025_outbox_route_assignments.sql"
            })
            {
                await fixture.ExecuteAsync(fixture.ReadMigration(migration));
            }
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
    public async Task SimultaneousPinsConfirmOneIdenticalScopedAssignment()
    {
        await using var firstContext = fixture.CreateContext();
        await using var secondContext = fixture.CreateContext();
        await SeedRouteAsync(firstContext, Route, Owner, SenderId);
        var claim = await SeedAndClaimAsync(firstContext);
        var first = new OutboxRouteStore(firstContext);
        var second = new OutboxRouteStore(secondContext);
        var results = await Task.WhenAll(first.TryPinAsync(Owner, claim, Route, Now),
            second.TryPinAsync(Owner, claim, Route, Now));
        Assert.All(results, result => Assert.True(result));
        Assert.Equal(Route, await first.FindPinnedAsync(Owner, claim.DispatchId));
        Assert.Null(await second.FindPinnedAsync(Foreign, claim.DispatchId));
        Assert.Equal(1, await CountAsync());
    }

    [Fact]
    public async Task PinRejectsWrongScopeWrongClaimExpiredLeaseAndExpiredMessage()
    {
        await using var context = fixture.CreateContext();
        await SeedRouteAsync(context, Route, Owner, SenderId);
        var claim = await SeedAndClaimAsync(context, expiresAt: Now.AddSeconds(10));
        var store = new OutboxRouteStore(context);
        Assert.False(await store.TryPinAsync(Foreign, claim, Route, Now));
        Assert.False(await store.TryPinAsync(Owner, claim with { RecipientId = Guid.NewGuid() }, Route, Now));
        Assert.False(await store.TryPinAsync(Owner, claim with { MessageId = Guid.NewGuid() }, Route, Now));
        Assert.False(await store.TryPinAsync(Owner, claim with { Sequence = claim.Sequence + 1 }, Route, Now));
        Assert.False(await store.TryPinAsync(Owner, claim with { LeaseOwner = "worker-other" }, Route, Now));
        Assert.False(await store.TryPinAsync(Owner, claim with { LeaseId = Guid.NewGuid() }, Route, Now));
        Assert.False(await store.TryPinAsync(Owner, claim, Route, Now.AddSeconds(10)));
        Assert.False(await store.TryPinAsync(Owner, claim, Route, claim.LeaseExpiresAt));
        Assert.Equal(0, await CountAsync());
    }

    [Fact]
    public async Task LeaseDeadlineDeniesPinEvenWhenTheMessageIsStillCurrent()
    {
        await using var context = fixture.CreateContext();
        await SeedRouteAsync(context, Route, Owner, SenderId);
        var claim = await SeedAndClaimAsync(context);
        var store = new OutboxRouteStore(context);
        Assert.False(await store.TryPinAsync(Owner, claim, Route, claim.LeaseExpiresAt));
        Assert.Null(await store.FindPinnedAsync(Owner, claim.DispatchId));
    }

    [Fact]
    public async Task SameRouteSurvivesProvenRequeueButCannotBeReplaced()
    {
        await using var context = fixture.CreateContext();
        await SeedRouteAsync(context, Route, Owner, SenderId);
        await SeedRouteAsync(context, Replacement, Owner, SenderId);
        var claim = await SeedAndClaimAsync(context);
        var store = new OutboxRouteStore(context);
        Assert.True(await store.TryPinAsync(Owner, claim, Route, Now));

        var outbox = new OutboxStore(context);
        var retryTime = Now.AddSeconds(3);
        var completion = await outbox.CompleteAsync(new OutboxCompletionRequest
        {
            DispatchId = claim.DispatchId,
            LeaseId = claim.LeaseId,
            Outcome = OutboxOutcome.Failed,
            RetryAfter = retryTime
        }, Now.AddSeconds(1));
        Assert.Equal(OutboxCompletionStatus.Recorded, completion.Status);
        Assert.Equal(Route, await store.FindPinnedAsync(Owner, claim.DispatchId));
        Assert.False(await store.TryPinAsync(Owner, claim, Route, Now.AddSeconds(2)));

        var next = await outbox.ClaimAsync(Owner.Tenant.Value, "worker-next", LeaseDuration, retryTime);
        var newClaim = Assert.IsType<OutboxClaim>(next.Claim);
        Assert.Equal(claim.DispatchId, newClaim.DispatchId);
        Assert.NotEqual(claim.LeaseId, newClaim.LeaseId);
        Assert.False(await store.TryPinAsync(Owner, claim, Route, retryTime));
        Assert.False(await store.TryPinAsync(Owner, newClaim, Replacement, retryTime));
        Assert.True(await store.TryPinAsync(Owner, newClaim, Route, retryTime));
        Assert.Equal(Route, await store.FindPinnedAsync(Owner, claim.DispatchId));
        Assert.Equal(1, await CountAsync());
    }

    [Fact]
    public async Task RouteMustBelongToTheMessageSenderAndKeepCurrentVerification()
    {
        await using var context = fixture.CreateContext();
        var other = RouteVersionId.Create("other-sender");
        var foreign = RouteVersionId.Create("foreign-route");
        var disabled = RouteVersionId.Create("disabled-route");
        await SeedRouteAsync(context, Route, Owner, SenderId);
        await SeedRouteAsync(context, other, Owner, OtherSenderId, method: "manual");
        await SeedRouteAsync(context, foreign, Foreign, ForeignSenderId);
        await SeedRouteAsync(context, disabled, Owner, SenderId, enabled: false);
        var claim = await SeedAndClaimAsync(context);
        var store = new OutboxRouteStore(context);
        Assert.False(await store.TryPinAsync(Owner, claim, other, Now));
        Assert.False(await store.TryPinAsync(Owner, claim, foreign, Now));
        Assert.False(await store.TryPinAsync(Owner, claim, disabled, Now));
        Assert.True(await store.TryPinAsync(Owner, claim, Route, Now));

        await fixture.ExecuteAsync($"UPDATE mailer_sender_identities SET verification_status = 0 WHERE id = '{SenderId}'");
        Assert.False(await store.TryPinAsync(Owner, claim, Route, Now));
        Assert.Equal(Route, await store.FindPinnedAsync(Owner, claim.DispatchId));
    }

    [Fact]
    public async Task LegacyMessageWithNoSenderBindingCannotBeAssigned()
    {
        await using var context = fixture.CreateContext();
        await SeedRouteAsync(context, Route, Owner, SenderId);
        var claim = await SeedAndClaimAsync(context, bindSender: false);
        var store = new OutboxRouteStore(context);
        Assert.False(await store.TryPinAsync(Owner, claim, Route, Now));
        Assert.Null(await store.FindPinnedAsync(Owner, claim.DispatchId));
    }

    [Fact]
    public async Task DatabaseRejectsUnrelatedRowsAndRewritesButPreservesOutboxCascade()
    {
        await using var context = fixture.CreateContext();
        await SeedRouteAsync(context, Route, Owner, SenderId);
        await SeedRouteAsync(context, Replacement, Owner, SenderId);
        var unrelatedRoute = RouteVersionId.Create("unrelated");
        await SeedRouteAsync(context, unrelatedRoute, Owner, OtherSenderId, method: "manual");
        var claim = await SeedAndClaimAsync(context);

        await fixture.AssertSqlStateAsync(() => fixture.ExecuteAsync(DirectInsert(claim, Guid.NewGuid(), Route)),
            PostgresErrorCodes.ForeignKeyViolation);
        await fixture.AssertSqlStateAsync(() => fixture.ExecuteAsync(DirectInsert(claim, claim.RecipientId, unrelatedRoute)),
            PostgresErrorCodes.ForeignKeyViolation);

        var store = new OutboxRouteStore(context);
        Assert.True(await store.TryPinAsync(Owner, claim, Route, Now));
        await fixture.AssertSqlStateAsync(() => fixture.ExecuteAsync($"""
            UPDATE mailer_outbox_route_assignments SET route_version_id = '{Replacement}' WHERE dispatch_id = '{claim.DispatchId}';
            """), PostgresErrorCodes.RestrictViolation);
        await fixture.AssertSqlStateAsync(() => fixture.ExecuteAsync($"""
            DELETE FROM mailer_outbox_route_assignments WHERE dispatch_id = '{claim.DispatchId}';
            """), PostgresErrorCodes.RestrictViolation);
        Assert.Equal(Route, await store.FindPinnedAsync(Owner, claim.DispatchId));

        await fixture.ExecuteAsync($"DELETE FROM mailer_messages WHERE id = '{claim.MessageId}';");
        Assert.Null(await store.FindPinnedAsync(Owner, claim.DispatchId));
        Assert.Equal(0, await CountAsync());
    }

    [Fact]
    public async Task ReadPinnedDispatchReturnsExactPersistedInputsWithoutMutatingStateOrLeakingAddress()
    {
        await using var context = fixture.CreateContext();
        await SeedRouteAsync(context, Route, Owner, SenderId);
        await SeedRouteAsync(context, Replacement, Owner, SenderId);
        var created = Now.AddMinutes(-2);
        var expiresAt = Now.AddHours(1);
        var sender = SenderIdentity.Create(Owner, SenderVerificationStatus.Verified, "dkim");
        var message = Message.Create(Owner, sender, "welcome", 1, new Dictionary<string, string> { ["name"] = "Ada" },
            [Recipient.Create("pinned-recipient@fixture.invalid", 0, created)], expiresAt, created);
        var intake = new IntakeStore(context);
        var intakeResult = await intake.SubmitWithVerifiedSenderAsync(message, SenderId, "read-pinned", Now.AddDays(1), created);
        Assert.True(intakeResult.IsNew);

        var outbox = new OutboxStore(context);
        var lease = await outbox.ClaimAsync(Owner.Tenant.Value, "worker-read", LeaseDuration, Now);
        var claim = Assert.IsType<OutboxClaim>(lease.Claim);

        var store = new OutboxRouteStore(context);
        Assert.True(await store.TryPinAsync(Owner, claim, Route, Now));

        var projection = await store.ReadPinnedDispatchAsync(Owner, claim.DispatchId, Route, Now);
        Assert.NotNull(projection);
        Assert.Equal(claim.DispatchId, projection.DispatchId);
        Assert.Equal(message.Id, projection.MessageId);
        Assert.Equal(claim.RecipientId, projection.RecipientId);
        Assert.Equal(SenderId, projection.SenderId);
        Assert.Equal(Route, projection.RouteVersion);
        Assert.Equal("pinned-recipient@fixture.invalid", projection.RecipientAddress);
        Assert.Equal(message.ContentHash, projection.ContentHash);
        Assert.Equal(created, projection.CreatedAt);
        Assert.Equal(expiresAt, projection.ExpiresAt);
        Assert.DoesNotContain("pinned-recipient@fixture.invalid", projection.ToString(), StringComparison.Ordinal);

        Assert.Equal(Route, await store.FindPinnedAsync(Owner, claim.DispatchId));
        Assert.Equal(1, await CountAsync());
        Assert.Equal((int)OutboxState.InProgress, await fixture.ScalarAsync<int>(
            $"SELECT state FROM mailer_outbox WHERE id = '{claim.DispatchId}';"));
        Assert.Equal(claim.LeaseId, await fixture.ScalarAsync<Guid>(
            $"SELECT lease_id FROM mailer_outbox WHERE id = '{claim.DispatchId}';"));
    }

    [Fact]
    public async Task ReadPinnedDispatchRejectsInvalidInputAndReturnsNullForMismatchAbsenceOrExpiry()
    {
        await using var context = fixture.CreateContext();
        await SeedRouteAsync(context, Route, Owner, SenderId);
        await SeedRouteAsync(context, Replacement, Owner, SenderId);
        var expiresAt = Now.AddSeconds(10);
        var claim = await SeedAndClaimAsync(context, expiresAt: expiresAt);
        var store = new OutboxRouteStore(context);

        await Assert.ThrowsAsync<ArgumentException>(() => store.ReadPinnedDispatchAsync(default, claim.DispatchId, Route, Now));
        await Assert.ThrowsAsync<ArgumentException>(() => store.ReadPinnedDispatchAsync(Owner, Guid.Empty, Route, Now));
        await Assert.ThrowsAsync<ArgumentException>(() => store.ReadPinnedDispatchAsync(Owner, claim.DispatchId, default, Now));
        await Assert.ThrowsAsync<ArgumentException>(() => store.ReadPinnedDispatchAsync(Owner, claim.DispatchId, Route, default));

        Assert.Null(await store.ReadPinnedDispatchAsync(Owner, claim.DispatchId, Route, Now));

        Assert.True(await store.TryPinAsync(Owner, claim, Route, Now));

        var foreignApp = Scope.Create(Owner.Tenant, AppId.Create("other-app"), Owner.Stream);
        var foreignStream = Scope.Create(Owner.Tenant, Owner.App, StreamId.Create("other-stream"));
        Assert.Null(await store.ReadPinnedDispatchAsync(Owner, Guid.NewGuid(), Route, Now));
        Assert.Null(await store.ReadPinnedDispatchAsync(Foreign, claim.DispatchId, Route, Now));
        Assert.Null(await store.ReadPinnedDispatchAsync(foreignApp, claim.DispatchId, Route, Now));
        Assert.Null(await store.ReadPinnedDispatchAsync(foreignStream, claim.DispatchId, Route, Now));
        Assert.Null(await store.ReadPinnedDispatchAsync(Owner, claim.DispatchId, Replacement, Now));
        Assert.Null(await store.ReadPinnedDispatchAsync(Owner, claim.DispatchId, Route, expiresAt));
        Assert.Null(await store.ReadPinnedDispatchAsync(Owner, claim.DispatchId, Route, expiresAt.AddSeconds(1)));
    }

    [Fact]
    public async Task ReadPinnedDispatchPropagatesCancellation()
    {
        await using var context = fixture.CreateContext();
        var store = new OutboxRouteStore(context);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.ReadPinnedDispatchAsync(Owner, Guid.NewGuid(), Route, Now, cts.Token));
    }

    private static async Task<OutboxClaim> SeedAndClaimAsync(
        MailerDbContext context, bool bindSender = true, DateTimeOffset? expiresAt = null)
    {
        var created = Now.AddMinutes(-2);
        var sender = SenderIdentity.Create(Owner, SenderVerificationStatus.Verified, "dkim");
        var message = Message.Create(Owner, sender, "welcome", 1, new Dictionary<string, string>(),
            [Recipient.Create("test@fixture.invalid", 0, created)], expiresAt ?? Now.AddHours(1), created);
        var intake = new IntakeStore(context);
        var result = bindSender
            ? await intake.SubmitWithVerifiedSenderAsync(message, SenderId, "outbox-route", Now.AddDays(1), created)
            : await intake.SubmitAsync(message, "outbox-route", Now.AddDays(1), created);
        Assert.True(result.IsNew);

        var outbox = new OutboxStore(context);
        var lease = await outbox.ClaimAsync(Owner.Tenant.Value, "worker-first", LeaseDuration, Now);
        return Assert.IsType<OutboxClaim>(lease.Claim);
    }

    private static async Task SeedRouteAsync(
        MailerDbContext context, RouteVersionId routeId, Scope scope, Guid senderId, string method = "dkim", bool enabled = true)
    {
        var sender = SenderIdentity.Create(scope, SenderVerificationStatus.Verified, method);
        var route = RouteVersion.Create(routeId, scope, sender, "fake", "local-instance", "local/ref", "local/options",
            RouteLimits.Create(1, 8192), RouteVerificationState.Verified, enabled);
        Assert.True(await new RouteVersionStore(context).TryInsertAsync(route, senderId));
    }

    private Task<int> CountAsync() => fixture.ScalarAsync<int>("SELECT count(*)::int FROM mailer_outbox_route_assignments");

    private static string DirectInsert(OutboxClaim claim, Guid recipientId, RouteVersionId route) => $"""
        INSERT INTO mailer_outbox_route_assignments
            (dispatch_id, message_id, recipient_id, tenant_id, app_id, stream_id, sender_id, route_version_id)
        VALUES ('{claim.DispatchId}', '{claim.MessageId}', '{recipientId}',
            'acme', 'billing', 'transactional', '{SenderId}', '{route}');
        """;
}
