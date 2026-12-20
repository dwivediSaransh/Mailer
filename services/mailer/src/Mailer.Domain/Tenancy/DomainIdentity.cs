using System;

namespace Mailer.Domain.Tenancy;

/// <summary>
/// Durable domain record for a sender identity. It pairs an opaque record id with the validated
/// sender identity and an explicit creation timestamp, and can only be created through
/// <see cref="Create"/>; it has no public default instance and no mutators, so a record cannot
/// be re-pointed at another scope or lose its verification state.
/// </summary>
public sealed class DomainIdentity
{
    /// <summary>
    /// The opaque record identifier. Never <see cref="Guid.Empty"/> once created through
    /// <see cref="Create"/>.
    /// </summary>
    public Guid Id { get; }

    /// <summary>
    /// The validated sender identity owned by this record. Never default once created through
    /// <see cref="Create"/>.
    /// </summary>
    public SenderIdentity Identity { get; }

    /// <summary>
    /// The explicit creation timestamp. Never the default value once created through
    /// <see cref="Create"/>.
    /// </summary>
    public DateTimeOffset CreatedAt { get; }

    private DomainIdentity(Guid id, SenderIdentity identity, DateTimeOffset createdAt)
    {
        Id = id;
        Identity = identity;
        CreatedAt = createdAt;
    }

    /// <summary>
    /// Creates a domain record from its explicit id, sender identity and creation timestamp.
    /// A default id, a default identity or a default timestamp is rejected so no placeholder or
    /// real-looking default record can exist.
    /// </summary>
    /// <param name="id">The opaque record identifier.</param>
    /// <param name="identity">The validated sender identity.</param>
    /// <param name="createdAt">The explicit creation timestamp.</param>
    /// <returns>The immutable domain record.</returns>
    /// <exception cref="ArgumentException">The id, identity or timestamp is default or malformed.</exception>
    public static DomainIdentity Create(Guid id, SenderIdentity identity, DateTimeOffset createdAt)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("A domain identity requires a non-empty record identifier.", nameof(id));
        }

        if (identity.Equals(default(SenderIdentity)))
        {
            throw new ArgumentException(
                "A domain identity requires an explicit sender identity; the default identity is not allowed.",
                nameof(identity));
        }

        if (createdAt == default)
        {
            throw new ArgumentException(
                "A domain identity requires an explicit creation timestamp; the default timestamp is not allowed.",
                nameof(createdAt));
        }

        return new DomainIdentity(id, identity, createdAt);
    }

    /// <summary>
    /// Returns the record id and the underlying sender identity in canonical form.
    /// </summary>
    public override string ToString() => $"{Id}: {Identity}";
}