using System;
using System.Collections.Generic;
using System.Linq;
using Mailer.Domain.Messages;

namespace Mailer.Application.Status;

/// <summary>
/// Immutable per-recipient projection of one message's internal send attempts. The projection is
/// deterministic: the attempt with the greatest per-recipient attempt number determines the status
/// and the stable attempt id, and every attempt must share the message id. A status of
/// <see cref="SendAttemptStatus.AcceptedByTransport"/> is transport acceptance only, never inbox
/// delivery, and <see cref="SendAttemptStatus.Unknown"/> is distinct from every known outcome.
/// </summary>
public sealed record RecipientStatus
{
    /// <summary>The message whose attempts were projected. Never <see cref="Guid.Empty"/>.</summary>
    public required Guid MessageId { get; init; }

    /// <summary>The recipient this projection belongs to. Never <see cref="Guid.Empty"/>.</summary>
    public required Guid RecipientId { get; init; }

    /// <summary>The status recorded by the latest attempt for this recipient.</summary>
    public required SendAttemptStatus Status { get; init; }

    /// <summary>Stable id of the latest attempt that determined the projection.</summary>
    public required Guid LastAttemptId { get; init; }

    /// <summary>The latest attempt's last-update timestamp. Never default.</summary>
    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>The delivery-contract wire value for <see cref="Status"/>.</summary>
    public string WireStatus => Status switch
    {
        SendAttemptStatus.Queued => "queued",
        SendAttemptStatus.Leased => "leased",
        SendAttemptStatus.AcceptedByTransport => "accepted_by_transport",
        SendAttemptStatus.NotAcceptedTransient => "not_accepted_transient",
        SendAttemptStatus.NotAcceptedPermanent => "not_accepted_permanent",
        SendAttemptStatus.PolicyBlocked => "policy_blocked",
        SendAttemptStatus.Unknown => "unknown",
        _ => throw new ArgumentOutOfRangeException(nameof(Status), Status, "Unknown send attempt status.")
    };

    /// <summary>True when the latest attempt was accepted by a transport; not delivery.</summary>
    public bool IsAcceptedByTransport => Status == SendAttemptStatus.AcceptedByTransport;

    /// <summary>True when the latest attempt outcome is ambiguous after a possible handoff.</summary>
    public bool IsUnknown => Status == SendAttemptStatus.Unknown;

    /// <summary>
    /// Projects attempts to one immutable status per recipient. Throws for an empty collection,
    /// attempts from different messages, or duplicate attempt numbers for one recipient. A later
    /// attempt wins; an earlier acceptance never masks a later unknown or reworked outcome.
    /// </summary>
    /// <param name="attempts">Attempts for exactly one message.</param>
    /// <returns>One projection per recipient, ordered by recipient id.</returns>
    /// <exception cref="ArgumentException">The collection is empty, mixes messages, or repeats a recipient's attempt number.</exception>
    public static IReadOnlyList<RecipientStatus> Project(IReadOnlyCollection<SendAttempt> attempts)
    {
        if (attempts is null)
        {
            throw new ArgumentNullException(nameof(attempts));
        }

        if (attempts.Count == 0)
        {
            throw new ArgumentException("At least one send attempt is required.", nameof(attempts));
        }

        var messageId = attempts.First().MessageId;
        if (attempts.Any(attempt => attempt.MessageId != messageId))
        {
            throw new ArgumentException("All send attempts must belong to the same message.", nameof(attempts));
        }

        var duplicates = attempts
            .GroupBy(attempt => (attempt.RecipientId, attempt.AttemptNumber))
            .Where(group => group.Count() > 1)
            .ToList();

        if (duplicates.Count > 0)
        {
            throw new ArgumentException("Attempt numbers must be unique per recipient.", nameof(attempts));
        }

        return attempts
            .GroupBy(attempt => attempt.RecipientId)
            .OrderBy(group => group.Key, Comparer<Guid>.Default)
            .Select(group =>
            {
                var latest = group
                    .OrderByDescending(attempt => attempt.AttemptNumber)
                    .First();

                return new RecipientStatus
                {
                    MessageId = messageId,
                    RecipientId = group.Key,
                    Status = latest.Status,
                    LastAttemptId = latest.Id,
                    UpdatedAt = latest.UpdatedAt
                };
            })
            .ToList();
    }
}