using System;

namespace Mailer.Domain.Messages;

/// <summary>
/// Lifecycle state of one queued dispatch. The queue itself only carries ids and scheduling data;
/// it never retries, reroutes or decides policy. <see cref="Unknown"/> is the ambiguous handoff
/// state and is terminal: it must never be resumed without an explicit reconciliation decision.
/// </summary>
public enum OutboxState
{
    /// <summary>Queued and eligible to be claimed once <see cref="OutboxItem.AvailableAt"/> is reached.</summary>
    Pending,

    /// <summary>Currently held by a leased worker.</summary>
    InProgress,

    /// <summary>One transport submission was accepted.</summary>
    Sent,

    /// <summary>A proven preacceptance failure; retry requires caller caps and expiry.</summary>
    Failed,

    /// <summary>Outcome unknown after a possible handoff; quarantined and never blindly requeued.</summary>
    Unknown
}

/// <summary>
/// Immutable outbox record for one message/recipient pair. Identity is opaque and carries no
/// transport receipt; the record only says which message and recipient must be dispatched, in what
/// order, and from when. State transitions are explicit and validated, and a transition returns a
/// new instance so a queued record cannot be mutated in place.
/// </summary>
public sealed class OutboxItem
{
    /// <summary>Opaque dispatch identifier. Never <see cref="Guid.Empty"/>.</summary>
    public Guid Id { get; }

    /// <summary>The message this dispatch belongs to. Never <see cref="Guid.Empty"/>.</summary>
    public Guid MessageId { get; }

    /// <summary>The recipient this dispatch targets. Never <see cref="Guid.Empty"/>.</summary>
    public Guid RecipientId { get; }

    /// <summary>The canonical per-message dispatch order; never negative.</summary>
    public int Sequence { get; }

    /// <summary>Earliest time the dispatch may be claimed; never default and not before creation.</summary>
    public DateTimeOffset AvailableAt { get; }

    /// <summary>The explicit creation timestamp. Never default.</summary>
    public DateTimeOffset CreatedAt { get; }

    /// <summary>The current lifecycle state. Never unknown once created through <see cref="Create"/>.</summary>
    public OutboxState State { get; }

    private OutboxItem(
        Guid id,
        Guid messageId,
        Guid recipientId,
        int sequence,
        DateTimeOffset availableAt,
        DateTimeOffset createdAt,
        OutboxState state)
    {
        Id = id;
        MessageId = messageId;
        RecipientId = recipientId;
        Sequence = sequence;
        AvailableAt = availableAt;
        CreatedAt = createdAt;
        State = state;
    }

    /// <summary>
    /// Creates a queued dispatch in <see cref="OutboxState.Pending"/> with an explicit opaque id and
    /// scheduling time.
    /// </summary>
    /// <param name="id">The persisted opaque dispatch identifier.</param>
    /// <param name="messageId">The owning message identifier.</param>
    /// <param name="recipientId">The target recipient identifier.</param>
    /// <param name="sequence">The per-message dispatch order.</param>
    /// <param name="availableAt">Earliest claim time, not before creation.</param>
    /// <param name="createdAt">The explicit creation timestamp.</param>
    /// <returns>The immutable pending dispatch.</returns>
    /// <exception cref="ArgumentException">Any id, sequence, state or timestamp is default or malformed.</exception>
    public static OutboxItem Create(
        Guid id,
        Guid messageId,
        Guid recipientId,
        int sequence,
        DateTimeOffset availableAt,
        DateTimeOffset createdAt)
    {
        return Restore(id, messageId, recipientId, sequence, availableAt, createdAt, OutboxState.Pending);
    }

