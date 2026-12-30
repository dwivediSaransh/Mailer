using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Routing;
using Mailer.Domain.Messages;
using Mailer.Domain.Routing;
using Mailer.Domain.Tenancy;
using Mailer.Infrastructure;
using Mailer.Persistence.PostgreSql;
using Mailer.Ports;
using Mailer.Transport.Fake;
using Mailer.Worker;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

using AppDispatch = Mailer.Application.Dispatch;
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
            await TerminateFixtureBackendAsync(interrupted);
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
    public async Task Disconnect_After_Commit_Replays_The_Original_Without_Duplicate_Intake()
    {
        const string key = "committed-before-disconnect";
        var original = CreateMessage("committed@example.invalid");
        await using (var interrupted = fixture.CreateContext())
        {
            await interrupted.Database.OpenConnectionAsync();
            Assert.True((await SubmitAsync(interrupted, original, key)).IsNew);

            // The database committed. Model a caller that lost the response and must reconnect.
            await TerminateFixtureBackendAsync(interrupted);
            await using var probe = interrupted.Database.GetDbConnection().CreateCommand();
            probe.CommandText = "SELECT 1";
            await Assert.ThrowsAnyAsync<NpgsqlException>(() => probe.ExecuteScalarAsync());
        }

        await using var reconnected = fixture.CreateContext();
        var replay = await SubmitAsync(reconnected, original, key);
        Assert.True(replay.IsDuplicate);
        Assert.Equal(original.Id, replay.MessageId);
        var conflict = await SubmitAsync(reconnected, CreateMessage("changed@example.invalid"), key);
        Assert.True(conflict.IsConflict);
        Assert.Equal(original.Id, conflict.MessageId);
        await AssertDurableIntakeAsync(1);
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

    private async Task TerminateFixtureBackendAsync(MailerDbContext context)
    {
        int pid = ((NpgsqlConnection)context.Database.GetDbConnection()).ProcessID;
        var terminated = await fixture.ScalarAsync<bool>(
            $"SELECT pg_terminate_backend(pid, 5000) FROM pg_stat_activity WHERE pid = {pid} AND datname = current_database()");
        Assert.True(terminated);
    }

    private async Task AssertDurableIntakeAsync(int expected)
    {
        await using var context = fixture.CreateContext();
        Assert.Equal(expected, await context.Messages.CountAsync());
        Assert.Equal(expected, await context.Recipients.CountAsync());
        Assert.Equal(expected, await context.IdempotencyKeys.CountAsync());
        Assert.Equal(expected, await context.Outbox.CountAsync());
    }

    [Fact]
    public async Task Proven_Throttle_Does_Not_Authorize_A_Second_Submission()
    {
        await PrepareDispatchAsync();
        var snapshot = CreateAttempt("throttle@throttled.invalid");
        var transport = new FakeEmailTransport(snapshot.Route.InstanceId, clock: () => Now);
        var clock = new DispatchClock(Now);
        var work = new DispatchWorkItem(snapshot.AttemptId, "throttle-worker", Lease);
        await using var context = fixture.CreateContext();
        var worker = CreateDispatchWorker(context, snapshot, transport, clock);

        var outcome = await worker.RunOnceAsync(work);

        Assert.Equal(DispatchWorkerStatus.DoNotRetry, outcome.Status);
        Assert.Equal(AppDispatch.AttemptTransitionKind.DoNotRetry, outcome.Transition);
        Assert.Equal(1, outcome.TransportCalls);
        Assert.False(outcome.ReauthorizationAllowed);
        Assert.Null(outcome.Retry);
        var capture = Assert.Single(transport.Captures);
        Assert.Equal(SubmissionOutcome.NotAcceptedTransient, capture.Result.Outcome);
        Assert.Equal(FakeFeedback.DeterministicDelay, capture.RetryAfter);
        Assert.Equal(snapshot.AttemptId.ToString("N"), capture.Request.AttemptId);
        var lease = Assert.IsType<AttemptLease>(await new AttemptLeaseStore(context).GetLeaseAsync(snapshot.AttemptId));
        Assert.False(lease.IsTerminal);

        clock.UtcNow = Now + FakeFeedback.DeterministicDelay + TimeSpan.FromSeconds(1);
        var repeat = await worker.RunOnceAsync(work);
        Assert.Equal(DispatchWorkerStatus.NotLeased, repeat.Status);
        Assert.Equal(0, repeat.TransportCalls);
        Assert.Single(transport.ReceivedRequests);
    }

    [Fact]
    public async Task Network_Loss_After_Handoff_Persists_Unknown_And_Fences_Another_Worker()
    {
        await PrepareDispatchAsync();
        var snapshot = CreateAttempt("network-loss@example.invalid");
        var transport = new FakeEmailTransport(snapshot.Route.InstanceId, clock: () => Now);
        var lostResponse = new LoseTransportResponse(transport);
        var clock = new DispatchClock(Now);
        var work = new DispatchWorkItem(snapshot.AttemptId, "network-worker", Lease);
        DispatchWorkerResult first;
        await using (var context = fixture.CreateContext())
        {
            first = await CreateDispatchWorker(context, snapshot, lostResponse, clock).RunOnceAsync(work);
        }

        Assert.Equal(SubmissionOutcome.AcceptedByTransport, Assert.Single(transport.Captures).Result.Outcome);
        Assert.Equal(DispatchWorkerStatus.Unknown, first.Status);
        Assert.Equal(AppDispatch.AttemptTransitionKind.PersistUnknown, first.Transition);
        Assert.Equal(1, first.TransportCalls);
        Assert.False(first.ReauthorizationAllowed);
        Assert.Null(first.Retry);

        await using var restartedContext = fixture.CreateContext();
        var outcomes = new AttemptOutcomeStore(restartedContext);
        var persisted = Assert.IsType<Store.PersistedAttemptEvidence>(await outcomes.GetOutcomeAsync(snapshot.AttemptId));
        Assert.Equal(Store.PersistedAttemptOutcome.Unknown, persisted.Outcome);
        Assert.Equal(first.Fence, persisted.Fence);
        Assert.Equal(work.LeaseOwner, persisted.LeaseOwner);

        clock.UtcNow = persisted.LeaseExpiresAt.AddSeconds(1);
        var replacement = await CreateDispatchWorker(restartedContext, snapshot, lostResponse, clock)
            .RunOnceAsync(work with { LeaseOwner = "replacement-worker" });
        Assert.Equal(DispatchWorkerStatus.NotLeased, replacement.Status);
        Assert.Equal(0, replacement.TransportCalls);
        Assert.Single(transport.ReceivedRequests);
        Assert.Equal(persisted, await outcomes.GetOutcomeAsync(snapshot.AttemptId));
    }

    private async Task PrepareDispatchAsync()
    {
        if (await fixture.ScalarAsync<bool>("SELECT to_regclass('mailer_attempt_leases') IS NULL"))
        {
            await fixture.ExecuteAsync(fixture.ReadMigration("005_attempt_lease.sql"));
            await fixture.ExecuteAsync(fixture.ReadMigration("008_suppression.sql"));
        }
    }

    private static AttemptSnapshot CreateAttempt(string address)
    {
        var sender = SenderIdentity.Create(IntakeScope, SenderVerificationStatus.Verified, "dkim");
        var route = RouteVersion.Create(RouteVersionId.Create("route-provider-faults"), IntakeScope, sender,
            "fake", "fixture-transport", "fixture-secret-ref", "fixture-options-ref", RouteLimits.Create(10, 1024),
            RouteVerificationState.Verified, true);
        return new AttemptSnapshot(Guid.NewGuid(), "acme", "fixture-message", "fixture-sender", "fixture-recipient",
            address, "fixture-content", new string('a', 64), "Subject: Fixture\r\n\r\nLocal test"u8.ToArray(),
            Now.AddHours(1), route, IntakeScope, AttemptNumber: 1, RetryExpiresAt: Now.AddHours(1));
    }

    private static DispatchWorker CreateDispatchWorker(
        MailerDbContext context, AttemptSnapshot snapshot, IEmailTransport transport, TimeProvider clock)
    {
        var ports = new DispatchTestPorts(context, snapshot);
        return new DispatchWorker(ports, ports, ports, transport, ports,
            new RoutePauseService(clock), new RouteHealthService(clock), clock);
    }

    private static Message CreateMessage(string address) =>
        Message.Create(IntakeScope, SenderIdentity.Create(IntakeScope, SenderVerificationStatus.Verified, "dkim"),
            "fault-recovery", 1, new Dictionary<string, string>(), [Recipient.Create(address, 0, Now)],
            Now.AddHours(1), Now);

    private static Task<IntakeStoreResult> SubmitAsync(MailerDbContext context, Message message, string key) =>
        new IntakeStore(context).SubmitAsync(message, key, Now.AddDays(1), Now);

    private sealed class DispatchClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private sealed class LoseTransportResponse(FakeEmailTransport transport) : IEmailTransport
    {
        public async Task<SubmissionResult> SubmitAsync(TransportSubmission request, CancellationToken cancellationToken)
        {
            await transport.SubmitAsync(request, cancellationToken);
            throw new HttpRequestException("Injected loss of the fixture transport response.");
        }
    }

    private sealed class DispatchTestPorts(MailerDbContext context, AttemptSnapshot snapshot)
        : IAttemptLeaseStore, IAttemptSnapshotStore, AppDispatch.IDispatchAdmissionStore, AppDispatch.IAttemptOutcomeStore
    {
        private readonly AttemptLeaseStore _leases = new(context);
        private readonly DispatchAdmissionStore _admission = new(context);
        private readonly AttemptOutcomeStore _outcomes = new(context);

        public Task<AttemptSnapshot?> LoadAsync(Guid attemptId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(attemptId == snapshot.AttemptId ? snapshot : null);
        }

        public async Task<AttemptLeaseSnapshot?> ReadAsync(Guid attemptId, CancellationToken cancellationToken = default) =>
            ToSnapshot(await _leases.GetLeaseAsync(attemptId, cancellationToken));

        public async Task<AttemptLeaseClaimResult> ClaimAsync(Guid attemptId, string leaseOwner, TimeSpan leaseDuration,
            DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            var result = await _leases.ClaimAsync(attemptId, leaseOwner, leaseDuration, now, cancellationToken);
            return new AttemptLeaseClaimResult(result.IsClaimed, ToSnapshot(result.Lease), result.Reason);
        }

        public Task<AttemptLeaseWriteResult> CompleteAsync(Guid attemptId, AttemptRecoveryOutcome outcome, long fence,
            DateTimeOffset now, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("The dispatch pass records handoff outcomes through the outcome port.");

        public async Task<AppDispatch.AdmissionSnapshot> ReadSnapshotAsync(
            AppDispatch.AdmissionRequest request, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            var persisted = await _admission.ReadSnapshotAsync(request.AttemptId, request.LeaseOwner, request.Fence,
                request.Scope, request.Recipient, now, cancellationToken);
            return new AppDispatch.AdmissionSnapshot(persisted.LeaseExists, persisted.LeaseOwner, persisted.Fence,
                persisted.LeaseExpiresAt, persisted.IsTerminal, persisted.SuppressionMatches);
        }

        public async Task<AppDispatch.AttemptOutcomeWriteResult> RecordOutcomeAsync(
            AppDispatch.AttemptOutcomeWriteRequest request, CancellationToken cancellationToken = default)
        {
            var kind = request.Outcome == AppDispatch.PersistedAttemptOutcome.Unknown
                ? Store.PersistedAttemptOutcome.Unknown : Store.PersistedAttemptOutcome.AcceptedByTransport;
            var result = await _outcomes.RecordOutcomeAsync(new Store.AttemptOutcomeWriteRequest(
                request.AttemptId, request.Fence, request.LeaseOwner, request.ObservedAt, kind, request.Result), cancellationToken);
            var status = result.Status switch
            {
                Store.AttemptOutcomeWriteStatus.Recorded => AppDispatch.AttemptOutcomeWriteStatus.Recorded,
                Store.AttemptOutcomeWriteStatus.AlreadyRecorded => AppDispatch.AttemptOutcomeWriteStatus.AlreadyRecorded,
                Store.AttemptOutcomeWriteStatus.LeaseLost => AppDispatch.AttemptOutcomeWriteStatus.LeaseLost,
                _ => AppDispatch.AttemptOutcomeWriteStatus.Rejected
            };
            AppDispatch.PersistedAttemptEvidence? evidence = null;
            if (result.Evidence is { } persisted)
            {
                var outcome = persisted.Outcome == Store.PersistedAttemptOutcome.Unknown
                    ? AppDispatch.PersistedAttemptOutcome.Unknown : AppDispatch.PersistedAttemptOutcome.AcceptedByTransport;
                evidence = new AppDispatch.PersistedAttemptEvidence(persisted.AttemptId, outcome, persisted.Fence,
                    persisted.LeaseOwner, persisted.ClaimedAt, persisted.LeaseExpiresAt, persisted.CompletedAt);
            }
            return new AppDispatch.AttemptOutcomeWriteResult(status, result.AttemptId, result.Reason, evidence);
        }

        private static AttemptLeaseSnapshot? ToSnapshot(AttemptLease? lease) => lease is null ? null :
            new AttemptLeaseSnapshot(lease.AttemptId, lease.LeaseOwner, lease.Fence, lease.LeaseExpiresAt, lease.IsTerminal);
    }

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
