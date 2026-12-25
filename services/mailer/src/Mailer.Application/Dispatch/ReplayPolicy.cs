using System;
using Mailer.Domain.Dispatch;
using Mailer.Ports;

namespace Mailer.Application.Dispatch;

/// <summary>
/// The facts one replay request carries. <see cref="ResendAuthorized"/> is the explicit
/// authorization, <see cref="Authorization"/> records who or what authorized it, and
/// <see cref="Reason"/> records why the dead letter is being replayed. All three are mandatory.
/// </summary>
public sealed record ReplayRequest(
    bool ResendAuthorized,
    string Authorization,
    string Reason);

/// <summary>
/// The outcome of a replay decision. <see cref="Replay"/> means the request is definite and the
/// recorded expiry is still open; <see cref="Blocked"/> carries the reason and never schedules a
/// resend.
/// </summary>
public sealed record ReplayDecision(
    ReplayDecisionKind Kind,
    string Reason,
    DateTimeOffset? ReplayExpiresAt)
{
    /// <summary>True only when a replay is authorized and definite.</summary>
    public bool IsReplay => Kind == ReplayDecisionKind.Replay;

    internal static ReplayDecision Replay(DateTimeOffset expiresAt, string reason) =>
        new(ReplayDecisionKind.Replay, reason, expiresAt);

    internal static ReplayDecision Block(string reason) => new(ReplayDecisionKind.Blocked, reason, null);
}

/// <summary>
/// The disposition of a replay decision: authorized, or blocked with a mandatory reason.
/// </summary>
public enum ReplayDecisionKind
{
    /// <summary>The replay is authorized and the retry window is still open.</summary>
    Replay,

    /// <summary>No replay is authorized; the caller must not resend or fail over.</summary>
    Blocked,
}

/// <summary>
/// Decides whether a dead letter may be replayed. Replay is definite only when the request carries
/// an explicit resend authorization and a reason, the dead letter carries its own reason, the
/// outcome is a proven preacceptance transient non-acceptance (or an unknown that has been
/// resolved), and the request time is inside the recorded replay expiry. An expired or absent
/// window, a permanent or policy-blocked outcome, an unmatched attempt and an unresolved unknown
/// are all blocked. Unknown outcomes are never replayed automatically; a resolution is required
/// and the resolved record remains quarantined for review. The decision reuses the predecessor's
/// reconciliation classification and never treats a contradictory record as permissive.
/// </summary>
public static class ReplayPolicy
{
    /// <summary>
    /// Decides one replay request against a dead letter.
    /// </summary>
    /// <param name="deadLetter">The safe dead-letter record.</param>
    /// <param name="request">The authorization, reason and requested replay facts.</param>
    /// <param name="now">The injected request time used for the expiry and ordering checks.</param>
    /// <returns>The decision; always carries a non-empty reason. Never throws for a blocked request.</returns>
    public static ReplayDecision Decide(
        DeadLetterRecord deadLetter,
        ReplayRequest request,
        DateTimeOffset now)
    {
        if (deadLetter is null)
        {
            throw new ArgumentNullException(nameof(deadLetter));
        }

        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            return ReplayDecision.Block("A replay requires a non-empty reason.");
        }

        if (string.IsNullOrWhiteSpace(request.Authorization))
        {
            return ReplayDecision.Block(
                "Replay authorization is required; record the authorizing actor or ticket.");
        }

        if (!request.ResendAuthorized)
        {
            return ReplayDecision.Block("Resend is not authorized; this dead letter is not replayable.");
        }

        if (string.IsNullOrWhiteSpace(deadLetter.Reason))
        {
            return ReplayDecision.Block("The dead letter reason is required before replay.");
        }

        if (deadLetter.Reason.Length > DeadLetterRecord.MaxReasonLength)
        {
            return ReplayDecision.Block(
                "The dead letter reason exceeds the bounded length; replay is blocked for review.");
        }

        if (deadLetter.RequiresResolution && string.IsNullOrWhiteSpace(deadLetter.Resolution))
        {
            return ReplayDecision.Block(
                "The outcome is still unknown; a resolution is required before replay.");
        }

        if (deadLetter.RequiresResolution)
        {
            return ReplayDecision.Block(
                "The resolved unknown outcome still requires review before replay.");
        }

        ReconciliationDecision decision;
        try
        {
            decision = ReconciliationPolicy.Decide(Map(deadLetter));
        }
        catch (ArgumentException ex)
        {
            return ReplayDecision.Block($"The dead letter is contradictory and cannot be replayed: {ex.Message}");
        }

        if (decision.Action != ReconciliationAction.AllowRetry)
        {
            return ReplayDecision.Block(decision.Reason);
        }

        if (deadLetter.ReplayExpiresAt is not DateTimeOffset expiresAt)
        {
            return ReplayDecision.Block(
                "No replay expiry is recorded; retry is not definite.");
        }

        if (now < deadLetter.CreatedAt)
        {
            return ReplayDecision.Block(
                "The replay request precedes the dead letter; replay is not definite.");
        }

        if (now >= expiresAt)
        {
            return ReplayDecision.Block(
                $"The replay window expired at {expiresAt:O}; replay is no longer definite.");
        }

        return ReplayDecision.Replay(
            expiresAt,
            "Replay is authorized, the reason and authorization are recorded, and the retry window is still open.");
    }

    private static ReconciliationResult Map(DeadLetterRecord record)
    {
        var (status, disposition, resendAuthorized) = record.ReasonCode switch
        {
            DeadLetterReasonCode.TransientPreacceptanceFailure =>
                (ReconciliationStatus.ReconciledNotAcceptedTransient,
                 ReconciliationDisposition.RecordNotAccepted,
                 true),

            DeadLetterReasonCode.PermanentNonAcceptance =>
                (ReconciliationStatus.ReconciledNotAcceptedPermanent,
                 ReconciliationDisposition.RecordNotAccepted,
                 false),

            DeadLetterReasonCode.PolicyBlocked =>
                (ReconciliationStatus.ReconciledPolicyBlocked,
                 ReconciliationDisposition.RecordNotAccepted,
                 false),

            DeadLetterReasonCode.UnknownOutcome =>
                (ReconciliationStatus.StillUnknown,
                 ReconciliationDisposition.QuarantineUnknown,
                 false),

            DeadLetterReasonCode.UnmatchedAttempt =>
                (ReconciliationStatus.Unmatched,
                 ReconciliationDisposition.EscalateForReview,
                 false),

            _ => throw new ArgumentException($"Unknown dead-letter reason '{record.ReasonCode}'.", nameof(record)),
        };

        return new ReconciliationResult
        {
            Status = status,
            Disposition = disposition,
            AttemptId = record.AttemptId.ToString(),
            TransportInstanceId = "dead-letter",
            Reason = record.Reason,
            ResendAuthorized = resendAuthorized,
        };
    }
}