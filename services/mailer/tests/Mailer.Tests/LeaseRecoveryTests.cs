using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Persistence.PostgreSql;
using Npgsql;
using Mailer.Ports;
using Mailer.Tests.Fixtures;
using Mailer.Worker;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for expired attempt lease recovery classification: a pre-admission lease is
/// safe for the normal claim path to take over and requeue, an ambiguous lease becomes Unknown and
/// is terminalized so no fresh worker can claim it, and a proven acceptance is recorded accepted.
/// The unit cases run on synthetic lease snapshots; the integration cases run the same decisions
/// against the real versioned 001-005 schema and the real fenced store.
/// </summary>
public sealed class LeaseRecoveryTests : IClassFixture<AttemptLeaseFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 5, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);

    private static readonly DateTimeOffset Expired = Now + Lease + TimeSpan.FromSeconds(1);

    private readonly AttemptLeaseFixture _fixture;

    public LeaseRecoveryTests(AttemptLeaseFixture fixture) => _fixture = fixture;

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    // ---------------------------------------------------------------- unit: decision table

    [Fact]
    public void Classify_PreAdmission_ExpiredLease_IsSafeToReclaim_And_Requeue_IsAllowed()
    {
        var disposition = AttemptLeaseRecovery.Classify(
            LeaseSnapshot("worker-1", 1, Expired),
            Input(Guid.NewGuid(), "worker-1", 1, AttemptHandoffObservation.PreAdmission),
            Expired);

        Assert.Equal(AttemptLeaseRecoveryDisposition.SafeToReclaim, disposition);
        Assert.True(AttemptLeaseRecovery.RequeueAllowedFor(disposition));
    }

    [Fact]
    public void Classify_ProvenNotAccepted_ExpiredLease_IsSafeToReclaim_And_Requeue_IsAllowed()
    {
        var disposition = AttemptLeaseRecovery.Classify(
            LeaseSnapshot("worker-1", 1, Expired),
            Input(Guid.NewGuid(), "worker-1", 1, AttemptHandoffObservation.ProvenNotAccepted),
            Expired);

        Assert.Equal(AttemptLeaseRecoveryDisposition.SafeToReclaim, disposition);
        Assert.True(AttemptLeaseRecovery.RequeueAllowedFor(disposition));
    }

    [Fact]
    public void Classify_Unknown_ExpiredLease_IsQuarantined_And_Never_Requeued()
    {
        var disposition = AttemptLeaseRecovery.Classify(
            LeaseSnapshot("worker-1", 1, Expired),
            Input(Guid.NewGuid(), "worker-1", 1, AttemptHandoffObservation.Unknown),
            Expired);

        Assert.Equal(AttemptLeaseRecoveryDisposition.UnknownQuarantined, disposition);
        Assert.False(AttemptLeaseRecovery.RequeueAllowedFor(disposition));
    }

    [Fact]
    public void Classify_AcceptedByTransport_ExpiredLease_IsProvenAccepted_And_Never_Requeued()
    {
        var disposition = AttemptLeaseRecovery.Classify(
            LeaseSnapshot("worker-1", 1, Expired),
            Input(Guid.NewGuid(), "worker-1", 1, AttemptHandoffObservation.AcceptedByTransport),
            Expired);

        Assert.Equal(AttemptLeaseRecoveryDisposition.ProvenAccepted, disposition);
        Assert.False(AttemptLeaseRecovery.RequeueAllowedFor(disposition));
    }

    [Fact]
    public void Classify_LiveLease_Is_NotExpired_Even_When_Observation_Is_Unknown()
    {
        var disposition = AttemptLeaseRecovery.Classify(
            LeaseSnapshot("worker-1", 1, Now + Lease),
            Input(Guid.NewGuid(), "worker-1", 1, AttemptHandoffObservation.Unknown),
            Now);

        Assert.Equal(AttemptLeaseRecoveryDisposition.NotExpired, disposition);
        Assert.False(AttemptLeaseRecovery.RequeueAllowedFor(disposition));
    }

    [Fact]
    public void Classify_TerminalLease_Is_AlreadyTerminal_And_Never_Requeued()
    {
        var disposition = AttemptLeaseRecovery.Classify(
            LeaseSnapshot("worker-1", 1, Expired, isTerminal: true),
            Input(Guid.NewGuid(), "worker-1", 1, AttemptHandoffObservation.PreAdmission),
            Expired);

        Assert.Equal(AttemptLeaseRecoveryDisposition.AlreadyTerminal, disposition);
        Assert.False(AttemptLeaseRecovery.RequeueAllowedFor(disposition));
    }

    [Fact]
    public void Classify_MissingLease_Is_NoLease_And_Never_Requeued()
    {
        var disposition = AttemptLeaseRecovery.Classify(
            null,
            Input(Guid.NewGuid(), "worker-1", 1, AttemptHandoffObservation.PreAdmission),
            Expired);

        Assert.Equal(AttemptLeaseRecoveryDisposition.NoLease, disposition);
        Assert.False(AttemptLeaseRecovery.RequeueAllowedFor(disposition));
    }

    [Fact]
    public void Classify_UndefinedObservation_Fails_Closed_To_UnknownQuarantined()
    {
        var disposition = AttemptLeaseRecovery.Classify(
            LeaseSnapshot("worker-1", 1, Expired),
            Input(Guid.NewGuid(), "worker-1", 1, (AttemptHandoffObservation)99),
            Expired);

        Assert.Equal(AttemptLeaseRecoveryDisposition.UnknownQuarantined, disposition);
        Assert.False(AttemptLeaseRecovery.RequeueAllowedFor(disposition));
    }

    // ------------------------------------------------- orchestrator: in-memory lease port

    [Fact]
    public async Task Recover_Unknown_ExpiredLease_Terminates_It_With_The_New_Fence_And_Refuses_Requeue()
    {
        var attempt = Guid.NewGuid();
        var store = StoreWith(attempt, "worker-1", 1, Expired);
        var recovery = new AttemptLeaseRecovery(store, Lease);

        var result = await recovery.RecoverAsync(
            Input(attempt, "worker-1", 1, AttemptHandoffObservation.Unknown),
            Expired);

        Assert.Equal(AttemptLeaseRecoveryDisposition.UnknownQuarantined, result.Disposition);
        Assert.False(result.RequeueAllowed);
        Assert.True(result.TerminalRecorded);
        Assert.Equal(2, result.Fence);
        Assert.Equal(AttemptLeaseRecovery.RecoveryLeaseOwner, result.LeaseOwner);
        Assert.Equal(1, store.ClaimCount);
        Assert.Equal(1, store.CompletionCount);
        Assert.Equal(AttemptRecoveryOutcome.Unknown, store.LastCompletion?.Outcome);
        Assert.Equal(2, store.LastCompletion?.Fence);

        // A fresh worker cannot take the terminalized attempt over: the quarantine is durable.
        var fresh = await store.ClaimAsync(attempt, "worker-2", Lease, Expired);
        Assert.False(fresh.IsTaken);
        Assert.Contains("terminal", fresh.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, store.ClaimCount);
        Assert.Equal(1, store.CompletionCount);
    }

    [Fact]
    public async Task Recover_PreAdmission_ExpiredLease_Makes_No_Write_And_Allows_Requeue()
    {
        var attempt = Guid.NewGuid();
        var store = StoreWith(attempt, "worker-1", 1, Expired);
        var recovery = new AttemptLeaseRecovery(store, Lease);

        var result = await recovery.RecoverAsync(
            Input(attempt, "worker-1", 1, AttemptHandoffObservation.PreAdmission),
            Expired);

        Assert.Equal(AttemptLeaseRecoveryDisposition.SafeToReclaim, result.Disposition);
        Assert.True(result.RequeueAllowed);
        Assert.False(result.TerminalRecorded);
        Assert.Equal(0, store.ClaimCount);
        Assert.Equal(0, store.CompletionCount);

        // The lease is untouched and still open, so the normal claim path takes it over at fence 2.
        var lease = await store.ReadAsync(attempt);
        Assert.NotNull(lease);
        Assert.Equal("worker-1", lease!.LeaseOwner);
        Assert.Equal(1, lease.Fence);
        Assert.False(lease.IsTerminal);

        var takeover = await store.ClaimAsync(attempt, "worker-2", Lease, Expired);
        Assert.True(takeover.IsTaken);
        Assert.Equal(2, takeover.Lease!.Fence);
        Assert.Equal("worker-2", takeover.Lease.LeaseOwner);
    }

    [Fact]
    public async Task Recover_LiveOrTerminal_Lease_Makes_No_Write_And_Does_Not_Requeue()
    {
        var live = Guid.NewGuid();
        var liveStore = StoreWith(live, "worker-1", 1, Now + Lease);
        var liveResult = await new AttemptLeaseRecovery(liveStore, Lease).RecoverAsync(
            Input(live, "worker-1", 1, AttemptHandoffObservation.Unknown),
            Now);
        Assert.Equal(AttemptLeaseRecoveryDisposition.NotExpired, liveResult.Disposition);
        Assert.False(liveResult.RequeueAllowed);
        Assert.Equal(0, liveStore.ClaimCount);
        Assert.Equal(0, liveStore.CompletionCount);

        var terminal = Guid.NewGuid();
        var terminalStore = StoreWith(terminal, "worker-1", 1, Expired, isTerminal: true);
        var terminalResult = await new AttemptLeaseRecovery(terminalStore, Lease).RecoverAsync(
            Input(terminal, "worker-1", 1, AttemptHandoffObservation.PreAdmission),
            Expired);
        Assert.Equal(AttemptLeaseRecoveryDisposition.AlreadyTerminal, terminalResult.Disposition);
        Assert.False(terminalResult.RequeueAllowed);
        Assert.Equal(0, terminalStore.ClaimCount);
        Assert.Equal(0, terminalStore.CompletionCount);
    }

    [Fact]
    public async Task Recover_AcceptedByTransport_ExpiredLease_Records_Accepted_And_Refuses_Requeue()
    {
        var attempt = Guid.NewGuid();
        var store = StoreWith(attempt, "worker-1", 1, Expired);
        var recovery = new AttemptLeaseRecovery(store, Lease);

        var result = await recovery.RecoverAsync(
            Input(attempt, "worker-1", 1, AttemptHandoffObservation.AcceptedByTransport),
            Expired);

        Assert.Equal(AttemptLeaseRecoveryDisposition.ProvenAccepted, result.Disposition);
        Assert.False(result.RequeueAllowed);
        Assert.Equal(AttemptRecoveryOutcome.AcceptedByTransport, store.LastCompletion?.Outcome);
        Assert.Equal(2, store.LastCompletion?.Fence);
    }

    // ------------------------------------------------- integration: real schema and real store

    [Fact]
    public async Task Recover_Unknown_ExpiredLease_On_The_Real_Store_Terminates_It_So_No_Fresh_Worker_Claims_It()
    {
        var attempt = Guid.NewGuid();
        var store = new AttemptLeaseStoreAdapter(new AttemptLeaseStore(_fixture.CreateContext()));
        var recovery = new AttemptLeaseRecovery(store, Lease);

        var claimed = await store.ClaimAsync(attempt, "worker-1", Lease, Now);
        Assert.True(claimed.IsTaken);
        Assert.Equal(1, claimed.Lease!.Fence);

        var result = await recovery.RecoverAsync(
            Input(attempt, "worker-1", 1, AttemptHandoffObservation.Unknown),
            Expired);

        Assert.Equal(AttemptLeaseRecoveryDisposition.UnknownQuarantined, result.Disposition);
        Assert.False(result.RequeueAllowed);
        Assert.Equal(2, result.Fence);

        var row = await _fixture.GetLeaseAsync(attempt);
        Assert.NotNull(row);
        Assert.True(row!.IsTerminal);
        Assert.Equal(2, row.Fence);
        Assert.Equal(AttemptLeaseRecovery.RecoveryLeaseOwner, row.LeaseOwner);
        Assert.Equal(2, await TerminalOutcomeAsync(attempt));

        var fresh = await store.ClaimAsync(attempt, "worker-2", Lease, Expired);
        Assert.False(fresh.IsTaken);
        Assert.Contains("terminal", fresh.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Recover_PreAdmission_ExpiredLease_On_The_Real_Store_Leaves_The_Attempt_Takeable_At_A_New_Fence()
    {
        var attempt = Guid.NewGuid();
        var store = new AttemptLeaseStoreAdapter(new AttemptLeaseStore(_fixture.CreateContext()));
        var recovery = new AttemptLeaseRecovery(store, Lease);

        var claimed = await store.ClaimAsync(attempt, "worker-1", Lease, Now);
        Assert.True(claimed.IsTaken);

        var result = await recovery.RecoverAsync(
            Input(attempt, "worker-1", 1, AttemptHandoffObservation.PreAdmission),
            Expired);

        Assert.Equal(AttemptLeaseRecoveryDisposition.SafeToReclaim, result.Disposition);
        Assert.True(result.RequeueAllowed);

        // No write by recovery: the original owner and fence are still current, and the stale fence
        // cannot complete anything once a fresh worker takes over.
        var untouched = await _fixture.GetLeaseAsync(attempt);
        Assert.NotNull(untouched);
        Assert.Equal("worker-1", untouched!.LeaseOwner);
        Assert.Equal(1, untouched.Fence);
        Assert.False(untouched.IsTerminal);

        var takeover = await store.ClaimAsync(attempt, "worker-2", Lease, Expired);
        Assert.True(takeover.IsTaken);
        Assert.Equal(2, takeover.Lease!.Fence);

        var staleCompletion = await store.CompleteAsync(attempt, AttemptRecoveryOutcome.Failed, 1, Expired);
        Assert.Equal(AttemptLeaseWriteStatus.LeaseLost, staleCompletion.Status);

        var recorded = await store.CompleteAsync(attempt, AttemptRecoveryOutcome.Failed, 2, Expired);
        Assert.Equal(AttemptLeaseWriteStatus.Recorded, recorded.Status);
        Assert.True((await _fixture.GetLeaseAsync(attempt))!.IsTerminal);
    }

    // ---------------------------------------------------------------- helpers and fakes

    private async Task<int> TerminalOutcomeAsync(Guid attemptId)
    {
        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            $"SELECT terminal_outcome FROM mailer_attempt_leases WHERE attempt_id = '{attemptId:D}'",
            connection);
        var value = await command.ExecuteScalarAsync();
        return Convert.ToInt32(value);
    }

    private static AttemptLeaseRecoveryInput Input(
        Guid attemptId,
        string leaseOwner,
        long fence,
        AttemptHandoffObservation observation) =>
        new(attemptId, leaseOwner, fence, Expired, observation);

    private static AttemptLeaseSnapshot LeaseSnapshot(
        string owner,
        long fence,
        DateTimeOffset expiresAt,
        bool isTerminal = false) =>
        new(Guid.NewGuid(), owner, fence, expiresAt, isTerminal);

    private static FakeLeaseStore StoreWith(
        Guid attemptId,
        string owner,
        long fence,
        DateTimeOffset expiresAt,
        bool isTerminal = false) =>
        new FakeLeaseStore().Seed(new AttemptLeaseSnapshot(attemptId, owner, fence, expiresAt, isTerminal));

    private sealed class FakeLeaseStore : IAttemptLeaseStore
    {
        private readonly Dictionary<Guid, AttemptLeaseSnapshot> _leases = new();

        public FakeLeaseStore Seed(AttemptLeaseSnapshot snapshot)
        {
            _leases[snapshot.AttemptId] = snapshot;
            return this;
        }

        public int ClaimCount { get; private set; }

        public int CompletionCount { get; private set; }

        public (Guid AttemptId, AttemptRecoveryOutcome Outcome, long Fence)? LastCompletion { get; private set; }

        public Task<AttemptLeaseSnapshot?> ReadAsync(Guid attemptId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_leases.TryGetValue(attemptId, out var lease) ? lease : null);

        public Task<AttemptLeaseClaimResult> ClaimAsync(
            Guid attemptId,
            string leaseOwner,
            TimeSpan leaseDuration,
            DateTimeOffset now,
            CancellationToken cancellationToken = default)
        {
            ClaimCount++;

            if (!_leases.TryGetValue(attemptId, out var lease))
            {
                return Task.FromResult(new AttemptLeaseClaimResult(false, null, "The attempt does not exist."));
            }

            if (lease.IsTerminal)
            {
                return Task.FromResult(new AttemptLeaseClaimResult(
                    false, null, "The attempt is already terminal and cannot be leased again."));
            }

            if (lease.LeaseExpiresAt > now)
            {
                return Task.FromResult(new AttemptLeaseClaimResult(
                    false, null, "The attempt is held by another worker for the remainder of its lease."));
            }

            if (lease.LeaseOwner == leaseOwner)
            {
                return Task.FromResult(new AttemptLeaseClaimResult(
                    false, null, "The caller holds a stale lease and cannot claim a new lease; a fresh worker must take over."));
            }

            var next = lease with
            {
                LeaseOwner = leaseOwner,
                Fence = lease.Fence + 1,
                LeaseExpiresAt = now + leaseDuration,
                IsTerminal = false
            };

            _leases[attemptId] = next;

            return Task.FromResult(new AttemptLeaseClaimResult(true, next, null));
        }

        public Task<AttemptLeaseWriteResult> CompleteAsync(
            Guid attemptId,
            AttemptRecoveryOutcome outcome,
            long fence,
            DateTimeOffset now,
            CancellationToken cancellationToken = default)
        {
            CompletionCount++;

            if (!_leases.TryGetValue(attemptId, out var lease))
            {
                return Task.FromResult(new AttemptLeaseWriteResult(AttemptLeaseWriteStatus.Rejected, "The attempt does not exist."));
            }

            if (lease.IsTerminal)
            {
                return Task.FromResult(new AttemptLeaseWriteResult(AttemptLeaseWriteStatus.AlreadyRecorded, "The attempt is already terminal."));
            }

            if (lease.Fence != fence)
            {
                return Task.FromResult(new AttemptLeaseWriteResult(AttemptLeaseWriteStatus.LeaseLost, "The fence was superseded."));
            }

            if (lease.LeaseExpiresAt <= now)
            {
                return Task.FromResult(new AttemptLeaseWriteResult(AttemptLeaseWriteStatus.LeaseLost, "The lease expired."));
            }

            _leases[attemptId] = lease with { IsTerminal = true };
            LastCompletion = (attemptId, outcome, fence);

            return Task.FromResult(new AttemptLeaseWriteResult(AttemptLeaseWriteStatus.Recorded, null));
        }
    }

    /// <summary>Adapts the real Postgres lease store to the worker port, mapping typed outcomes.</summary>
    private sealed class AttemptLeaseStoreAdapter : IAttemptLeaseStore
    {
        private readonly AttemptLeaseStore _store;

        public AttemptLeaseStoreAdapter(AttemptLeaseStore store) => _store = store;

        public async Task<AttemptLeaseSnapshot?> ReadAsync(Guid attemptId, CancellationToken cancellationToken = default)
        {
            var lease = await _store.GetLeaseAsync(attemptId, cancellationToken).ConfigureAwait(false);
            return lease is null ? null : Map(lease);
        }

        public async Task<AttemptLeaseClaimResult> ClaimAsync(
            Guid attemptId,
            string leaseOwner,
            TimeSpan leaseDuration,
            DateTimeOffset now,
            CancellationToken cancellationToken = default)
        {
            var claimed = await _store
                .ClaimAsync(attemptId, leaseOwner, leaseDuration, now, cancellationToken)
                .ConfigureAwait(false);

            return new AttemptLeaseClaimResult(
                claimed.IsClaimed,
                claimed.Lease is null ? null : Map(claimed.Lease),
                claimed.Reason);
        }

        public async Task<AttemptLeaseWriteResult> CompleteAsync(
            Guid attemptId,
            AttemptRecoveryOutcome outcome,
            long fence,
            DateTimeOffset now,
            CancellationToken cancellationToken = default)
        {
            var completed = await _store
                .CompleteAsync(new AttemptCompletionRequest(attemptId, ToPersistence(outcome), fence), now, cancellationToken)
                .ConfigureAwait(false);

            return new AttemptLeaseWriteResult(MapWrite(completed.Status), completed.Reason);
        }

        private static AttemptLeaseSnapshot? Map(AttemptLease lease) =>
            new(lease.AttemptId, lease.LeaseOwner, lease.Fence, lease.LeaseExpiresAt, lease.IsTerminal);

        private static AttemptCompletion ToPersistence(AttemptRecoveryOutcome outcome) => outcome switch
        {
            AttemptRecoveryOutcome.AcceptedByTransport => AttemptCompletion.AcceptedByTransport,
            AttemptRecoveryOutcome.Failed => AttemptCompletion.Failed,
            _ => AttemptCompletion.Unknown
        };

        private static AttemptLeaseWriteStatus MapWrite(AttemptCompletionStatus status) => status switch
        {
            AttemptCompletionStatus.Recorded => AttemptLeaseWriteStatus.Recorded,
            AttemptCompletionStatus.LeaseLost => AttemptLeaseWriteStatus.LeaseLost,
            AttemptCompletionStatus.AlreadyRecorded => AttemptLeaseWriteStatus.AlreadyRecorded,
            _ => AttemptLeaseWriteStatus.Rejected
        };
    }
}