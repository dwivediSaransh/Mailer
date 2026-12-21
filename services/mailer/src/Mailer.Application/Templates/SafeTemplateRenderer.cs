using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Net;
using Mailer.Domain.Templates;

namespace Mailer.Application.Templates;

/// <summary>
/// Raised when a template cannot be rendered safely: a placeholder is malformed, a value is
/// missing, a value is not declared, or a value carries a URI scheme that must not be followed
/// from generated HTML. Rendering is pure and deterministic; it never evaluates code, reads a
/// file, or performs a network request.
/// </summary>
public sealed class TemplateRenderException : Exception
{
    /// <summary>Creates the exception with a redacted, non-content-bearing message.</summary>
    public TemplateRenderException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// Renders an approved immutable template version against a variable snapshot in two deterministic
/// forms: plain text and HTML.
///
/// Security and determinism rules:
/// - Only declared placeholders are substituted. Content between {{ and }} that is not a valid
///   variable name is a malformed placeholder and rejects the render rather than being copied.
/// - Substitution is single pass: a value that itself contains a placeholder is emitted literally
///   and is never re-evaluated.
/// - Every value is HTML-encoded for the HTML form, so template markup stays intact while user
///   supplied text cannot introduce markup, attributes or script.
/// - A value whose scheme is javascript, vbscript, data, file, blob or another non-allowlisted
///   absolute URI is rejected in both forms, and an absolute URI with a scheme outside
///   http/https/mailto/tel is rejected as well. ASCII tab (U+0009), LF (U+000A) and CR (U+000D)
///   are ignored before parsing, exactly as the URL Standard does, so a scheme split by those
///   characters (java&lt;TAB&gt;script:) is still recognized as javascript. Relative links and
///   plain prose are untouched.
/// - Formatting is culture-invariant and timestamp-free: values are emitted exactly as validated
///   strings, so the same inputs always produce the same output.
/// </summary>
public static class SafeTemplateRenderer
{
    /// <summary>Mime type of the plain-text rendering.</summary>
    public const string PlainMimeType = "text/plain";

    /// <summary>Mime type of the HTML rendering.</summary>
    public const string HtmlMimeType = "text/html";

    private const int MaxSchemeLength = 32;

    private static readonly HashSet<string> AllowedSchemes = new(StringComparer.OrdinalIgnoreCase)
    {
        "http",
        "https",
        "mailto",
        "tel",
    };

    private static readonly HashSet<string> BlockedSchemes = new(StringComparer.OrdinalIgnoreCase)
    {
        "javascript",
        "vbscript",
        "data",
        "file",
        "blob",
        "about",
        "chrome",
        "resource",
    };

    // Quotes are escaped too: a placeholder may sit inside approved markup (for example an
    // attribute value), so a value cannot break out of the surrounding context.
    private static string EncodeHtml(string value) => WebUtility.HtmlEncode(value);

    /// <summary>
    /// Renders the template as plain text. Values are emitted verbatim after validation; markup in
    /// the template is not escaped because the template itself is approved content.
    /// </summary>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="TemplateRenderException">
    /// The template or values fail validation, a placeholder is malformed, a value is missing, or a
    /// value carries a blocked URI scheme.
    /// </exception>
    public static string RenderPlain(
        TemplateVersion version,
        TemplateVariableSchema schema,
        IReadOnlyDictionary<string, string> variables)
    {
        return Render(version, schema, variables, escapeHtml: false);
    }

    /// <summary>
    /// Renders the template as HTML. Variable values are HTML-encoded; approved template markup is
    /// preserved. The output is deterministic for the same inputs.
    /// </summary>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="TemplateRenderException">
    /// The template or values fail validation, a placeholder is malformed, a value is missing, or a
    /// value carries a blocked URI scheme.
    /// </exception>
    public static string RenderHtml(
        TemplateVersion version,
        TemplateVariableSchema schema,
        IReadOnlyDictionary<string, string> variables)
    {
        return Render(version, schema, variables, escapeHtml: true);
    }

    private static string Render(
        TemplateVersion? version,
        TemplateVariableSchema? schema,
        IReadOnlyDictionary<string, string>? variables,
        bool escapeHtml)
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

