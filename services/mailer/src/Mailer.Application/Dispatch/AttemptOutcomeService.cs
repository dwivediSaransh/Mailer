using System;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Ports;

namespace Mailer.Application.Dispatch;

/// <summary>
/// The terminal transitions an attempt can move to, and the one path that reauthorizes another
/// attempt. Accepted and Unknown are terminal: Accepted hands the message to the transport (which
/// owns any further delivery retries) and Unknown is an ambiguous handoff quarantined for review.
/// Neither can be requeued, failed over or resent. Only a proven preacceptance transient
/// non-acceptance with an explicit resend authorization can return a retry schedule, and only when
/// the predecessor's bounded schedule still allows it.
/// </summary>
public enum AttemptTransitionKind
{
    /// <summary>The transport accepted the handoff; persist Accepted and never requeue.</summary>
    PersistAccepted,

    /// <summary>The handoff is ambiguous; persist Unknown, quarantine it, and never requeue.</summary>
    PersistUnknown,

    /// <summary>A proven preacceptance transient non-acceptance authorizes the next scheduled attempt.</summary>
    Retry,

    /// <summary>No next attempt is authorized; the handoff is settled or the budget is exhausted.</summary>
    DoNotRetry,

    /// <summary>The attempt cannot be matched or the outcome is unrecognized; escalate for review.</summary>
    EscalateForReview,

    /// <summary>The record is unusable or contradictory; nothing was written and nothing is reauthorized.</summary>
    Rejected
}

/// <summary>
/// The facts of one attempt observation: the fenced lease, when it was observed, the one-based
/// attempt number, the typed submission result and whether that result explicitly authorizes a
/// resend. Only ids, timestamps, the typed outcome and the authorization flag cross here; no
/// recipient, content or credential is carried.
/// </summary>
public sealed record AttemptOutcomeObservation(
    Guid AttemptId,
    long Fence,
    string LeaseOwner,
    DateTimeOffset ObservedAt,
    int AttemptNumber,
    SubmissionResult Result,
    bool ResendAuthorized,
    DateTimeOffset RetryExpiresAt);

/// <summary>
/// The decision for one observation. <see cref="ReauthorizationAllowed"/> is true only for a retry
/// that the bounded schedule actually scheduled; every terminal transition is false. The
/// <see cref="Evidence"/> is populated by <see cref="ApplyAsync"/> when the store confirms the
/// durable row, so the caller can persist the transition without re-reading it.
/// <see cref="NewlyRecordedTransportReceiptId"/> is populated only when the current observation
/// actually produced a new matching durable Accepted outcome.
/// </summary>
public sealed record AttemptOutcomeTransition(
    AttemptTransitionKind Kind,
    Guid AttemptId,
    long Fence,
    string Reason,
    SubmissionResult Result,
    RetrySchedulePlan? Retry = null,
    PersistedAttemptEvidence? Evidence = null,
    string? NewlyRecordedTransportReceiptId = null)
{
    /// <summary>True only when a concrete next attempt was scheduled under the cap and expiry window.</summary>
    public bool ReauthorizationAllowed => Kind == AttemptTransitionKind.Retry && Retry is not null && Retry.IsRetry;

    /// <summary>True when the attempt is terminal and must never be leased or requeued again.</summary>
    public bool Terminal =>
        Kind == AttemptTransitionKind.PersistAccepted || Kind == AttemptTransitionKind.PersistUnknown;

    /// <summary>True for an ambiguous handoff that must be quarantined rather than retried.</summary>
    public bool Quarantined => Kind == AttemptTransitionKind.PersistUnknown;
}

/// <summary>The terminal outcomes this story persists. A settled permanent or policy failure is not
/// an Accepted or Unknown handoff and is left to the lease/completion path.</summary>
public enum PersistedAttemptOutcome
{
    AcceptedByTransport,
    Unknown
}

