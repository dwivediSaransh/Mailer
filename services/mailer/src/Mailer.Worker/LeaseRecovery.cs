using System;
using System.Threading;
using System.Threading.Tasks;

namespace Mailer.Worker;

/// <summary>
/// What the attempt owner observed when its lease went stale or the worker stopped. The recovery
/// policy never guesses: an observation that does not prove the handoff never happened is
/// quarantined, and a quarantined attempt is never requeued.
/// </summary>
public enum AttemptHandoffObservation
{
    /// <summary>The worker stopped before the transport call; nothing was handed off.</summary>
    PreAdmission,

    /// <summary>The transport call was attempted and the typed outcome is a proven preacceptance failure.</summary>
    ProvenNotAccepted,

    /// <summary>The transport accepted the handoff. This is not inbox delivery.</summary>
    AcceptedByTransport,

    /// <summary>The submission outcome is unknown: the handoff may have happened.</summary>
    Unknown,
}

/// <summary>Classification of one expired attempt lease.</summary>
public enum AttemptLeaseRecoveryDisposition
{
    /// <summary>The lease expired before any handoff and the attempt was proven never handed off; a fresh worker may reclaim it.</summary>
    SafeToReclaim,

    /// <summary>The handoff is proven accepted; the attempt must be recorded accepted and is never requeued.</summary>
    ProvenAccepted,

    /// <summary>The lease expired after a possible handoff; the attempt is quarantined as Unknown and is never requeued.</summary>
    UnknownQuarantined,

    /// <summary>The lease is still valid; recovery must not act on a live lease.</summary>
    NotExpired,

    /// <summary>The attempt is already terminal; it is never leased again and never requeued.</summary>
    AlreadyTerminal,

    /// <summary>No lease row exists; there is nothing to recover.</summary>
    NoLease,

    /// <summary>A takeover was unavailable, so the attempt was left open without a requeue decision.</summary>
    LeaseUnavailable,

    /// <summary>The input is unusable; nothing was read or written.</summary>
    Rejected,
}

/// <summary>
/// One expired attempt lease plus the owner's typed observation. Only ids, the fence and the
/// observation cross the boundary; no transport, customer content or credential is carried here.
/// </summary>
public sealed record AttemptLeaseRecoveryInput(
    Guid AttemptId,
    string LeaseOwner,
    long Fence,
    DateTimeOffset ObservedAt,
    AttemptHandoffObservation Observation);

/// <summary>The lease facts recovery needs. A port view, so the worker never references the persistence assembly.</summary>
public sealed record AttemptLeaseSnapshot(
    Guid AttemptId,
    string LeaseOwner,
    long Fence,
    DateTimeOffset LeaseExpiresAt,
    bool IsTerminal);

/// <summary>Result of closing an attempt lease through the recovery port.</summary>
public enum AttemptRecoveryOutcome
{
    AcceptedByTransport,
    Failed,
    Unknown,
}

/// <summary>Result of a lease takeover or a terminal record.</summary>
public enum AttemptLeaseWriteStatus
{
    Recorded,
    LeaseLost,
    AlreadyRecorded,
    Rejected,
}

public sealed record AttemptLeaseWriteResult(AttemptLeaseWriteStatus Status, string? Reason);

/// <summary>Result of taking a lease over for recovery.</summary>
public sealed record AttemptLeaseClaimResult(bool IsClaimed, AttemptLeaseSnapshot? Lease, string? Reason)
{
    public bool IsTaken => IsClaimed && Lease is not null;
}

/// <summary>
/// The lease operations recovery needs. The composition root adapts
/// <c>AttemptLeaseStore</c> to this port; the worker project deliberately does not reference the
/// persistence assembly. Every write is fenced and conditional, exactly like the store it adapts.
/// </summary>
public interface IAttemptLeaseStore
{
    Task<AttemptLeaseSnapshot?> ReadAsync(Guid attemptId, CancellationToken cancellationToken = default);

    Task<AttemptLeaseClaimResult> ClaimAsync(
        Guid attemptId,
        string leaseOwner,
        TimeSpan leaseDuration,
        DateTimeOffset now,
        CancellationToken cancellationToken = default);