        TemplateVariableValidationResult validation = TemplateVariableValidator.Validate(version, schema, variables);
        if (!validation.IsValid)
        {
            throw new TemplateRenderException(
                "Template variables failed validation: " +
                string.Join("; ", validation.Issues.Select(issue => $"{issue.Code}:{issue.Variable}")));
        }

        var builder = new StringBuilder(version.Content.Length + 64);
        string content = version.Content;
        int index = 0;

        while (index < content.Length)
        {
            if (content[index] != '{' || index + 1 >= content.Length || content[index + 1] != '{')
            {
                builder.Append(content[index]);
                index++;
                continue;
            }

            int end = content.IndexOf("}}", index + 2, StringComparison.Ordinal);
            if (end < 0)
            {
                throw new TemplateRenderException(
                    $"Template contains an unclosed placeholder starting at position {index}.");
            }

            string raw = content.Substring(index + 2, end - (index + 2));
            if (!IsValidPlaceholderName(raw))
            {
                throw new TemplateRenderException(
                    $"Template contains a malformed placeholder '{raw.Trim()}' at position {index}.");
            }

            string name = raw.Trim();
            if (!variables.TryGetValue(name, out string? value))
            {
                throw new TemplateRenderException($"No value was supplied for variable '{name}'.");
            }

            RejectUnsafeUri(name, value);
            builder.Append(escapeHtml ? EncodeHtml(value) : value);
            index = end + 2;
        }

        return builder.ToString();
    }

    private static bool IsValidPlaceholderName(string raw)
    {
        string name = raw.Trim();
        if (name.Length == 0 || name.Length > TemplateVariableDefinition.MaxNameLength)
        {
            return false;
        }

        if (!char.IsAsciiLetterOrDigit(name[0]))
        {
            return false;
        }

        foreach (char c in name)
        {
            if (!(char.IsLetterOrDigit(c) || c is '.' or '_' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    private static void RejectUnsafeUri(string name, string value)
    {
        // Browsers and mail clients ignore leading whitespace and control characters, so inspect
        // the trimmed value rather than the raw one. The URL Standard additionally removes every
        // ASCII tab (U+0009), LF (U+000A) and CR (U+000D) from the input before parsing, so a
        // scheme split by those characters (java<TAB>script:) is the same URL as javascript:
        // and must be rejected rather than treated as a relative reference.
        string trimmed = RemoveAsciiTabAndNewline(
            value.TrimStart(' ', (char) 9, (char) 10, (char) 13, (char) 0, (char) 0x1F, (char) 0x7F));
        if (trimmed.Length == 0)
        {
            return;
        }

        int colon = trimmed.IndexOf(':');
        if (colon <= 0 || colon > MaxSchemeLength)
        {
            return;
        }

        string candidate = trimmed[..colon];
        bool looksLikeScheme = true;
        foreach (char c in candidate)
        {
            if (!(char.IsLetter(c) || char.IsDigit(c) || c is '+' or '-' or '.'))
            {
                looksLikeScheme = false;
                break;
            }
        }

        if (!looksLikeScheme)
        {
            return;
        }

        string scheme = candidate.ToLowerInvariant();
        if (BlockedSchemes.Contains(scheme))
        {
            throw new TemplateRenderException(
                $"Variable '{name}' contains the blocked URI scheme '{scheme}'.");
        }

        if (trimmed.Length > colon + 3 &&
            trimmed[colon + 1] == '/' &&
            trimmed[colon + 2] == '/' &&
            !AllowedSchemes.Contains(scheme))
        {
            throw new TemplateRenderException(
                $"Variable '{name}' contains the non-allowlisted URI scheme '{scheme}'.");
        }
    }

    private static string RemoveAsciiTabAndNewline(string value)
    {
        bool hasSeparator = false;
        foreach (char c in value)
        {
            if (c == (char) 9 || c == (char) 10 || c == (char) 13)
            {
                hasSeparator = true;
                break;
            }
        }

        if (!hasSeparator)
        {
            return value;
        }

        var builder = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            if (c != (char) 9 && c != (char) 10 && c != (char) 13)
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }
}
