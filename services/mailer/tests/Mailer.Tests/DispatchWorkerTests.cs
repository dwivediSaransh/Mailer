using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Dispatch;
using Mailer.Application.Routing;
using Mailer.Worker;
using Mailer.Domain.Routing;
using Mailer.Domain.Tenancy;
using Mailer.Ports;
using Xunit;


namespace Mailer.Tests;

/// <summary>
/// Focused coverage for MLR-0096 dispatch worker handoff. Every branch runs against in-memory fakes
/// of the worker ports: the claim, the immutable snapshot, the admission read, the transport and
/// the typed outcome write. The point is the sequence and the counts - one claim, one snapshot,
/// one admission, one transport submission on a handoff and zero on every refusal, and a single
/// terminal outcome write. No database and no transport are used.
/// </summary>
public sealed class DispatchWorkerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

    private static readonly Scope Scope = Scope.Create(
        TenantId.Create("tenant-1"),
        AppId.Create("app-1"),
        StreamId.Create("stream-1"));

    private static readonly RouteVersion Route = CreateRoute("route-1", Scope, "instance-1");

    private static readonly Guid AttemptId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FakeLeaseStore : IAttemptLeaseStore
    {
        public AttemptLeaseClaimResult ClaimResult { get; set; } = new(
            true,
            new AttemptLeaseSnapshot(AttemptId, "worker-1", 1, Now.AddSeconds(30), false),
            null);

        public int Claims { get; private set; }

        /// <summary>The lease the last claim granted, mirrored so admission sees the same fence.</summary>
        public AttemptLeaseSnapshot? LastLease { get; private set; }

        public Task<AttemptLeaseSnapshot?> ReadAsync(Guid attemptId, CancellationToken cancellationToken = default) =>
            Task.FromResult<AttemptLeaseSnapshot?>(null);

        public Task<AttemptLeaseClaimResult> ClaimAsync(
            Guid attemptId,
            string leaseOwner,
            TimeSpan leaseDuration,
            DateTimeOffset now,
            CancellationToken cancellationToken = default)
        {
            Claims++;
            LastLease = ClaimResult.Lease;
            return Task.FromResult(ClaimResult);
        }

        public Task<AttemptLeaseWriteResult> CompleteAsync(
            Guid attemptId,
            AttemptRecoveryOutcome outcome,
            long fence,
            DateTimeOffset now,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new AttemptLeaseWriteResult(AttemptLeaseWriteStatus.Recorded, null));
    }

    private sealed class FakeSnapshotStore : IAttemptSnapshotStore
    {
        public AttemptSnapshot? Snapshot { get; set; }

        public int Reads { get; private set; }

        /// <summary>Optional override for what the durable lease/suppression snapshot reports.</summary>
        public AdmissionSnapshot? AdmissionOverride { get; set; }

        public Task<AttemptSnapshot?> LoadAsync(Guid attemptId, CancellationToken cancellationToken = default)
        {
            Reads++;
            return Task.FromResult(Snapshot);
        }
    }

    private sealed class FakeOutcomeStore : IAttemptOutcomeStore
    {
        public List<AttemptOutcomeWriteRequest> Writes { get; } = new();

        public AttemptOutcomeWriteStatus Status { get; set; } = AttemptOutcomeWriteStatus.Recorded;

        public Func<AttemptOutcomeWriteRequest, PersistedAttemptEvidence?>? EvidenceFactory { get; set; }

        public Task<AttemptOutcomeWriteResult> RecordOutcomeAsync(
            AttemptOutcomeWriteRequest request,
            CancellationToken cancellationToken = default)
        {
            Writes.Add(request);
            PersistedAttemptEvidence? evidence = EvidenceFactory is not null
                ? EvidenceFactory(request)
                : Status is AttemptOutcomeWriteStatus.Recorded or AttemptOutcomeWriteStatus.AlreadyRecorded
                    ? new PersistedAttemptEvidence(
                        request.AttemptId,
                        request.Outcome,
                        request.Fence,
                        request.LeaseOwner,
                        Now,
                        Now.AddSeconds(30),
                        Now)
                    : null;

            return Task.FromResult(new AttemptOutcomeWriteResult(
                Status,
                request.AttemptId,
                Status == AttemptOutcomeWriteStatus.Recorded ? null : "The outcome was not recorded.",
                evidence));
        }
    }

    private sealed class FakeTransport : IEmailTransport
    {
        public SubmissionResult Result { get; set; } = new()
        {
            Outcome = SubmissionOutcome.AcceptedByTransport,
            TransportInstanceId = "instance-1",
            TransportReceiptId = "receipt-1"
        };

        public Exception? Throw { get; set; }

        public List<TransportSubmission> Submissions { get; } = new();

        public Task<SubmissionResult> SubmitAsync(TransportSubmission request, CancellationToken cancellationToken)
        {
            Submissions.Add(request);
            return Throw is null
                ? Task.FromResult(Result)
                : Task.FromException<SubmissionResult>(Throw);
        }
    }

    private static AttemptSnapshot Snapshot() => new(
        AttemptId,
        "tenant-1",
        "message-1",
        "sender-1",
        "recipient-1",
        "user@example.invalid",
        "content-ref-1",
        "aaaa...",
        """{"mime":true}"""u8.ToArray(),
        Now.AddHours(1),
        Route,
        Scope,
        AttemptNumber: 1,
        RetryExpiresAt: Now.AddHours(24));

    private static RouteVersion CreateRoute(string id, Scope scope, string instanceId) =>
        RouteVersion.Create(
            RouteVersionId.Create(id),
            scope,
            SenderIdentity.Create(scope, SenderVerificationStatus.Verified, "dns"),
            "smtp",
            instanceId,
            "secret-ref",
            "options-ref",
            RouteLimits.Create(10, 1024 * 1024),
            RouteVerificationState.Verified,
            true);

    private static (DispatchWorker Worker, FakeLeaseStore Leases, FakeSnapshotStore Snapshots,
        FakeOutcomeStore Outcomes, FakeTransport Transport, RoutePauseService Pauses,
        RouteHealthService Health) Build(
        AttemptSnapshot? snapshot = null,
        AttemptLeaseClaimResult? claim = null,
        SubmissionResult? transportResult = null,
        bool snapshotMissing = false)
    {
        var clock = new FixedTimeProvider(Now);
        var leases = new FakeLeaseStore { ClaimResult = claim ?? leasesDefault() };
        var snapshots = new FakeSnapshotStore { Snapshot = snapshotMissing ? null : snapshot ?? Snapshot() };
        var outcomes = new FakeOutcomeStore();
        var transport = new FakeTransport { Result = transportResult ?? new SubmissionResult
        {
            Outcome = SubmissionOutcome.AcceptedByTransport,
            TransportInstanceId = Route.InstanceId,
            TransportReceiptId = "receipt-1"
        } };
        var pauses = new RoutePauseService(clock);
        var health = new RouteHealthService(clock);
        var worker = new DispatchWorker(leases, snapshots, new FakeAdmissionStore(snapshots, leases), transport, outcomes, pauses, health, clock);
        return (worker, leases, snapshots, outcomes, transport, pauses, health);

        static AttemptLeaseClaimResult leasesDefault() => new(
            true,
            new AttemptLeaseSnapshot(AttemptId, "worker-1", 1, Now.AddSeconds(30), false),
            null);
    }

    private sealed class FakeAdmissionStore : IDispatchAdmissionStore
    {
        private readonly FakeSnapshotStore _snapshots;
        private readonly FakeLeaseStore _leases;

        public FakeAdmissionStore(FakeSnapshotStore snapshots, FakeLeaseStore leases)
        {
            _snapshots = snapshots;
            _leases = leases;
        }

        public Task<AdmissionSnapshot> ReadSnapshotAsync(
            AdmissionRequest request,
            DateTimeOffset now,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<AdmissionSnapshot>(
                _snapshots.AdmissionOverride ?? Read(request, now));

        private AdmissionSnapshot Read(AdmissionRequest request, DateTimeOffset now)
        {
            AttemptLeaseSnapshot? lease = _leases.LastLease;
            return new(
                LeaseExists: lease is not null,
                LeaseOwner: lease?.LeaseOwner ?? request.LeaseOwner,
                Fence: lease?.Fence ?? request.Fence,
                LeaseExpiresAt: lease?.LeaseExpiresAt ?? now.AddSeconds(30),
                IsTerminal: false,
                SuppressionMatches: Array.Empty<Mailer.Domain.Suppression.SuppressionRecord>());
        }
    }

    [Fact]
    public async Task Accepted_handoff_makes_one_transport_call_and_persists_accepted()
    {
        var (worker, leases, snapshots, outcomes, transport, _, _) = Build();

        DispatchWorkerResult result = await worker.RunOnceAsync(
            new DispatchWorkItem(AttemptId, "worker-1", TimeSpan.FromMinutes(5)));

        Assert.Equal(DispatchWorkerStatus.Accepted, result.Status);
        Assert.Equal(1, result.TransportCalls);
        Assert.True(result.TransportAttempted);
        Assert.True(result.Terminal);
        Assert.False(result.ReauthorizationAllowed);
        Assert.Equal(1, leases.Claims);
        Assert.Equal(1, snapshots.Reads);
        Assert.Single(transport.Submissions);
        Assert.Equal(AttemptId.ToString("N"), transport.Submissions[0].AttemptId);
        Assert.Equal("route-1", transport.Submissions[0].RouteVersionId);
        Assert.Equal("user@example.invalid", transport.Submissions[0].Recipient.Address);
        Assert.Single(outcomes.Writes);
        Assert.Equal(PersistedAttemptOutcome.AcceptedByTransport, outcomes.Writes[0].Outcome);
        Assert.Equal(1, outcomes.Writes[0].Fence);
        Assert.Equal("worker-1", outcomes.Writes[0].LeaseOwner);
        Assert.Equal(AttemptTransitionKind.PersistAccepted, result.Transition);
        Assert.NotNull(result.Evidence);
        Assert.Equal("receipt-1", result.NewlyRecordedTransportReceiptId);
    }

    [Fact]
    public async Task Unknown_handoff_is_quarantined_and_never_reauthorized()
    {
        var (worker, _, _, outcomes, transport, _, _) = Build(transportResult: new SubmissionResult
        {
            Outcome = SubmissionOutcome.Unknown,
            TransportInstanceId = Route.InstanceId
        });

        DispatchWorkerResult result = await worker.RunOnceAsync(
            new DispatchWorkItem(AttemptId, "worker-1", TimeSpan.FromMinutes(5)));

        Assert.Equal(DispatchWorkerStatus.Unknown, result.Status);
        Assert.True(result.Terminal);
        Assert.Equal(1, result.TransportCalls);
        Assert.Single(transport.Submissions);
        Assert.Single(outcomes.Writes);
        Assert.Equal(PersistedAttemptOutcome.Unknown, outcomes.Writes[0].Outcome);
        Assert.Equal(AttemptTransitionKind.PersistUnknown, result.Transition);
        Assert.False(result.ReauthorizationAllowed);
        Assert.Null(result.Retry);
        Assert.Null(result.NewlyRecordedTransportReceiptId);
    }

    [Fact]
    public async Task Transient_non_acceptance_without_resend_authorization_does_not_retry()
    {
        var (worker, _, _, outcomes, transport, _, _) = Build(transportResult: new SubmissionResult
        {
            Outcome = SubmissionOutcome.NotAcceptedTransient,
            TransportInstanceId = Route.InstanceId,
            RetryAfter = TimeSpan.FromSeconds(30)
        });

        DispatchWorkerResult result = await worker.RunOnceAsync(
            new DispatchWorkItem(AttemptId, "worker-1", TimeSpan.FromMinutes(5)));

        Assert.Equal(DispatchWorkerStatus.DoNotRetry, result.Status);
        Assert.True(result.Terminal);
        Assert.Equal(1, result.TransportCalls);
        Assert.Empty(outcomes.Writes);
        Assert.Equal(AttemptTransitionKind.DoNotRetry, result.Transition);
        Assert.Null(result.Retry);
        Assert.False(result.ReauthorizationAllowed);
        Assert.Null(result.NewlyRecordedTransportReceiptId);
    }

    [Fact]
    public async Task Ambiguous_transport_exception_is_quarantined_as_unknown()
    {
        var (worker, _, _, outcomes, transport, _, _) = Build();
        transport.Throw = new InvalidOperationException("transport blew up");

        DispatchWorkerResult result = await worker.RunOnceAsync(
            new DispatchWorkItem(AttemptId, "worker-1", TimeSpan.FromMinutes(5)));

        Assert.Equal(DispatchWorkerStatus.Unknown, result.Status);
        Assert.Equal(1, result.TransportCalls);
        Assert.Single(outcomes.Writes);
        Assert.Equal(PersistedAttemptOutcome.Unknown, outcomes.Writes[0].Outcome);
        Assert.Equal(AttemptTransitionKind.PersistUnknown, result.Transition);
        Assert.Null(result.NewlyRecordedTransportReceiptId);
    }

    [Fact]
    public async Task Paused_route_denies_without_any_transport_call_or_write()
    {
        var (worker, _, _, outcomes, transport, pauses, _) = Build();
        pauses.PauseRoute(Route, "operator-1", "maintenance", Now);

        DispatchWorkerResult result = await worker.RunOnceAsync(
            new DispatchWorkItem(AttemptId, "worker-1", TimeSpan.FromMinutes(5)));

        Assert.Equal(DispatchWorkerStatus.Denied, result.Status);
        Assert.False(result.TransportAttempted);
        Assert.Empty(transport.Submissions);
        Assert.Empty(outcomes.Writes);
        Assert.Contains("paused", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Not_leashed_attempt_is_not_handed_off()
    {
        var (worker, leases, _, outcomes, transport, _, _) = Build(claim: new AttemptLeaseClaimResult(
            false,
            null,
            "The attempt is held by another worker for the remainder of its lease."));

        DispatchWorkerResult result = await worker.RunOnceAsync(
            new DispatchWorkItem(AttemptId, "worker-1", TimeSpan.FromMinutes(5)));

        Assert.Equal(DispatchWorkerStatus.NotLeased, result.Status);
        Assert.False(result.TransportAttempted);
        Assert.Empty(transport.Submissions);
        Assert.Empty(outcomes.Writes);
        Assert.Equal(1, leases.Claims);
    }

    [Fact]
    public async Task Missing_snapshot_is_not_handed_off()
    {
        var (worker, _, _, outcomes, transport, _, _) = Build(snapshotMissing: true);

        DispatchWorkerResult result = await worker.RunOnceAsync(
            new DispatchWorkItem(AttemptId, "worker-1", TimeSpan.FromMinutes(5)));

        Assert.Equal(DispatchWorkerStatus.SnapshotUnavailable, result.Status);
        Assert.False(result.TransportAttempted);
        Assert.Empty(transport.Submissions);
        Assert.Empty(outcomes.Writes);
    }

    [Fact]
    public async Task Stale_fence_is_denied_before_the_transport()
    {
        // The lease was taken over with fence 2, but the durable snapshot still reports fence 1,
        // so admission must refuse the stale lease before any submission or write.
        var (worker, _, snapshots, outcomes, transport, _, _) = Build(
            claim: new AttemptLeaseClaimResult(
                true,
                new AttemptLeaseSnapshot(AttemptId, "worker-1", 2, Now.AddSeconds(30), false),
                null));
        snapshots.AdmissionOverride = new AdmissionSnapshot(
            LeaseExists: true,
            LeaseOwner: "worker-1",
            Fence: 1,
            LeaseExpiresAt: Now.AddSeconds(30),
            IsTerminal: false,
            SuppressionMatches: Array.Empty<Mailer.Domain.Suppression.SuppressionRecord>());

        DispatchWorkerResult result = await worker.RunOnceAsync(
            new DispatchWorkItem(AttemptId, "worker-1", TimeSpan.FromMinutes(5)));

        Assert.Equal(DispatchWorkerStatus.Denied, result.Status);
        Assert.False(result.TransportAttempted);
        Assert.Empty(transport.Submissions);
        Assert.Empty(outcomes.Writes);
        Assert.Contains("lease_stale", result.Reason, StringComparison.Ordinal);
        Assert.Null(result.NewlyRecordedTransportReceiptId);
    }

    [Fact]
    public async Task Already_recorded_accepted_preserves_terminal_status_without_surfacing_receipt()
    {
        var (worker, _, _, outcomes, transport, _, _) = Build();
        outcomes.Status = AttemptOutcomeWriteStatus.AlreadyRecorded;

        DispatchWorkerResult result = await worker.RunOnceAsync(
            new DispatchWorkItem(AttemptId, "worker-1", TimeSpan.FromMinutes(5)));

        Assert.Equal(DispatchWorkerStatus.Accepted, result.Status);
        Assert.True(result.Terminal);
        Assert.Equal(1, result.TransportCalls);
        Assert.Single(transport.Submissions);
        Assert.Single(outcomes.Writes);
        Assert.NotNull(result.Evidence);
        Assert.Null(result.NewlyRecordedTransportReceiptId);
    }

    [Fact]
    public async Task Already_recorded_unknown_preserves_quarantine_without_surfacing_receipt()
    {
        var (worker, _, _, outcomes, transport, _, _) = Build();
        outcomes.Status = AttemptOutcomeWriteStatus.AlreadyRecorded;
        outcomes.EvidenceFactory = request => new PersistedAttemptEvidence(
            request.AttemptId,
            PersistedAttemptOutcome.Unknown,
            request.Fence,
            request.LeaseOwner,
            Now,
            Now.AddSeconds(30),
            Now);

        DispatchWorkerResult result = await worker.RunOnceAsync(
            new DispatchWorkItem(AttemptId, "worker-1", TimeSpan.FromMinutes(5)));

        Assert.Equal(DispatchWorkerStatus.Unknown, result.Status);
        Assert.True(result.Terminal);
        Assert.Equal(1, result.TransportCalls);
        Assert.Single(transport.Submissions);
        Assert.Single(outcomes.Writes);
        Assert.Null(result.NewlyRecordedTransportReceiptId);
    }

    [Theory]
    [InlineData(AttemptOutcomeWriteStatus.LeaseLost)]
    [InlineData(AttemptOutcomeWriteStatus.Rejected)]
    public async Task Write_failure_or_lease_loss_does_not_surface_receipt_or_retry(AttemptOutcomeWriteStatus status)
    {
        var (worker, _, _, outcomes, transport, _, _) = Build();
        outcomes.Status = status;

        DispatchWorkerResult result = await worker.RunOnceAsync(
            new DispatchWorkItem(AttemptId, "worker-1", TimeSpan.FromMinutes(5)));

        Assert.Equal(DispatchWorkerStatus.OutcomeNotPersisted, result.Status);
        Assert.False(result.Terminal);
        Assert.False(result.ReauthorizationAllowed);
        Assert.Equal(1, result.TransportCalls);
        Assert.Single(transport.Submissions);
        Assert.Single(outcomes.Writes);
        Assert.Null(result.Evidence);
        Assert.Null(result.NewlyRecordedTransportReceiptId);
    }

    [Fact]
    public async Task Evidence_fence_or_attempt_id_mismatch_does_not_surface_receipt()
    {
        var (workerByFence, _, _, outcomesByFence, transportByFence, _, _) = Build();
        outcomesByFence.EvidenceFactory = request => new PersistedAttemptEvidence(
            request.AttemptId,
            PersistedAttemptOutcome.AcceptedByTransport,
            request.Fence + 1,
            request.LeaseOwner,
            Now,
            Now.AddSeconds(30),
            Now);

        DispatchWorkerResult fenceMismatch = await workerByFence.RunOnceAsync(
            new DispatchWorkItem(AttemptId, "worker-1", TimeSpan.FromMinutes(5)));

        Assert.Equal(1, fenceMismatch.TransportCalls);
        Assert.Single(transportByFence.Submissions);
        Assert.Null(fenceMismatch.NewlyRecordedTransportReceiptId);

        var (workerById, _, _, outcomesById, transportById, _, _) = Build();
        outcomesById.EvidenceFactory = request => new PersistedAttemptEvidence(
            Guid.NewGuid(),
            PersistedAttemptOutcome.AcceptedByTransport,
            request.Fence,
            request.LeaseOwner,
            Now,
            Now.AddSeconds(30),
            Now);

        DispatchWorkerResult idMismatch = await workerById.RunOnceAsync(
            new DispatchWorkItem(AttemptId, "worker-1", TimeSpan.FromMinutes(5)));

        Assert.Equal(1, idMismatch.TransportCalls);
        Assert.Single(transportById.Submissions);
        Assert.Null(idMismatch.NewlyRecordedTransportReceiptId);
    }
}