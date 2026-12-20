using System;

namespace Mailer.Domain.Tenancy;

/// <summary>
/// Opaque stream identifier within an app. Immutable and value-equal to other stream ids, but never
/// equal to a tenant or app id with the same text.
/// </summary>
public readonly record struct StreamId
{
    /// <summary>
    /// The validated identifier text. Never null once created through <see cref="Create"/>.
    /// </summary>
    public string Value { get; }

    private StreamId(string value) => Value = value;

    /// <summary>
    /// Creates a stream id, rejecting null, empty, whitespace-padded, over-length or malformed values.
    /// </summary>
    /// <param name="value">The identifier text; ASCII letters, digits, '.', '_' and '-' only, starting alphanumeric.</param>
    /// <returns>The validated stream id.</returns>
    /// <exception cref="ArgumentException">The value is null or malformed.</exception>
    public static StreamId Create(string? value)
    {
        IdentifierRules.RequireValid(value, nameof(StreamId));
        return new StreamId(value!);
    }

    /// <summary>
    /// Tries to create a stream id without throwing.
    /// </summary>
    /// <param name="value">The candidate identifier text.</param>
    /// <param name="id">The created id when valid; otherwise <see cref="default"/>.</param>
    /// <returns>True when <paramref name="value"/> is a valid stream id.</returns>
    public static bool TryCreate(string? value, out StreamId id)
    {
        id = default;
        try
        {
            id = Create(value);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Returns the identifier text.
    /// </summary>
    public override string ToString() => Value;
}