using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mailer.Application.Intake;
using Mailer.Domain.Templates;

namespace Mailer.Application.Templates;

/// <summary>
/// Versioned JSON codec for frozen intake render snapshots.
/// Encryption and decryption stay outside this codec; it handles only bounded serialization,
/// deserialization, schema/version validation, and UTF-8 size/SHA-256 verification.
/// </summary>
public sealed class RenderSnapshotEnvelope
{
    /// <summary>Current supported frozen-render envelope format version.</summary>
    public const int CurrentVersion = 1;

    /// <summary>Maximum permitted UTF-8 byte length of the serialized composed content.</summary>
    public const int MaxComposedContentBytes = IntakeLimits.DefaultMaxComposedMessageBytes;

    /// <summary>Maximum permitted UTF-8 byte length of a serialized envelope.</summary>
    public const int MaxEnvelopeBytes = 6 * IntakeLimits.DefaultMaxComposedMessageBytes + 4096;

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private static readonly JsonSerializerOptions WriteOptions = new();

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        MaxDepth = 8,
        AllowTrailingCommas = false,
        AllowDuplicateProperties = false,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private RenderSnapshotEnvelope(
        int version,
        string templateId,
        int templateVersion,
        string templateContentHash,
        string schemaFingerprint,
        string variablesHash,
        string plainText,
        string html,
        string plainSha256,
        string htmlSha256,
        DateTimeOffset frozenAt,
        long plainByteLength,
        long htmlByteLength)
    {
        Version = version;
        TemplateId = templateId;
        TemplateVersion = templateVersion;
        TemplateContentHash = templateContentHash;
        SchemaFingerprint = schemaFingerprint;
        VariablesHash = variablesHash;
        PlainText = plainText;
        Html = html;
        PlainSha256 = plainSha256;
        HtmlSha256 = htmlSha256;
        FrozenAt = frozenAt;
        PlainByteLength = plainByteLength;
        HtmlByteLength = htmlByteLength;
    }

    /// <summary>Envelope format version.</summary>
    public int Version { get; }

    /// <summary>Logical template identifier.</summary>
    public string TemplateId { get; }

    /// <summary>Positive template version number.</summary>
    public int TemplateVersion { get; }

    /// <summary>Lowercase hex SHA-256 hash of the template version content.</summary>
    public string TemplateContentHash { get; }

    /// <summary>Lowercase hex SHA-256 fingerprint of the declared variable schema.</summary>
    public string SchemaFingerprint { get; }

    /// <summary>Lowercase hex SHA-256 hash of the rendered variable set.</summary>
    public string VariablesHash { get; }

    /// <summary>Frozen plain-text body.</summary>
    public string PlainText { get; }

    /// <summary>Frozen HTML body.</summary>
    public string Html { get; }

    /// <summary>Lowercase hex SHA-256 hash of the UTF-8 plain-text body.</summary>
    public string PlainSha256 { get; }

    /// <summary>Lowercase hex SHA-256 hash of the UTF-8 HTML body.</summary>
    public string HtmlSha256 { get; }

    /// <summary>Explicit UTC/offset timestamp when the render was frozen.</summary>
    public DateTimeOffset FrozenAt { get; }

    /// <summary>UTF-8 byte length of <see cref="PlainText"/>.</summary>
    public long PlainByteLength { get; }

    /// <summary>UTF-8 byte length of <see cref="Html"/>.</summary>
    public long HtmlByteLength { get; }

    /// <summary>
    /// Serializes a verified <see cref="RenderedContent"/> snapshot into the version 1 UTF-8 JSON
    /// envelope, preserving the exact v1 wire contract and enforcing size limits.
    /// </summary>
    /// <param name="rendered">The frozen render snapshot to serialize.</param>
    /// <returns>The UTF-8 JSON bytes of the envelope.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="rendered"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The snapshot fails verification or exceeds the size limit.</exception>
    public static byte[] Serialize(RenderedContent rendered)
    {
        if (rendered is null)
        {
            throw new ArgumentNullException(nameof(rendered));
        }

        if (rendered.PlainByteLength + rendered.HtmlByteLength > MaxComposedContentBytes)
        {
            throw new InvalidOperationException("The rendered snapshot exceeds the local protection limit.");
        }

        rendered.Verify();

        var payload = new EnvelopePayloadV1
        {
            Version = CurrentVersion,
            TemplateId = rendered.Template.Template.TemplateId,
            TemplateVersion = rendered.Template.Version,
            TemplateContentHash = rendered.Template.ContentHash,
            SchemaFingerprint = rendered.SchemaFingerprint,
            VariablesHash = rendered.VariablesHash,
            PlainText = rendered.PlainText,
            Html = rendered.HtmlText,
            PlainSha256 = rendered.PlainSha256,
            HtmlSha256 = rendered.HtmlSha256,
            FrozenAt = rendered.FrozenAt
        };

        byte[] plaintext = JsonSerializer.SerializeToUtf8Bytes(payload, WriteOptions);
        if (plaintext.Length > MaxEnvelopeBytes)
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw new InvalidOperationException("The serialized snapshot exceeds the local protection limit.");
        }

