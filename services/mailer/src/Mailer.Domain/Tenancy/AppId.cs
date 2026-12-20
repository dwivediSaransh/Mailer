using System;

namespace Mailer.Domain.Tenancy;

/// <summary>
/// Opaque application identifier within a tenant. Immutable and value-equal to other app ids, but
/// never equal to a tenant or stream id with the same text.
/// </summary>
public readonly record struct AppId
{
    /// <summary>
    /// The validated identifier text. Never null once created through <see cref="Create"/>.
    /// </summary>
    public string Value { get; }

    private AppId(string value) => Value = value;

    /// <summary>
    /// Creates an app id, rejecting null, empty, whitespace-padded, over-length or malformed values.
    /// </summary>
    /// <param name="value">The identifier text; ASCII letters, digits, '.', '_' and '-' only, starting alphanumeric.</param>
    /// <returns>The validated app id.</returns>
    /// <exception cref="ArgumentException">The value is null or malformed.</exception>
    public static AppId Create(string? value)
    {
        IdentifierRules.RequireValid(value, nameof(AppId));
        return new AppId(value!);
    }

    /// <summary>
    /// Tries to create an app id without throwing.
    /// </summary>
    /// <param name="value">The candidate identifier text.</param>
    /// <param name="id">The created id when valid; otherwise <see cref="default"/>.</param>
    /// <returns>True when <paramref name="value"/> is a valid app id.</returns>
    public static bool TryCreate(string? value, out AppId id)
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