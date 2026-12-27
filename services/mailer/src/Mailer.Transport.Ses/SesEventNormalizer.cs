using System;
using System.Collections.Generic;
using Mailer.Contracts;

namespace Mailer.Transport.Ses;

/// <summary>
/// One SES/SNS feedback event as received by the local fixture pipeline. The record is deliberately
/// provider-shaped: it carries the SES event type, the scoped source namespace and provider event
/// identity, optional provider message id and the internal tags attached at send time. It performs
/// no I/O and never calls a cloud service.
/// </summary>
/// <param name="EventType">SES event type (Send, Delivery, Delay, Bounce, Complaint, Reject).</param>
/// <param name="SourceNamespace">Scoped ledger namespace owned by the trusted feedback source.</param>
/// <param name="SourceEventId">Provider source event identifier used for dedupe.</param>
/// <param name="ProviderMessageId">Optional provider message id used as a fallback correlation key.</param>
/// <param name="Tags">Internal tags carried on the event; correlation keys when present.</param>
/// <param name="OccurredAt">Provider event time.</param>
/// <param name="ObservedAt">Local observation time, never earlier than <paramref name="OccurredAt"/>.</param>
/// <param name="SourceTrusted">Whether the fixture passed the trusted source policy (MLR-0116).</param>
/// <param name="UntrustedReason">Contract quarantine reason when the source is untrusted.</param>
/// <param name="RawEventRef">Optional opaque reference to the raw event for evidence.</param>
public sealed record SesRawFeedbackEvent(
    string EventType,
    string SourceNamespace,
    string SourceEventId,
    string? ProviderMessageId,
    IReadOnlyDictionary<string, string>? Tags,
    DateTimeOffset OccurredAt,
    DateTimeOffset ObservedAt,
    bool SourceTrusted,
    string? UntrustedReason = null,
    string? RawEventRef = null);

/// <summary>
/// Internal correlation resolved from trusted feedback metadata: tenant, logical message, recipient,
/// optional attempt and route version.
/// </summary>
public sealed record SesCorrelationContext(
    string TenantId,
    string MessageId,
    string RecipientId,
    string? AttemptId,
    string RouteVersionId);

/// <summary>
/// Maps SES feedback events to normalized delivery facts. Send/suppressed events carry no remote
/// fact because submission outcomes are recorded locally; unknown sources, unmappable types and
/// events without internal correlation are quarantined as evidence, never applied as facts.
/// Remote facts are transport acceptance only, not inbox delivery.
/// </summary>
public static class SesEventNormalizer
{
    public const string TenantTagKey = "mailer_tenant_id";
    public const string MessageTagKey = "mailer_message_id";
    public const string RecipientTagKey = "mailer_recipient_id";
    public const string AttemptTagKey = "mailer_attempt_id";
    public const string RouteVersionTagKey = "mailer_route_version_id";

    /// <summary>
    /// Normalizes one raw SES feedback event. Returns null for suppressed events (no remote fact is
    /// emitted), a non-quarantined <see cref="DeliveryEvent"/> for a mapped and correlated event, or
    /// a quarantined <see cref="DeliveryEvent"/> when the source is untrusted, the type is unknown
    /// or correlation cannot be resolved.
    /// </summary>
    /// <param name="raw">Raw SES/SNS feedback event.</param>
    /// <param name="correlateByProviderMessageId">Optional fallback resolver keyed by provider message id.</param>
    /// <returns>The normalized fact, null when the event is suppressed, or quarantined evidence.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="raw"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// A structural key is blank or observation precedes the event time.
    /// </exception>
    public static DeliveryEvent? Normalize(
        SesRawFeedbackEvent raw,
        Func<string, SesCorrelationContext?>? correlateByProviderMessageId = null)
    {
        ArgumentNullException.ThrowIfNull(raw);

        if (string.IsNullOrWhiteSpace(raw.SourceNamespace) ||
            string.IsNullOrWhiteSpace(raw.SourceEventId))
        {
            throw new ArgumentException(
                "A SES feedback event requires a non-blank source namespace and source event id.",
                nameof(raw));
        }

        if (raw.ObservedAt < raw.OccurredAt)
        {
            throw new ArgumentException(
                "observedAt cannot be earlier than occurredAt.",
                nameof(raw));
        }

        if (!raw.SourceTrusted)
        {
            return Quarantine(
                raw,
                string.IsNullOrWhiteSpace(raw.UntrustedReason)
                    ? DeliveryQuarantineReasons.UnknownSourceNamespace
                    : raw.UntrustedReason);
        }

        if (IsSuppressedEventType(raw.EventType))
        {
            // Submission outcomes are recorded by the dispatch path; a remote Send/Suppressed
            // notice would duplicate or contradict that local fact, so it is suppressed, not applied.
            return null;
        }

        DeliveryEventType? type = MapEventType(raw.EventType);
        if (type is null)
        {
            return Quarantine(raw, DeliveryQuarantineReasons.MalformedEvent);
        }

        SesCorrelationContext? correlation = TryResolveCorrelation(raw, correlateByProviderMessageId);
        if (correlation is null)
        {
            return Quarantine(raw, DeliveryQuarantineReasons.UnmatchedCorrelation);
        }

        return new DeliveryEvent
        {
            EventId = EventIdFor(raw),
            SchemaVersion = DeliveryEventSchemaVersion.Value,
            TenantId = correlation.TenantId,
            MessageId = correlation.MessageId,
            RecipientId = correlation.RecipientId,
            AttemptId = correlation.AttemptId,
            RouteVersionId = correlation.RouteVersionId,
            Type = type.Value,
            OccurredAt = raw.OccurredAt,
            ObservedAt = raw.ObservedAt,
            ProvenanceClass = DeliveryProvenanceClass.TransportRemote,
            SourceNamespace = raw.SourceNamespace,
            SourceEventId = raw.SourceEventId,
            Quarantined = false,
            QuarantineReason = null,
            RawEventRef = raw.RawEventRef
        };
    }

