using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Mailer.Domain.Templates;

namespace Mailer.Application.Templates;

/// <summary>
/// The frozen output of rendering one immutable template version against one exact variable set:
/// both plain-text and HTML forms, their UTF-8 bytes, SHA-256 hashes and byte lengths, the
/// template version that produced them (including its content hash), and a hash of the variable
/// set. A snapshot is immutable once created: there is no setter or mutator, so the bytes, hashes
/// and version a retry observes are the ones that were frozen at first render.
/// </summary>
/// <remarks>
/// The snapshot carries everything needed to send without re-rendering, which is what makes a
/// retry use the original content even after a newer template version exists. Hashes are over the
/// UTF-8 bytes, matching <see cref="TemplateVersion.ComputeContentHash"/>'s encoding and lowercase
/// hexadecimal form. <see cref="Verify"/> recomputes every hash from the frozen bytes so a
/// corrupted snapshot is detected instead of being sent.
/// </remarks>
public sealed class RenderedContent
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly byte[] _plainUtf8;
    private readonly byte[] _htmlUtf8;

    /// <summary>
    /// Creates a frozen snapshot from already rendered text. Callers outside the snapshot service
    /// should not construct one; the service is the only place a snapshot is produced and pinned.
    /// </summary>
    /// <param name="template">The immutable template version that produced the content; must not be null.</param>
    /// <param name="plainText">The plain-text rendering; must not be null.</param>
    /// <param name="htmlText">The HTML rendering; must not be null.</param>
    /// <param name="schemaFingerprint">The canonical schema fingerprint; must not be null.</param>
    /// <param name="variablesHash">The canonical SHA-256 of the supplied variables; must not be null.</param>
    /// <param name="frozenAt">The explicit freeze timestamp; must not be the default value.</param>
    /// <exception cref="ArgumentNullException">The template, text, schema fingerprint or variables hash is null.</exception>
    /// <exception cref="ArgumentException">The freeze timestamp is default.</exception>
    internal RenderedContent(
        TemplateVersion template,
        string plainText,
        string htmlText,
        string schemaFingerprint,
        string variablesHash,
        DateTimeOffset frozenAt)
    {
        if (template is null)
        {
            throw new ArgumentNullException(nameof(template));
        }

        if (plainText is null)
        {
            throw new ArgumentNullException(nameof(plainText));
        }

        if (htmlText is null)
        {
            throw new ArgumentNullException(nameof(htmlText));
        }

        if (schemaFingerprint is null)
        {
            throw new ArgumentNullException(nameof(schemaFingerprint));
        }

        if (variablesHash is null)
        {
            throw new ArgumentNullException(nameof(variablesHash));
        }

        if (frozenAt == default)
        {
            throw new ArgumentException(
                "A render snapshot requires an explicit freeze timestamp; the default timestamp is not allowed.",
                nameof(frozenAt));
        }

        Template = template;
        PlainText = plainText;
        HtmlText = htmlText;
        _plainUtf8 = EncodeStrict(plainText);
        _htmlUtf8 = EncodeStrict(htmlText);
        PlainSha256 = Sha256Hex(_plainUtf8);
        HtmlSha256 = Sha256Hex(_htmlUtf8);
        SchemaFingerprint = schemaFingerprint;
        VariablesHash = variablesHash;
        FrozenAt = frozenAt;
    }

    /// <summary>The exact immutable template version (and content hash) that produced this snapshot.</summary>
    public TemplateVersion Template { get; }

    /// <summary>The frozen plain-text rendering. Never null.</summary>
    public string PlainText { get; }

    /// <summary>The frozen HTML rendering. Never null.</summary>
    public string HtmlText { get; }

    /// <summary>The frozen plain-text bytes as a UTF-8 span; never null.</summary>
    public ReadOnlySpan<byte> PlainUtf8 => _plainUtf8;

    /// <summary>The frozen HTML bytes as a UTF-8 span; never null.</summary>
    public ReadOnlySpan<byte> HtmlUtf8 => _htmlUtf8;

    /// <summary>SHA-256 of <see cref="PlainUtf8"/> as lowercase hexadecimal (64 characters).</summary>
    public string PlainSha256 { get; }

    /// <summary>SHA-256 of <see cref="HtmlUtf8"/> as lowercase hexadecimal (64 characters).</summary>
    public string HtmlSha256 { get; }

    /// <summary>Length of <see cref="PlainUtf8"/> in bytes; matches the frozen bytes, not the string.</summary>
    public long PlainByteLength => _plainUtf8.Length;

    /// <summary>Length of <see cref="HtmlUtf8"/> in bytes; matches the frozen bytes, not the string.</summary>
    public long HtmlByteLength => _htmlUtf8.Length;

    /// <summary>Canonical SHA-256 of the declared schema (names, types, required-ness, bounds).</summary>
    public string SchemaFingerprint { get; }

    /// <summary>Canonical SHA-256 of the exact variable set that was rendered.</summary>
    public string VariablesHash { get; }

    /// <summary>Explicit freeze timestamp; never the default value once created.</summary>
    public DateTimeOffset FrozenAt { get; }

    /// <summary>
    /// True when the supplied version and variables are exactly the ones this snapshot was frozen
    /// from. Version equality includes content, hash, state, approver and scope but not audit
    /// timestamps; schema and variables are compared by canonical hash.
    /// </summary>
    public bool Matches(TemplateVersion version, string schemaFingerprint, string variablesHash)
    {
        if (version is null)
        {
            throw new ArgumentNullException(nameof(version));
        }

        if (schemaFingerprint is null)
        {
            throw new ArgumentNullException(nameof(schemaFingerprint));
        }

        if (variablesHash is null)
        {
            throw new ArgumentNullException(nameof(variablesHash));
        }

        return Template.Equals(version)
            && string.Equals(schemaFingerprint, SchemaFingerprint, StringComparison.Ordinal)
            && string.Equals(VariablesHash, variablesHash, StringComparison.Ordinal);
    }

    /// <summary>
    /// Recomputes the hashes and byte lengths from the frozen bytes and throws when any value no
    /// longer matches. Use before sending a snapshot whose provenance cannot be trusted.
    /// </summary>
    /// <exception cref="InvalidOperationException">A hash, byte length or encoding does not match the frozen content.</exception>
    public void Verify()
    {
        if (!string.Equals(PlainSha256, Sha256Hex(_plainUtf8), StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The plain-text hash does not match the frozen bytes.");
        }

        if (!string.Equals(HtmlSha256, Sha256Hex(_htmlUtf8), StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The HTML hash does not match the frozen bytes.");
        }

        if (PlainText is null || HtmlText is null)
        {
            throw new InvalidOperationException("The frozen text is missing.");
        }

        if (Encoding.UTF8.GetByteCount(PlainText) != _plainUtf8.Length ||
            Encoding.UTF8.GetByteCount(HtmlText) != _htmlUtf8.Length)
        {
            throw new InvalidOperationException("The frozen text does not round-trip to the frozen bytes.");
        }

        if (Template.ContentHash != TemplateVersion.ComputeContentHash(Template.Content))
        {
            throw new InvalidOperationException("The pinned template content hash does not match its content.");
        }
    }

    /// <summary>
    /// Canonical SHA-256 over the schema declarations: names, types, required-ness and per-variable
    /// length bounds, ordered by name so declaration order does not change the fingerprint.
    /// </summary>
    internal static string ComputeSchemaFingerprint(TemplateVariableSchema schema)
    {
        if (schema is null)
        {
            throw new ArgumentNullException(nameof(schema));
        }

        var builder = new StringBuilder();
        foreach (TemplateVariableDefinition definition in schema.Variables.OrderBy(d => d.Name, StringComparer.Ordinal))
        {
            builder.Append(definition.Name).Append('\u001f')
                .Append(definition.Type).Append('\u001f')
                .Append(definition.Required).Append('\u001f')
                .Append(definition.MaxLength).Append('\u001e');
        }

        return Sha256Hex(Encoding.UTF8.GetBytes(builder.ToString()));
    }

    /// <summary>
    /// Canonical SHA-256 over the exact variable set: ordinally sorted names, each name and value
    /// length-prefixed with big-endian 32-bit lengths, so no key or value can be confused with
    /// another. A null value is rejected before cache lookup, so it cannot alias an empty string.
    /// </summary>
    internal static string ComputeVariablesHash(IReadOnlyDictionary<string, string> variables)
    {
        if (variables is null)
        {
            throw new ArgumentNullException(nameof(variables));
        }

        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> length = stackalloc byte[sizeof(int)];
        foreach (string key in variables.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            byte[] name = EncodeStrict(key);
            byte[] value = EncodeStrict(variables[key]
                ?? throw new TemplateRenderException("A supplied template variable has no value."));
            BinaryPrimitives.WriteInt32BigEndian(length, name.Length);
            hash.AppendData(length);
            hash.AppendData(name);
            BinaryPrimitives.WriteInt32BigEndian(length, value.Length);
            hash.AppendData(length);
            hash.AppendData(value);
        }

        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static byte[] EncodeStrict(string value)
    {
        try
        {
            return StrictUtf8.GetBytes(value);
        }
        catch (EncoderFallbackException)
        {
            throw new TemplateRenderException("Template input or output contains invalid UTF-16.");
        }
    }

    private static string Sha256Hex(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
}