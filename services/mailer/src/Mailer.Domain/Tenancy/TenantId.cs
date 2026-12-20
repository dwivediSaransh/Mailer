using System;

namespace Mailer.Domain.Tenancy;

/// <summary>
/// Opaque tenant identifier. Immutable, value-equal and scoped to this type, so a tenant id can never
/// be confused with an app or stream id of the same text.
/// </summary>
public readonly record struct TenantId
{
    /// <summary>
    /// Maximum accepted length in characters (ASCII).
    /// </summary>
    public const int MaxLength = IdentifierRules.MaxLength;

    /// <summary>
    /// The validated identifier text. Never null once created through <see cref="Create"/>.
    /// </summary>
    public string Value { get; }

    private TenantId(string value) => Value = value;

    /// <summary>
    /// Creates a tenant id, rejecting null, empty, whitespace-padded, over-length or malformed values.
    /// </summary>
    /// <param name="value">The identifier text; ASCII letters, digits, '.', '_' and '-' only, starting alphanumeric.</param>
    /// <returns>The validated tenant id.</returns>
    /// <exception cref="ArgumentException">The value is null or malformed.</exception>
    public static TenantId Create(string? value)
    {
        IdentifierRules.RequireValid(value, nameof(TenantId));
        return new TenantId(value!);
    }

    /// <summary>
    /// Tries to create a tenant id without throwing.
    /// </summary>
    /// <param name="value">The candidate identifier text.</param>
    /// <param name="id">The created id when valid; otherwise <see cref="default"/>.</param>
    /// <returns>True when <paramref name="value"/> is a valid tenant id.</returns>
    public static bool TryCreate(string? value, out TenantId id)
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

/// <summary>
/// Shared syntax rules for opaque, caller-supplied identifiers. ASCII only, no whitespace inside the
/// value, no control characters, bounded length, and a leading alphanumeric character.
/// </summary>
internal static class IdentifierRules
{
    /// <summary>Maximum accepted identifier length in characters.</summary>
    public const int MaxLength = 128;

    /// <summary>
    /// Validates <paramref name="value"/> or throws <see cref="ArgumentException"/>.
    /// </summary>
    /// <param name="value">The candidate identifier text.</param>
    /// <param name="typeName">The owning type name used in the exception message.</param>
    public static void RequireValid(string? value, string typeName)
    {
        if (value is null)
        {
            throw new ArgumentNullException(typeName);
        }

        if (value.Length == 0)
        {
            throw new ArgumentException($"{typeName} must not be empty.", nameof(value));
        }

        if (value.Length > MaxLength)
        {
            throw new ArgumentException($"{typeName} must not exceed {MaxLength} characters.", nameof(value));
        }

        if (!char.IsAsciiLetterOrDigit(value[0]))
        {
            throw new ArgumentException($"{typeName} must start with an ASCII letter or digit.", nameof(value));
        }

        foreach (char c in value)
        {
            if (!IsAllowed(c))
            {
                throw new ArgumentException($"{typeName} contains an invalid character '{c}'; allowed characters are ASCII letters, digits, '.', '_' and '-'.", nameof(value));
            }
        }
    }

    private static bool IsAllowed(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-';
}