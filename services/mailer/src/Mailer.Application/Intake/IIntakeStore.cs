using System;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Domain.Messages;
using Mailer.Domain.Tenancy;

namespace Mailer.Application.Intake;

/// <summary>
/// Outcome of submitting one atomic intake command. <see cref="Accepted"/> is a newly committed
/// message, <see cref="Duplicate"/> means the key already resolves to the same content and the
/// caller should reuse the returned message id, and <see cref="Conflict"/> means the key is bound
/// to different content and must be reported as HTTP 409 by the transport layer.
/// </summary>
public enum IntakeDecision
{
    Accepted,
    Duplicate,
    Conflict
}

/// <summary>
/// Result of an atomic intake submission. It carries the resolved message id and content hash so
/// the transport can return the same 202 body for a replay and a distinct conflict for a
/// payload mismatch. <see cref="ObservedAt"/> is the submission clock, not a new commit time.
/// </summary>
public sealed record IntakeResult(
    Guid MessageId,
    string ContentHash,
    DateTimeOffset ObservedAt,
    IntakeDecision Decision)
{
    public bool IsNew => Decision == IntakeDecision.Accepted;

    public bool IsDuplicate => Decision == IntakeDecision.Duplicate;

    public bool IsConflict => Decision == IntakeDecision.Conflict;
}

/// <summary>
/// One atomic intake submission: an already validated immutable message, the caller's idempotency
/// key, the key retention window and the server clock. The command is immutable and validates its
/// inputs before the store is called, so a bad key, an expired retention window or an expired
/// message is a client error (<see cref="ArgumentException"/>) rather than a database conflict.
/// </summary>
public sealed record IntakeCommand(
    Message Message,
    string IdempotencyKey,
    DateTimeOffset KeyExpiresAt,
    DateTimeOffset Now)
{
    /// <summary>The identity reference resolved by a scoped intake reader, when the host uses one.</summary>
    public string? VerifiedSenderIdentityId { get; internal init; }

    /// <summary>
    /// Creates a submission command. The message must not be expired, the key retention must be
    /// strictly in the future, and the key must be a single opaque token of at most 255 characters
    /// with no whitespace or control characters (the same bounds the persistence key column and the
    /// domain record enforce).
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="message"/> is null.</exception>
    /// <exception cref="ArgumentException">Any argument is default, malformed or inconsistent.</exception>
    public static IntakeCommand Create(
        Message message,
        string idempotencyKey,
        DateTimeOffset keyExpiresAt,
        DateTimeOffset now)
    {
        if (message is null)
        {
            throw new ArgumentNullException(nameof(message));
        }

        if (message.Scope == default)
        {
            throw new ArgumentException("An intake command requires a non-default tenancy scope.", nameof(message));
        }

        if (message.ExpiresAt <= now)
        {
            throw new ArgumentException(
                "An intake message must not be expired at the submission time.",
                nameof(message));
        }

        if (keyExpiresAt <= now)
        {
            throw new ArgumentException(
                "An idempotency key expiry must be strictly after the submission time.",
                nameof(keyExpiresAt));
        }

        ValidateKey(idempotencyKey);

        return new IntakeCommand(message, idempotencyKey, keyExpiresAt, now);
    }

    private static void ValidateKey(string? idempotencyKey)
    {
        if (string.IsNullOrEmpty(idempotencyKey))
        {
            throw new ArgumentException("An idempotency key must not be empty.", nameof(idempotencyKey));
        }

        if (idempotencyKey.Length > IdempotencyRecord.MaxKeyLength)
        {
            throw new ArgumentException(
                $"An idempotency key must not exceed {IdempotencyRecord.MaxKeyLength} characters.",
                nameof(idempotencyKey));
        }

        if (idempotencyKey != idempotencyKey.Trim())
        {
            throw new ArgumentException(
                "An idempotency key must not have leading or trailing whitespace.",
                nameof(idempotencyKey));
        }

        foreach (char character in idempotencyKey)
        {
            if (char.IsControl(character) || char.IsWhiteSpace(character))
            {
                throw new ArgumentException(
                    "An idempotency key must not contain whitespace or control characters.",
                    nameof(idempotencyKey));
            }
        }
    }
}

/// <summary>
/// Atomic intake persistence contract. One call commits the message, every recipient, one dispatch
/// per recipient and the idempotency record together, or none of them. Replays resolve to the
/// original message; payload mismatches are conflicts, not silent overwrites.
/// </summary>
public interface IIntakeStore
{
    /// <summary>
    /// Submits one intake atomically. On success the returned id is the newly committed message; a
    /// duplicate returns the original id and content hash; a conflict returns the existing hash.
    /// </summary>
    /// <param name="command">The validated submission.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The intake decision and resolved message.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="command"/> is null.</exception>
    /// <exception cref="Db.UpdateException">The database rejected the write and the transaction was rolled back.</exception>
    Task<IntakeResult> SubmitAsync(IntakeCommand command, CancellationToken cancellationToken = default);
}

/// <summary>
/// Optional atomic transaction boundary for quota reservation and intake persistence. When
/// supplied by the composition root, <see cref="MessageIntakeService"/> executes quota reservation
/// and intake submission inside one database transaction so any pre-commit failure or rejection
/// leaves neither quota nor message rows behind.
/// </summary>
public interface IIntakeTransaction
{
    Task<T> ExecuteAsync<T>(
        Func<CancellationToken, Task<T>> action,
        Func<T, bool> shouldCommit,
        CancellationToken cancellationToken = default);
}