    /// <summary>
    /// Rehydrates a persisted dispatch with its explicit id and stored state. The state must be a
    /// defined value; default (unspecified) states are rejected so no record can be created in a
    /// bogus state.
    /// </summary>
    /// <param name="id">The persisted opaque dispatch identifier.</param>
    /// <param name="messageId">The owning message identifier.</param>
    /// <param name="recipientId">The target recipient identifier.</param>
    /// <param name="sequence">The per-message dispatch order.</param>
    /// <param name="availableAt">The persisted earliest claim time.</param>
    /// <param name="createdAt">The persisted creation time.</param>
    /// <param name="state">The persisted lifecycle state.</param>
    /// <returns>The rehydrated immutable dispatch.</returns>
    /// <exception cref="ArgumentException">Any id, sequence, state or timestamp is default or malformed.</exception>
    public static OutboxItem Restore(
        Guid id,
        Guid messageId,
        Guid recipientId,
        int sequence,
        DateTimeOffset availableAt,
        DateTimeOffset createdAt,
        OutboxState state)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("A dispatch requires a non-empty opaque identifier.", nameof(id));
        }

        if (messageId == Guid.Empty)
        {
            throw new ArgumentException("A dispatch requires a non-empty message identifier.", nameof(messageId));
        }

        if (recipientId == Guid.Empty)
        {
            throw new ArgumentException("A dispatch requires a non-empty recipient identifier.", nameof(recipientId));
        }

        if (sequence < 0)
        {
            throw new ArgumentException("A dispatch sequence must not be negative.", nameof(sequence));
        }

        if (createdAt == default)
        {
            throw new ArgumentException(
                "A dispatch requires an explicit creation timestamp; the default timestamp is not allowed.",
                nameof(createdAt));
        }

        if (availableAt == default)
        {
            throw new ArgumentException(
                "A dispatch requires an explicit availability timestamp; the default timestamp is not allowed.",
                nameof(availableAt));
        }

        if (availableAt < createdAt)
        {
            throw new ArgumentException(
                "A dispatch availability time must not precede its creation timestamp.",
                nameof(availableAt));
        }

        if (!Enum.IsDefined(state))
        {
            throw new ArgumentOutOfRangeException(nameof(state), state, "Unknown dispatch state.");
        }

        return new OutboxItem(id, messageId, recipientId, sequence, availableAt, createdAt, state);
    }

    /// <summary>
    /// Returns a dispatch in <paramref name="next"/> with the same identity and timestamps. Only the
    /// documented transitions are allowed: pending can start, fail or become ambiguous; in-progress
    /// can complete, fail or become ambiguous; a proven failure may return to pending for a retry
    /// governed by caller caps and expiry; sent and unknown are terminal.
    /// </summary>
    /// <param name="next">The target lifecycle state.</param>
    /// <returns>The transitioned immutable dispatch.</returns>
    /// <exception cref="ArgumentException">The target state is unknown or the transition is not allowed.</exception>
    public OutboxItem Transition(OutboxState next)
    {
        if (!Enum.IsDefined(next))
        {
            throw new ArgumentOutOfRangeException(nameof(next), next, "Unknown dispatch state.");
        }

        if (!IsAllowedTransition(State, next))
        {
            throw new ArgumentException($"Dispatch state {State} cannot transition to {next}.", nameof(next));
        }

        return new OutboxItem(
            Id,
            MessageId,
            RecipientId,
            Sequence,
            AvailableAt,
            CreatedAt,
            next);
    }

    /// <summary>
    /// True when the dispatch is pending and its availability time has been reached. A dispatched,
    /// failed or ambiguous dispatch is never due.
    /// </summary>
    /// <param name="now">The explicit evaluation time.</param>
    /// <returns>True when the dispatch is claimable at <paramref name="now"/>.</returns>
    public bool IsDueAt(DateTimeOffset now) =>
        State == OutboxState.Pending && now >= AvailableAt;

    /// <summary>Returns the opaque id, message/recipient ids, sequence and state in canonical form.</summary>
    public override string ToString() =>
        $"{Id}: message={MessageId} recipient={RecipientId} seq={Sequence} {State}";

    private static bool IsAllowedTransition(OutboxState current, OutboxState next) => (current, next) switch
    {
        (OutboxState.Pending, OutboxState.InProgress) => true,
        (OutboxState.Pending, OutboxState.Failed) => true,
        (OutboxState.Pending, OutboxState.Unknown) => true,
        (OutboxState.InProgress, OutboxState.Sent) => true,
        (OutboxState.InProgress, OutboxState.Failed) => true,
        (OutboxState.InProgress, OutboxState.Unknown) => true,
        (OutboxState.Failed, OutboxState.Pending) => true,
        _ => false
    };
}