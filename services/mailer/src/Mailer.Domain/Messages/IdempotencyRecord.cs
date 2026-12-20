using System;
using System.Linq;

using Mailer.Domain.Tenancy;

namespace Mailer.Domain.Messages;

/// <summary>
/// Immutable idempotency record binding a caller key to exactly one message inside one tenancy scope.
/// The key is scoped: the same key text in a different scope is a different record, and the record
/// also pins the content hash so a retry with different content cannot silently reuse the first
/// message. Uniqueness of (scope, key) is enforced by persistence; this type only makes the binding
/// explicit and immutable. No transport receipt or provider value is stored.
/// </summary>
public sealed class IdempotencyRecord
{
    /// <summary>Maximum accepted idempotency key length in characters.</summary>
    public const int MaxKeyLength = 255;

    /// <summary>Length of a SHA-256 content hash in hexadecimal characters.</summary>
    public const int ContentHashLength = Message.ContentHashLength;

    /// <summary>The tenancy scope that owns the key. Never default.</summary>
    public Scope Scope { get; }

    /// <summary>The caller-supplied opaque key. Never empty, padded or containing whitespace/control characters.</summary>
    public string IdempotencyKey { get; }

    /// <summary>The message this key resolved to. Never <see cref="Guid.Empty"/>.</summary>
    public Guid MessageId { get; }

    /// <summary>The content hash of that message at creation time. Never empty.</summary>
    public string ContentHash { get; }

    /// <summary>The key retention expiry. Never default and strictly after creation.</summary>
    public DateTimeOffset ExpiresAt { get; }

    /// <summary>The explicit creation timestamp. Never default.</summary>
    public DateTimeOffset CreatedAt { get; }

    private IdempotencyRecord(
        Scope scope,
        string idempotencyKey,
        Guid messageId,
        string contentHash,
        DateTimeOffset expiresAt,
        DateTimeOffset createdAt)
    {
        Scope = scope;
        IdempotencyKey = idempotencyKey;
        MessageId = messageId;
        ContentHash = contentHash;
        ExpiresAt = expiresAt;
        CreatedAt = createdAt;
    }

    /// <summary>
    /// Creates a record from its explicit scope, key, message id and content hash.
    /// </summary>
    /// <param name="scope">The owning tenancy scope.</param>
    /// <param name="idempotencyKey">The caller-supplied opaque key.</param>
    /// <param name="messageId">The resolved message identifier.</param>
    /// <param name="contentHash">The resolved message content hash.</param>
    /// <param name="expiresAt">Key retention expiry strictly after creation.</param>
    /// <param name="createdAt">The explicit creation timestamp.</param>
    /// <returns>The immutable idempotency record.</returns>
    /// <exception cref="ArgumentException">Any argument is default, malformed or inconsistent.</exception>
    public static IdempotencyRecord Create(
        Scope scope,
        string idempotencyKey,
        Guid messageId,
        string contentHash,
        DateTimeOffset expiresAt,
        DateTimeOffset createdAt)
    {
        if (scope.Equals(default(Scope)))
        {
            throw new ArgumentException("An idempotency record requires a valid tenancy scope.", nameof(scope));
        }

        if (messageId == Guid.Empty)
        {
            throw new ArgumentException("An idempotency record requires a non-empty message identifier.", nameof(messageId));
        }

        ValidateKey(idempotencyKey);

        if (contentHash is null)
        {
            throw new ArgumentNullException(nameof(contentHash));
        }

        if (contentHash.Length != ContentHashLength || !contentHash.All(IsHexLower))
        {
            throw new ArgumentException(
                $"Content hash must be {ContentHashLength} lowercase hexadecimal characters.",
                nameof(contentHash));
        }

        if (createdAt == default)
        {
            throw new ArgumentException(
                "An idempotency record requires an explicit creation timestamp; the default timestamp is not allowed.",
                nameof(createdAt));
        }

        if (expiresAt == default)
        {
            throw new ArgumentException(
                "An idempotency record requires an explicit expiry timestamp; the default timestamp is not allowed.",
                nameof(expiresAt));
        }

        if (expiresAt <= createdAt)
        {
            throw new ArgumentException(
                "An idempotency record expiry must be strictly after its creation timestamp.",
                nameof(expiresAt));
        }

        return new IdempotencyRecord(scope, idempotencyKey, messageId, contentHash, expiresAt, createdAt);
    }

    /// <summary>
    /// Creates a record bound to an already constructed message, verifying that the message belongs
    /// to the supplied scope and using its id and content hash. This prevents a record from pointing
    /// at a message outside the key's scope or at different content than recorded.
    /// </summary>
    /// <param name="scope">The owning tenancy scope.</param>
    /// <param name="idempotencyKey">The caller-supplied opaque key.</param>
    /// <param name="message">The resolved message.</param>
    /// <param name="expiresAt">Key retention expiry strictly after creation.</param>
    /// <param name="createdAt">The explicit creation timestamp.</param>
    /// <returns>The immutable idempotency record.</returns>
    /// <exception cref="ArgumentException">The message is null, outside the scope, or any argument is malformed.</exception>
    public static IdempotencyRecord Create(
        Scope scope,
        string idempotencyKey,
        Message message,
        DateTimeOffset expiresAt,
        DateTimeOffset createdAt)
    {
        if (message is null)
        {
            throw new ArgumentNullException(nameof(message));
        }

        if (!message.Scope.Equals(scope))
        {
            throw new ArgumentException(
                "The idempotency key scope must match the message scope.",
                nameof(scope));
        }

        return Create(scope, idempotencyKey, message.Id, message.ContentHash, expiresAt, createdAt);
    }

    /// <summary>True when the record points at the given message and content.</summary>
    public bool Matches(Guid messageId, string contentHash) =>
        MessageId == messageId && string.Equals(ContentHash, contentHash, StringComparison.Ordinal);

    /// <summary>True when the record still points at the given message and the key has not expired.</summary>
    public bool IsActiveAt(DateTimeOffset now) =>
        now < ExpiresAt && Matches(MessageId, ContentHash);

    /// <summary>Returns the scope, key, message id and retention expiry in canonical form.</summary>
    public override string ToString() =>
        $"{Scope} key={IdempotencyKey} message={MessageId} expires={ExpiresAt:O}";

    private static void ValidateKey(string? idempotencyKey)
    {
        if (idempotencyKey is null)
        {
            throw new ArgumentNullException(nameof(idempotencyKey));
        }

        if (idempotencyKey.Length == 0)
        {
            throw new ArgumentException("An idempotency key must not be empty.", nameof(idempotencyKey));
        }

        if (idempotencyKey.Length > MaxKeyLength)
        {
            throw new ArgumentException($"An idempotency key must not exceed {MaxKeyLength} characters.", nameof(idempotencyKey));
        }

        if (idempotencyKey != idempotencyKey.Trim())
        {
            throw new ArgumentException(
                "An idempotency key must not have leading or trailing whitespace.",
                nameof(idempotencyKey));
        }

        foreach (char character in idempotencyKey)
        {
            // Keys are opaque but must survive transport as a single header/token value: no
            // whitespace or control characters, which would allow splitting or injection.
            if (char.IsControl(character) || char.IsWhiteSpace(character))
            {
                throw new ArgumentException(
                    "An idempotency key must not contain whitespace or control characters.",
                    nameof(idempotencyKey));
            }
        }
    }

    private static bool IsHexLower(char value) =>
        (value >= '0' && value <= '9') || (value >= 'a' && value <= 'f');
}