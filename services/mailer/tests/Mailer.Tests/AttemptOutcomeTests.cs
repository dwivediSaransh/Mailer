using System;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Ports;
using Xunit;

using App = Mailer.Application.Dispatch;
using Persist = Mailer.Persistence.PostgreSql;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for durable attempt outcome transitions. Accepted and Unknown are terminal
/// and persist through the fenced lease store with the row's evidence; a duplicate or stale write
/// never overwrites the row; neither terminal outcome reauthorizes a retry; and only a proven
/// preacceptance transient non-acceptance with an explicit resend authorization returns a bounded
/// retry schedule. Runs on a disposable PostgreSQL instance with the versioned 001-005 schema; no
/// live mail and no transport.
/// </summary>
public sealed class AttemptOutcomeTests : IClassFixture<AttemptLeaseFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 9, 0, 0, TimeSpan.Zero);

    private static readonly DateTimeOffset WindowEnd = Now.AddHours(4);

    private readonly AttemptLeaseFixture _fixture;

    public AttemptOutcomeTests(AttemptLeaseFixture fixture) => _fixture = fixture;

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class StoreAdapter : App.IAttemptOutcomeStore
    {
        private readonly Persist.MailerDbContext _context;

        public StoreAdapter(Persist.MailerDbContext context) => _context = context;

        public async Task<App.AttemptOutcomeWriteResult> RecordOutcomeAsync(
            App.AttemptOutcomeWriteRequest request,
            CancellationToken cancellationToken = default)
        {
            var store = new Persist.AttemptOutcomeStore(_context);
            var write = await store.RecordOutcomeAsync(
                new Persist.AttemptOutcomeWriteRequest(
                    request.AttemptId,
                    request.Fence,
                    request.LeaseOwner,
                    request.ObservedAt,
                    request.Outcome == App.PersistedAttemptOutcome.AcceptedByTransport
                        ? Persist.PersistedAttemptOutcome.AcceptedByTransport
                        : Persist.PersistedAttemptOutcome.Unknown,
                    request.Result),
                cancellationToken).ConfigureAwait(false);

            return new App.AttemptOutcomeWriteResult(
                write.Status switch
                {
                    Persist.AttemptOutcomeWriteStatus.Recorded => App.AttemptOutcomeWriteStatus.Recorded,
                    Persist.AttemptOutcomeWriteStatus.AlreadyRecorded => App.AttemptOutcomeWriteStatus.AlreadyRecorded,
                    Persist.AttemptOutcomeWriteStatus.LeaseLost => App.AttemptOutcomeWriteStatus.LeaseLost,
                    _ => App.AttemptOutcomeWriteStatus.Rejected
                },
                write.AttemptId,
                write.Reason,
                write.Evidence is null
                    ? null
                    : new App.PersistedAttemptEvidence(
                        write.Evidence.AttemptId,
                        write.Evidence.Outcome == Persist.PersistedAttemptOutcome.AcceptedByTransport
                            ? App.PersistedAttemptOutcome.AcceptedByTransport
                            : App.PersistedAttemptOutcome.Unknown,
                        write.Evidence.Fence,
                        write.Evidence.LeaseOwner,
                        write.Evidence.ClaimedAt,
                        write.Evidence.LeaseExpiresAt,
                        write.Evidence.CompletedAt));
        }
    }

    private static SubmissionResult Accepted(string receipt = "receipt-1") => new()
    {
        Outcome = SubmissionOutcome.AcceptedByTransport,
        TransportInstanceId = "transport-1",
        TransportReceiptId = receipt,
        PhaseEvidence = "handoff"
    };

    private static SubmissionResult Unknown() => new()
    {
        Outcome = SubmissionOutcome.Unknown,
        TransportInstanceId = "transport-1",
        PhaseEvidence = "timeout-after-submit"
    };

    private static SubmissionResult Transient() => new()
    {
        Outcome = SubmissionOutcome.NotAcceptedTransient,
        TransportInstanceId = "transport-1",
        ProviderDiagnostic = "451 temporary failure",
        RetryAfter = TimeSpan.FromSeconds(30)
    };

    private static App.AttemptOutcomeObservation Observation(
        Guid attempt,
        long fence,
        string owner,
        DateTimeOffset observedAt,
        int attemptNumber,
        SubmissionResult result,
        bool resendAuthorized,
        DateTimeOffset? expiresAt = null) =>
        new(attempt, fence, owner, observedAt, attemptNumber, result, resendAuthorized,
            expiresAt ?? observedAt.AddHours(1));

    private async Task<Persist.AttemptLeaseResult> ClaimAsync(Guid attempt, string owner, DateTimeOffset now) =>
        await new Persist.AttemptLeaseStore(_fixture.CreateContext())
            .ClaimAsync(attempt, owner, TimeSpan.FromSeconds(30), now)
            .ConfigureAwait(false);

    private async Task<App.AttemptOutcomeTransition> Apply(App.AttemptOutcomeObservation observation) =>
        await App.AttemptOutcomeService.ApplyAsync(
            observation,
            new StoreAdapter(_fixture.CreateContext()),
            new FixedTimeProvider(observation.ObservedAt),
            new Random(1234),
            null,
            CancellationToken.None).ConfigureAwait(false);

    private async Task<long> ScalarAsync(string sql) => await _fixture.ScalarAsync(sql).ConfigureAwait(false);

    [Fact]
    public async Task Open_Attempt_Has_No_Outcome_And_Can_Later_Record_Unknown()
    {
        var attempt = Guid.NewGuid();
        await using var context = _fixture.CreateContext();
        var leases = new Persist.AttemptLeaseStore(context);
        var outcomes = new Persist.AttemptOutcomeStore(context);
        Assert.Null(await outcomes.GetOutcomeAsync(attempt));

        var claim = await leases.ClaimAsync(attempt, "worker-1", TimeSpan.FromSeconds(30), Now);
        Assert.True(claim.IsClaimed);
        var held = Assert.IsType<Persist.AttemptLease>(claim.Lease);

        Assert.Null(await outcomes.GetOutcomeAsync(attempt));
        Assert.Equal(held, await leases.GetLeaseAsync(attempt));

        var recorded = await outcomes.RecordOutcomeAsync(new Persist.AttemptOutcomeWriteRequest(
            attempt, held.Fence, held.LeaseOwner, Now.AddSeconds(1), Persist.PersistedAttemptOutcome.Unknown, Unknown()));
        Assert.Equal(Persist.AttemptOutcomeWriteStatus.Recorded, recorded.Status);
        var stored = Assert.IsType<Persist.PersistedAttemptEvidence>(await outcomes.GetOutcomeAsync(attempt));
        Assert.Equal(Persist.PersistedAttemptOutcome.Unknown, stored.Outcome);
        Assert.Equal(held.Fence, stored.Fence);
        Assert.Equal(held.LeaseOwner, stored.LeaseOwner);
    }

    [Fact]
    public async Task Accepted_Is_Persisted_With_Evidence_And_Never_Reauthorizes()
    {
        var attempt = Guid.NewGuid();
        var claimed = await ClaimAsync(attempt, "worker-1", Now);
        Assert.True(claimed.IsClaimed);

        var transition = await Apply(Observation(
            attempt,
            claimed.Lease!.Fence,
            "worker-1",
            Now,
            attemptNumber: 1,
            Accepted(),
            resendAuthorized: false));

        Assert.Equal(App.AttemptTransitionKind.PersistAccepted, transition.Kind);
        Assert.True(transition.Terminal);
        Assert.False(transition.Quarantined);
        Assert.False(transition.ReauthorizationAllowed);
        Assert.NotNull(transition.Evidence);
        Assert.Equal("receipt-1", transition.NewlyRecordedTransportReceiptId);
        Assert.Equal(App.PersistedAttemptOutcome.AcceptedByTransport, transition.Evidence!.Outcome);
        Assert.Equal(claimed.Lease.Fence, transition.Evidence.Fence);
        Assert.Equal("worker-1", transition.Evidence.LeaseOwner);
        Assert.Equal(Now, transition.Evidence.CompletedAt);
        Assert.Equal(Now, transition.Evidence.ClaimedAt);
        Assert.Equal(Now + TimeSpan.FromSeconds(30), transition.Evidence.LeaseExpiresAt);

        Assert.Equal(1, await ScalarAsync(
            "SELECT count(*) FROM mailer_attempt_leases WHERE attempt_id = '%s' AND terminal_outcome = 0"
                .Replace("%s", attempt.ToString("D"))));
        Assert.Equal(0, await ScalarAsync(
            "SELECT count(*) FROM mailer_attempt_leases WHERE attempt_id = '%s' AND terminal_outcome = 2"
                .Replace("%s", attempt.ToString("D"))));

        await using var context = _fixture.CreateContext();
        var stored = await new Persist.AttemptOutcomeStore(context).GetOutcomeAsync(attempt);
        Assert.NotNull(stored);
        Assert.Equal(Persist.PersistedAttemptOutcome.AcceptedByTransport, stored!.Outcome);
        Assert.Equal(claimed.Lease.Fence, stored.Fence);
        Assert.Equal(Now, stored.CompletedAt);
    }

    [Fact]
    public async Task Unknown_Is_Persisted_As_Quarantined_And_A_Duplicate_Accepted_Does_Not_Overwrite()
    {
        var attempt = Guid.NewGuid();
        var claimed = await ClaimAsync(attempt, "worker-1", Now);
        Assert.True(claimed.IsClaimed);

        var first = await Apply(Observation(
            attempt,
            claimed.Lease!.Fence,
            "worker-1",
            Now,
            attemptNumber: 1,
            Unknown(),
            resendAuthorized: false));

        Assert.Equal(App.AttemptTransitionKind.PersistUnknown, first.Kind);
        Assert.True(first.Terminal);
        Assert.True(first.Quarantined);
        Assert.False(first.ReauthorizationAllowed);
        Assert.NotNull(first.Evidence);
        Assert.Equal(App.PersistedAttemptOutcome.Unknown, first.Evidence!.Outcome);

        // A duplicate Accepted with the same fence is discarded; the durable Unknown wins.
        var duplicate = await Apply(Observation(
            attempt,
            claimed.Lease.Fence,
            "worker-1",
            Now.AddSeconds(1),
            attemptNumber: 1,
            Accepted(),
            resendAuthorized: false));

        Assert.Equal(App.AttemptTransitionKind.PersistUnknown, duplicate.Kind);
        Assert.False(duplicate.ReauthorizationAllowed);
        Assert.NotNull(duplicate.Evidence);
        Assert.Equal(App.PersistedAttemptOutcome.Unknown, duplicate.Evidence!.Outcome);
        Assert.Null(duplicate.NewlyRecordedTransportReceiptId);
        Assert.Contains("already terminal", duplicate.Reason, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(1, await ScalarAsync(
            "SELECT count(*) FROM mailer_attempt_leases WHERE attempt_id = '%s' AND terminal_outcome = 2"
                .Replace("%s", attempt.ToString("D"))));
        Assert.Equal(0, await ScalarAsync(
            "SELECT count(*) FROM mailer_attempt_leases WHERE attempt_id = '%s' AND terminal_outcome = 0"
                .Replace("%s", attempt.ToString("D"))));
    }

    [Fact]
    public async Task Accepted_With_A_Contradictory_Resend_Flag_Is_Rejected_Without_Writing()
    {
        var attempt = Guid.NewGuid();

        var transition = await Apply(Observation(
            attempt,
            fence: 1,
            owner: "worker-1",
            observedAt: Now,
            attemptNumber: 1,
            Accepted(),
            resendAuthorized: true));

        Assert.Equal(App.AttemptTransitionKind.Rejected, transition.Kind);
        Assert.False(transition.ReauthorizationAllowed);
        Assert.Null(transition.Evidence);
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM mailer_attempt_leases"));
    }

    [Fact]
    public async Task Unknown_With_A_Transport_Receipt_Is_Rejected_Without_Writing()
    {
        var attempt = Guid.NewGuid();
        var result = new SubmissionResult
        {
            Outcome = SubmissionOutcome.Unknown,
            TransportInstanceId = "transport-1",
            TransportReceiptId = "receipt-1"
        };

        var transition = await Apply(Observation(
            attempt,
            fence: 1,
            owner: "worker-1",
            observedAt: Now,
            attemptNumber: 1,
            result,
            resendAuthorized: false));

        Assert.Equal(App.AttemptTransitionKind.Rejected, transition.Kind);
        Assert.Null(transition.Evidence);
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM mailer_attempt_leases"));
    }

    [Fact]
    public async Task Accepted_Without_A_Transport_Receipt_Is_Rejected_Without_Writing()
    {
        var attempt = Guid.NewGuid();
        var result = new SubmissionResult
        {
            Outcome = SubmissionOutcome.AcceptedByTransport,
            TransportInstanceId = "transport-1"
        };

        var transition = await Apply(Observation(
            attempt,
            fence: 1,
            owner: "worker-1",
            observedAt: Now,
            attemptNumber: 1,
            result,
            resendAuthorized: false));

        Assert.Equal(App.AttemptTransitionKind.Rejected, transition.Kind);
        Assert.Null(transition.Evidence);
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM mailer_attempt_leases"));
    }

    [Fact]
    public async Task A_Stale_Fence_Is_Fenced_Off_And_The_Current_Fence_Still_Records()
    {
        var attempt = Guid.NewGuid();
        var claimed = await ClaimAsync(attempt, "worker-1", Now);
        Assert.True(claimed.IsClaimed);

        var stale = await Apply(Observation(
            attempt,
            fence: 999,
            owner: "worker-1",
            observedAt: Now,
            attemptNumber: 1,
            Accepted(),
            resendAuthorized: false));

        Assert.Equal(App.AttemptTransitionKind.Rejected, stale.Kind);
        Assert.False(stale.ReauthorizationAllowed);
        Assert.Null(stale.Evidence);
        Assert.Equal(0, await ScalarAsync(
            "SELECT count(*) FROM mailer_attempt_leases WHERE attempt_id = '%s' AND state = 1"
                .Replace("%s", attempt.ToString("D"))));

        var current = await Apply(Observation(
            attempt,
            claimed.Lease!.Fence,
            "worker-1",
            Now,
            attemptNumber: 1,
            Accepted(),
            resendAuthorized: false));

        Assert.Equal(App.AttemptTransitionKind.PersistAccepted, current.Kind);
        Assert.NotNull(current.Evidence);
        Assert.Equal(claimed.Lease.Fence, current.Evidence!.Fence);
        Assert.Equal(1, await ScalarAsync(
            "SELECT count(*) FROM mailer_attempt_leases WHERE attempt_id = '%s' AND terminal_outcome = 0"
                .Replace("%s", attempt.ToString("D"))));
    }

    [Fact]
    public async Task ProvenNotAcceptedTransient_With_Authorization_Reauthorizes_And_Persists_No_Terminal_Row()
    {
        var attempt = Guid.NewGuid();
        var claimed = await ClaimAsync(attempt, "worker-1", Now);
        Assert.True(claimed.IsClaimed);

        var transition = await Apply(Observation(
            attempt,
            claimed.Lease!.Fence,
            "worker-1",
            Now,
            attemptNumber: 1,
            Transient(),
            resendAuthorized: true,
            expiresAt: WindowEnd));

        Assert.Equal(App.AttemptTransitionKind.Retry, transition.Kind);
        Assert.True(transition.ReauthorizationAllowed);
        Assert.False(transition.Terminal);
        Assert.NotNull(transition.Retry);
        Assert.True(transition.Retry!.IsRetry);
        Assert.Equal(2, transition.Retry.AttemptNumber);
        Assert.NotNull(transition.Retry.NextAttemptAt);
        Assert.True(transition.Retry.NextAttemptAt!.Value > Now);
        Assert.True(transition.Retry.NextAttemptAt.Value <= WindowEnd);
        Assert.Null(transition.Evidence);

        Assert.Equal(0, await ScalarAsync(
            "SELECT count(*) FROM mailer_attempt_leases WHERE attempt_id = '%s' AND state = 1"
                .Replace("%s", attempt.ToString("D"))));
    }

    [Fact]
    public async Task Transient_Without_Authorization_Does_Not_Reauthorize_Or_Persist()
    {
        var attempt = Guid.NewGuid();
        var claimed = await ClaimAsync(attempt, "worker-1", Now);
        Assert.True(claimed.IsClaimed);

        var transition = await Apply(Observation(
            attempt,
            claimed.Lease!.Fence,
            "worker-1",
            Now,
            attemptNumber: 1,
            Transient(),
            resendAuthorized: false));

        Assert.Equal(App.AttemptTransitionKind.DoNotRetry, transition.Kind);
        Assert.False(transition.ReauthorizationAllowed);
        Assert.Null(transition.Retry);
        Assert.Null(transition.Evidence);
        Assert.Equal(0, await ScalarAsync(
            "SELECT count(*) FROM mailer_attempt_leases WHERE attempt_id = '%s' AND state = 1"
                .Replace("%s", attempt.ToString("D"))));
    }

    [Fact]
    public async Task Permanent_And_Policy_Blocked_Never_Reauthorize()
    {
        var permanent = Guid.NewGuid();
        var claimedPermanent = await ClaimAsync(permanent, "worker-1", Now);
        var policy = Guid.NewGuid();
        var claimedPolicy = await ClaimAsync(policy, "worker-1", Now);

        var permanentTransition = await Apply(Observation(
            permanent,
            claimedPermanent.Lease!.Fence,
            "worker-1",
            Now,
            attemptNumber: 1,
            new SubmissionResult
            {
                Outcome = SubmissionOutcome.NotAcceptedPermanent,
                TransportInstanceId = "transport-1",
                ProviderDiagnostic = "550 no such user"
            },
            resendAuthorized: false));

        var policyTransition = await Apply(Observation(
            policy,
            claimedPolicy.Lease!.Fence,
            "worker-1",
            Now,
            attemptNumber: 1,
            new SubmissionResult
            {
                Outcome = SubmissionOutcome.PolicyBlocked,
                TransportInstanceId = "transport-1"
            },
            resendAuthorized: false));

        Assert.Equal(App.AttemptTransitionKind.DoNotRetry, permanentTransition.Kind);
        Assert.Equal(App.AttemptTransitionKind.DoNotRetry, policyTransition.Kind);
        Assert.False(permanentTransition.ReauthorizationAllowed);
        Assert.False(policyTransition.ReauthorizationAllowed);
        Assert.Null(permanentTransition.Evidence);
        Assert.Null(policyTransition.Evidence);
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM mailer_attempt_leases WHERE state = 1"));
    }

    [Fact]
    public async Task The_Store_Rejects_An_Outcome_Outside_Accepted_Or_Unknown()
    {
        await using var context = _fixture.CreateContext();
        var store = new Persist.AttemptOutcomeStore(context);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.RecordOutcomeAsync(
            new Persist.AttemptOutcomeWriteRequest(
                Guid.NewGuid(),
                1,
                "worker-1",
                Now,
                (Persist.PersistedAttemptOutcome)99,
                Accepted())));
    }
}

