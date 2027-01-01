using System;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Dispatch;
using Mailer.Application.Routing;
using Mailer.Domain.Routing;
using Mailer.Ports;
using Microsoft.EntityFrameworkCore;
using Postgres = Mailer.Persistence.PostgreSql;

namespace Mailer.Worker.Hosting;

/// <summary>Result of recovering an expired submit-fenced attempt without invoking transport.</summary>
public sealed record MarkedAttemptRecoveryResult(
    bool Recovered,
    Guid AttemptId,
    long? Fence,
    string? LeaseOwner,
    AttemptOutcomeWriteStatus? WriteStatus,
    PersistedAttemptEvidence? Evidence,
    string? Reason);

/// <summary>
/// PostgreSQL adapter and explicit guarded composition for pre-transport submit fencing and
/// recovery of expired marked attempt leases. Every database operation uses a short-lived context
/// and commits outside any transport call.
/// </summary>
public sealed class PostgresAttemptSubmitFence : IAttemptSubmitFence
{
    private readonly IDbContextFactory<Postgres.MailerDbContext> _contexts;
    private readonly TimeProvider _clock;

    public PostgresAttemptSubmitFence(
        IDbContextFactory<Postgres.MailerDbContext> contexts,
        TimeProvider? clock = null)
    {
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<AttemptSubmitFenceResult> ReserveForSubmitAsync(
        Guid attemptId,
        string leaseOwner,
        long fence,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        await using var context = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var result = await new Postgres.AttemptLeaseStore(context)
            .ReserveForSubmitAsync(attemptId, leaseOwner, fence, now, cancellationToken)
            .ConfigureAwait(false);

        return new AttemptSubmitFenceResult(result.IsReserved, result.Reason);
    }

    /// <summary>
    /// Creates an <see cref="IAttemptLeaseStore"/> backed by short-lived PostgreSQL contexts.
    /// </summary>
    public IAttemptLeaseStore CreateLeaseStore() => new PostgresLeaseStoreAdapter(_contexts);

    /// <summary>
    /// Composes a <see cref="DispatchWorker"/> wired with the real PostgreSQL lease store,
    /// durable submit fence, and atomic <see cref="Postgres.AttemptHandoffStore"/> outcome store.
    /// </summary>
    public DispatchWorker CreateGuardedWorker(
        IAttemptSnapshotStore snapshots,
        IDispatchAdmissionStore admission,
        IEmailTransport transport,
        RouteVersion route,
        string handoffNamespace,
        string callbackNamespace,
        RoutePauseService pauses,
        RouteHealthService health)
    {
        ArgumentNullException.ThrowIfNull(snapshots);
        ArgumentNullException.ThrowIfNull(admission);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(route);
        ArgumentNullException.ThrowIfNull(pauses);
        ArgumentNullException.ThrowIfNull(health);

        return new DispatchWorker(
            CreateLeaseStore(),
            snapshots,
            admission,
            transport,
            new PostgresHandoffOutcomeAdapter(_contexts, route, handoffNamespace, callbackNamespace, _clock),
            pauses,
            health,
            _clock,
            this);
    }

    /// <summary>
    /// Recovers an expired submit-fenced attempt from the authorized historical route context,
    /// verified by the durable outbox pin in <see cref="Postgres.AttemptHandoffStore"/>, before
    /// send eligibility or snapshot load and without invoking transport.
    /// </summary>
    public async Task<MarkedAttemptRecoveryResult> RecoverExpiredMarkedAttemptAsync(
        Guid attemptId,
        string recoveryOwner,
        TimeSpan leaseDuration,
        RouteVersion historicalRoute,
        string handoffNamespace,
        string callbackNamespace,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(historicalRoute);

        DateTimeOffset claimNow = _clock.GetUtcNow();
        Postgres.AttemptLeaseResult claim;
        await using (var claimContext = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            claim = await new Postgres.AttemptLeaseStore(claimContext)
                .ClaimForRecoveryAsync(attemptId, recoveryOwner, leaseDuration, claimNow, cancellationToken)
                .ConfigureAwait(false);
        }

        if (!claim.IsClaimed || claim.Lease is null)
        {
            return new MarkedAttemptRecoveryResult(
                false,
                attemptId,
                null,
                null,
                null,
                null,
                claim.Reason ?? "The expired marked attempt could not be claimed for recovery.");
        }

        DateTimeOffset observedAt = _clock.GetUtcNow();
        if (observedAt >= claim.Lease.LeaseExpiresAt)
        {
            return new MarkedAttemptRecoveryResult(
                false,
                attemptId,
                claim.Lease.Fence,
                claim.Lease.LeaseOwner,
                AttemptOutcomeWriteStatus.LeaseLost,
                null,
                "The recovery lease expired before the Unknown handoff could be recorded.");
        }

        var request = new AttemptOutcomeWriteRequest(
            attemptId,
            claim.Lease.Fence,
            claim.Lease.LeaseOwner,
            observedAt,
            PersistedAttemptOutcome.Unknown,
            new SubmissionResult
            {
                Outcome = SubmissionOutcome.Unknown,
                TransportInstanceId = historicalRoute.InstanceId,
                ProviderDiagnostic = "recovered expired submit-fenced attempt without invoking transport"
            });

        AttemptOutcomeWriteResult write;
        await using (var handoffContext = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            write = await new Postgres.AttemptHandoffStore(
                    handoffContext,
                    historicalRoute,
                    handoffNamespace,
                    callbackNamespace,
                    _clock)
                .RecordOutcomeAsync(request, cancellationToken)
                .ConfigureAwait(false);
        }

        bool recovered = write.Status is AttemptOutcomeWriteStatus.Recorded or AttemptOutcomeWriteStatus.AlreadyRecorded;
        return new MarkedAttemptRecoveryResult(
            recovered,
            attemptId,
            claim.Lease.Fence,
            claim.Lease.LeaseOwner,
            write.Status,
            write.Evidence,
            write.Reason);
    }

    private sealed class PostgresLeaseStoreAdapter(IDbContextFactory<Postgres.MailerDbContext> contexts) : IAttemptLeaseStore
    {
        public async Task<AttemptLeaseSnapshot?> ReadAsync(Guid attemptId, CancellationToken cancellationToken = default)
        {
            await using var context = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var lease = await new Postgres.AttemptLeaseStore(context).GetLeaseAsync(attemptId, cancellationToken).ConfigureAwait(false);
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
            await using var context = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var result = await new Postgres.AttemptLeaseStore(context)
                .ClaimAsync(attemptId, leaseOwner, leaseDuration, now, cancellationToken)
                .ConfigureAwait(false);

            var snapshot = result.Lease is { } lease
                ? new AttemptLeaseSnapshot(lease.AttemptId, lease.LeaseOwner, lease.Fence, lease.LeaseExpiresAt, lease.IsTerminal)
                : null;

            return new AttemptLeaseClaimResult(result.IsClaimed, snapshot, result.Reason);
        }

        public async Task<AttemptLeaseWriteResult> CompleteAsync(
            Guid attemptId,
            AttemptRecoveryOutcome outcome,
            long fence,
            DateTimeOffset now,
            CancellationToken cancellationToken = default)
        {
            await using var context = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var mapped = outcome switch
            {
                AttemptRecoveryOutcome.AcceptedByTransport => Postgres.AttemptCompletion.AcceptedByTransport,
                AttemptRecoveryOutcome.Failed => Postgres.AttemptCompletion.Failed,
                _ => Postgres.AttemptCompletion.Unknown
            };

            var result = await new Postgres.AttemptLeaseStore(context)
                .CompleteAsync(new Postgres.AttemptCompletionRequest(attemptId, mapped, fence), now, cancellationToken)
                .ConfigureAwait(false);

            var status = result.Status switch
            {
                Postgres.AttemptCompletionStatus.Recorded => AttemptLeaseWriteStatus.Recorded,
                Postgres.AttemptCompletionStatus.AlreadyRecorded => AttemptLeaseWriteStatus.AlreadyRecorded,
                Postgres.AttemptCompletionStatus.LeaseLost => AttemptLeaseWriteStatus.LeaseLost,
                _ => AttemptLeaseWriteStatus.Rejected
            };

            return new AttemptLeaseWriteResult(status, result.Reason);
        }
    }

    private sealed class PostgresHandoffOutcomeAdapter(
        IDbContextFactory<Postgres.MailerDbContext> contexts,
        RouteVersion route,
        string handoffNamespace,
        string callbackNamespace,
        TimeProvider clock) : IAttemptOutcomeStore
    {
        public async Task<AttemptOutcomeWriteResult> RecordOutcomeAsync(
            AttemptOutcomeWriteRequest request,
            CancellationToken cancellationToken = default)
        {
            await using var context = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            return await new Postgres.AttemptHandoffStore(context, route, handoffNamespace, callbackNamespace, clock)
                .RecordOutcomeAsync(request, cancellationToken)
                .ConfigureAwait(false);
        }
    }
}
