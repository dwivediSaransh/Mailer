using System;

namespace Mailer.Domain.Messages;

/// <summary>
/// Lifecycle state of one internal send attempt. <see cref="AcceptedByTransport"/> means a transport
/// accepted the handoff; it is not inbox delivery. <see cref="Unknown"/> is the ambiguous handoff
/// state and is terminal: it must never be resumed without an explicit reconciliation decision.
/// The queue itself only carries ids and scheduling data; it never retries, reroutes or decides policy.
/// </summary>
public enum SendAttemptStatus
{
    /// <summary>Created and eligible to be leased once the dispatch is ready.</summary>
    Queued,

    /// <summary>Currently held by a worker for one submission.</summary>
    Leased,

    /// <summary>One transport submission was accepted. Not delivery.</summary>
    AcceptedByTransport,

    /// <summary>A proven preacceptance failure; retry requires caller caps and expiry.</summary>
    NotAcceptedTransient,

    /// <summary>A proven preacceptance permanent failure.</summary>
    NotAcceptedPermanent,

    /// <summary>Refused before handoff by a policy check.</summary>
    PolicyBlocked,

    /// <summary>Outcome unknown after a possible handoff; quarantined and never blindly requeued.</summary>
    Unknown
}

/// <summary>
/// Immutable record of one internal send attempt for one recipient. The attempt identifier is
/// stable across every transition and restore and is supplied by the caller; it is never derived
/// from the message, recipient, content hash or any transport receipt, so it remains a reliable
/// internal correlation key. Status transitions are explicit and validated, and a transition
/// returns a new instance so an attempt cannot be mutated in place.
/// </summary>
public sealed class SendAttempt
{
    /// <summary>
    /// Stable opaque attempt identifier. Never <see cref="Guid.Empty"/> once created through
    /// <see cref="Create"/> or <see cref="Restore"/>.
    /// </summary>
    public Guid Id { get; }

    /// <summary>The message this attempt belongs to. Never <see cref="Guid.Empty"/>.</summary>
    public Guid MessageId { get; }

    /// <summary>The recipient this attempt targets. Never <see cref="Guid.Empty"/>.</summary>
    public Guid RecipientId { get; }

    /// <summary>The per-recipient attempt sequence; never zero and unique per recipient.</summary>
    public int AttemptNumber { get; }

    /// <summary>
    /// The recorded lifecycle state. Never undefined once created through <see cref="Create"/> or
    /// <see cref="Restore"/>.
    /// </summary>
    public SendAttemptStatus Status { get; }

    /// <summary>The explicit creation timestamp. Never default.</summary>
    public DateTimeOffset CreatedAt { get; }

    /// <summary>
    /// The explicit last-update timestamp. Never default and never before <see cref="CreatedAt"/>.
    /// </summary>
    public DateTimeOffset UpdatedAt { get; }

    private SendAttempt(
        Guid id,
        Guid messageId,
        Guid recipientId,
        int attemptNumber,
        SendAttemptStatus status,
        DateTimeOffset createdAt,
        DateTimeOffset updatedAt)
    {
        Id = id;
        MessageId = messageId;
        RecipientId = recipientId;
        AttemptNumber = attemptNumber;
        Status = status;
        CreatedAt = createdAt;
        UpdatedAt = updatedAt;
    }

    /// <summary>
    /// Creates an attempt with an explicit stable id, owning message/recipient ids, attempt number
    /// and creation timestamp. The creation time is also the initial last-update time.
    /// </summary>
    /// <param name="id">The persisted opaque attempt identifier.</param>
    /// <param name="messageId">The owning message identifier.</param>
    /// <param name="recipientId">The target recipient identifier.</param>
    /// <param name="attemptNumber">The per-recipient attempt sequence; positive and unique.</param>
    /// <param name="status">The initial lifecycle state; must be defined.</param>
    /// <param name="createdAt">The explicit creation timestamp.</param>
    /// <returns>The immutable attempt.</returns>
    /// <exception cref="ArgumentException">Any id, attempt number or timestamp is default or malformed.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The status is not a defined send attempt state.</exception>
    public static SendAttempt Create(
        Guid id,
        Guid messageId,
        Guid recipientId,
        int attemptNumber,
        SendAttemptStatus status,
        DateTimeOffset createdAt)
    {
        return Restore(id, messageId, recipientId, attemptNumber, status, createdAt, createdAt);
    }

