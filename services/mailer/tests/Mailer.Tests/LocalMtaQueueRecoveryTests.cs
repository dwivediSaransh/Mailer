using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Domain.Messages;
using Mailer.Domain.Tenancy;
using Mailer.Infrastructure;
using Mailer.Persistence.PostgreSql;
using Mailer.Ports;
using Mailer.Tests.Fixtures;
using Mailer.Transport.Fake;
using Mailer.Worker;
using Npgsql;
using Xunit;

using Persist = Mailer.Persistence.PostgreSql;
using WorkerOutboxClaim = Mailer.Worker.OutboxClaim;
using WorkerOutboxClaimResult = Mailer.Worker.OutboxClaimResult;
using WorkerOutboxClaimStatus = Mailer.Worker.OutboxClaimStatus;
using WorkerOutboxCompletionResult = Mailer.Worker.OutboxCompletionResult;
using WorkerOutboxCompletionStatus = Mailer.Worker.OutboxCompletionStatus;

namespace Mailer.Tests;

/// <summary>
/// Focused tests for MLR-0319: exercises durable intake/outbox queue recovery across
/// defined handoff interruption points and fresh service instance resumption using the
/// isolated PostgreSQL intake/outbox fixture, <see cref="LocalDispatchQueue"/>,
/// <see cref="AttemptLeaseStore"/>, <see cref="AttemptOutcomeStore"/>,
/// <see cref="AttemptLeaseRecovery"/>, and <see cref="FakeEmailTransport"/>.
/// Synthetic data and fake in-memory transport only; no live mail or external MTA.
/// </summary>
public sealed class LocalMtaQueueRecoveryTests : IClassFixture<IntakeMigrationFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset BaseTime = DateTimeOffset.UtcNow;
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(30);

    private const string Tenant = "acme";
    private const string App = "billing";
    private const string Stream = "transactional";
    private const string RouteVersionId = "route-local-mta-v1";
    private const string ContentHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private readonly IntakeMigrationFixture _fixture;

    public LocalMtaQueueRecoveryTests(IntakeMigrationFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await _fixture.ResetAsync();

        if (!await TableExistsAsync("mailer_attempt_leases"))
        {
            await _fixture.ExecuteAsync(_fixture.ReadMigration("005_attempt_lease.sql"));
        }

        await _fixture.ExecuteAsync(_fixture.ReadMigration("007_outbox_claim_fence.sql"));
        await _fixture.ExecuteAsync("TRUNCATE TABLE mailer_attempt_leases;");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Accepted_Work_Interrupted_After_Intake_Resumes_On_Fresh_Instance_Without_Loss()
    {
        var address = $"ada@{FakeTransportFixture.AcceptedHost}";
        var seeded = await SeedAcceptedMessageAsync(address, BaseTime.AddMinutes(-1));
        var queue = new LocalDispatchQueue(() => BaseTime);
        var transport = new FakeEmailTransport("fake-instance-1", clock: () => BaseTime);

        // Instance 1 accepted the message into durable intake/outbox and stopped before relay/dispatch.
        Assert.Equal((int)OutboxState.Pending, await OutboxStateAsync(seeded.DispatchId));

        // Fresh instance 2 resumes against the same durable store and completes the handoff.
        await using (var context = _fixture.CreateContext())
        {
            var outbox = new OutboxStore(context);
            var leases = new AttemptLeaseStore(context);
            var outcomes = new AttemptOutcomeStore(context);
            var relay = new OutboxRelay(
                new RelayStoreAdapter(() => _fixture.CreateContext()),
                queue,
                Tenant,
                "worker-instance-2",
                LeaseDuration,
                RouteVersionId);

            OutboxRelayResult relayResult = await relay.RunOnceAsync(BaseTime);
            Assert.True(relayResult.Claimed);
            Assert.True(relayResult.Published);
            Assert.True(relayResult.Completed);
            Assert.Equal(seeded.DispatchId, relayResult.Claim!.Dispatch.DispatchId);

            DispatchClaimResult queueClaim = await queue.ClaimAsync(Tenant, "worker-instance-2", LeaseDuration, CancellationToken.None);
            Assert.Equal(DispatchClaimStatus.Claimed, queueClaim.Status);

            AttemptLeaseResult lease = await leases.ClaimAsync(seeded.DispatchId, "worker-instance-2", LeaseDuration, BaseTime);
            Assert.Equal(AttemptLeaseStatus.Claimed, lease.Status);

            SubmissionResult submission = await transport.SubmitAsync(
                CreateSubmission(seeded, address),
                CancellationToken.None);
            Assert.Equal(SubmissionOutcome.AcceptedByTransport, submission.Outcome);
            Assert.False(string.IsNullOrWhiteSpace(submission.TransportReceiptId));

            var outcomeWrite = await outcomes.RecordOutcomeAsync(new Persist.AttemptOutcomeWriteRequest(
                seeded.DispatchId,
                lease.Lease!.Fence,
                "worker-instance-2",
                BaseTime.AddSeconds(1),
                Persist.PersistedAttemptOutcome.AcceptedByTransport,
                submission));
            Assert.Equal(Persist.AttemptOutcomeWriteStatus.Recorded, outcomeWrite.Status);

            DispatchCompletionResult queueComplete = await queue.CompleteAsync(
                new DispatchCompletionRequest
                {
                    DispatchId = queueClaim.Lease!.DispatchId,
                    LeaseId = queueClaim.Lease.LeaseId,
                    FencingToken = queueClaim.Lease.FencingToken,
                    Outcome = SubmissionOutcome.AcceptedByTransport,
                    TransportReceiptId = submission.TransportReceiptId
                },
                CancellationToken.None);
            Assert.Equal(DispatchCompletionStatus.Recorded, queueComplete.Status);
        }

        Assert.Equal((int)OutboxState.Sent, await OutboxStateAsync(seeded.DispatchId));
        Assert.Single(transport.ReceivedRequests);

        // A third fresh instance cannot re-claim the outbox or attempt lease.
        await using var instance3Context = _fixture.CreateContext();
        Persist.OutboxClaimResult reClaim = await new OutboxStore(instance3Context)
            .ClaimAsync(Tenant, "worker-instance-3", LeaseDuration, BaseTime.AddMinutes(5));
        Assert.False(reClaim.IsClaimed);

        AttemptLeaseResult reLease = await new AttemptLeaseStore(instance3Context)
            .ClaimAsync(seeded.DispatchId, "worker-instance-3", LeaseDuration, BaseTime.AddMinutes(5));
        Assert.NotEqual(AttemptLeaseStatus.Claimed, reLease.Status);
        Assert.Single(transport.ReceivedRequests);
    }

    [Fact]
    public async Task Interrupted_After_Outbox_Claim_And_Queue_Publish_Resumes_Without_Duplicate_Dispatch()
    {
        var address = $"bob@{FakeTransportFixture.AcceptedHost}";
        var seeded = await SeedAcceptedMessageAsync(address, BaseTime.AddMinutes(-1));
        var queueNow = BaseTime;
        var queue = new LocalDispatchQueue(() => queueNow);
        var transport = new FakeEmailTransport("fake-instance-1", clock: () => queueNow);

        // Instance 1 claims the outbox row and publishes to the queue, then stops before CompleteSentAsync.
        Persist.OutboxClaim claim1Snapshot;
        await using (var context1 = _fixture.CreateContext())
        {
            var outbox1 = new OutboxStore(context1);
            Persist.OutboxClaimResult claim1 = await outbox1.ClaimAsync(Tenant, "worker-instance-1", LeaseDuration, BaseTime);
            Assert.True(claim1.IsClaimed);
            claim1Snapshot = claim1.Claim!;

            var relay1 = new OutboxRelay(
                new RelayStoreAdapter(() => _fixture.CreateContext()),
                queue,
                Tenant,
                "worker-instance-1",
                LeaseDuration,
                RouteVersionId);

            DispatchEnqueueResult publish1 = await relay1.PublishAsync(ToWorkerClaim(claim1Snapshot));
            Assert.Equal(DispatchEnqueueStatus.Enqueued, publish1.Status);
            Assert.Equal((int)OutboxState.InProgress, await OutboxStateAsync(seeded.DispatchId));
            Assert.Equal(1, queue.DispatchCount);

            // While the lease is live, another worker cannot steal it.
            Persist.OutboxClaimResult contended = await outbox1.ClaimAsync(
                Tenant, "worker-instance-2", LeaseDuration, BaseTime.AddSeconds(10));
            Assert.False(contended.IsClaimed);
        }

        // Lease expires; fresh instance 2 resumes without creating a second outbox claim or queue entry.
        DateTimeOffset afterExpiry = BaseTime + LeaseDuration + TimeSpan.FromSeconds(5);
        queueNow = afterExpiry;

        await using (var context2 = _fixture.CreateContext())
        {
            var outbox2 = new OutboxStore(context2);
            var relay2 = new OutboxRelay(
                new RelayStoreAdapter(() => _fixture.CreateContext()),
                queue,
                Tenant,
                "worker-instance-2",
                LeaseDuration,
                RouteVersionId);

            // OutboxStore never silently re-queues an InProgress row, even after lease expiry.
            OutboxRelayResult resumedRelay = await relay2.RunOnceAsync(afterExpiry);
            Assert.False(resumedRelay.Claimed);

            // Re-publishing the same claim is idempotent and reuses the single queue entry.
            DispatchEnqueueResult repUBLISH = await relay2.PublishAsync(ToWorkerClaim(claim1Snapshot));
            Assert.Equal(DispatchEnqueueStatus.AlreadyEnqueued, repUBLISH.Status);
            Assert.Equal(1, queue.DispatchCount);

            DispatchClaimResult queueClaim = await queue.ClaimAsync(Tenant, "worker-instance-2", LeaseDuration, CancellationToken.None);
            Assert.Equal(DispatchClaimStatus.Claimed, queueClaim.Status);

            var leases = new AttemptLeaseStore(context2);
            var outcomes = new AttemptOutcomeStore(context2);
            AttemptLeaseResult lease = await leases.ClaimAsync(seeded.DispatchId, "worker-instance-2", LeaseDuration, afterExpiry);
            Assert.Equal(AttemptLeaseStatus.Claimed, lease.Status);

            SubmissionResult submission = await transport.SubmitAsync(
                CreateSubmission(seeded, address),
                CancellationToken.None);
            Assert.Equal(SubmissionOutcome.AcceptedByTransport, submission.Outcome);

            var outcomeWrite = await outcomes.RecordOutcomeAsync(new Persist.AttemptOutcomeWriteRequest(
                seeded.DispatchId,
                lease.Lease!.Fence,
                "worker-instance-2",
                afterExpiry.AddSeconds(1),
                Persist.PersistedAttemptOutcome.AcceptedByTransport,
                submission));
            Assert.Equal(Persist.AttemptOutcomeWriteStatus.Recorded, outcomeWrite.Status);

            Persist.OutboxCompletionResult completed = await outbox2.CompleteAsync(
                new OutboxCompletionRequest
                {
                    DispatchId = seeded.DispatchId,
                    LeaseId = claim1Snapshot.LeaseId,
                    Outcome = OutboxOutcome.Sent
                },
                afterExpiry.AddSeconds(2));
            Assert.Equal(Persist.OutboxCompletionStatus.LeaseLost, completed.Status);
        }

        Assert.Equal((int)OutboxState.InProgress, await OutboxStateAsync(seeded.DispatchId));
        Assert.Equal(1, queue.DispatchCount);
        Assert.Single(transport.ReceivedRequests);
    }

    [Fact]
    public async Task Interrupted_PreAdmission_After_Attempt_Lease_Resumes_At_New_Fence_And_Delivers_Once()
    {
        var address = $"carol@{FakeTransportFixture.AcceptedHost}";
        var seeded = await SeedAcceptedMessageAsync(address, BaseTime.AddMinutes(-1));
        var transport = new FakeEmailTransport("fake-instance-1", clock: () => BaseTime);

        long staleFence;

        // Instance 1 claims outbox and attempt lease (Fence 1), then stops BEFORE calling transport.
        await using (var context1 = _fixture.CreateContext())
        {
            var leases1 = new AttemptLeaseStore(context1);
            AttemptLeaseResult lease1 = await leases1.ClaimAsync(seeded.DispatchId, "worker-instance-1", LeaseDuration, BaseTime);
            Assert.Equal(AttemptLeaseStatus.Claimed, lease1.Status);
            staleFence = lease1.Lease!.Fence;
            Assert.Equal(1, staleFence);
            Assert.Empty(transport.ReceivedRequests);
        }

        DateTimeOffset afterExpiry = BaseTime + LeaseDuration + TimeSpan.FromSeconds(2);

        // Fresh instance 2 classifies the expired pre-admission lease and takes over at Fence 2.
        await using (var context2 = _fixture.CreateContext())
        {
            var leaseAdapter = new AttemptLeaseStoreAdapter(() => _fixture.CreateContext());
            var recovery = new AttemptLeaseRecovery(leaseAdapter, LeaseDuration);

            AttemptLeaseRecoveryResult recoveryResult = await recovery.RecoverAsync(
                new AttemptLeaseRecoveryInput(
                    seeded.DispatchId,
                    "worker-instance-1",
                    staleFence,
                    afterExpiry,
                    AttemptHandoffObservation.PreAdmission),
                afterExpiry);

            Assert.Equal(AttemptLeaseRecoveryDisposition.SafeToReclaim, recoveryResult.Disposition);
            Assert.True(recoveryResult.RequeueAllowed);

            var leases2 = new AttemptLeaseStore(context2);
            var outcomes2 = new AttemptOutcomeStore(context2);

            AttemptLeaseResult lease2 = await leases2.ClaimAsync(seeded.DispatchId, "worker-instance-2", LeaseDuration, afterExpiry);
            Assert.Equal(AttemptLeaseStatus.Claimed, lease2.Status);
            Assert.Equal(2, lease2.Lease!.Fence);

            // Stale Fence 1 from instance 1 cannot complete or record an outcome after takeover.
            AttemptCompletionResult staleWrite = await leases2.CompleteAsync(
                new AttemptCompletionRequest(seeded.DispatchId, AttemptCompletion.Failed, staleFence),
                afterExpiry.AddSeconds(1));
            Assert.Equal(AttemptCompletionStatus.LeaseLost, staleWrite.Status);

            SubmissionResult submission = await transport.SubmitAsync(
                CreateSubmission(seeded, address),
                CancellationToken.None);
            Assert.Equal(SubmissionOutcome.AcceptedByTransport, submission.Outcome);

            var outcomeWrite = await outcomes2.RecordOutcomeAsync(new Persist.AttemptOutcomeWriteRequest(
                seeded.DispatchId,
                lease2.Lease.Fence,
                "worker-instance-2",
                afterExpiry.AddSeconds(2),
                Persist.PersistedAttemptOutcome.AcceptedByTransport,
                submission));
            Assert.Equal(Persist.AttemptOutcomeWriteStatus.Recorded, outcomeWrite.Status);
        }

        Assert.Single(transport.ReceivedRequests);
    }

    [Fact]
    public async Task Interrupted_With_Uncertain_Handoff_Quarantines_Attempt_And_Never_Blindly_Resends()
    {
        var address = $"dave@{FakeTransportFixture.AmbiguousHost}";
        var seeded = await SeedAcceptedMessageAsync(address, BaseTime.AddMinutes(-1));
        var transport = new FakeEmailTransport("fake-instance-1", clock: () => BaseTime);

        long initialFence;

        // Instance 1 claims attempt lease, calls transport and gets Unknown, then stops before recording outcome.
        await using (var context1 = _fixture.CreateContext())
        {
            var leases1 = new AttemptLeaseStore(context1);
            AttemptLeaseResult lease1 = await leases1.ClaimAsync(seeded.DispatchId, "worker-instance-1", LeaseDuration, BaseTime);
            Assert.Equal(AttemptLeaseStatus.Claimed, lease1.Status);
            initialFence = lease1.Lease!.Fence;

            SubmissionResult uncertain = await transport.SubmitAsync(
                CreateSubmission(seeded, address),
                CancellationToken.None);
            Assert.Equal(SubmissionOutcome.Unknown, uncertain.Outcome);
            Assert.Null(uncertain.TransportReceiptId);
        }

        DateTimeOffset afterExpiry = BaseTime + LeaseDuration + TimeSpan.FromSeconds(2);

        // Fresh instance 2 observes Unknown handoff: must quarantine as terminal and never requeue or resend.
        await using (var context2 = _fixture.CreateContext())
        {
            var leaseAdapter = new AttemptLeaseStoreAdapter(() => _fixture.CreateContext());
            var recovery = new AttemptLeaseRecovery(leaseAdapter, LeaseDuration);

            AttemptLeaseRecoveryResult recoveryResult = await recovery.RecoverAsync(
                new AttemptLeaseRecoveryInput(
                    seeded.DispatchId,
                    "worker-instance-1",
                    initialFence,
                    afterExpiry,
                    AttemptHandoffObservation.Unknown),
                afterExpiry);

            Assert.Equal(AttemptLeaseRecoveryDisposition.UnknownQuarantined, recoveryResult.Disposition);
            Assert.False(recoveryResult.RequeueAllowed);
            Assert.True(recoveryResult.TerminalRecorded);

            // Fresh instance 2 and instance 3 cannot claim the quarantined attempt to resend it.
            var leases2 = new AttemptLeaseStore(context2);
            AttemptLeaseResult reclaimAttempt = await leases2.ClaimAsync(
                seeded.DispatchId, "worker-instance-2", LeaseDuration, afterExpiry.AddSeconds(5));
            Assert.NotEqual(AttemptLeaseStatus.Claimed, reclaimAttempt.Status);
        }

        await using (var context3 = _fixture.CreateContext())
        {
            AttemptLeaseResult instance3Claim = await new AttemptLeaseStore(context3)
                .ClaimAsync(seeded.DispatchId, "worker-instance-3", LeaseDuration, afterExpiry.AddMinutes(5));
            Assert.NotEqual(AttemptLeaseStatus.Claimed, instance3Claim.Status);
        }

        Assert.Single(transport.ReceivedRequests);
    }

    [Fact]
    public async Task Interrupted_After_Transport_Acceptance_Before_Outbox_Completion_Does_Not_Resend_On_Fresh_Instance()
    {
        var address = $"erin@{FakeTransportFixture.AcceptedHost}";
        var seeded = await SeedAcceptedMessageAsync(address, BaseTime.AddMinutes(-1));
        var transport = new FakeEmailTransport("fake-instance-1", clock: () => BaseTime);

        // Instance 1 claims outbox, claims attempt lease, gets AcceptedByTransport, records outcome,
        // and stops BEFORE marking the outbox row Sent.
        Guid originalLeaseId;
        await using (var context1 = _fixture.CreateContext())
        {
            var outbox1 = new OutboxStore(context1);
            var leases1 = new AttemptLeaseStore(context1);
            var outcomes1 = new AttemptOutcomeStore(context1);

            Persist.OutboxClaimResult outboxClaim1 = await outbox1.ClaimAsync(Tenant, "worker-instance-1", LeaseDuration, BaseTime);
            Assert.True(outboxClaim1.IsClaimed);
            originalLeaseId = outboxClaim1.Claim!.LeaseId;

            AttemptLeaseResult lease1 = await leases1.ClaimAsync(seeded.DispatchId, "worker-instance-1", LeaseDuration, BaseTime);
            Assert.Equal(AttemptLeaseStatus.Claimed, lease1.Status);

            SubmissionResult submission = await transport.SubmitAsync(
                CreateSubmission(seeded, address),
                CancellationToken.None);
            Assert.Equal(SubmissionOutcome.AcceptedByTransport, submission.Outcome);

            var outcomeWrite = await outcomes1.RecordOutcomeAsync(new Persist.AttemptOutcomeWriteRequest(
                seeded.DispatchId,
                lease1.Lease!.Fence,
                "worker-instance-1",
                BaseTime.AddSeconds(1),
                Persist.PersistedAttemptOutcome.AcceptedByTransport,
                submission));
            Assert.Equal(Persist.AttemptOutcomeWriteStatus.Recorded, outcomeWrite.Status);
            Assert.Equal((int)OutboxState.InProgress, await OutboxStateAsync(seeded.DispatchId));
        }

        DateTimeOffset afterExpiry = BaseTime + LeaseDuration + TimeSpan.FromSeconds(2);

        // Fresh instance 2 cannot re-claim the InProgress outbox row, sees the terminal attempt
        // outcome, closes the outbox as Sent with the original lease, and never invokes transport again.
        await using (var context2 = _fixture.CreateContext())
        {
            var outbox2 = new OutboxStore(context2);
            var leases2 = new AttemptLeaseStore(context2);
            var outcomes2 = new AttemptOutcomeStore(context2);

            Persist.OutboxClaimResult outboxClaim2 = await outbox2.ClaimAsync(Tenant, "worker-instance-2", LeaseDuration, afterExpiry);
            Assert.False(outboxClaim2.IsClaimed);

            PersistedAttemptEvidence? existingOutcome = await outcomes2.GetOutcomeAsync(seeded.DispatchId);
            Assert.NotNull(existingOutcome);
            Assert.Equal(Persist.PersistedAttemptOutcome.AcceptedByTransport, existingOutcome!.Outcome);

            AttemptLeaseResult lease2 = await leases2.ClaimAsync(seeded.DispatchId, "worker-instance-2", LeaseDuration, afterExpiry);
            Assert.NotEqual(AttemptLeaseStatus.Claimed, lease2.Status);

            Persist.OutboxCompletionResult completed = await outbox2.CompleteAsync(
                new OutboxCompletionRequest
                {
                    DispatchId = seeded.DispatchId,
                    LeaseId = originalLeaseId,
                    Outcome = OutboxOutcome.Sent
                },
                afterExpiry.AddSeconds(1));
            Assert.Equal(Persist.OutboxCompletionStatus.LeaseLost, completed.Status);
        }

        Assert.Equal((int)OutboxState.InProgress, await OutboxStateAsync(seeded.DispatchId));
        Assert.Single(transport.ReceivedRequests);
    }

    private async Task<bool> TableExistsAsync(string tableName) =>
        await _fixture.ScalarAsync<bool>($"SELECT to_regclass('{tableName}') IS NOT NULL");

    private async Task<int> OutboxStateAsync(Guid dispatchId) =>
        await _fixture.ScalarAsync<int>($"SELECT state FROM mailer_outbox WHERE id = '{dispatchId:D}'");

    private async Task<SeededMessage> SeedAcceptedMessageAsync(string recipientAddress, DateTimeOffset availableAt)
    {
        var scope = Scope.Create(TenantId.Create(Tenant), AppId.Create(App), StreamId.Create(Stream));
        var sender = SenderIdentity.Create(scope, SenderVerificationStatus.Verified, "dkim");
        var recipient = Recipient.Create(recipientAddress, 0, BaseTime.AddMinutes(-5));
        var message = Message.Create(
            scope,
            sender,
            "welcome",
            1,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["template"] = "welcome" },
            [recipient],
            BaseTime.AddHours(1),
            BaseTime.AddMinutes(-5));

        var dispatchId = Guid.NewGuid();
        var outboxItem = OutboxItem.Create(
            dispatchId,
            message.Id,
            recipient.Id,
            0,
            availableAt,
            BaseTime.AddMinutes(-5));

        await _fixture.SaveAsync(
            MessageMapping.CreateRow(message),
            MessageMapping.CreateRow(outboxItem));

        return new SeededMessage(message.Id, recipient.Id, dispatchId, Guid.Parse("11111111-1111-1111-1111-111111111111"));
    }

    private static TransportSubmission CreateSubmission(SeededMessage seeded, string recipientAddress) => new()
    {
        TenantId = Tenant,
        MessageId = seeded.MessageId.ToString("D"),
        AttemptId = seeded.DispatchId.ToString("D"),
        RouteVersionId = RouteVersionId,
        SenderIdentityId = seeded.SenderIdentityId.ToString("D"),
        Recipient = new TransportRecipient
        {
            RecipientId = seeded.RecipientId.ToString("D"),
            Address = recipientAddress
        },
        ContentRef = $"content-{seeded.MessageId:N}",
        ContentHash = ContentHash,
        RenderedMime = Encoding.UTF8.GetBytes("Subject: local mta queue recovery\r\n\r\nsynthetic fixture body"),
        ExpiresAt = BaseTime.AddHours(1),
        Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [TransportSubmission.TransportMetadataKeys.CorrelationId] = $"corr-{seeded.DispatchId:N}"
        }
    };

    private static WorkerOutboxClaim ToWorkerClaim(Persist.OutboxClaim claim) => new(
        new OutboxDispatch(claim.DispatchId, claim.MessageId, claim.RecipientId, claim.Sequence, claim.ClaimedAt),
        claim.LeaseOwner,
        claim.LeaseId,
        claim.LeaseExpiresAt);

    private sealed record SeededMessage(Guid MessageId, Guid RecipientId, Guid DispatchId, Guid SenderIdentityId);

    private sealed class RelayStoreAdapter(Func<MailerDbContext> factory) : IOutboxDispatchStore
    {
        public async Task<WorkerOutboxClaimResult> ClaimAsync(
            string tenantId,
            string leaseOwner,
            TimeSpan leaseDuration,
            DateTimeOffset now,
            CancellationToken cancellationToken = default)
        {
            await using var context = factory();
            Persist.OutboxClaimResult result = await new OutboxStore(context)
                .ClaimAsync(tenantId, leaseOwner, leaseDuration, now, cancellationToken)
                .ConfigureAwait(false);

            if (!result.IsClaimed || result.Claim is null)
            {
                return new WorkerOutboxClaimResult(WorkerOutboxClaimStatus.NotAvailable, null, result.Reason);
            }

            return new WorkerOutboxClaimResult(WorkerOutboxClaimStatus.Claimed, ToWorkerClaim(result.Claim), null);
        }

        public async Task<WorkerOutboxCompletionResult> CompleteSentAsync(
            Guid dispatchId,
            Guid leaseId,
            DateTimeOffset now,
            CancellationToken cancellationToken = default)
        {
            await using var context = factory();
            Persist.OutboxCompletionResult result = await new OutboxStore(context)
                .CompleteAsync(
                    new OutboxCompletionRequest
                    {
                        DispatchId = dispatchId,
                        LeaseId = leaseId,
                        Outcome = OutboxOutcome.Sent
                    },
                    now,
                    cancellationToken)
                .ConfigureAwait(false);

            WorkerOutboxCompletionStatus status = result.Status switch
            {
                Persist.OutboxCompletionStatus.Recorded => WorkerOutboxCompletionStatus.Recorded,
                Persist.OutboxCompletionStatus.AlreadyRecorded => WorkerOutboxCompletionStatus.AlreadyRecorded,
                Persist.OutboxCompletionStatus.LeaseLost => WorkerOutboxCompletionStatus.LeaseLost,
                _ => WorkerOutboxCompletionStatus.Rejected
            };

            return new WorkerOutboxCompletionResult(status, result.DispatchId, result.Reason);
        }
    }

    private sealed class AttemptLeaseStoreAdapter(Func<MailerDbContext> factory) : Mailer.Worker.IAttemptLeaseStore
    {
        public async Task<AttemptLeaseSnapshot?> ReadAsync(Guid attemptId, CancellationToken cancellationToken = default)
        {
            await using var context = factory();
            AttemptLease? lease = await new AttemptLeaseStore(context).GetLeaseAsync(attemptId, cancellationToken).ConfigureAwait(false);
            return lease is null
                ? null
                : new AttemptLeaseSnapshot(lease.AttemptId, lease.LeaseOwner, lease.Fence, lease.LeaseExpiresAt, lease.IsTerminal);
        }

        public async Task<AttemptLeaseClaimResult> ClaimAsync(
            Guid attemptId,
            string leaseOwner,
            TimeSpan leaseDuration,
            DateTimeOffset now,
            CancellationToken cancellationToken = default)
        {
            await using var context = factory();
            AttemptLeaseResult result = await new AttemptLeaseStore(context)
                .ClaimAsync(attemptId, leaseOwner, leaseDuration, now, cancellationToken)
                .ConfigureAwait(false);

            return result.Lease is { } lease
                ? new AttemptLeaseClaimResult(true, new AttemptLeaseSnapshot(lease.AttemptId, lease.LeaseOwner, lease.Fence, lease.LeaseExpiresAt, lease.IsTerminal), null)
                : new AttemptLeaseClaimResult(false, null, result.Reason);
        }

        public async Task<AttemptLeaseWriteResult> CompleteAsync(
            Guid attemptId,
            AttemptRecoveryOutcome outcome,
            long fence,
            DateTimeOffset now,
            CancellationToken cancellationToken = default)
        {
            AttemptCompletion mapped = outcome switch
            {
                AttemptRecoveryOutcome.AcceptedByTransport => AttemptCompletion.AcceptedByTransport,
                AttemptRecoveryOutcome.Failed => AttemptCompletion.Failed,
                _ => AttemptCompletion.Unknown
            };

            await using var context = factory();
            AttemptCompletionResult result = await new AttemptLeaseStore(context)
                .CompleteAsync(new AttemptCompletionRequest(attemptId, mapped, fence), now, cancellationToken)
                .ConfigureAwait(false);

            AttemptLeaseWriteStatus status = result.Status switch
            {
                AttemptCompletionStatus.Recorded => AttemptLeaseWriteStatus.Recorded,
                AttemptCompletionStatus.LeaseLost => AttemptLeaseWriteStatus.LeaseLost,
                AttemptCompletionStatus.AlreadyRecorded => AttemptLeaseWriteStatus.AlreadyRecorded,
                _ => AttemptLeaseWriteStatus.Rejected
            };

            return new AttemptLeaseWriteResult(status, result.Reason);
        }
    }
}
