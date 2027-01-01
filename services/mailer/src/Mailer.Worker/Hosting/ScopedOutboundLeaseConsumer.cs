using System;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using Mailer.Application.Routing;
using Mailer.Domain.Routing;
using Mailer.Domain.Tenancy;
using Mailer.Infrastructure;
using Mailer.Ports;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Postgres = Mailer.Persistence.PostgreSql;

namespace Mailer.Worker.Hosting;

/// <summary>Outcome of one broker-leased outbound consumer pass.</summary>
public enum OutboundLeaseConsumerStatus
{
    NoLease = 0,
    AcknowledgedFromDispatch,
    AcknowledgedFromRecovery,
    AcknowledgedFromCommittedProof,
    NotAcknowledged,
    DuplicateCompletion,
    BrokerLeaseLost,
    BrokerUnavailable,
    Rejected
}

/// <summary>
/// Non-PII result of one <see cref="ScopedOutboundLeaseConsumer"/> pass, keeping broker handles
/// distinct from the logical attempt UUID and PostgreSQL lease owner/fence.
/// </summary>
public sealed record OutboundLeaseConsumerResult(
    OutboundLeaseConsumerStatus Status,
    Guid? AttemptId,
    string? BrokerDispatchId,
    string? BrokerLeaseId,
    long? BrokerFencingToken,
    long? PostgresFence,
    string? PostgresLeaseOwner,
    SubmissionOutcome? AcknowledgedOutcome,
    DispatchWorkerStatus? DispatchStatus,
    bool RecoveryAttempted,
    bool BrokerAcknowledged,
    string Reason);

/// <summary>
/// Composes an <see cref="IDispatchQueue"/> consumer for one trusted scope and route using
/// <see cref="ScopedOutboundDispatch"/>, acknowledging a broker lease only after proving
/// durable committed terminal settlement in a fresh non-enlisted database context.
/// </summary>
public sealed class ScopedOutboundLeaseConsumer
{
    private readonly IDbContextFactory<Postgres.MailerDbContext> _contexts;
    private readonly IDispatchQueue _queue;
    private readonly Scope _scope;
    private readonly RouteVersion _route;
    private readonly string _handoffNamespace;
    private readonly string _callbackNamespace;
    private readonly string _brokerLeaseOwner;
    private readonly TimeSpan _brokerLeaseDuration;
    private readonly TimeProvider _clock;
    private readonly ScopedOutboundDispatch _dispatch;

    public ScopedOutboundLeaseConsumer(
        IDbContextFactory<Postgres.MailerDbContext> contexts,
        IDataProtectionProvider dataProtection,
        IDispatchQueue queue,
        Scope scope,
        RouteVersion route,
        IEmailTransport transport,
        RoutePauseService pauses,
        RouteHealthService health,
        string handoffNamespace,
        string callbackNamespace,
        string brokerLeaseOwner,
        TimeSpan brokerLeaseDuration,
        TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        ArgumentNullException.ThrowIfNull(dataProtection);
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(route);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(pauses);
        ArgumentNullException.ThrowIfNull(health);

        if (scope == default)
        {
            throw new ArgumentException("A scoped outbound consumer requires a tenant, application and stream.", nameof(scope));
        }

        if (route.Scope != scope)
        {
            throw new ArgumentException("The trusted route scope must match the consumer scope.", nameof(route));
        }

        if (string.IsNullOrWhiteSpace(handoffNamespace))
        {
            throw new ArgumentException("A handoff provenance namespace is required.", nameof(handoffNamespace));
        }

        if (string.IsNullOrWhiteSpace(callbackNamespace))
        {
            throw new ArgumentException("A callback provenance namespace is required.", nameof(callbackNamespace));
        }

        if (string.IsNullOrWhiteSpace(brokerLeaseOwner))
        {
            throw new ArgumentException("A broker lease owner is required.", nameof(brokerLeaseOwner));
        }

        if (brokerLeaseDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(brokerLeaseDuration), "The broker lease duration must be positive.");
        }