    /// <summary>
    /// Rehydrates a persisted attempt with its explicit stable id and stored state. The state must
    /// be a defined value and the timestamps must be explicit and ordered, so no attempt can be
    /// created in a bogus state or with a time before its creation.
    /// </summary>
    /// <param name="id">The persisted opaque attempt identifier.</param>
    /// <param name="messageId">The persisted message identifier.</param>
    /// <param name="recipientId">The persisted recipient identifier.</param>
    /// <param name="attemptNumber">The persisted per-recipient attempt sequence.</param>
    /// <param name="status">The persisted lifecycle state.</param>
    /// <param name="createdAt">The persisted creation timestamp.</param>
    /// <param name="updatedAt">The persisted last-update timestamp.</param>
    /// <returns>The rehydrated immutable attempt.</returns>
    /// <exception cref="ArgumentException">Any id, attempt number or timestamp is default or malformed.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The status is not a defined send attempt state.</exception>
    public static SendAttempt Restore(
        Guid id,
        Guid messageId,
        Guid recipientId,
        int attemptNumber,
        SendAttemptStatus status,
        DateTimeOffset createdAt,
        DateTimeOffset updatedAt)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("A send attempt requires a non-empty opaque identifier.", nameof(id));
        }

        if (messageId == Guid.Empty)
        {
            throw new ArgumentException("A send attempt requires a non-empty message identifier.", nameof(messageId));
        }

        if (recipientId == Guid.Empty)
        {
            throw new ArgumentException("A send attempt requires a non-empty recipient identifier.", nameof(recipientId));
        }

        if (attemptNumber <= 0)
        {
            throw new ArgumentException("A send attempt number must be positive.", nameof(attemptNumber));
        }

        if (createdAt == default)
        {
            throw new ArgumentException(
                "A send attempt requires an explicit creation timestamp; the default timestamp is not allowed.",
                nameof(createdAt));
        }

        if (updatedAt == default)
        {
            throw new ArgumentException(
                "A send attempt requires an explicit last-update timestamp; the default timestamp is not allowed.",
                nameof(updatedAt));
        }

        if (updatedAt < createdAt)
        {
            throw new ArgumentException(
                "A send attempt last-update time must not precede its creation timestamp.",
                nameof(updatedAt));
        }

        if (!Enum.IsDefined(status))
        {
            throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown send attempt state.");
        }

        return new SendAttempt(id, messageId, recipientId, attemptNumber, status, createdAt, updatedAt);
    }

    /// <summary>
    /// Returns the attempt in <paramref name="next"/> with the same stable identity, message,
    /// recipient and attempt number. Queued and leased attempts can move to any documented outcome;
    /// every terminal state is final.
    /// </summary>
    /// <param name="next">The target lifecycle state.</param>
    /// <param name="updatedAt">The explicit last-update timestamp for the transition.</param>
    /// <returns>The transitioned immutable attempt.</returns>
    /// <exception cref="ArgumentException">The target state is terminal for the current state or the timestamp is malformed.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The target state is not a defined send attempt state.</exception>
    public SendAttempt Transition(SendAttemptStatus next, DateTimeOffset updatedAt)
    {
        if (!Enum.IsDefined(next))
        {
            throw new ArgumentOutOfRangeException(nameof(next), next, "Unknown send attempt state.");
        }

        if (updatedAt == default)
        {
            throw new ArgumentException(
                "A transition requires an explicit last-update timestamp; the default timestamp is not allowed.",
                nameof(updatedAt));
        }

        if (updatedAt < CreatedAt)
        {
            throw new ArgumentException(
                "A transition last-update time must not precede the attempt creation timestamp.",
                nameof(updatedAt));
        }

        if (!IsAllowedTransition(Status, next))
        {
            throw new ArgumentException($"Send attempt {Status} cannot transition to {next}.", nameof(next));
        }

        return Restore(Id, MessageId, RecipientId, AttemptNumber, next, CreatedAt, updatedAt);
    }

    /// <summary>True when the attempt was accepted by a transport; this is not delivery.</summary>
    public bool IsAcceptedByTransport => Status == SendAttemptStatus.AcceptedByTransport;

    /// <summary>True when the attempt outcome is ambiguous after a possible handoff.</summary>
    public bool IsUnknown => Status == SendAttemptStatus.Unknown;

    /// <summary>Returns the stable id, message/recipient ids, attempt number and state in canonical form.</summary>
    public override string ToString() =>
        $"{Id}: message={MessageId} recipient={RecipientId} attempt={AttemptNumber} {Status}";

    private static bool IsAllowedTransition(SendAttemptStatus current, SendAttemptStatus next)
    {
        if (current is SendAttemptStatus.AcceptedByTransport
            or SendAttemptStatus.NotAcceptedTransient
            or SendAttemptStatus.NotAcceptedPermanent
            or SendAttemptStatus.PolicyBlocked
            or SendAttemptStatus.Unknown)
        {
            return false;
        }

        return current is SendAttemptStatus.Queued or SendAttemptStatus.Leased;
    }
}