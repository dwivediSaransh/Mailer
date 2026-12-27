using System;

namespace Mailer.Domain.Dispatch;

/// <summary>
/// Why an attempt is held in the dead-letter queue instead of being retried automatically.
/// </summary>
public enum DeadLetterReasonCode
{
    /// <summary>A proven preacceptance transient non-acceptance; replayable only under its expiry window.</summary>
    TransientPreacceptanceFailure,

    /// <summary>Permanent non-acceptance; terminal, replay is not authorized.</summary>
    PermanentNonAcceptance,

    /// <summary>The handoff was blocked by policy; replay is not authorized.</summary>
    PolicyBlocked,

    /// <summary>The handoff outcome is ambiguous; a resolution is required before any replay.</summary>
    UnknownOutcome,

    /// <summary>The attempt cannot be matched to a known submission; review is required.</summary>
    UnmatchedAttempt,
}

/// <summary>
/// A safe dead-letter record: ids, the bounded reason and the optional resolution only.
/// It deliberately carries no recipient, subject, body, provider identifier or credential, so a
/// dead letter can be persisted, inspected and replayed without retaining message content.
/// </summary>
public sealed record DeadLetterRecord(
    Guid DeadLetterId,
    Guid MessageId,
    Guid AttemptId,
    int AttemptNumber,
    DeadLetterReasonCode ReasonCode,
    string Reason,
    string? Resolution,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ReplayExpiresAt)
{
    /// <summary>Maximum accepted length of the dead-letter reason in characters.</summary>
    public const int MaxReasonLength = 512;

    /// <summary>Maximum accepted length of the resolution in characters.</summary>
    public const int MaxResolutionLength = 512;

    /// <summary>True when the outcome is ambiguous and an explicit resolution is mandatory before replay.</summary>
    public bool RequiresResolution => ReasonCode == DeadLetterReasonCode.UnknownOutcome;

    /// <summary>True only for a proven preacceptance transient non-acceptance.</summary>
    public bool IsRetryableReason => ReasonCode == DeadLetterReasonCode.TransientPreacceptanceFailure;

    /// <summary>
    /// Creates and validates a dead-letter record. Every id must be non-empty, the attempt number
    /// at least one, the reason non-empty and bounded, any resolution non-empty and bounded, and a
    /// recorded expiry must fall after creation. Validation fails closed: no record is produced
    /// with a missing reason, a contradictory expiry or an oversized diagnostic.
    /// </summary>
    public static DeadLetterRecord Create(
        Guid deadLetterId,
        Guid messageId,
        Guid attemptId,
        int attemptNumber,
        DeadLetterReasonCode reasonCode,
        string reason,
        string? resolution,
        DateTimeOffset createdAt,
        DateTimeOffset? replayExpiresAt)
    {
        if (deadLetterId == Guid.Empty)
        {
            throw new ArgumentException("The dead letter id is required.", nameof(deadLetterId));
        }

        if (messageId == Guid.Empty)
        {
            throw new ArgumentException("The message id is required.", nameof(messageId));
        }

        if (attemptId == Guid.Empty)
        {
            throw new ArgumentException("The attempt id is required.", nameof(attemptId));
        }

        if (attemptNumber < 1)
        {
            throw new ArgumentException("The attempt number must be at least one.", nameof(attemptNumber));
        }

        if (createdAt == default)
        {
            throw new ArgumentException("The dead letter creation time is required.", nameof(createdAt));
        }

        RequireBoundedText(reason, nameof(reason), MaxReasonLength);

        if (resolution is not null)
        {
            RequireBoundedText(resolution, nameof(resolution), MaxResolutionLength);

            if (resolution.Trim().Length == 0)
            {
                throw new ArgumentException("The resolution must not be blank.", nameof(resolution));
            }
        }

        if (replayExpiresAt is DateTimeOffset expiresAt && expiresAt <= createdAt)
        {
            throw new ArgumentException(
                "The replay expiry must be after the dead letter creation time.",
                nameof(replayExpiresAt));
        }

        return new DeadLetterRecord(
            deadLetterId,
            messageId,
            attemptId,
            attemptNumber,
            reasonCode,
            reason,
            resolution,
            createdAt,
            replayExpiresAt);
    }

    private static void RequireBoundedText(string? value, string propertyName, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"{propertyName} is required.", propertyName);
        }

        if (value.Length > maxLength)
        {
            throw new ArgumentException(
                $"{propertyName} must not exceed {maxLength} characters.",
                propertyName);
        }
    }
}