    private static bool IsSuppressedEventType(string eventType) =>
        eventType.Trim().ToLowerInvariant() is "send" or "suppressed";

    private static DeliveryEventType? MapEventType(string eventType) =>
        eventType.Trim().ToLowerInvariant() switch
        {
            "delivery" => DeliveryEventType.RemoteAccepted,
            "deliverydelay" or "delay" => DeliveryEventType.Delay,
            "bounce" => DeliveryEventType.Bounce,
            "complaint" => DeliveryEventType.Complaint,
            "reject" => DeliveryEventType.NotAcceptedPermanent,
            _ => null
        };

    private static SesCorrelationContext? TryResolveCorrelation(
        SesRawFeedbackEvent raw,
        Func<string, SesCorrelationContext?>? correlateByProviderMessageId)
    {
        if (TryReadCorrelation(raw.Tags, out SesCorrelationContext? fromTags))
        {
            return fromTags;
        }

        if (!string.IsNullOrWhiteSpace(raw.ProviderMessageId) &&
            correlateByProviderMessageId is not null)
        {
            return correlateByProviderMessageId(raw.ProviderMessageId);
        }

        return null;
    }

    private static bool TryReadCorrelation(
        IReadOnlyDictionary<string, string>? tags,
        out SesCorrelationContext? correlation)
    {
        correlation = null;
        if (tags is null ||
            !tags.TryGetValue(TenantTagKey, out string? tenantId) ||
            !tags.TryGetValue(MessageTagKey, out string? messageId) ||
            !tags.TryGetValue(RecipientTagKey, out string? recipientId) ||
            !tags.TryGetValue(RouteVersionTagKey, out string? routeVersionId) ||
            string.IsNullOrWhiteSpace(tenantId) ||
            string.IsNullOrWhiteSpace(messageId) ||
            string.IsNullOrWhiteSpace(recipientId) ||
            string.IsNullOrWhiteSpace(routeVersionId))
        {
            return false;
        }

        tags.TryGetValue(AttemptTagKey, out string? attemptId);
        correlation = new SesCorrelationContext(
            tenantId,
            messageId,
            recipientId,
            attemptId,
            routeVersionId);
        return true;
    }

    private static DeliveryEvent Quarantine(SesRawFeedbackEvent raw, string reason)
    {
        string tenantId = ReadTag(raw.Tags, TenantTagKey) ?? "unknown";
        string messageId = ReadTag(raw.Tags, MessageTagKey) ?? "unknown";
        string recipientId = ReadTag(raw.Tags, RecipientTagKey) ?? "unknown";
        string routeVersionId = ReadTag(raw.Tags, RouteVersionTagKey) ?? "unknown";

        return new DeliveryEvent
        {
            EventId = EventIdFor(raw),
            SchemaVersion = DeliveryEventSchemaVersion.Value,
            TenantId = tenantId,
            MessageId = messageId,
            RecipientId = recipientId,
            AttemptId = ReadTag(raw.Tags, AttemptTagKey),
            RouteVersionId = routeVersionId,
            Type = DeliveryEventType.Unknown,
            OccurredAt = raw.OccurredAt,
            ObservedAt = raw.ObservedAt,
            ProvenanceClass = DeliveryProvenanceClass.TransportRemote,
            SourceNamespace = raw.SourceNamespace,
            SourceEventId = raw.SourceEventId,
            Quarantined = true,
            QuarantineReason = reason,
            RawEventRef = raw.RawEventRef
        };
    }

    private static string? ReadTag(IReadOnlyDictionary<string, string>? tags, string key) =>
        tags is not null && tags.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : null;

    private static string EventIdFor(SesRawFeedbackEvent raw) => $"{raw.SourceNamespace}:{raw.SourceEventId}";
}