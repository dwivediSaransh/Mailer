using System;
using System.Text.Json.Serialization;

namespace Mailer.Contracts;

/// <summary>
/// Schema version of outbound <see cref="WebhookEvent"/> payloads.
/// </summary>
public static class WebhookEventSchemaVersion
{
    public const string Value = "1";
}

/// <summary>
/// Standard HTTP header names used for authenticated outbound webhook delivery.
/// </summary>
public static class WebhookSignatureHeaders
{
    public const string EventId = "X-Mailer-Event-Id";
    public const string Timestamp = "X-Mailer-Timestamp";
    public const string Signature = "X-Mailer-Signature";
}

/// <summary>
/// Provider-neutral outbound webhook event derived from an applied normalized delivery fact.
/// </summary>
public sealed record WebhookEvent
{
    public required string EventId { get; init; }

    public string SchemaVersion { get; init; } = WebhookEventSchemaVersion.Value;

    public required string TenantId { get; init; }

    public required string MessageId { get; init; }

    public required string RecipientId { get; init; }

    [JsonConverter(typeof(SnakeCaseEnumConverter<DeliveryEventType>))]
    public required DeliveryEventType Type { get; init; }

    public required DateTimeOffset OccurredAt { get; init; }

    public required DateTimeOffset ObservedAt { get; init; }

    public string? CorrelationId { get; init; }

    /// <summary>
    /// Projects an applied (non-quarantined) <see cref="DeliveryEvent"/> into a stable outbound
    /// <see cref="WebhookEvent"/>. Quarantined events are evidence only and cannot be emitted.
    /// </summary>
    public static WebhookEvent FromDeliveryEvent(DeliveryEvent deliveryEvent, string? correlationId = null)
    {
        ArgumentNullException.ThrowIfNull(deliveryEvent);
        DeliveryEventInvariants.Validate(deliveryEvent);

        if (deliveryEvent.Quarantined)
        {
            throw new ArgumentException(
                "Quarantined delivery events cannot be emitted as outbound webhooks.",
                nameof(deliveryEvent));
        }

        return new WebhookEvent
        {
            EventId = deliveryEvent.EventId,
            SchemaVersion = WebhookEventSchemaVersion.Value,
            TenantId = deliveryEvent.TenantId,
            MessageId = deliveryEvent.MessageId,
            RecipientId = deliveryEvent.RecipientId,
            Type = deliveryEvent.Type,
            OccurredAt = deliveryEvent.OccurredAt,
            ObservedAt = deliveryEvent.ObservedAt,
            CorrelationId = correlationId
        };
    }
}

/// <summary>
/// Contract invariants for <see cref="WebhookEvent"/>.
/// </summary>
public static class WebhookEventInvariants
{
    public static void Validate(WebhookEvent webhookEvent)
    {
        ArgumentNullException.ThrowIfNull(webhookEvent);

        RequireValue(webhookEvent.EventId, nameof(webhookEvent.EventId));
        RequireValue(webhookEvent.TenantId, nameof(webhookEvent.TenantId));
        RequireValue(webhookEvent.MessageId, nameof(webhookEvent.MessageId));
        RequireValue(webhookEvent.RecipientId, nameof(webhookEvent.RecipientId));

        if (webhookEvent.SchemaVersion != WebhookEventSchemaVersion.Value)
        {
            throw new ArgumentException(
                $"Unsupported schemaVersion '{webhookEvent.SchemaVersion}'.",
                nameof(webhookEvent));
        }

        if (webhookEvent.ObservedAt < webhookEvent.OccurredAt)
        {
            throw new ArgumentException(
                "observedAt cannot be earlier than occurredAt.",
                nameof(webhookEvent));
        }
    }

    private static void RequireValue(string? value, string propertyName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"{propertyName} is required.", propertyName);
        }
    }
}

/// <summary>
/// Canonical serialized outbound webhook payload together with its authentication metadata.
/// </summary>
public sealed record SignedWebhookPayload
{
    public required string EventId { get; init; }

    public required long Timestamp { get; init; }

    public required string Body { get; init; }

    public required string Signature { get; init; }
}