/// <summary>
/// Pure in-memory receipt propagation tests for <see cref="App.AttemptOutcomeService"/>.
/// No database and no transport are used.
/// </summary>
public sealed class AttemptOutcomeReceiptTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 9, 0, 0, TimeSpan.Zero);

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class StubOutcomeStore(App.AttemptOutcomeWriteResult result) : App.IAttemptOutcomeStore
    {
        public Task<App.AttemptOutcomeWriteResult> RecordOutcomeAsync(
            App.AttemptOutcomeWriteRequest request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(result);
    }

    private static SubmissionResult Accepted(string receipt = "receipt-new-1") => new()
    {
        Outcome = SubmissionOutcome.AcceptedByTransport,
        TransportInstanceId = "transport-1",
        TransportReceiptId = receipt,
        PhaseEvidence = "handoff"
    };

    private static SubmissionResult Unknown() => new()
    {
        Outcome = SubmissionOutcome.Unknown,
        TransportInstanceId = "transport-1",
        PhaseEvidence = "timeout-after-submit"
    };

    private static App.AttemptOutcomeObservation Observation(
        Guid attemptId,
        long fence,
        SubmissionResult result) =>
        new(attemptId, fence, "worker-1", Now, 1, result, ResendAuthorized: false, Now.AddHours(1));

    private static App.PersistedAttemptEvidence Evidence(
        Guid attemptId,
        long fence,
        App.PersistedAttemptOutcome outcome) =>
        new(attemptId, outcome, fence, "worker-1", Now, Now.AddSeconds(30), Now);

    [Fact]
    public async Task New_accepted_evidence_surfaces_the_opaque_receipt()
    {
        var attemptId = Guid.NewGuid();
        var observation = Observation(attemptId, fence: 3, Accepted("opaque-receipt-123"));
        var write = new App.AttemptOutcomeWriteResult(
            App.AttemptOutcomeWriteStatus.Recorded,
            attemptId,
            null,
            Evidence(attemptId, fence: 3, App.PersistedAttemptOutcome.AcceptedByTransport));

        Assert.Equal(
            "opaque-receipt-123",
            App.AttemptOutcomeService.ResolveNewlyRecordedTransportReceiptId(observation, write));

        var transition = await App.AttemptOutcomeService.ApplyAsync(
            observation,
            new StubOutcomeStore(write),
            new FixedTimeProvider(Now),
            new Random(1));

        Assert.Equal(App.AttemptTransitionKind.PersistAccepted, transition.Kind);
        Assert.Equal("opaque-receipt-123", transition.NewlyRecordedTransportReceiptId);
    }

    [Fact]
    public async Task Already_recorded_accepted_and_unknown_do_not_surface_receipt()
    {
        var attemptId = Guid.NewGuid();
        var observation = Observation(attemptId, fence: 2, Accepted("replay-receipt"));

        var existingAccepted = new App.AttemptOutcomeWriteResult(
            App.AttemptOutcomeWriteStatus.AlreadyRecorded,
            attemptId,
            "already terminal",
            Evidence(attemptId, fence: 2, App.PersistedAttemptOutcome.AcceptedByTransport));

        Assert.Null(App.AttemptOutcomeService.ResolveNewlyRecordedTransportReceiptId(observation, existingAccepted));

        var acceptedTransition = await App.AttemptOutcomeService.ApplyAsync(
            observation,
            new StubOutcomeStore(existingAccepted),
            new FixedTimeProvider(Now),
            new Random(1));

        Assert.Equal(App.AttemptTransitionKind.PersistAccepted, acceptedTransition.Kind);
        Assert.Null(acceptedTransition.NewlyRecordedTransportReceiptId);

        var existingUnknown = new App.AttemptOutcomeWriteResult(
            App.AttemptOutcomeWriteStatus.AlreadyRecorded,
            attemptId,
            "already terminal",
            Evidence(attemptId, fence: 2, App.PersistedAttemptOutcome.Unknown));

        Assert.Null(App.AttemptOutcomeService.ResolveNewlyRecordedTransportReceiptId(observation, existingUnknown));

        var unknownTransition = await App.AttemptOutcomeService.ApplyAsync(
            observation,
            new StubOutcomeStore(existingUnknown),
            new FixedTimeProvider(Now),
            new Random(1));

        Assert.Equal(App.AttemptTransitionKind.PersistUnknown, unknownTransition.Kind);
        Assert.Null(unknownTransition.NewlyRecordedTransportReceiptId);
    }

    [Fact]
    public async Task Fence_or_attempt_id_mismatch_and_contradictory_outcome_do_not_surface_receipt()
    {
        var attemptId = Guid.NewGuid();
        var otherAttemptId = Guid.NewGuid();
        var observation = Observation(attemptId, fence: 4, Accepted("receipt-4"));

        var fenceMismatch = new App.AttemptOutcomeWriteResult(
            App.AttemptOutcomeWriteStatus.Recorded,
            attemptId,
            null,
            Evidence(attemptId, fence: 5, App.PersistedAttemptOutcome.AcceptedByTransport));

        Assert.Null(App.AttemptOutcomeService.ResolveNewlyRecordedTransportReceiptId(observation, fenceMismatch));

        var resultIdMismatch = new App.AttemptOutcomeWriteResult(
            App.AttemptOutcomeWriteStatus.Recorded,
            otherAttemptId,
            null,
            Evidence(attemptId, fence: 4, App.PersistedAttemptOutcome.AcceptedByTransport));

        Assert.Null(App.AttemptOutcomeService.ResolveNewlyRecordedTransportReceiptId(observation, resultIdMismatch));

        var evidenceIdMismatch = new App.AttemptOutcomeWriteResult(
            App.AttemptOutcomeWriteStatus.Recorded,
            attemptId,
            null,
            Evidence(otherAttemptId, fence: 4, App.PersistedAttemptOutcome.AcceptedByTransport));

        Assert.Null(App.AttemptOutcomeService.ResolveNewlyRecordedTransportReceiptId(observation, evidenceIdMismatch));

        var contradictoryOutcome = new App.AttemptOutcomeWriteResult(
            App.AttemptOutcomeWriteStatus.Recorded,
            attemptId,
            null,
            Evidence(attemptId, fence: 4, App.PersistedAttemptOutcome.Unknown));

        Assert.Null(App.AttemptOutcomeService.ResolveNewlyRecordedTransportReceiptId(observation, contradictoryOutcome));

        var applied = await App.AttemptOutcomeService.ApplyAsync(
            observation,
            new StubOutcomeStore(contradictoryOutcome),
            new FixedTimeProvider(Now),
            new Random(1));

        Assert.Equal(App.AttemptTransitionKind.PersistUnknown, applied.Kind);
        Assert.Null(applied.NewlyRecordedTransportReceiptId);
    }

    [Theory]
    [InlineData(App.AttemptOutcomeWriteStatus.LeaseLost)]
    [InlineData(App.AttemptOutcomeWriteStatus.Rejected)]
    [InlineData(App.AttemptOutcomeWriteStatus.Recorded)]
    public async Task Write_failure_or_missing_evidence_does_not_surface_receipt(App.AttemptOutcomeWriteStatus status)
    {
        var attemptId = Guid.NewGuid();
        var observation = Observation(attemptId, fence: 1, Accepted("receipt-fail"));
        var write = new App.AttemptOutcomeWriteResult(status, attemptId, "write failed", Evidence: null);

        Assert.Null(App.AttemptOutcomeService.ResolveNewlyRecordedTransportReceiptId(observation, write));

        var transition = await App.AttemptOutcomeService.ApplyAsync(
            observation,
            new StubOutcomeStore(write),
            new FixedTimeProvider(Now),
            new Random(1));

        Assert.Equal(App.AttemptTransitionKind.Rejected, transition.Kind);
        Assert.Null(transition.NewlyRecordedTransportReceiptId);
    }

    [Fact]
    public async Task Ambiguous_unknown_outcome_never_surfaces_receipt()
    {
        var attemptId = Guid.NewGuid();
        var observation = Observation(attemptId, fence: 1, Unknown());
        var write = new App.AttemptOutcomeWriteResult(
            App.AttemptOutcomeWriteStatus.Recorded,
            attemptId,
            null,
            Evidence(attemptId, fence: 1, App.PersistedAttemptOutcome.Unknown));

        Assert.Null(App.AttemptOutcomeService.ResolveNewlyRecordedTransportReceiptId(observation, write));

        var transition = await App.AttemptOutcomeService.ApplyAsync(
            observation,
            new StubOutcomeStore(write),
            new FixedTimeProvider(Now),
            new Random(1));

        Assert.Equal(App.AttemptTransitionKind.PersistUnknown, transition.Kind);
        Assert.Null(transition.NewlyRecordedTransportReceiptId);
    }
}