/// <summary>Evidence read back from the durable attempt row after a terminal write.</summary>
public sealed record PersistedAttemptEvidence(
    Guid AttemptId,
    PersistedAttemptOutcome Outcome,
    long Fence,
    string LeaseOwner,
    DateTimeOffset ClaimedAt,
    DateTimeOffset LeaseExpiresAt,
    DateTimeOffset CompletedAt);

/// <summary>Result of asking the store to record one terminal attempt outcome.</summary>
public enum AttemptOutcomeWriteStatus
{
    Recorded,
    AlreadyRecorded,
    LeaseLost,
    Rejected
}

/// <summary>Result of a terminal outcome write. <see cref="Evidence"/> is present only when the row
/// is terminal (newly recorded or already recorded), and it is the durable row's evidence.</summary>
public sealed record AttemptOutcomeWriteResult(
    AttemptOutcomeWriteStatus Status,
    Guid AttemptId,
    string? Reason,
    PersistedAttemptEvidence? Evidence);

/// <summary>
/// The persistence port the outcome service needs: one fenced, terminal write of Accepted or
/// Unknown, plus nothing else. The implementation lives in the persistence project and reuses the
/// lease store's fencing, so a stale fence or an already terminal attempt can never rewrite a row.
/// </summary>
public interface IAttemptOutcomeStore
{
    Task<AttemptOutcomeWriteResult> RecordOutcomeAsync(
        AttemptOutcomeWriteRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>Request for one terminal outcome write: the fenced lease and the typed submission result
/// that justifies it.</summary>
public sealed record AttemptOutcomeWriteRequest(
    Guid AttemptId,
    long Fence,
    string LeaseOwner,
    DateTimeOffset ObservedAt,
    PersistedAttemptOutcome Outcome,
    SubmissionResult Result);

/// <summary>
/// Durable attempt outcome transitions. Accepted and Unknown are terminal and are persisted with
/// the lease row's evidence (fence, owner, claimed/expiry/completed timestamps); a duplicate or
/// stale write never overwrites the row. Reauthorization is returned only for a proven
/// preacceptance transient non-acceptance that the bounded retry schedule still permits; accepted,
/// unknown, permanent and policy-blocked outcomes never reauthorize, and a record that contradicts
/// its own status is refused rather than treated as permissive.
/// </summary>
public static class AttemptOutcomeService
{
    /// <summary>
    /// Decides the transition for one observation. Pure: no store or clock side effects, and it
    /// never throws for an unsettled or contradictory record (those return Rejected).
    /// </summary>
    public static AttemptOutcomeTransition Decide(
        AttemptOutcomeObservation observation,
        TimeProvider clock,
        Random random,
        RetryScheduleOptions? options = null)
    {
        if (observation is null)
        {
            throw new ArgumentNullException(nameof(observation));
        }

        if (clock is null)
        {
            throw new ArgumentNullException(nameof(clock));
        }

        if (random is null)
        {
            throw new ArgumentNullException(nameof(random));
        }

        if (observation.AttemptId == Guid.Empty)
        {
            return Rejected(observation, "The attempt id is required; nothing was written or reauthorized.");
        }

        if (observation.Fence <= 0)
        {
            return Rejected(observation, "The completion requires a positive lease fence; nothing was written or reauthorized.");
        }

        if (!IsValidOwner(observation.LeaseOwner))
        {
            return Rejected(observation, "The lease owner is empty or invalid; nothing was written or reauthorized.");
        }

        if (observation.ObservedAt == default)
        {
            return Rejected(observation, "The observation timestamp is required; nothing was written or reauthorized.");
        }

        if (observation.AttemptNumber < 1)
        {
            return Rejected(observation, "The attempt number must be at least one; nothing was written or reauthorized.");
        }

        if (observation.RetryExpiresAt == default)
        {
            return Rejected(observation, "The retry window expiry is required; nothing was written or reauthorized.");
        }

        try
        {
            SubmissionResult.Invariants.Validate(observation.Result);
        }
        catch (ArgumentException ex)
        {
            return Rejected(observation, ex.Message);
        }

        // A resend flag on anything but a proven preacceptance transient non-acceptance is a
        // contradiction; refusing is safer than treating the flag as permissive.
        if (observation.ResendAuthorized && observation.Result.Outcome != SubmissionOutcome.NotAcceptedTransient)
        {
            return Rejected(
                observation,
                $"Result '{observation.Result.Outcome}' must not authorize a resend; nothing was written or reauthorized.");
        }

        return observation.Result.Outcome switch
        {
            SubmissionOutcome.AcceptedByTransport => new AttemptOutcomeTransition(
                AttemptTransitionKind.PersistAccepted,
                observation.AttemptId,
                observation.Fence,
                "The transport accepted the handoff; the attempt is terminal and is never requeued or failed over.",
                observation.Result),

            SubmissionOutcome.Unknown => new AttemptOutcomeTransition(
                AttemptTransitionKind.PersistUnknown,
                observation.AttemptId,
                observation.Fence,
                "The handoff is ambiguous; the attempt is quarantined as Unknown and is never requeued or failed over.",
                observation.Result),

            SubmissionOutcome.NotAcceptedTransient when observation.ResendAuthorized => PlanRetry(observation, clock, random, options),

            SubmissionOutcome.NotAcceptedTransient => new AttemptOutcomeTransition(
                AttemptTransitionKind.DoNotRetry,
                observation.AttemptId,
                observation.Fence,
                "Transient non-acceptance is not authorized for retry; no next attempt is scheduled.",
                observation.Result),

            SubmissionOutcome.NotAcceptedPermanent => new AttemptOutcomeTransition(
                AttemptTransitionKind.DoNotRetry,
                observation.AttemptId,
                observation.Fence,
                "Permanent non-acceptance; retry is not authorized.",
                observation.Result),

            SubmissionOutcome.PolicyBlocked => new AttemptOutcomeTransition(
                AttemptTransitionKind.DoNotRetry,
                observation.AttemptId,
                observation.Fence,
                "Policy blocked the handoff; retry is not authorized.",
                observation.Result),

            _ => new AttemptOutcomeTransition(
                AttemptTransitionKind.EscalateForReview,
                observation.AttemptId,
                observation.Fence,
                "The submission outcome is unrecognized; quarantine and escalate for review.",
                observation.Result)
        };
    }

    /// <summary>
    /// Applies a decided transition. Terminal outcomes are written through the store exactly once:
    /// a fresh write returns Recorded, a duplicate returns AlreadyRecorded with the durable row's
    /// evidence, and a stale fence or rejected write returns LeaseLost/Rejected without writing.
    /// Retry decisions are not persisted as terminal and are returned as the schedule.
    /// </summary>
    public static async Task<AttemptOutcomeTransition> ApplyAsync(
        AttemptOutcomeObservation observation,
        IAttemptOutcomeStore store,
        TimeProvider clock,
        Random random,
        RetryScheduleOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (store is null)
        {
            throw new ArgumentNullException(nameof(store));
        }

        var transition = Decide(observation, clock, random, options);

        if (transition.Kind != AttemptTransitionKind.PersistAccepted
            && transition.Kind != AttemptTransitionKind.PersistUnknown)
        {
            return transition;
        }

        var request = new AttemptOutcomeWriteRequest(
            observation.AttemptId,
            observation.Fence,
            observation.LeaseOwner,
            observation.ObservedAt,
            transition.Kind == AttemptTransitionKind.PersistAccepted
                ? PersistedAttemptOutcome.AcceptedByTransport
                : PersistedAttemptOutcome.Unknown,
            observation.Result);

        var write = await store.RecordOutcomeAsync(request, cancellationToken).ConfigureAwait(false);

        return write.Status switch
        {
            AttemptOutcomeWriteStatus.Recorded or AttemptOutcomeWriteStatus.AlreadyRecorded
                when write.Evidence is not null => transition with
                {
                    Kind = write.Evidence.Outcome == PersistedAttemptOutcome.AcceptedByTransport
                        ? AttemptTransitionKind.PersistAccepted
                        : AttemptTransitionKind.PersistUnknown,
                    Reason = write.Status == AttemptOutcomeWriteStatus.AlreadyRecorded
                        ? $"The attempt was already terminal as {write.Evidence.Outcome}; the new outcome was discarded and the durable row is unchanged."
                        : transition.Reason,
                    Evidence = write.Evidence,
                    NewlyRecordedTransportReceiptId = transition.Kind == AttemptTransitionKind.PersistAccepted
                        ? ResolveNewlyRecordedTransportReceiptId(observation, write)
                        : null
                },

            _ => transition with
            {
                Kind = AttemptTransitionKind.Rejected,
                Reason = write.Status == AttemptOutcomeWriteStatus.LeaseLost
                    ? $"The lease was fenced off ({write.Reason}); nothing was written and no reauthorization is allowed."
                    : $"The outcome was not persisted ({write.Reason}); nothing was written and no reauthorization is allowed.",
                Evidence = null,
                NewlyRecordedTransportReceiptId = null
            }
        };
    }

    /// <summary>
    /// Returns the opaque accepted transport receipt only when the current observation produced
    /// a new matching durable Accepted outcome; replays, fence loss, Unknown, contradictory
    /// evidence and failed writes return <see langword="null"/>.
    /// </summary>
    public static string? ResolveNewlyRecordedTransportReceiptId(
        AttemptOutcomeObservation observation,
        AttemptOutcomeWriteResult write)
    {
        ArgumentNullException.ThrowIfNull(observation);
        ArgumentNullException.ThrowIfNull(write);

        if (observation.AttemptId == Guid.Empty
            || observation.Fence <= 0
            || observation.ResendAuthorized)
        {
            return null;
        }

        if (observation.Result is null
            || observation.Result.Outcome != SubmissionOutcome.AcceptedByTransport
            || string.IsNullOrWhiteSpace(observation.Result.TransportReceiptId))
        {
            return null;
        }

        if (write.Status != AttemptOutcomeWriteStatus.Recorded || write.Evidence is null)
        {
            return null;
        }

        if (write.AttemptId != observation.AttemptId
            || write.Evidence.AttemptId != observation.AttemptId
            || write.Evidence.Fence != observation.Fence
            || write.Evidence.Outcome != PersistedAttemptOutcome.AcceptedByTransport)
        {
            return null;
        }

        return observation.Result.TransportReceiptId;
    }

    private static AttemptOutcomeTransition PlanRetry(
        AttemptOutcomeObservation observation,
        TimeProvider clock,
        Random random,
        RetryScheduleOptions? options)
    {
        // Reuse the predecessor's classification: only its own authorization allows a retry, and a
        // contradictory record is refused rather than treated as permissive.
        var reconciliation = new ReconciliationResult
        {
            Status = ReconciliationStatus.ReconciledNotAcceptedTransient,
            Disposition = ReconciliationDisposition.RecordNotAccepted,
            AttemptId = observation.AttemptId.ToString(),
            TransportInstanceId = observation.Result.TransportInstanceId,
            ResendAuthorized = true
        };

        var plan = RetrySchedule.CreatePlan(
            new RetryScheduleInput(reconciliation, observation.AttemptNumber, observation.ObservedAt, observation.RetryExpiresAt),
            clock,
            random,
            options);

        return plan.IsRetry
            ? new AttemptOutcomeTransition(
                AttemptTransitionKind.Retry,
                observation.AttemptId,
                observation.Fence,
                plan.Reason,
                observation.Result,
                plan)
            : new AttemptOutcomeTransition(
                AttemptTransitionKind.DoNotRetry,
                observation.AttemptId,
                observation.Fence,
                plan.Reason,
                observation.Result);
    }

    private static AttemptOutcomeTransition Rejected(
        AttemptOutcomeObservation observation,
        string reason) =>
        new(
            AttemptTransitionKind.Rejected,
            observation.AttemptId,
            observation.Fence,
            reason,
            observation.Result);

    private static bool IsValidOwner(string? owner) =>
        !string.IsNullOrWhiteSpace(owner)
        && owner.Length <= 255
        && owner == owner.Trim()
        && !owner.Contains(' ');
}