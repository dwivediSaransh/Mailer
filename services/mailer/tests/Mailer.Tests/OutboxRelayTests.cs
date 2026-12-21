using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Domain.Messages;
using Mailer.Domain.Tenancy;
using Mailer.Persistence.PostgreSql;
using Mailer.Ports;
using Mailer.Worker;
using Xunit;

using RelayClaim = Mailer.Worker.OutboxClaim;
using RelayClaimResult = Mailer.Worker.OutboxClaimResult;
using RelayClaimStatus = Mailer.Worker.OutboxClaimStatus;
using RelayCompletionResult = Mailer.Worker.OutboxCompletionResult;
using RelayCompletionStatus = Mailer.Worker.OutboxCompletionStatus;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for the outbox relay loop: a due dispatch is claimed once, published to the
/// queue as ids only, and marked sent only after the queue acknowledged the publish; a refused
/// publish is not marked; a crash after the publish leaves exactly one logical dispatch and a
/// redelivery reuses the same queue id instead of creating a second notification; a lease held by
/// another worker is never claimed; and no due dispatch means no publish. Local fake queue and
/// disposable PostgreSQL only; no transport and no live mail.
/// </summary>
public sealed class OutboxRelayTests : IClassFixture<IntakeMigrationFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 4, 0, 0, TimeSpan.Zero);

    private static readonly DateTimeOffset CreatedAt = Now.AddMinutes(-10);

    private const string Tenant = "acme";

    private const string LeaseOwner = "worker-relay";

    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);

    private static readonly string[] QueueRequestProperties =
    [
        "AttemptId",
        "ContentHash",
        "DispatchKey",
        "MessageId",
        "NotBefore",
        "RecipientId",
        "RouteVersionId",
        "TenantId"
    ];

    private readonly IntakeMigrationFixture _fixture;

    public OutboxRelayTests(IntakeMigrationFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await _fixture.ResetAsync();
        await _fixture.ExecuteAsync(_fixture.ReadMigration("007_outbox_claim_fence.sql"));
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task RunOnce_Publishes_Ids_Only_And_Marks_Sent_After_Queue_Ack()
    {
        var seeded = await SeedAsync(Tenant, "billing", "transactional", Now.AddMinutes(-1), Now.AddMinutes(-2));
        var queue = new RecordingQueue();
        var relay = CreateRelay(queue);

        var result = await relay.RunOnceAsync(Now);

        Assert.True(result.Claimed);
        Assert.True(result.Published);
        Assert.True(result.Completed);
        Assert.NotNull(result.Claim);
        Assert.Equal(seeded.DispatchIds[1], result.Claim!.Dispatch.DispatchId);
        Assert.Equal(seeded.RecipientIds[1], result.Claim.Dispatch.RecipientId);
        Assert.Equal(1, result.Claim.Dispatch.Sequence);

        Assert.Single(queue.Requests);
        var request = queue.Requests[0];
        Assert.Equal(seeded.MessageId.ToString("N"), request.MessageId);
        Assert.Equal(seeded.RecipientIds[1].ToString("N"), request.RecipientId);
        Assert.Equal(Tenant, request.TenantId);
        Assert.Equal("route_local_v1", request.RouteVersionId);
        Assert.Equal(seeded.DispatchIds[1].ToString("N"), request.AttemptId);
        Assert.Equal(64, request.ContentHash.Length);
        Assert.All(request.ContentHash, character => Assert.True(Uri.IsHexDigit(character)));

        // The queue carries ids, a hash and a timestamp only: no body, recipient address or provider value.
        Assert.Equal(
            QueueRequestProperties,
            typeof(DispatchEnqueueRequest).GetProperties().Select(property => property.Name).OrderBy(name => name, StringComparer.Ordinal));
        Assert.Equal(2, await CountRowsAsync());

        Assert.Equal((int)OutboxState.Sent, await StateAsync(seeded.DispatchIds[1]));
        Assert.Equal((int)OutboxState.Pending, await StateAsync(seeded.DispatchIds[0]));

        // The second due dispatch is still claimed and published on the next pass.
        var second = await relay.RunOnceAsync(Now);
        Assert.True(second.Completed);
        Assert.Equal(seeded.DispatchIds[0], second.Claim!.Dispatch.DispatchId);
        Assert.Equal(2, queue.Requests.Count);
        Assert.Equal((int)OutboxState.Sent, await StateAsync(seeded.DispatchIds[0]));
        Assert.Equal((int)OutboxState.Sent, await StateAsync(seeded.DispatchIds[1]));
    }

    [Fact]
    public async Task RunOnce_Does_Not_Mark_Sent_When_Queue_Doesnot_Ack()
    {
        var seeded = await SeedAsync(Tenant, "billing", "transactional", Now.AddMinutes(-1));
        var queue = new RecordingQueue { FailEnqueue = true };
        var relay = CreateRelay(queue);

        var result = await relay.RunOnceAsync(Now);

        Assert.True(result.Claimed);
        Assert.False(result.Published);
        Assert.False(result.Completed);
        Assert.Empty(queue.Requests);
        Assert.Equal((int)OutboxState.InProgress, await StateAsync(seeded.DispatchIds[0]));
        Assert.Equal(1, await CountRowsAsync());
    }

    [Fact]
    public async Task Crash_After_Publish_Leaves_One_Logical_Dispatch_And_RePublish_Reuses_Its_Id()
    {
        var seeded = await SeedAsync(Tenant, "billing", "transactional", Now.AddMinutes(-1));
        var queue = new RecordingQueue();
        var relay = CreateRelay(queue);

        // Claim and publish, then simulate a process death before the completion write.
        var claimResult = await ClaimAsync(LeaseOwner);
        Assert.True(claimResult.IsClaimed);
        var published = await relay.PublishAsync(claimResult.Claim!);
        Assert.Equal(DispatchEnqueueStatus.Enqueued, published.Status);
        Assert.Single(queue.Requests);

        // The outbox row is still in progress: the crash did not create a second logical record.
        Assert.Equal(1, await CountRowsAsync());
        Assert.Equal((int)OutboxState.InProgress, await StateAsync(seeded.DispatchIds[0]));

        // Redelivery after the crash publishes the same logical dispatch with the same queue id.
        var redelivery = await relay.PublishAsync(claimResult.Claim!);
        Assert.Equal(DispatchEnqueueStatus.AlreadyEnqueued, redelivery.Status);
        Assert.Equal(published.DispatchId, redelivery.DispatchId);
        Assert.Single(queue.Requests);
        Assert.Equal(1, await CountRowsAsync());
        Assert.Equal((int)OutboxState.InProgress, await StateAsync(seeded.DispatchIds[0]));

        // A different worker still cannot claim the leased row, so no third notification appears.
        var other = await CreateRelay(new RecordingQueue()).RunOnceAsync(Now);
        Assert.False(other.Claimed);
        Assert.Single(queue.Requests);
        Assert.Equal(1, await CountRowsAsync());
    }

    [Fact]
    public async Task RunOnce_Does_Not_Claim_A_Dispatch_Held_By_Another_Worker()
    {
        await SeedAsync(Tenant, "billing", "transactional", Now.AddMinutes(-1));
        var claimed = await ClaimAsync("other-worker");
        Assert.True(claimed.IsClaimed);

        var queue = new RecordingQueue();
        var result = await CreateRelay(queue).RunOnceAsync(Now);

        Assert.False(result.Claimed);
        Assert.Empty(queue.Requests);
        Assert.Equal((int)OutboxState.InProgress, await StateAsync(claimed.Claim!.Dispatch.DispatchId));
    }

    [Fact]
    public async Task RunOnce_Queue_Ack_After_Lease_Expiry_Cannot_Mark_Sent()
    {
        var seeded = await SeedAsync(Tenant, "billing", "transactional", Now.AddMinutes(-1));
        var clock = new ManualClock();
        var queue = new RecordingQueue { BeforeAck = () => clock.Advance(Lease + TimeSpan.FromSeconds(1)) };
        var result = await CreateRelay(queue, clock).RunOnceAsync(Now);
        Assert.True(result.Claimed);
        Assert.True(result.Published);
        Assert.False(result.Completed);
        Assert.Equal((int)OutboxState.InProgress, await StateAsync(seeded.DispatchIds[0]));
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan duration) => _ticks += duration.Ticks;
    }

    [Fact]
    public async Task RunOnce_With_No_Due_Dispatch_Does_Not_Publish()
    {
        await SeedAsync(Tenant, "billing", "transactional", Now.AddMinutes(5));
        var queue = new RecordingQueue();

        var result = await CreateRelay(queue).RunOnceAsync(Now);

        Assert.False(result.Claimed);
        Assert.False(result.Published);
        Assert.False(result.Completed);
        Assert.Empty(queue.Requests);
        Assert.Equal((int)OutboxState.Pending, await StateAsync(await OnlyDispatchIdAsync()));
    }

    private OutboxRelay CreateRelay(RecordingQueue queue, TimeProvider? timeProvider = null) =>
        new(new StoreAdapter(() => _fixture.CreateContext()), queue, Tenant, LeaseOwner, Lease, "route_local_v1", timeProvider);

    private async Task<RelayClaimResult> ClaimAsync(string leaseOwner)
    {
        await using var context = _fixture.CreateContext();
        var result = await new OutboxStore(context).ClaimAsync(Tenant, leaseOwner, Lease, Now);

        if (!result.IsClaimed || result.Claim is null)
        {
            return new RelayClaimResult(RelayClaimStatus.NotAvailable, null, result.Reason);
        }

        var claim = result.Claim;
        return new RelayClaimResult(
            RelayClaimStatus.Claimed,
            new RelayClaim(
                new OutboxDispatch(
                    claim.DispatchId,
                    claim.MessageId,
                    claim.RecipientId,
                    claim.Sequence,
                    claim.ClaimedAt),
                claim.LeaseOwner,
                claim.LeaseId,
                claim.LeaseExpiresAt),
            null);
    }

    private async Task<int> CountRowsAsync() => await _fixture.ScalarAsync<int>("SELECT count(*)::int FROM mailer_outbox");

    private async Task<int> StateAsync(Guid dispatchId) =>
        await _fixture.ScalarAsync<int>($"SELECT state FROM mailer_outbox WHERE id = '{dispatchId}'");

    private async Task<Guid> OnlyDispatchIdAsync() =>
        await _fixture.ScalarAsync<Guid>("SELECT id FROM mailer_outbox");

    private async Task<SeededDispatch> SeedAsync(
        string tenant,
        string app,
        string stream,
        params DateTimeOffset[] availableAt)
    {
        var scope = Scope.Create(TenantId.Create(tenant), AppId.Create(app), StreamId.Create(stream));
        var sender = SenderIdentity.Create(scope, SenderVerificationStatus.Verified, "dkim");
        var recipients = availableAt
            .Select((_, index) => Recipient.Create($"user{index}@invalid.test", index, CreatedAt))
            .ToArray();

        var message = Message.Create(
            scope,
            sender,
            "welcome",
            1,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["template"] = "welcome" },
            recipients,
            CreatedAt.AddDays(1),
            CreatedAt);

        var dispatchIds = recipients.Select(_ => Guid.NewGuid()).ToArray();
        var rows = new List<object> { MessageMapping.CreateRow(message) };

        for (var index = 0; index < recipients.Length; index++)
        {
            rows.Add(MessageMapping.CreateRow(OutboxItem.Create(
                dispatchIds[index],
                message.Id,
                recipients[index].Id,
                index,
                availableAt[index],
                CreatedAt)));
        }

        await _fixture.SaveAsync(rows.ToArray());

        return new SeededDispatch(message.Id, dispatchIds, recipients.Select(recipient => recipient.Id).ToArray());
    }

    private sealed record SeededDispatch(
        Guid MessageId,
        IReadOnlyList<Guid> DispatchIds,
        IReadOnlyList<Guid> RecipientIds);

    /// <summary>
    /// In-memory at-least-once queue: records id-only requests, deduplicates by the derived
    /// dispatch key and returns the original id on a repeat. It never claims or completes.
    /// </summary>
    private sealed class RecordingQueue : IDispatchQueue
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, string> _idsByKey = new(StringComparer.Ordinal);
        private readonly List<DispatchEnqueueRequest> _requests = [];

        public List<DispatchEnqueueRequest> Requests
        {
            get
            {
                lock (_gate)
                {
                    return _requests.ToList();
                }
            }
        }

        public bool FailEnqueue { get; init; }
        public Action? BeforeAck { get; init; }

        public Task<DispatchEnqueueResult> EnqueueAsync(
            DispatchEnqueueRequest request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (FailEnqueue)
            {
                return Task.FromResult(new DispatchEnqueueResult
                {
                    Status = DispatchEnqueueStatus.QueueUnavailable,
                    DispatchId = string.Empty,
                    Reason = "The queue is unavailable; the dispatch was not enqueued."
                });
            }

            lock (_gate)
            {
                if (_idsByKey.TryGetValue(request.DispatchKey, out var existingId))
                {
                    return Task.FromResult(new DispatchEnqueueResult
                    {
                        Status = DispatchEnqueueStatus.AlreadyEnqueued,
                        DispatchId = existingId,
                        Reason = "The dispatch key is already enqueued; the original id is returned unchanged."
                    });
                }

                var dispatchId = Guid.NewGuid().ToString("N");
                _idsByKey[request.DispatchKey] = dispatchId;
                _requests.Add(request);
                BeforeAck?.Invoke();

                return Task.FromResult(new DispatchEnqueueResult
                {
                    Status = DispatchEnqueueStatus.Enqueued,
                    DispatchId = dispatchId
                });
            }
        }

        public Task<DispatchClaimResult> ClaimAsync(
            string tenantId,
            string leaseOwner,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken) =>
            Task.FromResult(new DispatchClaimResult
            {
                Status = DispatchClaimStatus.LeaseUnavailable,
                Reason = "The relay does not claim from the queue; it publishes from the outbox."
            });

        public Task<DispatchCompletionResult> CompleteAsync(
            DispatchCompletionRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new DispatchCompletionResult
            {
                Status = DispatchCompletionStatus.Rejected,
                DispatchId = request.DispatchId,
                Reason = "The relay does not complete queue leases; the outbox completion is separate."
            });
    }

    /// <summary>
    /// Adapts the real PostgreSQL <see cref="OutboxStore"/> to the worker-side relay port, so the
    /// relay is exercised against the durable claim/complete implementation without the worker
    /// referencing the persistence assembly.
    /// </summary>
    private sealed class StoreAdapter : IOutboxDispatchStore
    {
        private readonly Func<MailerDbContext> _factory;

        public StoreAdapter(Func<MailerDbContext> factory) => _factory = factory;

        public async Task<RelayClaimResult> ClaimAsync(
            string tenantId,
            string leaseOwner,
            TimeSpan leaseDuration,
            DateTimeOffset now,
            CancellationToken cancellationToken = default)
        {
            await using var context = _factory();
            var result = await new OutboxStore(context)
                .ClaimAsync(tenantId, leaseOwner, leaseDuration, now, cancellationToken)
                .ConfigureAwait(false);

            if (!result.IsClaimed || result.Claim is null)
            {
                return new RelayClaimResult(RelayClaimStatus.NotAvailable, null, result.Reason);
            }

            var claim = result.Claim;
            return new RelayClaimResult(
                RelayClaimStatus.Claimed,
                new RelayClaim(
                    new OutboxDispatch(
                        claim.DispatchId,
                        claim.MessageId,
                        claim.RecipientId,
                        claim.Sequence,
                        claim.ClaimedAt),
                    claim.LeaseOwner,
                    claim.LeaseId,
                    claim.LeaseExpiresAt),
                null);
        }

        public async Task<RelayCompletionResult> CompleteSentAsync(
            Guid dispatchId,
            Guid leaseId,
            DateTimeOffset now,
            CancellationToken cancellationToken = default)
        {
            await using var context = _factory();
            var result = await new OutboxStore(context)
                .CompleteAsync(
                    new OutboxCompletionRequest
                    {
                        DispatchId = dispatchId,
                        LeaseId = leaseId,
                        Outcome = OutboxOutcome.Sent
                    },
                    now,
                    cancellationToken).ConfigureAwait(false);

            var status = result.Status switch
            {
                Mailer.Persistence.PostgreSql.OutboxCompletionStatus.Recorded => RelayCompletionStatus.Recorded,
                Mailer.Persistence.PostgreSql.OutboxCompletionStatus.AlreadyRecorded => RelayCompletionStatus.AlreadyRecorded,
                Mailer.Persistence.PostgreSql.OutboxCompletionStatus.LeaseLost => RelayCompletionStatus.LeaseLost,
                _ => RelayCompletionStatus.Rejected
            };

            return new RelayCompletionResult(status, result.DispatchId, result.Reason);
        }
    }
}