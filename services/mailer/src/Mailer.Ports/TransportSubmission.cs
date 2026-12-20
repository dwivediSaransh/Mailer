using System;
using System.Collections.Generic;

namespace Mailer.Ports;

/// <summary>
/// One canonical recipient inside a submission: an opaque server-owned recipient id and
/// one address. Envelopes carry exactly one recipient, so a submission can never be
/// interpreted as a multi-recipient broadcast.
/// </summary>
public sealed record TransportRecipient
{
    public required string RecipientId { get; init; }

    public required string Address { get; init; }
}

/// <summary>
/// Canonical provider-neutral submission envelope for exactly one recipient. All
/// identifiers are opaque server-owned strings; no provider id, credential or transport
/// receipt is carried in. The adapter owns vendor configuration and resolves it itself.
/// </summary>
public sealed record TransportSubmission
{
    /// <summary>Upper bound for the rendered immutable MIME body; adapters never receive unbounded content.</summary>
    public const int MaxMimeBytes = 25 * 1024 * 1024;

    public required string TenantId { get; init; }

    public required string MessageId { get; init; }

    public required string AttemptId { get; init; }

    public required string RouteVersionId { get; init; }

    public required string SenderIdentityId { get; init; }

    public required TransportRecipient Recipient { get; init; }

    public required string ContentRef { get; init; }

    /// <summary>Opaque immutable content digest, for dedupe and evidence; not a provider identifier.</summary>
    public required string ContentHash { get; init; }

    public required byte[] RenderedMime { get; init; }

    public required DateTimeOffset ExpiresAt { get; init; }

    /// <summary>Flat, allowlisted scalar metadata only; no nested objects or provider values.</summary>
    public IReadOnlyDictionary<string, string> Metadata { get; init; } =
        new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Neutral metadata keys accepted in <see cref="TransportSubmission.Metadata"/>.</summary>
    public static class TransportMetadataKeys
    {
        public const string TemplateId = "template_id";

        public const string TemplateVersion = "template_version";

        public const string CorrelationId = "correlation_id";

        public const string Locale = "locale";
    }

    /// <summary>
    /// Applies the submission envelope invariants. Callers must validate before invoking
    /// <see cref="IEmailTransport"/> so malformed content never reaches a provider.
    /// </summary>
    public static class Invariants
    {
        public const int MaxMetadataValueLength = 256;

        public static void Validate(TransportSubmission request)
        {
            ArgumentNullException.ThrowIfNull(request);

            RequireValue(request.TenantId, nameof(request.TenantId));
            RequireValue(request.MessageId, nameof(request.MessageId));
            RequireValue(request.AttemptId, nameof(request.AttemptId));
            RequireValue(request.RouteVersionId, nameof(request.RouteVersionId));
            RequireValue(request.SenderIdentityId, nameof(request.SenderIdentityId));
            RequireValue(request.ContentRef, nameof(request.ContentRef));
            RequireValue(request.ContentHash, nameof(request.ContentHash));

            if (request.Recipient is null)
            {
                throw new ArgumentException("A submission requires exactly one recipient.", nameof(request));
            }

            RequireValue(request.Recipient.RecipientId, nameof(request.Recipient.RecipientId));
            RequireValue(request.Recipient.Address, nameof(request.Recipient.Address));

            if (request.RenderedMime is null || request.RenderedMime.Length == 0)
            {
                throw new ArgumentException("RenderedMime must contain the rendered message body.", nameof(request.RenderedMime));
            }

            if (request.RenderedMime.Length > MaxMimeBytes)
            {
                throw new ArgumentException(
                    $"RenderedMime exceeds the {MaxMimeBytes}-byte bound.",
                    nameof(request.RenderedMime));
            }

            if (request.ExpiresAt <= DateTimeOffset.UtcNow)
            {
                throw new ArgumentException("ExpiresAt must be in the future.", nameof(request.ExpiresAt));
            }

            ValidateMetadata(request.Metadata);
        }

        private static void ValidateMetadata(IReadOnlyDictionary<string, string>? metadata)
        {
            if (metadata is null)
            {
                throw new ArgumentException("Metadata must not be null.", nameof(metadata));
            }

            foreach (KeyValuePair<string, string> entry in metadata)
            {
                if (string.IsNullOrWhiteSpace(entry.Key))
                {
                    throw new ArgumentException("Metadata keys must not be blank.", nameof(metadata));
                }

                if (string.IsNullOrWhiteSpace(entry.Value) || entry.Value.Length > MaxMetadataValueLength)
                {
                    throw new ArgumentException(
                        $"Metadata value '{entry.Key}' must be non-blank and at most {MaxMetadataValueLength} characters.",
                        nameof(metadata));
                }

                if (!IsAllowedMetadataKey(entry.Key))
                {
                    throw new ArgumentException(
                        $"Metadata key '{entry.Key}' is not a neutral allowlisted key.",
                        nameof(metadata));
                }
            }
        }

        private static bool IsAllowedMetadataKey(string key) =>
            key is TransportMetadataKeys.TemplateId
                or TransportMetadataKeys.TemplateVersion
                or TransportMetadataKeys.CorrelationId
                or TransportMetadataKeys.Locale;

        private static void RequireValue(string? value, string propertyName)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException($"{propertyName} is required.", propertyName);
            }
        }
    }
}
