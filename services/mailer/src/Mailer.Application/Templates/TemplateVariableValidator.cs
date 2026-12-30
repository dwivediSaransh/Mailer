using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Mailer.Domain.Messages;
using Mailer.Domain.Templates;

namespace Mailer.Application.Templates;

/// <summary>
/// The accepted type of a template variable. Values are always strings at the message boundary;
/// the type describes how the value must be interpreted so a template cannot silently receive a
/// number formatted as text or a boolean spelled incorrectly.
/// </summary>
public enum TemplateVariableType
{
    /// <summary>Any text; only its length is constrained.</summary>
    String,

    /// <summary>A base-10 decimal number parsed invariantly.</summary>
    Number,

    /// <summary>The literal text true or false, case-insensitive.</summary>
    Boolean,

    /// <summary>An ISO 8601 date/time parsed with the invariant culture.</summary>
    DateTime,
}

/// <summary>
/// One declared template variable: its name, type, whether the template requires it and the
/// maximum accepted value length in characters. Construction is the only way to set a part and
/// every part is validated, so no invalid declaration can enter a schema.
/// </summary>
public sealed class TemplateVariableDefinition
{
    /// <summary>Maximum accepted variable name length in characters (matches the template id rule).</summary>
    public const int MaxNameLength = TemplateDefinition.MaxIdLength;

    /// <summary>Hard ceiling for every variable value, shared with the persisted message envelope.</summary>
    public const int MaxValueLength = Message.MaxVariableValueLength;

    /// <summary>The validated variable name; never null, empty or malformed once created.</summary>
    public string Name { get; }

    /// <summary>The required interpretation of the value; never unknown once created.</summary>
    public TemplateVariableType Type { get; }

    /// <summary>True when the template requires the variable to be present.</summary>
    public bool Required { get; }

    /// <summary>The maximum accepted value length in characters; never zero, negative or over the shared ceiling.</summary>
    public int MaxLength { get; }

    private TemplateVariableDefinition(string name, TemplateVariableType type, bool required, int maxLength)
    {
        Name = name;
        Type = type;
        Required = required;
        MaxLength = maxLength;
    }

    /// <summary>
    /// Creates a variable declaration. Names follow the template id rules (ASCII letters, digits,
    /// '.', '_' and '-', starting alphanumeric, at most 128 characters), types must be known,
    /// required is explicit and the length bound is between 1 and the shared message ceiling.
    /// </summary>
    /// <exception cref="ArgumentNullException">The name is null.</exception>
    /// <exception cref="ArgumentException">The name is empty, over-long or malformed, the length bound is out of range, or the type is not a known <see cref="TemplateVariableType"/>.</exception>
    public static TemplateVariableDefinition Create(
        string? name,
        TemplateVariableType type,
        bool required,
        int maxLength)
    {
        if (name is null)
        {
            throw new ArgumentNullException(nameof(name));
        }

        if (name.Length == 0)
        {
            throw new ArgumentException("Variable name must not be empty.", nameof(name));
        }

        if (name.Length > MaxNameLength)
        {
            throw new ArgumentException($"Variable name must not exceed {MaxNameLength} characters.", nameof(name));
        }

        if (!char.IsAsciiLetterOrDigit(name[0]))
        {
            throw new ArgumentException("Variable name must start with an ASCII letter or digit.", nameof(name));
        }

        foreach (char c in name)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-'))
            {
                throw new ArgumentException(
                    $"Variable name contains an invalid character '{c}'; allowed characters are ASCII letters, digits, '.', '_' and '-'.",
                    nameof(name));
            }
        }

        if (!Enum.IsDefined(typeof(TemplateVariableType), type))
        {
            throw new ArgumentException($"Unknown variable type '{type}'.", nameof(type));
        }

        if (maxLength < 1 || maxLength > MaxValueLength)
        {
            throw new ArgumentException(
                $"Variable max length must be between 1 and {MaxValueLength} characters.",
                nameof(maxLength));
        }