    Task<AttemptLeaseWriteResult> CompleteAsync(
        Guid attemptId,
        AttemptRecoveryOutcome outcome,
        long fence,
        DateTimeOffset now,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Result of recovering one expired attempt lease. <see cref="RequeueAllowed"/> is true only for a
/// lease that was proven pre-admission; every other outcome is false, and the ambiguous ones are
/// terminalized so no later claim can resurrect them.
/// </summary>
public sealed record AttemptLeaseRecoveryResult(
    AttemptLeaseRecoveryDisposition Disposition,
    Guid AttemptId,
    bool RequeueAllowed,
    long? Fence,
    string? LeaseOwner,
    string? Reason)
{
    public bool TerminalRecorded =>
        Disposition is AttemptLeaseRecoveryDisposition.ProvenAccepted or AttemptLeaseRecoveryDisposition.UnknownQuarantined;
}

/// <summary>
/// Classifies and recovers one expired attempt lease.
///
/// The invariant is asymmetric on purpose. A lease that expired before the transport call is safe:
/// nothing was handed off, so a fresh worker may take it over with a new fence and re-queue the
/// attempt. A lease that expired after a possible handoff is not safe: the message may already be
/// accepted, so the attempt is quarantined as Unknown and recorded terminal, which makes every
/// later claim fail. Recovery never requeues by itself and never treats a missing observation as
/// pre-admission.
/// </summary>
public sealed class AttemptLeaseRecovery
{
    /// <summary>Stable owner used for the takeover that terminalizes an ambiguous attempt.</summary>
    public const string RecoveryLeaseOwner = "mailer-recovery";

    private readonly IAttemptLeaseStore _store;
    private readonly TimeSpan _leaseDuration;

    /// <summary>
    /// Creates a recovery pass over the lease port.
    /// </summary>
    /// <param name="store">The fenced lease port, adapted by the composition root.</param>
    /// <param name="leaseDuration">Duration of the takeover lease; must be positive.</param>
    /// <exception cref="ArgumentNullException">The store is null.</exception>
    /// <exception cref="ArgumentException">The lease duration is not positive.</exception>
    public AttemptLeaseRecovery(IAttemptLeaseStore store, TimeSpan leaseDuration)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));

        if (leaseDuration <= TimeSpan.Zero)
        {
            throw new ArgumentException("The recovery lease duration must be positive.", nameof(leaseDuration));
        }

