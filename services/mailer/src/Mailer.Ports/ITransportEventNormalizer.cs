using System;
using System.Collections.Generic;
using Mailer.Contracts;

namespace Mailer.Ports;

/// <summary>
/// Provider-neutral feedback envelope. Adapter-owned vendor payloads are mapped by the
/// adapter into these opaque ids and scalar fields; no vendor SDK type crosses this port and
/// no raw provider document is interpreted here.
/// </summary>
public sealed record TransportFeedbackEnvelope
{
    public required string TenantId { get; init; }

    public required string MessageId { get; init; }

    public required string RecipientId { get; init; }

    /// <summary>Opaque source namespace, for example a registered feedback webhook id.</summary>
    public required string SourceNamespace { get; init; }

    /// <summary>Source-native event identifier; the dedupe key is namespace plus this value.</summary>
    public required string SourceEventId { get; init; }

    /// <summary>Neutral kind: accepted, delay, bounce or complaint. Any other value is not understood.</summary>
    public required string Kind { get; init; }

    public required DateTimeOffset OccurredAt { get; init; }

    public string? AttemptId { get; init; }

    /// <summary>Immutable route version the feedback belongs to; the event schema requires it.</summary>
    public required string RouteVersionId { get; init; }

    public string? RawEventRef { get; init; }

    /// <summary>Flat allowlisted scalar context only; no nested objects or provider values.</summary>
    public IReadOnlyDictionary<string, string> Fields { get; init; } =
        new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Neutral feedback keys accepted in <see cref="TransportFeedbackEnvelope.Fields"/>.</summary>
    public static class FeedbackKeys
    {
        public const string SendingIp = "sending_ip";

        public const string BounceType = "bounce_type";

        public const string ComplaintType = "complaint_type";

        public const string ProviderReference = "provider_reference";
    }

    /// <summary>
    /// Applies the envelope invariants. The normalizer applies these before building any
    /// fact, so a malformed envelope never enters the ledger as an accepted event.
    /// </summary>
    public static class Invariants
    {
        public const int MaxFieldValueLength = 256;

        public static void Validate(TransportFeedbackEnvelope envelope)
        {
            ArgumentNullException.ThrowIfNull(envelope);

            RequireValue(envelope.TenantId, nameof(envelope.TenantId));
            RequireValue(envelope.MessageId, nameof(envelope.MessageId));
            RequireValue(envelope.RecipientId, nameof(envelope.RecipientId));
            RequireValue(envelope.SourceNamespace, nameof(envelope.SourceNamespace));
            RequireValue(envelope.SourceEventId, nameof(envelope.SourceEventId));
            RequireValue(envelope.Kind, nameof(envelope.Kind));

            if (envelope.Fields is null)
            {
                throw new ArgumentException("Fields must not be null.", nameof(envelope));
            }

            foreach (KeyValuePair<string, string> entry in envelope.Fields)
            {
                if (string.IsNullOrWhiteSpace(entry.Key))
                {
                    throw new ArgumentException("Feedback keys must not be blank.", nameof(envelope));
                }

                if (!IsAllowedFeedbackKey(entry.Key))
                {
                    throw new ArgumentException(
                        $"Feedback key '{entry.Key}' is not a neutral allowlisted key.",
                        nameof(envelope));
                }

                if (string.IsNullOrWhiteSpace(entry.Value) || entry.Value.Length > MaxFieldValueLength)
                {
                    throw new ArgumentException(
                        $"Feedback value '{entry.Key}' must be non-blank and at most {MaxFieldValueLength} characters.",
                        nameof(envelope));
                }
            }
        }

        private static bool IsAllowedFeedbackKey(string key) =>
            key is FeedbackKeys.SendingIp
                or FeedbackKeys.BounceType
                or FeedbackKeys.ComplaintType
                or FeedbackKeys.ProviderReference;

        private static void RequireValue(string? value, string propertyName)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException($"{propertyName} is required.", propertyName);
            }
        }
    }
}

/// <summary>Outcome of normalizing one feedback envelope.</summary>
public enum TransportNormalizationStatus
{
    /// <summary>A normalized, non-quarantined fact ready for the append-only ledger.</summary>
    Normalized,

    /// <summary>The source namespace plus source event id was already applied; no new fact.</summary>
    Duplicate,

    /// <summary>Retained as quarantined evidence with a reason; never an accepted fact.</summary>
    Quarantined,

    /// <summary>Unusable envelope that must be dropped rather than stored.</summary>
    Rejected
}

/// <summary>Result of a normalization attempt.</summary>
public sealed record TransportNormalizationResult
{
    public required TransportNormalizationStatus Status { get; init; }

    /// <summary>Present only when Status is Normalized or Quarantined with a reason.</summary>
    public DeliveryEvent? Event { get; init; }

    public string? Reason { get; init; }
}

/// <summary>
/// Normalizes provider-neutral feedback into an append-only scoped <see cref="DeliveryEvent"/>.
/// Trusted feedback is deduped by source namespace plus source event id; unmatched or forged
/// events are quarantined instead of guessed, and late complaints block future sends without
/// erasing facts already recorded.
///
/// The normalizer never invents a submission outcome: remote feedback is a
/// <see cref="DeliveryProvenanceClass.TransportRemote"/> fact (remote accepted, delay, bounce
/// or complaint), while server-observed submission outcomes come from the submission port.
/// </summary>
public interface ITransportEventNormalizer
{
    /// <summary>Normalizes one envelope without ledger state; the result may be quarantined.</summary>
    TransportNormalizationResult Normalize(TransportFeedbackEnvelope envelope);

    /// <summary>
    /// Normalizes one envelope against a dedupe ledger, returning
    /// <see cref="TransportNormalizationStatus.Duplicate"/> for an already applied source event.
    /// </summary>
    TransportNormalizationResult Normalize(
        TransportFeedbackEnvelope envelope,
        DeliveryEventDeduplicator deduplicator);
}