        return new TemplateVariableDefinition(name, type, required, maxLength);
    }

    /// <summary>
    /// Tries to create a variable declaration without throwing.
    /// </summary>
    public static bool TryCreate(
        string? name,
        TemplateVariableType type,
        bool required,
        int maxLength,
        out TemplateVariableDefinition? definition)
    {
        definition = null;
        try
        {
            definition = Create(name, type, required, maxLength);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}

/// <summary>
/// An immutable, ordered declaration of the variables a template may use. The schema is the
/// single source of truth for names, types, required-ness and per-variable size bounds; the
/// validator never invents a variable and never reads anything from outside its arguments.
/// </summary>
public sealed class TemplateVariableSchema
{
    /// <summary>A schema with no declarations; valid for templates with no placeholders.</summary>
    public static TemplateVariableSchema Empty { get; } = new(Array.Empty<TemplateVariableDefinition>());

    /// <summary>The declared variables in declaration order; never null or mutated.</summary>
    public IReadOnlyList<TemplateVariableDefinition> Variables { get; }

    private TemplateVariableSchema(IEnumerable<TemplateVariableDefinition> variables)
    {
        Variables = Array.AsReadOnly(variables.ToArray());
    }

    /// <summary>
    /// Creates a schema from declarations. Names must be unique ordinally and every declaration
    /// must already be valid; duplicates would make lookup ambiguous, so they are rejected.
    /// </summary>
    /// <exception cref="ArgumentNullException">The sequence or an element is null.</exception>
    /// <exception cref="ArgumentException">The sequence is null, a name repeats or a declaration is invalid.</exception>
    public static TemplateVariableSchema Create(IEnumerable<TemplateVariableDefinition> definitions)
    {
        if (definitions is null)
        {
            throw new ArgumentNullException(nameof(definitions));
        }

        var list = definitions.ToArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var definition in list)
        {
            if (definition is null)
            {
                throw new ArgumentNullException(nameof(definitions));
            }

            if (!seen.Add(definition.Name))
            {
                throw new ArgumentException($"Variable name '{definition.Name}' is declared more than once.", nameof(definitions));
            }
        }

        return new TemplateVariableSchema(list);
    }

    /// <summary>
    /// Tries to create a schema without throwing.
    /// </summary>
    public static bool TryCreate(
        IEnumerable<TemplateVariableDefinition> definitions,
        out TemplateVariableSchema? schema)
    {
        schema = null;
        try
        {
            schema = Create(definitions);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Looks up a declaration by name ordinally; false when the name is not declared.</summary>
    public bool TryGet(string name, out TemplateVariableDefinition definition)
    {
        foreach (var candidate in Variables)
        {
            if (string.Equals(candidate.Name, name, StringComparison.Ordinal))
            {
                definition = candidate;
                return true;
            }
        }

        definition = null!;
        return false;
    }
}

/// <summary>
/// The kind of a template variable validation problem. Codes are stable so callers can map them
/// to a typed 400/422 without parsing messages.
/// </summary>
public enum TemplateVariableIssueCode
{
    /// <summary>A required variable has no value.</summary>
    Missing,

    /// <summary>A placeholder or supplied key is not declared in the schema.</summary>
    Unknown,

    /// <summary>A value cannot be interpreted as its declared type.</summary>
    TypeMismatch,

    /// <summary>A value is longer than its declared or the shared maximum length.</summary>
    TooLong,

    /// <summary>The template content contains a malformed or unclosed placeholder.</summary>
    MalformedPlaceholder,
}

/// <summary>
/// One concrete validation problem, including the variable it applies to and a redacted,
/// non-content-bearing message suitable for a typed error response.
/// </summary>
public sealed record TemplateVariableIssue(string Variable, TemplateVariableIssueCode Code, string Message);

/// <summary>
/// The result of validating a template version's content and variables against a schema. It is
/// valid exactly when there are no issues; failures are data, not exceptions, so intake can
/// reject the request before enqueue without throwing on ordinary validation input.
/// </summary>
public sealed record TemplateVariableValidationResult(IReadOnlyList<TemplateVariableIssue> Issues)
{
    /// <summary>True when the content, schema and supplied values agree.</summary>
    public bool IsValid => Issues.Count == 0;

    /// <summary>The shared valid result for a schema with no issues.</summary>
    public static TemplateVariableValidationResult Valid { get; } = new(Array.Empty<TemplateVariableIssue>());
}

/// <summary>
/// Pure template variable validation: extracts every {{placeholder}} from the template content,
/// checks it against the declared schema, checks every supplied value against its declaration
/// and enforces the shared variable size ceiling. It performs no I/O, no remote fetch and no
/// rendering, so it can run before enqueue with only the in-memory template and values.
/// </summary>
public static class TemplateVariableValidator
{
    /// <summary>
    /// Validates a template version's content against a schema and a variable snapshot.
    /// </summary>
    /// <param name="version">The template version whose content is validated; must not be null.</param>
    /// <param name="schema">The declared variable schema; must not be null.</param>
    /// <param name="variables">The supplied variable values keyed by name; must not be null.</param>
    /// <returns>The validation result; valid when no issue is produced.</returns>
    /// <exception cref="ArgumentNullException">Any argument is null.</exception>
    public static TemplateVariableValidationResult Validate(
        TemplateVersion version,
        TemplateVariableSchema schema,
        IReadOnlyDictionary<string, string> variables)
    {
        if (version is null)
        {
            throw new ArgumentNullException(nameof(version));
        }

        if (schema is null)
        {
            throw new ArgumentNullException(nameof(schema));
        }

        if (variables is null)
        {
            throw new ArgumentNullException(nameof(variables));
        }

        var issues = new List<TemplateVariableIssue>();

        foreach (string name in ExtractPlaceholders(version.Content, issues))
        {
            if (!schema.TryGet(name, out _))
            {
                issues.Add(new TemplateVariableIssue(
                    name,
                    TemplateVariableIssueCode.Unknown,
                    $"Template references variable '{name}' which is not declared in the schema."));
            }
        }

        foreach (string key in variables.Keys)
        {
            if (!schema.TryGet(key, out _))
            {
                issues.Add(new TemplateVariableIssue(
                    key,
                    TemplateVariableIssueCode.Unknown,
                    $"Variable '{key}' is supplied but not declared in the schema."));
            }
        }

        foreach (TemplateVariableDefinition definition in schema.Variables)
        {
            if (!variables.TryGetValue(definition.Name, out string? value))
            {
                if (definition.Required)
                {
                    issues.Add(new TemplateVariableIssue(
                        definition.Name,
                        TemplateVariableIssueCode.Missing,
                        $"Required variable '{definition.Name}' is missing."));
                }

                continue;
            }

            if (value is null)
            {
                issues.Add(new TemplateVariableIssue(
                    definition.Name,
                    definition.Required ? TemplateVariableIssueCode.Missing : TemplateVariableIssueCode.TypeMismatch,
                    $"Variable '{definition.Name}' has no value."));
                continue;
            }

            int maxLength = Math.Min(definition.MaxLength, TemplateVariableDefinition.MaxValueLength);
            if (value.Length > maxLength)
            {
                issues.Add(new TemplateVariableIssue(
                    definition.Name,
                    TemplateVariableIssueCode.TooLong,
                    $"Variable '{definition.Name}' must not exceed {maxLength} characters."));
            }

            if (!TryConvert(definition.Type, value, out _))
            {
                issues.Add(new TemplateVariableIssue(
                    definition.Name,
                    TemplateVariableIssueCode.TypeMismatch,
                    $"Variable '{definition.Name}' value does not match its declared type {definition.Type}."));
            }
        }

        return issues.Count == 0 ? TemplateVariableValidationResult.Valid : new TemplateVariableValidationResult(issues);
    }

    /// <summary>
    /// Extracts declared placeholder names in content order and records malformed or unclosed
    /// placeholders. Single braces (for example in CSS or JSON fragments) are literal text and
    /// are not placeholders.
    /// </summary>
    private static IEnumerable<string> ExtractPlaceholders(string content, List<TemplateVariableIssue> issues)
    {
        int index = 0;
        while (true)
        {
            int start = content.IndexOf("{{", index, StringComparison.Ordinal);
            if (start < 0)
            {
                yield break;
            }

            int end = content.IndexOf("}}", start + 2, StringComparison.Ordinal);
            if (end < 0)
            {
                issues.Add(new TemplateVariableIssue(
                    string.Empty,
                    TemplateVariableIssueCode.MalformedPlaceholder,
                    $"Template contains an unclosed placeholder starting at position {start}."));
                yield break;
            }

            string raw = content.Substring(start + 2, end - (start + 2));
            if (raw.Length == 0 || raw.Contains('{') || raw.Contains('}'))
            {
                issues.Add(new TemplateVariableIssue(
                    raw.Trim(),
                    TemplateVariableIssueCode.MalformedPlaceholder,
                    $"Template contains a malformed placeholder at position {start}."));
            }
            else
            {
                yield return raw.Trim();
            }

            index = end + 2;
        }
    }

    /// <summary>
    /// Interprets a value under its declared type using invariant parsing; false when the text
    /// is not a value of that type.
    /// </summary>
    private static bool TryConvert(TemplateVariableType type, string value, out string normalized)
    {
        normalized = value;
        return type switch
        {
            TemplateVariableType.String => true,
            TemplateVariableType.Number => decimal.TryParse(
                value.Trim(),
                NumberStyles.Number,
                CultureInfo.InvariantCulture,
                out _),
            TemplateVariableType.Boolean => bool.TryParse(value.Trim(), out _),
            TemplateVariableType.DateTime => DateTimeOffset.TryParse(
                value.Trim(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out _),
            _ => false,
        };
    }
}
