using System;

using Mailer.Domain.Usage;

namespace Mailer.Application.Intake;

/// <summary>
/// Outcome of applying the local intake limits and the per-stream quota reservation. A denied
/// decision never yields <see cref="IntakePolicyDecision.IsAccepted"/>, so the caller must not enqueue
/// or reserve an outbox row; an accepted decision carries the effective expiry to persist.
/// </summary>
public enum IntakePolicyDecisionKind
{
    Accepted,
    InvalidRequest,
    RecipientLimitExceeded,
    PayloadTooLarge,
    ComposedMessageTooLarge,
    Expired,
    ExpiryTooLong,
    QuotaExceeded,
    QuotaReservationMismatch
}

/// <summary>
/// Result of the intake policy evaluation. <see cref="StatusCode"/> is the HTTP status the caller
/// maps to, <see cref="ProblemType"/> the stable problem-details type, and
/// <see cref="RetryAfterSeconds"/> the mandatory Retry-After hint for 429 responses (zero for
/// every other outcome).
/// </summary>
public sealed record IntakePolicyDecision(
    IntakePolicyDecisionKind Kind,
    bool IsAccepted,
    int StatusCode,
    string? ProblemType,
    string Detail,
    int RetryAfterSeconds,
    DateTimeOffset? ResolvedExpiry)
{
    public static IntakePolicyDecision Accept(DateTimeOffset expiry) => new(
        IntakePolicyDecisionKind.Accepted,
        true,
        202,
        null,
        "Message accepted for intake.",
        0,
        expiry);

    public static IntakePolicyDecision Reject(
        IntakePolicyDecisionKind kind,
        int statusCode,
        string problemType,
        string detail,
        int retryAfterSeconds = 0,
        DateTimeOffset? resolvedExpiry = null) => new(
            kind,
            false,
            statusCode,
            problemType,
            detail,
            retryAfterSeconds,
            resolvedExpiry);
}

/// <summary>
/// Applies recipient, body and composed-message caps, the expiry window and the atomic
/// per-stream quota reservation before any intake state is written. Quota denial returns
/// 429 with a Retry-After hint and must not be followed by enqueue; duplicate reservations
/// consume no new units and are still accepted; a granted reservation must cover exactly the
/// new recipient count so no recipient is charged twice or left uncharged.
/// </summary>
public static class QuotaPolicy
{
    public const string InvalidRequestProblemType = "urn:mailer:problem:invalid-request";

    public const string RecipientLimitExceededProblemType = "urn:mailer:problem:recipient-limit-exceeded";

    public const string PayloadTooLargeProblemType = "urn:mailer:problem:payload-too-large";

    public const string ComposedMessageTooLargeProblemType = "urn:mailer:problem:composed-message-too-large";

    public const string ExpiredProblemType = "urn:mailer:problem:expired-request";

    public const string ExpiryTooLongProblemType = "urn:mailer:problem:expiry-too-long";

    public const string RateLimitedProblemType = "urn:mailer:problem:rate-limited";

    public const string QuotaReservationMismatchProblemType = "urn:mailer:problem:quota-reservation-mismatch";

    /// <summary>
    /// Evaluates one intake request against the limits and the quota reservation produced by the
    /// caller in the same transaction. The quota result must come from the reservation attempt
    /// for the same scope and recipient count; a mismatch is a server fault and never accepted.
    /// </summary>
    public static IntakePolicyDecision Evaluate(
        IntakeLimits limits,
        int recipientCount,
        int bodyBytes,
        int composedMessageBytes,
        DateTimeOffset now,
        DateTimeOffset? requestedExpiry,
        QuotaReservationResult quota)
    {
        if (recipientCount < 1)
        {
            return IntakePolicyDecision.Reject(
                IntakePolicyDecisionKind.InvalidRequest,
                400,
                InvalidRequestProblemType,
                "recipients must contain at least one address.");
        }

        if (recipientCount > limits.MaxRecipients)
        {
            return IntakePolicyDecision.Reject(
                IntakePolicyDecisionKind.RecipientLimitExceeded,
                400,
                RecipientLimitExceededProblemType,
                $"The request contains {recipientCount} recipients, above the {limits.MaxRecipients} per-request cap.");
        }

        if (bodyBytes > limits.MaxBodyBytes)
        {
            return IntakePolicyDecision.Reject(
                IntakePolicyDecisionKind.PayloadTooLarge,
                413,
                PayloadTooLargeProblemType,
                $"The request body is {bodyBytes} bytes, above the {limits.MaxBodyBytes}-byte intake limit.");
        }

        if (composedMessageBytes > limits.MaxComposedMessageBytes)
        {
            return IntakePolicyDecision.Reject(
                IntakePolicyDecisionKind.ComposedMessageTooLarge,
                413,
                ComposedMessageTooLargeProblemType,
                $"The composed message is {composedMessageBytes} bytes, above the {limits.MaxComposedMessageBytes}-byte limit.");
        }

        var expiry = requestedExpiry ?? now.Add(limits.DefaultExpiry);

        if (expiry <= now)
        {
            return IntakePolicyDecision.Reject(
                IntakePolicyDecisionKind.Expired,
                400,
                ExpiredProblemType,
                "The message expiry must be in the future.");
        }

        if (expiry > now.Add(limits.MaxExpiry))
        {
            return IntakePolicyDecision.Reject(
                IntakePolicyDecisionKind.ExpiryTooLong,
                400,
                ExpiryTooLongProblemType,
                $"The message expiry exceeds the maximum {limits.MaxExpiry} intake window.");
        }

        if (quota.IsDenied)
        {
            return IntakePolicyDecision.Reject(
                IntakePolicyDecisionKind.QuotaExceeded,
                429,
                RateLimitedProblemType,
                $"The tenant/app/stream quota is exhausted ({quota.UsedUnits}/{quota.QuotaLimit} units used).",
                retryAfterSeconds: limits.QuotaRetryAfterSeconds);
        }

        if (!quota.IsDuplicate && quota.ReservedUnits != recipientCount)
        {
            return IntakePolicyDecision.Reject(
                IntakePolicyDecisionKind.QuotaReservationMismatch,
                500,
                QuotaReservationMismatchProblemType,
                $"The quota reservation covered {quota.ReservedUnits} units for {recipientCount} new recipients.");
        }

        return IntakePolicyDecision.Accept(expiry);
    }
}