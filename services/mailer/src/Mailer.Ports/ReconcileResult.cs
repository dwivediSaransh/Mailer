using System;

namespace Mailer.Ports;

/// <summary>
/// Outcome of applying the reconciliation retry policy to a typed result.
/// </summary>
public enum ReconciliationAction
{
    /// <summary>The handoff was proven not accepted before admission and may be retried under caps/expiry.</summary>
    AllowRetry,

    /// <summary>No retry is authorized; the handoff is settled and must not be resent or failed over.</summary>
    DoNotRetry,

    /// <summary>The handoff is still ambiguous; quarantine for review, never blind resend.</summary>
    QuarantineUnknown,

    /// <summary>The attempt cannot be matched to a known submission; quarantine and escalate.</summary>
    EscalateForReview
}

/// <summary>
/// A policy decision with its reason, so a caller can log why a retry was refused without
/// re-deriving the rule.
/// </summary>
public sealed record ReconciliationDecision(ReconciliationAction Action, string Reason);

/// <summary>
/// Retry policy over a reconciliation result. The only retry authorization is a proven
/// preacceptance transient non-acceptance; accepted, permanent, policy-blocked, unknown and
/// unmatched outcomes never retry, and a result that contradicts its own status is refused
/// rather than treated as permissive. The policy never claims inbox delivery: acceptance is
/// a transport fact, not proof the recipient received the message.
/// </summary>
public static class ReconciliationPolicy
{
    public static ReconciliationDecision Decide(ReconciliationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        bool transientNotAccepted = result.Status == ReconciliationStatus.ReconciledNotAcceptedTransient;

        // A transient non-acceptance authorizes retry only when the result itself says so.
        // Any other status that carries the flag is contradictory and must not silently retry.
        if (result.ResendAuthorized && !transientNotAccepted)
        {
            throw new ArgumentException(
                $"Result status '{result.Status}' must not authorize a resend.",
                nameof(result));
        }

        if (transientNotAccepted)
        {
            return result.ResendAuthorized
                ? new ReconciliationDecision(
                    ReconciliationAction.AllowRetry,
                    "Proven preacceptance transient non-acceptance; retry only under caps and expiry.")
                : new ReconciliationDecision(
                    ReconciliationAction.DoNotRetry,
                    "Transient non-acceptance is not authorized for retry.");
        }

        return result.Status switch
        {
            ReconciliationStatus.ReconciledAcceptedByTransport => new ReconciliationDecision(
                ReconciliationAction.DoNotRetry,
                "Transport accepted the handoff; no resend and no failover."),

            ReconciliationStatus.ReconciledNotAcceptedPermanent => new ReconciliationDecision(
                ReconciliationAction.DoNotRetry,
                "Permanent non-acceptance; retry is not authorized."),

            ReconciliationStatus.ReconciledPolicyBlocked => new ReconciliationDecision(
                ReconciliationAction.DoNotRetry,
                "Policy blocked the handoff; retry is not authorized."),

            ReconciliationStatus.StillUnknown => new ReconciliationDecision(
                ReconciliationAction.QuarantineUnknown,
                "Outcome is still unknown; quarantine instead of blind resend."),

            ReconciliationStatus.Unmatched => new ReconciliationDecision(
                ReconciliationAction.EscalateForReview,
                "Attempt is unmatched to any known submission; quarantine and escalate."),

            _ => throw new ArgumentOutOfRangeException(
                nameof(result),
                result.Status,
                "Unknown reconciliation status.")
        };
    }
}