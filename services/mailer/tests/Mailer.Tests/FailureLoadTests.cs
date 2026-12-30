using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Domain.Messages;
using Mailer.Domain.Tenancy;
using Mailer.Infrastructure;
using Mailer.Persistence.PostgreSql;
using Mailer.Ports;
using Mailer.Worker;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

using Relay = Mailer.Worker;
using Store = Mailer.Persistence.PostgreSql;

namespace Mailer.Tests;

public sealed class FailureLoadTests(IntakeMigrationFixture fixture) : IClassFixture<IntakeMigrationFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);
    private static readonly Scope IntakeScope = Scope.Create(
        TenantId.Create("acme"), AppId.Create("billing"), StreamId.Create("transactional"));

    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Disconnect_Before_Commit_Preserves_Acknowledged_Intake_And_Allows_Same_Key_Retry()
    {
        var accepted = CreateMessage("accepted@example.invalid");
        await using (var context = fixture.CreateContext())
        {
            Assert.True((await SubmitAsync(context, accepted, "accepted-before-disconnect")).IsNew);
        }

        var pending = CreateMessage("interrupted@example.invalid");
        await using (var interrupted = fixture.CreateContext())
        {
            await using var transaction = await interrupted.Database.BeginTransactionAsync();
            var staged = await SubmitAsync(interrupted, pending, "retry-after-disconnect");
            Assert.True(staged.IsNew);

            // A separate session sees only the committed intake while the second is in flight.
            await AssertDurableIntakeAsync(1);
            int pid = ((NpgsqlConnection)interrupted.Database.GetDbConnection()).ProcessID;
            var terminated = await fixture.ScalarAsync<bool>(
                $"SELECT pg_terminate_backend(pid, 5000) FROM pg_stat_activity WHERE pid = {pid} AND datname = current_database()");
            Assert.True(terminated);
            await Assert.ThrowsAnyAsync<NpgsqlException>(() => transaction.CommitAsync());
        }

        await AssertDurableIntakeAsync(1);
        await using var reconnected = fixture.CreateContext();
        var original = await SubmitAsync(reconnected, accepted, "accepted-before-disconnect");
        Assert.True(original.IsDuplicate);
        Assert.Equal(accepted.Id, original.MessageId);
        var retried = await SubmitAsync(reconnected, pending, "retry-after-disconnect");
        Assert.True(retried.IsNew);
        Assert.Equal(pending.Id, retried.MessageId);
        await AssertDurableIntakeAsync(2);
    }

    [Fact]
    public async Task Lost_Queue_Acknowledgment_Reconciles_The_Same_Dispatch_Within_Its_Lease()
    {
        await fixture.ExecuteAsync(fixture.ReadMigration("007_outbox_claim_fence.sql"));
        var message = CreateMessage("dispatch@example.invalid");
        await using var context = fixture.CreateContext();
        Assert.True((await SubmitAsync(context, message, "lost-queue-ack")).IsNew);

        var queue = new LoseFirstAcknowledgmentQueue(new LocalDispatchQueue(() => Now.AddMinutes(1)));
        var store = new RelayStore(new OutboxStore(context));
        var relay = new OutboxRelay(store, queue, "acme", "fault-recovery-worker", Lease, "route-fixture-v1");
        var firstPass = await relay.RunOnceAsync(Now.AddSeconds(1));
        var original = Assert.IsType<Relay.OutboxClaim>(firstPass.Claim);
        Assert.False(firstPass.Published);
        Assert.False(firstPass.Completed);
        Assert.Equal(DispatchEnqueueStatus.Enqueued, Assert.Single(queue.AcceptedPublishes).Status);
        Assert.Equal(1, queue.DispatchCount);
        Assert.Equal((int)OutboxState.InProgress, await fixture.ScalarAsync<int>("SELECT state FROM mailer_outbox"));
        Assert.False((await relay.RunOnceAsync(Now.AddSeconds(2))).Claimed);

        var recoveredAt = Now.AddSeconds(3);
        var fenced = await store.CompleteSentAsync(original.Dispatch.DispatchId, Guid.NewGuid(), recoveredAt);
        Assert.Equal(Relay.OutboxCompletionStatus.LeaseLost, fenced.Status);

        // Reconcile using the known idempotent queue and the original, still-valid lease.
        var recovered = await relay.PublishAsync(original);
        Assert.Equal(DispatchEnqueueStatus.AlreadyEnqueued, recovered.Status);
        Assert.Equal(queue.AcceptedPublishes[0].DispatchId, recovered.DispatchId);
        Assert.Equal(1, queue.DispatchCount);
        var completed = await store.CompleteSentAsync(original.Dispatch.DispatchId, original.LeaseId, recoveredAt);
        Assert.Equal(Relay.OutboxCompletionStatus.Recorded, completed.Status);
        var duplicate = await store.CompleteSentAsync(original.Dispatch.DispatchId, original.LeaseId, recoveredAt);
        Assert.Equal(Relay.OutboxCompletionStatus.AlreadyRecorded, duplicate.Status);
        Assert.Equal((int)OutboxState.Sent, await fixture.ScalarAsync<int>("SELECT state FROM mailer_outbox"));
        Assert.False((await relay.RunOnceAsync(original.LeaseExpiresAt.AddSeconds(1))).Claimed);
        Assert.Equal(2, queue.AcceptedPublishes.Count);
        await AssertDurableIntakeAsync(1);
    }

    private async Task AssertDurableIntakeAsync(int expected)
    {
        await using var context = fixture.CreateContext();
        Assert.Equal(expected, await context.Messages.CountAsync());
        Assert.Equal(expected, await context.Recipients.CountAsync());
        Assert.Equal(expected, await context.IdempotencyKeys.CountAsync());
        Assert.Equal(expected, await context.Outbox.CountAsync());
    }

    private static Message CreateMessage(string address) =>
        Message.Create(IntakeScope, SenderIdentity.Create(IntakeScope, SenderVerificationStatus.Verified, "dkim"),
            "fault-recovery", 1, new Dictionary<string, string>(), [Recipient.Create(address, 0, Now)],
            Now.AddHours(1), Now);

    private static Task<IntakeStoreResult> SubmitAsync(MailerDbContext context, Message message, string key) =>
        new IntakeStore(context).SubmitAsync(message, key, Now.AddDays(1), Now);

    private sealed class LoseFirstAcknowledgmentQueue(LocalDispatchQueue queue) : IDispatchQueue
    {
        public int DispatchCount => queue.DispatchCount;
        public List<DispatchEnqueueResult> AcceptedPublishes { get; } = [];

        public async Task<DispatchEnqueueResult> EnqueueAsync(DispatchEnqueueRequest request, CancellationToken cancellationToken)
        {
            var result = await queue.EnqueueAsync(request, cancellationToken);
            AcceptedPublishes.Add(result);
            return AcceptedPublishes.Count == 1
                ? new DispatchEnqueueResult { Status = DispatchEnqueueStatus.QueueUnavailable, DispatchId = "" }
                : result;
        }

        public Task<DispatchClaimResult> ClaimAsync(
            string tenantId, string owner, TimeSpan leaseDuration, CancellationToken cancellationToken) =>
            queue.ClaimAsync(tenantId, owner, leaseDuration, cancellationToken);

        public Task<DispatchCompletionResult> CompleteAsync(DispatchCompletionRequest request, CancellationToken cancellationToken) =>
            queue.CompleteAsync(request, cancellationToken);
    }

    private sealed class RelayStore(OutboxStore store) : IOutboxDispatchStore
    {
        public async Task<Relay.OutboxClaimResult> ClaimAsync(
            string tenantId, string owner, TimeSpan leaseDuration, DateTimeOffset now,
            CancellationToken cancellationToken = default)
        {
            var result = await store.ClaimAsync(tenantId, owner, leaseDuration, now, cancellationToken);
            if (result.Claim is not { } claim)
                return new Relay.OutboxClaimResult(Relay.OutboxClaimStatus.NotAvailable, null, result.Reason);

            var dispatch = new OutboxDispatch(claim.DispatchId, claim.MessageId, claim.RecipientId, claim.Sequence, claim.ClaimedAt);
            return new Relay.OutboxClaimResult(Relay.OutboxClaimStatus.Claimed,
                new Relay.OutboxClaim(dispatch, claim.LeaseOwner, claim.LeaseId, claim.LeaseExpiresAt), null);
        }

        public async Task<Relay.OutboxCompletionResult> CompleteSentAsync(
            Guid dispatchId, Guid leaseId, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            var result = await store.CompleteAsync(new OutboxCompletionRequest
            {
                DispatchId = dispatchId,
                LeaseId = leaseId,
                Outcome = OutboxOutcome.Sent
            }, now, cancellationToken);
            var status = result.Status switch
            {
                Store.OutboxCompletionStatus.Recorded => Relay.OutboxCompletionStatus.Recorded,
                Store.OutboxCompletionStatus.AlreadyRecorded => Relay.OutboxCompletionStatus.AlreadyRecorded,
                Store.OutboxCompletionStatus.LeaseLost => Relay.OutboxCompletionStatus.LeaseLost,
                _ => Relay.OutboxCompletionStatus.Rejected
            };
            return new Relay.OutboxCompletionResult(status, result.DispatchId, result.Reason);
        }
    }
}
