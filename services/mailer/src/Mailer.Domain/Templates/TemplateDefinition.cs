using System;
using Mailer.Domain.Tenancy;

namespace Mailer.Domain.Templates;

/// <summary>
/// Immutable identity of a logical template inside one tenancy scope (tenant/app/stream). A
/// definition pins the template id and the scope that owns it, so a version can never be created
/// in another tenant or under another app/stream without a new definition. There is no public
/// constructor or mutator and no default instance is meaningful.
/// </summary>
public sealed class TemplateDefinition
{
    /// <summary>Maximum accepted template id length in characters.</summary>
    public const int MaxIdLength = 128;

    /// <summary>The validated template id. Never null or empty once created through <see cref="Create"/>.</summary>
    public string TemplateId { get; }

    /// <summary>The owning tenancy scope. Never default once created through <see cref="Create"/>.</summary>
    public Scope Scope { get; }

    /// <summary>Explicit creation timestamp. Never the default value once created through <see cref="Create"/>.</summary>
    public DateTimeOffset CreatedAt { get; }

    private TemplateDefinition(string templateId, Scope scope, DateTimeOffset createdAt)
    {
        TemplateId = templateId;
        Scope = scope;
        CreatedAt = createdAt;
    }

    /// <summary>
    /// Creates a logical template definition from its explicit id, scope and creation timestamp.
    /// Every part must be supplied: no overload invents a scope, and a default scope, default
    /// timestamp or malformed id is rejected, so no placeholder definition can exist.
    /// </summary>
    /// <param name="templateId">The template id; ASCII letters, digits, '.', '_' and '-', starting alphanumeric, at most 128 characters.</param>
    /// <param name="scope">The tenancy scope that owns the template.</param>
    /// <param name="createdAt">The explicit creation timestamp.</param>
    /// <returns>The immutable definition.</returns>
    /// <exception cref="ArgumentException">The scope or timestamp is default, the id is null, empty, over-long or malformed.</exception>
    public static TemplateDefinition Create(string? templateId, Scope scope, DateTimeOffset createdAt)
    {
        if (scope.Equals(default(Scope)))
        {
            throw new ArgumentException(
                "A template definition requires a valid tenancy scope; the default scope is not allowed.",
                nameof(scope));
        }

        if (createdAt == default)
        {
            throw new ArgumentException(
                "A template definition requires an explicit creation timestamp; the default timestamp is not allowed.",
                nameof(createdAt));
        }

        return new TemplateDefinition(RequireId(templateId), scope, createdAt);
    }

    /// <summary>
    /// Tries to create a template definition without throwing.
    /// </summary>
    /// <param name="templateId">The candidate template id.</param>
    /// <param name="scope">The candidate tenancy scope.</param>
    /// <param name="createdAt">The candidate creation timestamp.</param>
    /// <param name="definition">The created definition when valid; otherwise <see cref="null"/>.</param>
    /// <returns>True when every part is valid.</returns>
    public static bool TryCreate(
        string? templateId,
        Scope scope,
        DateTimeOffset createdAt,
        out TemplateDefinition? definition)
    {
        definition = null;
        try
        {
            definition = Create(templateId, scope, createdAt);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Structural equality: definitions are equal only when the template id and the owning scope
    /// match. Creation timestamps are audit metadata, not identity, so they are excluded.
    /// </summary>
    public bool Equals(TemplateDefinition? other) =>
        other is not null
        && string.Equals(TemplateId, other.TemplateId, StringComparison.Ordinal)
        && Scope == other.Scope;

    /// <summary>Structural equality against any object; non-definition values are never equal.</summary>
    public override bool Equals(object? obj) => Equals(obj as TemplateDefinition);

    /// <summary>Hash code over the id and scope so equal definitions hash equally.</summary>
    public override int GetHashCode() => HashCode.Combine(TemplateId, Scope);

    /// <summary>Compares two definitions by id and scope.</summary>
    public static bool operator ==(TemplateDefinition? left, TemplateDefinition? right) => Equals(left, right);

    /// <summary>Compares two definitions by id and scope.</summary>
    public static bool operator !=(TemplateDefinition? left, TemplateDefinition? right) => !Equals(left, right);

    /// <summary>Canonical log form: template id and owning scope.</summary>
    public override string ToString() => $"{TemplateId} @ {Scope}";

    private static string RequireId(string? value)
    {
        if (value is null)
        {
            throw new ArgumentNullException(nameof(value));
        }

        if (value.Length == 0)
        {
            throw new ArgumentException("Template id must not be empty.", nameof(value));
        }

        if (value.Length > MaxIdLength)
        {
            throw new ArgumentException($"Template id must not exceed {MaxIdLength} characters.", nameof(value));
        }

        if (!char.IsAsciiLetterOrDigit(value[0]))
        {
            throw new ArgumentException("Template id must start with an ASCII letter or digit.", nameof(value));
        }

        foreach (char c in value)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-'))
            {
                throw new ArgumentException(
                    $"Template id contains an invalid character '{c}'; allowed characters are ASCII letters, digits, '.', '_' and '-'.",
                    nameof(value));
            }
        }

        return value;
    }
}