        _leaseDuration = leaseDuration;
    }

    /// <summary>
    /// Classifies an expired lease from the owner's observation without writing anything. This is
    /// the pure decision table: a live or terminal lease is never reclaimed, and an undefined
    /// observation fails closed to Unknown.
    /// </summary>
    public static AttemptLeaseRecoveryDisposition Classify(
        AttemptLeaseSnapshot? snapshot,
        AttemptLeaseRecoveryInput input,
        DateTimeOffset now)
    {
        if (snapshot is null)
        {
            return AttemptLeaseRecoveryDisposition.NoLease;
        }

        if (snapshot.IsTerminal)
        {
            return AttemptLeaseRecoveryDisposition.AlreadyTerminal;
        }

        if (snapshot.LeaseExpiresAt > now)
        {
            return AttemptLeaseRecoveryDisposition.NotExpired;
        }

        return input.Observation switch
        {
            AttemptHandoffObservation.PreAdmission => AttemptLeaseRecoveryDisposition.SafeToReclaim,
            AttemptHandoffObservation.ProvenNotAccepted => AttemptLeaseRecoveryDisposition.SafeToReclaim,
            AttemptHandoffObservation.AcceptedByTransport => AttemptLeaseRecoveryDisposition.ProvenAccepted,
            _ => AttemptLeaseRecoveryDisposition.UnknownQuarantined,
        };
    }

    /// <summary>
    /// True only for the one disposition that proves the lease expired before any handoff, which is
    /// the only case that lets a caller re-queue the attempt. Every ambiguous or proven-accepted
    /// disposition is false, so a caller cannot opt a quarantine back into a requeue.
    /// </summary>
    public static bool RequeueAllowedFor(AttemptLeaseRecoveryDisposition disposition) =>
        disposition == AttemptLeaseRecoveryDisposition.SafeToReclaim;

    /// <summary>
    /// Recovers one expired lease. A proven pre-admission lease is reported as safe for the normal
    /// claim path to take over with a new fence and requeue; anything ambiguous is taken over and
    /// recorded terminal (Unknown, or AcceptedByTransport when acceptance is proven) so it can never
    /// be requeued. No write is made for a live lease, a terminal attempt or a missing lease.
    /// </summary>
    /// <param name="input">The expired lease and the owner's typed observation.</param>
    /// <param name="now">The explicit evaluation time.</param>
    /// <param name="cancellationToken">Cancels the recovery pass.</param>
    /// <returns>The classification and the fence/owner of any takeover that was written.</returns>
    /// <exception cref="ArgumentNullException">The input is null.</exception>
    /// <exception cref="ArgumentException">An id, owner, fence or observation timestamp is unusable.</exception>
    public async Task<AttemptLeaseRecoveryResult> RecoverAsync(
        AttemptLeaseRecoveryInput input,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (input.AttemptId == Guid.Empty)
        {
            throw new ArgumentException("A recovery requires a non-empty attempt id.", nameof(input));
        }

        if (string.IsNullOrWhiteSpace(input.LeaseOwner))
        {
            throw new ArgumentException("A recovery requires a non-empty lease owner.", nameof(input));
        }

        if (input.Fence <= 0)
        {
            throw new ArgumentException("A recovery requires a positive lease fence.", nameof(input));
        }

        if (input.ObservedAt == default)
        {
            throw new ArgumentException("A recovery requires an explicit observation timestamp.", nameof(input));
        }

        if (input.LeaseOwner == RecoveryLeaseOwner)
        {
            // The recovery owner cannot take over its own lease; fail closed instead of looping.
            return new AttemptLeaseRecoveryResult(
                AttemptLeaseRecoveryDisposition.LeaseUnavailable,
                input.AttemptId,
                RequeueAllowed: false,
                input.Fence,
                input.LeaseOwner,
                "The stale owner is the recovery owner, so no takeover is available; the attempt stays open and is not requeued.");
        }

        var snapshot = await _store.ReadAsync(input.AttemptId, cancellationToken).ConfigureAwait(false);
        var disposition = Classify(snapshot, input, now);

        if (disposition == AttemptLeaseRecoveryDisposition.SafeToReclaim)
        {
            // No write: the normal claim path takes the expired lease over with a new fence and the
            // caller re-queues it under its own caps and expiry. Recording anything here would let
            // recovery decide policy, which is the queue's job and not this one.
            return new AttemptLeaseRecoveryResult(
                disposition,
                input.AttemptId,
                RequeueAllowed: true,
                input.Fence,
                input.LeaseOwner,
                "The expired lease was proven pre-admission, so nothing was handed off; the normal claim path may take it over with a new fence and requeue the attempt under its own caps and expiry.");
        }

        if (disposition is AttemptLeaseRecoveryDisposition.NotExpired
            or AttemptLeaseRecoveryDisposition.AlreadyTerminal
            or AttemptLeaseRecoveryDisposition.NoLease)
        {
            return new AttemptLeaseRecoveryResult(
                disposition,
                input.AttemptId,
                RequeueAllowed: false,
                snapshot?.Fence,
                snapshot?.LeaseOwner,
                disposition switch
                {
                    AttemptLeaseRecoveryDisposition.NotExpired => "The lease is still valid, so recovery must not act on it.",
                    AttemptLeaseRecoveryDisposition.AlreadyTerminal => "The attempt is already terminal, so it is neither leased nor requeued.",
                    _ => "The attempt has no lease row, so there is nothing to recover."
                });
        }

        if (disposition == AttemptLeaseRecoveryDisposition.Rejected)
        {
            return new AttemptLeaseRecoveryResult(
                disposition,
                input.AttemptId,
                RequeueAllowed: false,
                input.Fence,
                input.LeaseOwner,
                "The recovery input was rejected; nothing was read or written.");
        }

        // Ambiguous or proven accepted: take the expired lease over, then record the terminal
        // outcome with the new fence so a fresh worker cannot claim the attempt.
        var takeover = await _store
            .ClaimAsync(input.AttemptId, RecoveryLeaseOwner, _leaseDuration, now, cancellationToken)
            .ConfigureAwait(false);

        if (!takeover.IsTaken || takeover.Lease is null)
        {
            var current = await _store.ReadAsync(input.AttemptId, cancellationToken).ConfigureAwait(false);
            var currentDisposition = Classify(current, input, now);

            return new AttemptLeaseRecoveryResult(
                currentDisposition,
                input.AttemptId,
                RequeueAllowed: false,
                current?.Fence,
                current?.LeaseOwner,
                current is null
                    ? "The attempt has no lease row after the takeover attempt, so there is nothing to recover."
                    : currentDisposition == AttemptLeaseRecoveryDisposition.NotExpired
                        ? $"The lease was taken over by '{current.LeaseOwner}' at fence {current.Fence} while recovery was running; recovery did not write."
                        : $"The takeover was not available ({takeover.Reason}), so the attempt stays open and is not requeued.");
        }

        var outcome = disposition == AttemptLeaseRecoveryDisposition.ProvenAccepted
            ? AttemptRecoveryOutcome.AcceptedByTransport
            : AttemptRecoveryOutcome.Unknown;

        var completion = await _store
            .CompleteAsync(input.AttemptId, outcome, takeover.Lease.Fence, now, cancellationToken)
            .ConfigureAwait(false);

        if (completion.Status != AttemptLeaseWriteStatus.Recorded)
        {
            return new AttemptLeaseRecoveryResult(
                AttemptLeaseRecoveryDisposition.LeaseUnavailable,
                input.AttemptId,
                RequeueAllowed: false,
                takeover.Lease.Fence,
                RecoveryLeaseOwner,
                $"The terminal {outcome} record was {completion.Status}: {completion.Reason}");
        }

        var reason = disposition == AttemptLeaseRecoveryDisposition.ProvenAccepted
            ? "The handoff is proven accepted, so the attempt was recorded accepted and is never requeued."
            : "The lease expired after a possible handoff, so the attempt was quarantined as Unknown and is never requeued.";

        return new AttemptLeaseRecoveryResult(
            disposition,
            input.AttemptId,
            RequeueAllowed: false,
            takeover.Lease.Fence,
            RecoveryLeaseOwner,
            reason);
    }
}