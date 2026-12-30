using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Domain.Messages;
using Mailer.Domain.Routing;
using Mailer.Domain.Tenancy;
using Mailer.Persistence.PostgreSql;
using Mailer.Ports;
using Mailer.Worker.Hosting;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Mailer.Tests;

public sealed class ScopedOutboxRelayTests(IntakeMigrationFixture fixture)
    : IClassFixture<IntakeMigrationFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 18, 20, 0, TimeSpan.Zero);
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);
    private static readonly Scope Scope = Scope.Create(TenantId.Create("acme"), AppId.Create("billing"), StreamId.Create("transactional"));
    private static readonly RouteVersionId Route = RouteVersionId.Create("scoped-v1");
    private static readonly Guid SenderId = Guid.Parse("11111111-1111-1111-1111-111111111111");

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
        await fixture.ExecuteAsync("""
            INSERT INTO mailer_applications (tenant_id, app_id, created_at) VALUES ('acme', 'marketing', now());
            INSERT INTO mailer_streams (tenant_id, app_id, stream_id, created_at)
            VALUES ('acme', 'marketing', 'transactional', now()), ('acme', 'billing', 'alerts', now());
            """);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task ScopedPassCommitsThePinBeforeEnqueueAndCompletesOnlyAfterAck()
    {
        var foreignApp = Scope.Create(Scope.Tenant, AppId.Create("marketing"), Scope.Stream);
        var foreignStream = Scope.Create(Scope.Tenant, Scope.App, StreamId.Create("alerts"));
        var foreignAppRow = await SeedDispatchAsync(foreignApp, Now.AddMinutes(-4));
        var foreignStreamRow = await SeedDispatchAsync(foreignStream, Now.AddMinutes(-3));
        var own = await SeedDispatchAsync(Scope, Now.AddMinutes(-1), bindSender: true);
        await SeedRouteAsync();

        var queue = new RecordingQueue(async request =>
        {
            Assert.Equal(own.DispatchId.ToString("N"), request.AttemptId);
            Assert.Equal(own.MessageId.ToString("N"), request.MessageId);
            Assert.Equal(own.RecipientId.ToString("N"), request.RecipientId);
            Assert.Equal(Scope.Tenant.Value, request.TenantId);
            Assert.Equal(Route.Value, request.RouteVersionId);
            Assert.Equal(Now, request.NotBefore);
            Assert.Equal(64, request.ContentHash.Length);
            Assert.Equal((int)OutboxState.InProgress, await StateAsync(own.DispatchId));
            Assert.Equal(Route, await PinnedAsync(own.DispatchId));
            return DispatchEnqueueStatus.Enqueued;
        });

        var result = await CreateRelay(queue).RunOnceAsync(Now);
        Assert.True(result.Published);
        Assert.True(result.Completed);
        Assert.Single(queue.Requests);
        Assert.Equal((int)OutboxState.Sent, await StateAsync(own.DispatchId));
        Assert.Equal((int)OutboxState.Pending, await StateAsync(foreignAppRow.DispatchId));
        Assert.Equal((int)OutboxState.Pending, await StateAsync(foreignStreamRow.DispatchId));
    }

    [Fact]
    public async Task RefusedPinDoesNotEnqueueOrCompleteTheLease()
    {
        var own = await SeedDispatchAsync(Scope, Now.AddMinutes(-1), bindSender: true);
        await SeedRouteAsync(enabled: false);
        var queue = new RecordingQueue(_ => Task.FromResult(DispatchEnqueueStatus.Enqueued));

        var result = await CreateRelay(queue).RunOnceAsync(Now);
        Assert.False(result.Published);
        Assert.False(result.Completed);
        Assert.Contains(own.DispatchId.ToString("D"), result.Reason);
        Assert.Empty(queue.Requests);
        Assert.Null(await PinnedAsync(own.DispatchId));
        Assert.Equal((int)OutboxState.InProgress, await StateAsync(own.DispatchId));
    }

    [Fact]
    public async Task BrokerRefusalPreservesTheLeaseAndTheRoutePin()
    {
        var own = await SeedDispatchAsync(Scope, Now.AddMinutes(-1), bindSender: true);
        await SeedRouteAsync();
        var queue = new RecordingQueue(_ => Task.FromResult(DispatchEnqueueStatus.QueueUnavailable));

        var result = await CreateRelay(queue).RunOnceAsync(Now);
        Assert.False(result.Published);
        Assert.False(result.Completed);
        Assert.Single(queue.Requests);
        Assert.Equal(Route, await PinnedAsync(own.DispatchId));
        Assert.Equal((int)OutboxState.InProgress, await StateAsync(own.DispatchId));
    }

    [Fact]
    public async Task AcknowledgementAfterTheLeaseDeadlineDoesNotCompleteOrRequeueTheDispatch()
    {
        var own = await SeedDispatchAsync(Scope, Now.AddMinutes(-1), bindSender: true);
        await SeedRouteAsync();
        var clock = new ManualClock();
        var queue = new RecordingQueue(_ =>
        {
            clock.Advance(Lease + TimeSpan.FromSeconds(1));
            return Task.FromResult(DispatchEnqueueStatus.Enqueued);
        });
        var relay = CreateRelay(queue, clock);

        var result = await relay.RunOnceAsync(Now);
        Assert.True(result.Published);
        Assert.False(result.Completed);
        Assert.NotNull(result.Claim);
        Assert.Equal(Route, await PinnedAsync(own.DispatchId));
        Assert.Equal((int)OutboxState.InProgress, await StateAsync(own.DispatchId));
        Assert.False((await relay.RunOnceAsync(Now + Lease + TimeSpan.FromSeconds(1))).Published);
        Assert.Single(queue.Requests);
    }

    private ScopedOutboxRelay CreateRelay(RecordingQueue queue, TimeProvider? clock = null) =>
        new(new ContextFactory(fixture), queue, Scope, Route, "fixture-relay", Lease, clock);

    private async Task SeedRouteAsync(bool enabled = true)
    {
        await using var context = fixture.CreateContext();
        var sender = SenderIdentity.Create(Scope, SenderVerificationStatus.Verified, "dkim");
        var version = RouteVersion.Create(Route, Scope, sender, "fake", "loopback", "fixture/ref", "fixture/options",
            RouteLimits.Create(1, 8192), RouteVerificationState.Verified, enabled);
        Assert.True(await new RouteVersionStore(context).TryInsertAsync(version, SenderId));
    }

    private async Task<(Guid MessageId, Guid RecipientId, Guid DispatchId)> SeedDispatchAsync(
        Scope scope, DateTimeOffset createdAt, bool bindSender = false)
    {
        var recipient = Recipient.Create("recipient@fixture.invalid", 0, createdAt);
        var sender = SenderIdentity.Create(scope, SenderVerificationStatus.Verified, "dkim");
        var message = Message.Create(scope, sender, "template", 1, new Dictionary<string, string>(), [recipient],
            Now.AddHours(1), createdAt);
        await using var context = fixture.CreateContext();
        var store = new IntakeStore(context);
        var result = bindSender
            ? await store.SubmitWithVerifiedSenderAsync(message, SenderId, "relay-fixture", Now.AddDays(1), createdAt)
            : await store.SubmitAsync(message, "relay-fixture", Now.AddDays(1), createdAt);
        Assert.True(result.IsNew);
        var dispatchId = await fixture.ScalarAsync<Guid>($"SELECT id FROM mailer_outbox WHERE message_id = '{message.Id}';");
        Assert.NotEqual(Guid.Empty, dispatchId);
        return (message.Id, recipient.Id, dispatchId);
    }

    private Task<int> StateAsync(Guid dispatchId) =>
        fixture.ScalarAsync<int>($"SELECT state FROM mailer_outbox WHERE id = '{dispatchId}';");

    private async Task<RouteVersionId?> PinnedAsync(Guid dispatchId)
    {
        await using var context = fixture.CreateContext();
        return await new OutboxRouteStore(context).FindPinnedAsync(Scope, dispatchId);
    }

    private sealed class ContextFactory(IntakeMigrationFixture source) : IDbContextFactory<MailerDbContext>
    {
        public MailerDbContext CreateDbContext() => source.CreateContext();
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public void Advance(TimeSpan elapsed) => Interlocked.Add(ref _ticks, elapsed.Ticks);
    }

    private sealed class RecordingQueue(Func<DispatchEnqueueRequest, Task<DispatchEnqueueStatus>> enqueue) : IDispatchQueue
    {
        public List<DispatchEnqueueRequest> Requests { get; } = [];

        public async Task<DispatchEnqueueResult> EnqueueAsync(DispatchEnqueueRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return new DispatchEnqueueResult
            {
                DispatchId = request.AttemptId,
                Status = await enqueue(request)
            };
        }

        public Task<DispatchClaimResult> ClaimAsync(
            string tenantId, string leaseOwner, TimeSpan leaseDuration, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("This fixture queue only records publication.");

        public Task<DispatchCompletionResult> CompleteAsync(DispatchCompletionRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("This fixture queue only records publication.");
    }
}
