using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Mailer.Contracts;

namespace Mailer.Application.Intake;

/// <summary>
/// Canonical content hash for an intake request.
///
/// The digest is SHA-256 over a deterministic UTF-8 JSON document. The canonical document has a
/// fixed property order, ordinal-sorted variable keys and ordinal-sorted recipients, so the same
/// logical request always produces the same bytes and the same digest. Recipient order is not
/// significant: the canonical form sorts addresses, which makes a reordered recipient array a
/// representation change rather than a content change.
///
/// Covered fields: senderIdentityId, recipients (address only), templateId, templateVersion,
/// variables and expiresAt when the caller supplied one. Excluded by design: transport/provider/
/// route selection (there is none in the request and none is added), server-derived timestamps,
/// and the client correlation reference, which is tracing metadata rather than message content.
/// The digest is lowercase hexadecimal and is <see cref="HashLength"/> characters long.
///
/// This is a request-level hash. It is independent of generated ids, transport receipts and
/// provider values, none of which are part of an intake request.
/// </summary>
public static class CanonicalRequestHasher
{
    /// <summary>Length of the lowercase SHA-256 hex digest in characters.</summary>
    public const int HashLength = 64;

    private const string CanonicalVersion = "mlr-intake-canon-v1";

    /// <summary>
    /// Hashes an intake request using its canonical form.
    /// </summary>
    /// <param name="request">The intake request to hash.</param>
    /// <returns>The 64-character lowercase hexadecimal SHA-256 digest.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is null.</exception>
    /// <exception cref="ArgumentException">The request has no recipients or a null recipient entry.</exception>
    public static string Hash(MessageIntakeDto request)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(BuildCanonicalJson(request))))
            .ToLowerInvariant();
    }

    /// <summary>
    /// Builds the canonical JSON document for an intake request. Exposed for golden-vector tests
    /// and diagnostics; the digest is produced by <see cref="Hash"/>.
    /// </summary>
    public static string BuildCanonicalJson(MessageIntakeDto request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Recipients is null || request.Recipients.Count == 0)
        {
            throw new ArgumentException("An intake request must contain at least one recipient.", nameof(request));
        }

        var recipientAddresses = new string[request.Recipients.Count];
        for (int index = 0; index < request.Recipients.Count; index++)
        {
            MessageRecipientDto? recipient = request.Recipients[index];
            if (recipient is null)
            {
                throw new ArgumentException("Recipient entries must not be null.", nameof(request));
            }

            // The intake validator normalizes addresses by trimming; hashing the normalized value
            // keeps " a@example.invalid " and "a@example.invalid" the same recipient.
            recipientAddresses[index] = recipient.Address.Trim();
        }

        // Recipient order is defined as ordinal by normalized address. OrderBy is stable, so
        // duplicate addresses keep their relative input order but produce identical addresses.
        string[] canonicalAddresses = recipientAddresses
            .OrderBy(address => address, StringComparer.Ordinal)
            .ToArray();

        var variables = request.Variables ?? new Dictionary<string, string>(StringComparer.Ordinal);
        var builder = new StringBuilder(256);
        builder.Append('{');
        AppendStringProperty(builder, "canonicalVersion", CanonicalVersion, first: true);
        AppendStringProperty(builder, "senderIdentityId", request.SenderIdentityId, first: false);
        AppendStringArrayProperty(builder, "recipients", canonicalAddresses, first: false);
        AppendStringProperty(builder, "templateId", request.TemplateId, first: false);
        builder.Append(",\"templateVersion\":")
            .Append(request.TemplateVersion.ToString(CultureInfo.InvariantCulture));
        AppendVariablesProperty(builder, variables);
        if (request.ExpiresAt is DateTimeOffset expiresAt)
        {
            builder.Append(",\"expiresAt\":")
                .Append(JsonString(expiresAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)));
        }

        builder.Append('}');
        return builder.ToString();
    }

    private static void AppendStringProperty(
        StringBuilder builder,
        string name,
        string value,
        bool first)
    {
        if (!first)
        {
            builder.Append(',');
        }

        builder.Append(JsonString(name)).Append(':').Append(JsonString(value));
    }

    private static void AppendStringArrayProperty(
        StringBuilder builder,
        string name,
        IReadOnlyList<string> values,
        bool first)
    {
        if (!first)
        {
            builder.Append(',');
        }

        builder.Append(JsonString(name)).Append(":[");
        for (int index = 0; index < values.Count; index++)
        {
            if (index > 0)
            {
                builder.Append(',');
            }

            builder.Append(JsonString(values[index]));
        }

        builder.Append(']');
    }

    private static void AppendVariablesProperty(
        StringBuilder builder,
        IReadOnlyDictionary<string, string> variables)
    {
        builder.Append(",\"variables\":{");
        bool first = true;
        foreach (KeyValuePair<string, string> pair in variables.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (!first)
            {
                builder.Append(',');
            }

            first = false;
            builder.Append(JsonString(pair.Key)).Append(':').Append(JsonString(pair.Value));
        }

        builder.Append('}');
    }

    private static string JsonString(string value)
    {
        var builder = new StringBuilder(value.Length + 2);
        builder.Append('"');

        foreach (char character in value)
        {
            switch (character)
            {
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '\b':
                    builder.Append("\\b");
                    break;
                case '\f':
                    builder.Append("\\f");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\r':
                    builder.Append("\\r");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                default:
                    if (character < 0x20)
                    {
                        builder.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        builder.Append(character);
                    }

                    break;
            }
        }

        builder.Append('"');
        return builder.ToString();
    }
}