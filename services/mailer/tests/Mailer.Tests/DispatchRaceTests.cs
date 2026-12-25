using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Dispatch;
using Mailer.Application.Routing;
using Mailer.Domain.Routing;
using Mailer.Domain.Tenancy;
using Mailer.Ports;
using Mailer.Worker;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused barrier coverage for MLR-0097: the three race boundaries around dispatch admission and
/// the handoff receipt. The tests use in-memory fakes of the worker ports only - no database and
/// no transport - and assert the ordering that matters: a pause before admission prevents the call,
/// a pause after admission cannot retract an accepted handoff, and a crashed or lost receipt is
/// quarantined as Unknown with no second handoff.
/// </summary>
public sealed class DispatchRaceTests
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
        private readonly Func<Guid, bool>? _terminalGuard;
        private long _fence;

        public FakeLeaseStore(Func<Guid, bool>? terminalGuard = null) => _terminalGuard = terminalGuard;

        public int Claims { get; private set; }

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
            if (_terminalGuard is not null && _terminalGuard(attemptId))
            {
                return Task.FromResult(new AttemptLeaseClaimResult(
                    false,
                    null,
                    "The attempt is terminal and cannot be leased or requeued."));
            }

            var lease = new AttemptLeaseSnapshot(
                attemptId,
                leaseOwner,
                ++_fence,
                now.AddSeconds(30),
                false);
            LastLease = lease;
            return Task.FromResult(new AttemptLeaseClaimResult(true, lease, null));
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

        public AdmissionSnapshot? AdmissionOverride { get; set; }

        public int Reads { get; private set; }

        public Task<AttemptSnapshot?> LoadAsync(Guid attemptId, CancellationToken cancellationToken = default)
        {
            Reads++;
            return Task.FromResult(Snapshot);
        }
    }

    private sealed class FakeOutcomeStore : IAttemptOutcomeStore
    {
        public List<AttemptOutcomeWriteRequest> Writes { get; } = new();

        public IEnumerable<Guid> TerminalAttempts =>
            Writes.Where(w => w.Outcome is PersistedAttemptOutcome.AcceptedByTransport or PersistedAttemptOutcome.Unknown)
                .Select(w => w.AttemptId)
                .Distinct();

        public Task<AttemptOutcomeWriteResult> RecordOutcomeAsync(
            AttemptOutcomeWriteRequest request,
            CancellationToken cancellationToken = default)
        {
            Writes.Add(request);
            return Task.FromResult(new AttemptOutcomeWriteResult(
                AttemptOutcomeWriteStatus.Recorded,
                request.AttemptId,
                null,
                new PersistedAttemptEvidence(
                    request.AttemptId,
                    request.Outcome,
                    request.Fence,
                    request.LeaseOwner,
                    Now,
                    Now.AddSeconds(30),
                    Now)));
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

    private sealed class FakeAdmissionStore : IDispatchAdmissionStore
    {
        private readonly FakeSnapshotStore _snapshots;
        private readonly FakeLeaseStore _leases;
        private readonly FakeOutcomeStore _outcomes;

        public FakeAdmissionStore(
            FakeSnapshotStore snapshots,
            FakeLeaseStore leases,
            FakeOutcomeStore outcomes)
        {
            _snapshots = snapshots;
            _leases = leases;
            _outcomes = outcomes;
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
            return new AdmissionSnapshot(
                LeaseExists: lease is not null,
                LeaseOwner: lease?.LeaseOwner ?? request.LeaseOwner,
                Fence: lease?.Fence ?? request.Fence,
                LeaseExpiresAt: lease?.LeaseExpiresAt ?? now.AddSeconds(30),
                IsTerminal: _outcomes.TerminalAttempts.Contains(request.AttemptId),
                SuppressionMatches: Array.Empty<Mailer.Domain.Suppression.SuppressionRecord>());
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
        SubmissionResult? transportResult = null,
        Exception? transportThrow = null,
        bool terminalGuard = false)
    {
        var clock = new FixedTimeProvider(Now);
        var outcomes = new FakeOutcomeStore();
        var leases = new FakeLeaseStore(
            terminalGuard ? id => outcomes.TerminalAttempts.Contains(id) : null);
        var snapshots = new FakeSnapshotStore { Snapshot = Snapshot() };
        var transport = new FakeTransport
        {
            Result = transportResult ?? new SubmissionResult
            {
                Outcome = SubmissionOutcome.AcceptedByTransport,
                TransportInstanceId = Route.InstanceId,
                TransportReceiptId = "receipt-1"
            },
            Throw = transportThrow
        };
        var pauses = new RoutePauseService(clock);
        var health = new RouteHealthService(clock);
        var worker = new DispatchWorker(
            leases,
            snapshots,
            new FakeAdmissionStore(snapshots, leases, outcomes),
            transport,
            outcomes,
            pauses,
            health,
            clock);
        return (worker, leases, snapshots, outcomes, transport, pauses, health);
    }

    private static DispatchWorkItem Item(string owner, long fence) =>
        new(AttemptId, owner, TimeSpan.FromMinutes(5));

    [Fact]
    public async Task Pause_before_admission_prevents_the_call_and_writes_nothing()
    {
        var (worker, _, _, outcomes, transport, pauses, _) = Build();
        pauses.PauseRoute(Route, "operator-1", "maintenance", Now);

        DispatchWorkerResult result = await worker.RunOnceAsync(Item("worker-1", 1));

        Assert.Equal(DispatchWorkerStatus.Denied, result.Status);
        Assert.False(result.TransportAttempted);
        Assert.Equal(0, result.TransportCalls);
        Assert.Empty(transport.Submissions);
        Assert.Empty(outcomes.Writes);
        Assert.Contains("paused", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pause_after_admission_cannot_recall_an_accepted_handoff()
    {
        var (worker, _, snapshots, outcomes, transport, pauses, _) = Build();

        DispatchWorkerResult accepted = await worker.RunOnceAsync(Item("worker-1", 1));

        Assert.Equal(DispatchWorkerStatus.Accepted, accepted.Status);
        Assert.Equal(1, accepted.TransportCalls);
        Assert.Single(transport.Submissions);
        Assert.Single(outcomes.Writes);
        Assert.Equal(PersistedAttemptOutcome.AcceptedByTransport, outcomes.Writes[0].Outcome);

        // The pause arrives after the transport accepted the message. A duplicate delivery with a
        // fresh lease must not retract or re-send it.
        pauses.PauseRoute(Route, "operator-1", "incident-review", Now);
        snapshots.AdmissionOverride = new AdmissionSnapshot(
            LeaseExists: true,
            LeaseOwner: "worker-2",
            Fence: 2,
            LeaseExpiresAt: Now.AddSeconds(30),
            IsTerminal: false,
            SuppressionMatches: Array.Empty<Mailer.Domain.Suppression.SuppressionRecord>());

        DispatchWorkerResult duplicate = await worker.RunOnceAsync(Item("worker-2", 2));

        Assert.Equal(DispatchWorkerStatus.Denied, duplicate.Status);
        Assert.False(duplicate.TransportAttempted);
        Assert.Single(transport.Submissions);
        Assert.Single(outcomes.Writes);
        Assert.Equal(PersistedAttemptOutcome.AcceptedByTransport, outcomes.Writes[0].Outcome);
        Assert.Equal(1, accepted.TransportCalls);
        Assert.Contains("paused", duplicate.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Crash_after_submission_is_unknown_and_redelivery_does_not_resend()
    {
        var (worker, _, _, outcomes, transport, _, _) = Build(
            transportThrow: new InvalidOperationException("worker crashed after submitting"),
            terminalGuard: true);

        DispatchWorkerResult crashed = await worker.RunOnceAsync(Item("worker-1", 1));

        Assert.Equal(DispatchWorkerStatus.Unknown, crashed.Status);
        Assert.True(crashed.Terminal);
        Assert.Equal(1, crashed.TransportCalls);
        Assert.Single(transport.Submissions);
        Assert.Single(outcomes.Writes);
        Assert.Equal(PersistedAttemptOutcome.Unknown, outcomes.Writes[0].Outcome);
        Assert.False(crashed.ReauthorizationAllowed);
        Assert.Null(crashed.Retry);

        // The lease is gone with the crashed worker; the next delivery cannot claim the terminal
        // attempt, so there is no second handoff and no second receipt.
        DispatchWorkerResult redelivery = await worker.RunOnceAsync(Item("worker-2", 2));

        Assert.Equal(DispatchWorkerStatus.NotLeased, redelivery.Status);
        Assert.False(redelivery.TransportAttempted);
        Assert.Single(transport.Submissions);
        Assert.Single(outcomes.Writes);
        Assert.Equal(PersistedAttemptOutcome.Unknown, outcomes.Writes[0].Outcome);
    }

    [Fact]
    public async Task Lost_receipt_unknown_is_quarantined_and_redelivery_does_not_resend()
    {
        var (worker, _, _, outcomes, transport, _, _) = Build(
            transportResult: new SubmissionResult
            {
                Outcome = SubmissionOutcome.Unknown,
                TransportInstanceId = Route.InstanceId
            },
            terminalGuard: true);

        DispatchWorkerResult unknown = await worker.RunOnceAsync(Item("worker-1", 1));

        Assert.Equal(DispatchWorkerStatus.Unknown, unknown.Status);
        Assert.True(unknown.Terminal);
        Assert.Equal(1, unknown.TransportCalls);
        Assert.Single(transport.Submissions);
        Assert.Single(outcomes.Writes);
        Assert.Equal(PersistedAttemptOutcome.Unknown, outcomes.Writes[0].Outcome);
        Assert.False(unknown.ReauthorizationAllowed);
        Assert.Null(unknown.Retry);

        DispatchWorkerResult redelivery = await worker.RunOnceAsync(Item("worker-2", 2));

        Assert.Equal(DispatchWorkerStatus.NotLeased, redelivery.Status);
        Assert.False(redelivery.TransportAttempted);
        Assert.Single(transport.Submissions);
        Assert.Single(outcomes.Writes);
        Assert.Equal(PersistedAttemptOutcome.Unknown, outcomes.Writes[0].Outcome);
    }
}