        return plaintext;
    }

    /// <summary>
    /// Deserializes and validates a UTF-8 JSON frozen-render envelope, enforcing bounded size,
    /// version, required fields, and SHA-256 content integrity.
    /// </summary>
    /// <param name="utf8Json">The UTF-8 JSON envelope bytes.</param>
    /// <returns>The validated <see cref="RenderSnapshotEnvelope"/>.</returns>
    /// <exception cref="InvalidDataException">The payload is empty, oversized, malformed, unsupported, or fails hash/field validation.</exception>
    public static RenderSnapshotEnvelope Deserialize(ReadOnlySpan<byte> utf8Json)
    {
        if (utf8Json.IsEmpty)
        {
            throw new InvalidDataException("The render snapshot envelope payload is empty.");
        }

        if (utf8Json.Length > MaxEnvelopeBytes)
        {
            throw new InvalidDataException("The render snapshot envelope exceeds the maximum allowed size.");
        }

        EnvelopePayloadV1? payload;
        try
        {
            payload = JsonSerializer.Deserialize<EnvelopePayloadV1>(utf8Json, ReadOptions);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("The render snapshot envelope is malformed.");
        }

        if (payload is null)
        {
            throw new InvalidDataException("The render snapshot envelope is malformed.");
        }

        if (payload.Version != CurrentVersion)
        {
            throw new InvalidDataException($"Unsupported render snapshot envelope version: {payload.Version}.");
        }

        if (string.IsNullOrWhiteSpace(payload.TemplateId))
        {
            throw new InvalidDataException("The render snapshot envelope is missing templateId.");
        }

        if (payload.TemplateVersion < 1 || payload.TemplateVersion > Domain.Templates.TemplateVersion.MaxVersion)
        {
            throw new InvalidDataException("The render snapshot envelope has an invalid templateVersion.");
        }

        if (!IsLowercaseSha256Hex(payload.TemplateContentHash))
        {
            throw new InvalidDataException("The render snapshot envelope has an invalid templateContentHash.");
        }

        if (!IsLowercaseSha256Hex(payload.SchemaFingerprint))
        {
            throw new InvalidDataException("The render snapshot envelope has an invalid schemaFingerprint.");
        }

        if (!IsLowercaseSha256Hex(payload.VariablesHash))
        {
            throw new InvalidDataException("The render snapshot envelope has an invalid variablesHash.");
        }

        if (payload.PlainText is null || payload.Html is null)
        {
            throw new InvalidDataException("The render snapshot envelope is missing rendered content.");
        }

        if (!IsLowercaseSha256Hex(payload.PlainSha256) || !IsLowercaseSha256Hex(payload.HtmlSha256))
        {
            throw new InvalidDataException("The render snapshot envelope has an invalid content hash.");
        }

        if (payload.FrozenAt == default)
        {
            throw new InvalidDataException("The render snapshot envelope is missing frozenAt.");
        }

        byte[] plainUtf8 = EncodeStrict(payload.PlainText);
        byte[] htmlUtf8 = EncodeStrict(payload.Html);

        if ((long)plainUtf8.Length + htmlUtf8.Length > MaxComposedContentBytes)
        {
            throw new InvalidDataException("The render snapshot envelope content exceeds the maximum allowed size.");
        }

        string actualPlainSha256 = Sha256Hex(plainUtf8);
        if (!string.Equals(actualPlainSha256, payload.PlainSha256, StringComparison.Ordinal))
        {
            throw new InvalidDataException("The render snapshot envelope plain-text hash does not match its content.");
        }

        string actualHtmlSha256 = Sha256Hex(htmlUtf8);
        if (!string.Equals(actualHtmlSha256, payload.HtmlSha256, StringComparison.Ordinal))
        {
            throw new InvalidDataException("The render snapshot envelope HTML hash does not match its content.");
        }

        return new RenderSnapshotEnvelope(
            payload.Version,
            payload.TemplateId,
            payload.TemplateVersion,
            payload.TemplateContentHash,
            payload.SchemaFingerprint,
            payload.VariablesHash,
            payload.PlainText,
            payload.Html,
            payload.PlainSha256,
            payload.HtmlSha256,
            payload.FrozenAt,
            plainUtf8.Length,
            htmlUtf8.Length);
    }

    private static byte[] EncodeStrict(string value)
    {
        try
        {
            return StrictUtf8.GetBytes(value);
        }
        catch (EncoderFallbackException)
        {
            throw new InvalidDataException("The render snapshot envelope contains invalid UTF-16.");
        }
    }

    private static string Sha256Hex(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static bool IsLowercaseSha256Hex(string? value)
    {
        if (value is null || value.Length != 64)
        {
            return false;
        }

        foreach (char c in value)
        {
            bool isHexDigit = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
            if (!isHexDigit)
            {
                return false;
            }
        }

        return true;
    }

    private sealed class EnvelopePayloadV1
    {
        [JsonPropertyName("version")]
        [JsonRequired]
        public int Version { get; set; }

        [JsonPropertyName("templateId")]
        [JsonRequired]
        public string TemplateId { get; set; } = string.Empty;

        [JsonPropertyName("templateVersion")]
        [JsonRequired]
        public int TemplateVersion { get; set; }

        [JsonPropertyName("templateContentHash")]
        [JsonRequired]
        public string TemplateContentHash { get; set; } = string.Empty;

        [JsonPropertyName("schemaFingerprint")]
        [JsonRequired]
        public string SchemaFingerprint { get; set; } = string.Empty;

        [JsonPropertyName("variablesHash")]
        [JsonRequired]
        public string VariablesHash { get; set; } = string.Empty;

        [JsonPropertyName("plainText")]
        [JsonRequired]
        public string PlainText { get; set; } = string.Empty;

        [JsonPropertyName("html")]
        [JsonRequired]
        public string Html { get; set; } = string.Empty;

        [JsonPropertyName("plainSha256")]
        [JsonRequired]
        public string PlainSha256 { get; set; } = string.Empty;

        [JsonPropertyName("htmlSha256")]
        [JsonRequired]
        public string HtmlSha256 { get; set; } = string.Empty;

        [JsonPropertyName("frozenAt")]
        [JsonRequired]
        public DateTimeOffset FrozenAt { get; set; }
    }
}
