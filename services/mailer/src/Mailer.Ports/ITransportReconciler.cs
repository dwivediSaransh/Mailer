using System;
using System.Threading;
using System.Threading.Tasks;

namespace Mailer.Ports;

/// <summary>
/// Result of reconciling one ambiguous submission attempt against durable transport or
/// feedback evidence. Unknown stays Unknown until evidence proves otherwise; it never
/// becomes a success by default.
/// </summary>
public enum ReconciliationStatus
{
    ReconciledAcceptedByTransport,
    ReconciledNotAcceptedTransient,
    ReconciledNotAcceptedPermanent,
    ReconciledPolicyBlocked,
    StillUnknown,
    Unmatched
}

/// <summary>What the caller should do with a reconciliation result.</summary>
public enum ReconciliationDisposition
{
    /// <summary>The handoff is proven accepted; no resend and no failover.</summary>
    RecordAccepted,

    /// <summary>The handoff is proven not accepted; a retry may be considered by the caller under caps and expiry.</summary>
    RecordNotAccepted,

    /// <summary>Still ambiguous after reconciliation; quarantine for review, never blind resend.</summary>
    QuarantineUnknown,

    /// <summary>The attempt could not be matched to any known submission; quarantine and escalate.</summary>
    EscalateForReview
}

/// <summary>
/// One ambiguous attempt to reconcile. Only ids and the observed typed outcome cross this
/// port; the adapter resolves its own transport evidence.
/// </summary>
public sealed record ReconciliationQuery
{
    public required string TenantId { get; init; }

    public required string MessageId { get; init; }

    public required string AttemptId { get; init; }

    public required string RouteVersionId { get; init; }

    public required string TransportInstanceId { get; init; }

    /// <summary>The typed outcome recorded when the lease was fenced or the worker died.</summary>
    public required SubmissionOutcome ObservedOutcome { get; init; }

    public required DateTimeOffset ObservedAt { get; init; }

    /// <summary>Opaque transport receipt when one was already observed.</summary>
    public string? TransportReceiptId { get; init; }
}

/// <summary>
/// Reconciliation result. <see cref="ReconciliationResult.ResendAuthorized"/> is true only
/// for a proven preacceptance transient failure; it is false for every accepted, permanent,
/// policy-blocked, unknown or unmatched outcome, so an ambiguous handoff can never trigger a
/// blind resend or failover.
/// </summary>
public sealed record ReconciliationResult
{
    public required ReconciliationStatus Status { get; init; }

    public required ReconciliationDisposition Disposition { get; init; }

    public required string AttemptId { get; init; }

    public required string TransportInstanceId { get; init; }

    public string? TransportReceiptId { get; init; }

    public string? Reason { get; init; }

    /// <summary>True only for a proven preacceptance transient failure; false otherwise, always.</summary>
    public bool ResendAuthorized { get; init; }
}

/// <summary>
/// Reconciles an ambiguous submission against durable evidence without guessing. The
/// reconciler must not resend, fail over or erase earlier facts: a late complaint blocks
/// future sends but prior facts remain recorded. Unmatched correlation is quarantined and
/// escalated, never mapped onto the nearest attempt.
/// </summary>
public interface ITransportReconciler
{
    /// <summary>
    /// Reconciles one attempt. Unknown observations resolve to
    /// <see cref="ReconciliationStatus.StillUnknown"/> with
    /// <see cref="ReconciliationDisposition.QuarantineUnknown"/> and
    /// <c>ResendAuthorized == false</c>; accepted observations with a receipt resolve to
    /// accepted; proven transient, permanent and policy-blocked observations resolve to their
    /// typed status with a resend authorization limited to the transient case.
    /// </summary>
    Task<ReconciliationResult> ReconcileAsync(
        ReconciliationQuery query,
        CancellationToken cancellationToken);
}