        _contexts = contexts;
        _queue = queue;
        _scope = scope;
        _route = route;
        _handoffNamespace = handoffNamespace;
        _callbackNamespace = callbackNamespace;
        _brokerLeaseOwner = brokerLeaseOwner;
        _brokerLeaseDuration = brokerLeaseDuration;
        _clock = clock ?? TimeProvider.System;
        _dispatch = new ScopedOutboundDispatch(
            contexts,
            dataProtection,
            scope,
            route,
            transport,
            pauses,
            health,
            handoffNamespace,
            callbackNamespace,
            _clock);
    }

    public async Task<OutboundLeaseConsumerResult> RunOnceAsync(
        PinnedTransactionalHeaders headers,
        string postgresLeaseOwner,
        TimeSpan postgresLeaseDuration,
        int attemptNumber,
        DateTimeOffset retryExpiresAt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(headers);
        cancellationToken.ThrowIfCancellationRequested();

        if (Transaction.Current is not null)
        {
            return new OutboundLeaseConsumerResult(
                OutboundLeaseConsumerStatus.Rejected,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                false,
                false,
                "Ambient transactions are rejected before claiming or proving handoffs.");
        }

        DispatchClaimResult claim;
        try
        {
            claim = await _queue.ClaimAsync(
                    _scope.Tenant.Value,
                    _brokerLeaseOwner,
                    _brokerLeaseDuration,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return new OutboundLeaseConsumerResult(
                OutboundLeaseConsumerStatus.BrokerUnavailable,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                false,
                false,
                "The broker queue was unavailable during claim.");
        }

        if (claim.Status == DispatchClaimStatus.LeaseUnavailable)
        {
            return new OutboundLeaseConsumerResult(
                OutboundLeaseConsumerStatus.NoLease,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                false,
                false,
                claim.Reason ?? "No broker dispatch lease was available.");
        }

        if (claim.Status == DispatchClaimStatus.QueueUnavailable)
        {
            return new OutboundLeaseConsumerResult(
                OutboundLeaseConsumerStatus.BrokerUnavailable,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                false,
                false,
                claim.Reason ?? "The broker queue was unavailable during claim.");
        }

        if (claim.Status != DispatchClaimStatus.Claimed || claim.Lease is null)
        {
            return new OutboundLeaseConsumerResult(
                OutboundLeaseConsumerStatus.Rejected,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                false,
                false,
                claim.Reason ?? "The broker claim was rejected.");
        }

        DispatchLease brokerLease = claim.Lease;
        if (string.IsNullOrWhiteSpace(brokerLease.DispatchId)
            || string.IsNullOrWhiteSpace(brokerLease.LeaseId)
            || brokerLease.FencingToken <= 0
            || !Guid.TryParseExact(brokerLease.AttemptId, "N", out Guid logicalAttemptId)
            || logicalAttemptId == Guid.Empty
            || brokerLease.ExpiresAt == default
            || !RouteVersionId.TryCreate(brokerLease.RouteVersionId, out RouteVersionId leaseRouteId)
            || leaseRouteId != _route.Id)
        {
            return NotAcknowledged(
                null,
                brokerLease,
                null,
                null,
                null,
                false,
                "The broker lease metadata is malformed or does not match the pinned route; kept visible without acknowledging.");
        }

        if (headers.Scope != _scope
            || headers.RouteVersion != _route.Id
            || !string.Equals(headers.RouteOptionsRef, _route.OptionsRef, StringComparison.Ordinal)
            || headers.SenderId == Guid.Empty
            || headers.MailClass != UnsubscribeMailClass.Transactional)
        {
            return NotAcknowledged(
                logicalAttemptId,
                brokerLease,
                null,
                null,
                null,
                false,
                "The transactional headers do not match the trusted scope and pinned route; kept visible without acknowledging.");
        }

        if (_clock.GetUtcNow() >= brokerLease.ExpiresAt)
        {
            return NotAcknowledged(
                logicalAttemptId,
                brokerLease,
                null,
                null,
                null,
                false,
                "The broker lease expired before handoff proof; kept visible without acknowledging.");
        }

        Postgres.CommittedAttemptHandoffProof initialProof;
        try
        {
            initialProof = await ReadCommittedProofAsync(logicalAttemptId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return NotAcknowledged(
                logicalAttemptId,
                brokerLease,
                null,
                null,
                null,
                false,
                "Committed handoff proof failed due to a database error; kept visible without acknowledging.");
        }

        if (initialProof.Status == Postgres.AttemptHandoffProofStatus.Proven)
        {
            return await CompleteWithProofAsync(
                brokerLease,
                initialProof,
                OutboundLeaseConsumerStatus.AcknowledgedFromCommittedProof,
                null,
                recoveryAttempted: false,
                cancellationToken).ConfigureAwait(false);
        }

        if (initialProof.Status is Postgres.AttemptHandoffProofStatus.Contradictory
            or Postgres.AttemptHandoffProofStatus.Rejected)
        {
            return NotAcknowledged(
                logicalAttemptId,
                brokerLease,
                initialProof.Fence,
                initialProof.LeaseOwner,
                null,
                false,
                initialProof.Reason ?? "The handoff state is contradictory or rejected; kept visible without acknowledging.");
        }

        bool recoveryAttempted = false;
        DispatchWorkerStatus? dispatchStatus = null;

        try
        {
            // Verify the unsettled attempt's historical route pin in the exact trusted scope
            // before any recovery or dispatch claim so a mislabeled foreign attempt cannot have its fence mutated.
            RouteVersionId? pinnedRoute = await ReadPinnedRouteAsync(logicalAttemptId, cancellationToken).ConfigureAwait(false);
            if (pinnedRoute != _route.Id)
            {
                return NotAcknowledged(
                    logicalAttemptId,
                    brokerLease,
                    null,
                    null,
                    null,
                    false,
                    "The attempt has no matching historical route pin in the trusted scope; kept visible without acknowledging.");
            }

            Postgres.AttemptLease? currentLease = await ReadCurrentAttemptLeaseAsync(logicalAttemptId, cancellationToken)
                .ConfigureAwait(false);

            if (currentLease is { IsTerminal: false, IsSubmitFenced: true })
            {
                DateTimeOffset now = _clock.GetUtcNow();
                if (now >= brokerLease.ExpiresAt)
                {
                    return NotAcknowledged(
                        logicalAttemptId,
                        brokerLease,
                        currentLease.Fence,
                        currentLease.LeaseOwner,
                        null,
                        false,
                        "The broker lease expired before marked recovery; kept visible without acknowledging.");
                }

                if (currentLease.LeaseExpiresAt <= now)
                {
                    recoveryAttempted = true;
                    TimeSpan remainingBroker = brokerLease.ExpiresAt - now;
                    TimeSpan boundedRecoveryDuration = postgresLeaseDuration <= remainingBroker
                        ? postgresLeaseDuration
                        : remainingBroker;
                    if (boundedRecoveryDuration <= TimeSpan.Zero)
                    {
                        return NotAcknowledged(
                            logicalAttemptId,
                            brokerLease,
                            currentLease.Fence,
                            currentLease.LeaseOwner,
                            null,
                            true,
                            "No broker lease window remained for marked recovery; kept visible without acknowledging.");
                    }

                    await _dispatch.RecoverExpiredMarkedAttemptAsync(
                            logicalAttemptId,
                            postgresLeaseOwner,
                            boundedRecoveryDuration,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            else
            {
                if (_clock.GetUtcNow() >= brokerLease.ExpiresAt)
                {
                    return NotAcknowledged(
                        logicalAttemptId,
                        brokerLease,
                        currentLease?.Fence,
                        currentLease?.LeaseOwner,
                        null,
                        false,
                        "The broker lease expired before dispatch; kept visible without acknowledging.");
                }

                DispatchWorkerResult dispatchResult = await _dispatch.RunOnceAsync(
                        brokerLease,
                        headers,
                        postgresLeaseOwner,
                        postgresLeaseDuration,
                        attemptNumber,
                        retryExpiresAt,
                        cancellationToken)
                    .ConfigureAwait(false);
                dispatchStatus = dispatchResult.Status;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return NotAcknowledged(
                logicalAttemptId,
                brokerLease,
                null,
                null,
                dispatchStatus,
                recoveryAttempted,
                "Execution failed due to a database or dependency error; kept visible without acknowledging.");
        }

        Postgres.CommittedAttemptHandoffProof postProof;
        try
        {
            postProof = await ReadCommittedProofAsync(logicalAttemptId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return NotAcknowledged(
                logicalAttemptId,
                brokerLease,
                null,
                null,
                dispatchStatus,
                recoveryAttempted,
                "Post-execution committed handoff proof failed due to a database error; kept visible without acknowledging.");
        }

        if (postProof.Status != Postgres.AttemptHandoffProofStatus.Proven)
        {
            return NotAcknowledged(
                logicalAttemptId,
                brokerLease,
                postProof.Fence,
                postProof.LeaseOwner,
                dispatchStatus,
                recoveryAttempted,
                postProof.Reason ?? "No committed Accepted or Unknown handoff was proven; kept visible without acknowledging.");
        }

        return await CompleteWithProofAsync(
            brokerLease,
            postProof,
            recoveryAttempted
                ? OutboundLeaseConsumerStatus.AcknowledgedFromRecovery
                : OutboundLeaseConsumerStatus.AcknowledgedFromDispatch,
            dispatchStatus,
            recoveryAttempted,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<Postgres.CommittedAttemptHandoffProof> ReadCommittedProofAsync(
        Guid attemptId,
        CancellationToken cancellationToken)
    {
        if (Transaction.Current is not null)
        {
            return new Postgres.CommittedAttemptHandoffProof(
                Postgres.AttemptHandoffProofStatus.Rejected,
                attemptId,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                "Committed handoff proof refuses ambient transactions.");
        }

        await using var proofContext = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await new Postgres.AttemptHandoffStore(
                proofContext,
                _route,
                _handoffNamespace,
                _callbackNamespace,
                _clock)
            .ProveCommittedHandoffAsync(attemptId, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<RouteVersionId?> ReadPinnedRouteAsync(Guid attemptId, CancellationToken cancellationToken)
    {
        await using var pinContext = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await new Postgres.OutboxRouteStore(pinContext)
            .FindPinnedAsync(_scope, attemptId, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<Postgres.AttemptLease?> ReadCurrentAttemptLeaseAsync(Guid attemptId, CancellationToken cancellationToken)
    {
        await using var leaseContext = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await new Postgres.AttemptLeaseStore(leaseContext)
            .GetLeaseAsync(attemptId, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<OutboundLeaseConsumerResult> CompleteWithProofAsync(
        DispatchLease brokerLease,
        Postgres.CommittedAttemptHandoffProof proof,
        OutboundLeaseConsumerStatus successStatus,
        DispatchWorkerStatus? dispatchStatus,
        bool recoveryAttempted,
        CancellationToken cancellationToken)
    {
        if (!proof.IsProven || proof.Outcome is not { } outcome)
        {
            return NotAcknowledged(
                proof.AttemptId,
                brokerLease,
                proof.Fence,
                proof.LeaseOwner,
                dispatchStatus,
                recoveryAttempted,
                proof.Reason ?? "Committed handoff proof was not satisfied.");
        }

        if (_clock.GetUtcNow() >= brokerLease.ExpiresAt)
        {
            return NotAcknowledged(
                proof.AttemptId,
                brokerLease,
                proof.Fence,
                proof.LeaseOwner,
                dispatchStatus,
                recoveryAttempted,
                "The broker lease expired before completion; kept visible without acknowledging.");
        }

        DispatchCompletionResult completion;
        try
        {
            completion = await _queue.CompleteAsync(
                    new DispatchCompletionRequest
                    {
                        DispatchId = brokerLease.DispatchId,
                        LeaseId = brokerLease.LeaseId,
                        FencingToken = brokerLease.FencingToken,
                        Outcome = outcome,
                        TransportReceiptId = null
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return new OutboundLeaseConsumerResult(
                OutboundLeaseConsumerStatus.BrokerUnavailable,
                proof.AttemptId,
                brokerLease.DispatchId,
                brokerLease.LeaseId,
                brokerLease.FencingToken,
                proof.Fence,
                proof.LeaseOwner,
                null,
                dispatchStatus,
                recoveryAttempted,
                false,
                "The broker queue was unavailable during completion.");
        }

        return completion.Status switch
        {
            DispatchCompletionStatus.Recorded => new OutboundLeaseConsumerResult(
                successStatus,
                proof.AttemptId,
                brokerLease.DispatchId,
                brokerLease.LeaseId,
                brokerLease.FencingToken,
                proof.Fence,
                proof.LeaseOwner,
                outcome,
                dispatchStatus,
                recoveryAttempted,
                true,
                completion.Reason ?? "Broker lease acknowledged after committed handoff proof."),

            DispatchCompletionStatus.AlreadyCompleted => new OutboundLeaseConsumerResult(
                OutboundLeaseConsumerStatus.DuplicateCompletion,
                proof.AttemptId,
                brokerLease.DispatchId,
                brokerLease.LeaseId,
                brokerLease.FencingToken,
                proof.Fence,
                proof.LeaseOwner,
                outcome,
                dispatchStatus,
                recoveryAttempted,
                true,
                completion.Reason ?? "Broker dispatch was already completed."),

            DispatchCompletionStatus.LeaseFenced => new OutboundLeaseConsumerResult(
                OutboundLeaseConsumerStatus.BrokerLeaseLost,
                proof.AttemptId,
                brokerLease.DispatchId,
                brokerLease.LeaseId,
                brokerLease.FencingToken,
                proof.Fence,
                proof.LeaseOwner,
                null,
                dispatchStatus,
                recoveryAttempted,
                false,
                completion.Reason ?? "Broker lease or fencing token was stale; kept visible without acknowledging."),

            DispatchCompletionStatus.QueueUnavailable => new OutboundLeaseConsumerResult(
                OutboundLeaseConsumerStatus.BrokerUnavailable,
                proof.AttemptId,
                brokerLease.DispatchId,
                brokerLease.LeaseId,
                brokerLease.FencingToken,
                proof.Fence,
                proof.LeaseOwner,
                null,
                dispatchStatus,
                recoveryAttempted,
                false,
                completion.Reason ?? "The broker queue was unavailable during completion."),

            _ => NotAcknowledged(
                proof.AttemptId,
                brokerLease,
                proof.Fence,
                proof.LeaseOwner,
                dispatchStatus,
                recoveryAttempted,
                completion.Reason ?? "The broker rejected the completion; kept visible without acknowledging.")
        };
    }

    private static OutboundLeaseConsumerResult NotAcknowledged(
        Guid? attemptId,
        DispatchLease brokerLease,
        long? postgresFence,
        string? postgresLeaseOwner,
        DispatchWorkerStatus? dispatchStatus,
        bool recoveryAttempted,
        string reason) =>
        new(
            OutboundLeaseConsumerStatus.NotAcknowledged,
            attemptId,
            brokerLease.DispatchId,
            brokerLease.LeaseId,
            brokerLease.FencingToken,
            postgresFence,
            postgresLeaseOwner,
            null,
            dispatchStatus,
            recoveryAttempted,
            false,
            reason);
}
