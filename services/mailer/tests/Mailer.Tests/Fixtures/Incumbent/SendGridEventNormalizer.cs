using System;
using System.Collections.Generic;
using Mailer.Contracts;
using Mailer.Domain.Tenancy;
using Mailer.Ports;

namespace Mailer.Tests.Fixtures.Incumbent;

/// <summary>
/// Provenance context for a synthetic SendGrid webhook event batch. Requires a non-default
/// <see cref="Scope"/>, a non-blank <see cref="SourceInstanceId"/>, and a
/// <see cref="SourceNamespace"/> so events are bound to an authenticated source instance.
/// Kept strictly inside the test assembly.
/// </summary>
public sealed record SendGridEventSource
{
    public required Scope Scope { get; init; }

    public required string SourceInstanceId { get; init; }

    public required string SourceNamespace { get; init; }

    public required DateTimeOffset ObservedAt { get; init; }

    public bool SourceTrusted { get; init; } = true;

    public string? UntrustedReason { get; init; }

    public string? RawEventRef { get; init; }
}

/// <summary>
/// Scoped submission receipt record used to correlate incoming SendGrid webhook events back to
/// an internal message, recipient, attempt, and route version.
/// </summary>
public sealed record SendGridCorrelatedReceipt
{
    public required Scope Scope { get; init; }

    public required string TransportInstanceId { get; init; }

    public required string TransportReceiptId { get; init; }

    public required string MessageId { get; init; }

    public required string RecipientId { get; init; }

    public string? AttemptId { get; init; }

    public required string RouteVersionId { get; init; }

    public static SendGridCorrelatedReceipt FromScopedReceipt(
        SendGridScopedReceipt scopedReceipt,
        string messageId,
        string recipientId,
        string routeVersionId)
    {
        ArgumentNullException.ThrowIfNull(scopedReceipt);
        SubmissionResult.Invariants.Validate(scopedReceipt.Result);

        if (string.IsNullOrWhiteSpace(scopedReceipt.Result.TransportReceiptId))
        {
            throw new ArgumentException(
                "Scoped receipt must carry a non-blank TransportReceiptId to correlate webhook events.",
                nameof(scopedReceipt));
        }

        if (string.IsNullOrWhiteSpace(messageId))
        {
            throw new ArgumentException("MessageId is required.", nameof(messageId));
        }

        if (string.IsNullOrWhiteSpace(recipientId))
        {
            throw new ArgumentException("RecipientId is required.", nameof(recipientId));
        }

        if (string.IsNullOrWhiteSpace(routeVersionId))
        {
            throw new ArgumentException("RouteVersionId is required.", nameof(routeVersionId));
        }

        return new SendGridCorrelatedReceipt
        {
            Scope = scopedReceipt.Scope,
            TransportInstanceId = scopedReceipt.Result.TransportInstanceId,
            TransportReceiptId = scopedReceipt.Result.TransportReceiptId,
            MessageId = messageId.Trim(),
            RecipientId = recipientId.Trim(),
            AttemptId = scopedReceipt.AttemptId,
            RouteVersionId = routeVersionId.Trim()
        };
    }
}

/// <summary>
/// Outcome of normalizing one synthetic SendGrid webhook event.
/// </summary>
public sealed record SendGridNormalizationResult
{
    public required TransportNormalizationStatus Status { get; init; }

    public bool IsSuppressed { get; init; }

    public DeliveryEvent? Event { get; init; }

    public string? Reason { get; init; }
}

/// <summary>
/// Normalizes synthetic <see cref="SendGridWebhookEvent"/> items into neutral
/// <see cref="DeliveryEvent"/> facts or quarantined evidence. Enforces source instance
/// provenance, scoped receipt correlation, deduplication, and provider feedback availability
/// semantics (remote facts never fabricate or overwrite local submission outcomes).
/// Kept strictly inside the test assembly.
/// </summary>
public static class SendGridEventNormalizer
{
    public static SendGridNormalizationResult Normalize(
        SendGridWebhookEvent rawEvent,
        SendGridEventSource source,
        IReadOnlyList<SendGridCorrelatedReceipt> knownReceipts,
        DeliveryEventDeduplicator? deduplicator = null)
    {
        ArgumentNullException.ThrowIfNull(knownReceipts);

        return Normalize(
            rawEvent,
            source,
            receiptId => FindReceipt(knownReceipts, receiptId, source),
            deduplicator);
    }

    public static SendGridNormalizationResult Normalize(
        SendGridWebhookEvent rawEvent,
        SendGridEventSource source,
        Func<string, SendGridCorrelatedReceipt?>? resolveReceipt,
        DeliveryEventDeduplicator? deduplicator = null)
    {
        ArgumentNullException.ThrowIfNull(rawEvent);
        ArgumentNullException.ThrowIfNull(source);

        if (string.IsNullOrWhiteSpace(rawEvent.EventId))
        {
            throw new ArgumentException("SendGrid event requires a non-blank EventId.", nameof(rawEvent));
        }

        if (rawEvent.Timestamp <= 0)
        {
            throw new ArgumentException("SendGrid event requires a positive Unix timestamp.", nameof(rawEvent));
        }

        DateTimeOffset occurredAt = DateTimeOffset.FromUnixTimeSeconds(rawEvent.Timestamp);
        if (source.ObservedAt < occurredAt)
        {
            throw new ArgumentException("ObservedAt cannot be earlier than OccurredAt.", nameof(source));
        }

        if (!HasValidProvenance(source))
        {
            return Quarantined(
                rawEvent,
                source,
                occurredAt,
                DeliveryQuarantineReasons.UnknownSourceNamespace);
        }

        if (!source.SourceTrusted)
        {
            string reason = string.IsNullOrWhiteSpace(source.UntrustedReason)
                ? DeliveryQuarantineReasons.UnknownSourceNamespace
                : source.UntrustedReason.Trim();

            return Quarantined(rawEvent, source, occurredAt, reason);
        }

        if (IsSuppressedEventType(rawEvent.EventType))
        {
            return new SendGridNormalizationResult
            {
                Status = TransportNormalizationStatus.Normalized,
                IsSuppressed = true,
                Event = null,
                Reason = "suppressed_local_submission_event"
            };
        }

        DeliveryEventType? mappedType = MapEventType(rawEvent.EventType);
        if (mappedType is null)
        {
            return Quarantined(
                rawEvent,
                source,
                occurredAt,
                DeliveryQuarantineReasons.MalformedEvent);
        }

        if (string.IsNullOrWhiteSpace(rawEvent.MessageId) || resolveReceipt is null)
        {
            return Quarantined(
                rawEvent,
                source,
                occurredAt,
                DeliveryQuarantineReasons.UnmatchedCorrelation);
        }

        SendGridCorrelatedReceipt? receipt = ResolveNormalizedReceipt(rawEvent.MessageId, resolveReceipt);
        if (receipt is null)
        {
            return Quarantined(
                rawEvent,
                source,
                occurredAt,
                DeliveryQuarantineReasons.UnmatchedCorrelation);
        }

        if (!string.Equals(receipt.TransportInstanceId, source.SourceInstanceId.Trim(), StringComparison.Ordinal))
        {
            return Quarantined(
                rawEvent,
                source,
                occurredAt,
                DeliveryQuarantineReasons.UnknownSourceNamespace,
                receipt);
        }

        if (!receipt.Scope.Equals(source.Scope) || !ReceiptMatchesMessageId(receipt.TransportReceiptId, rawEvent.MessageId))
        {
            return Quarantined(
                rawEvent,
                source,
                occurredAt,
                DeliveryQuarantineReasons.UnmatchedCorrelation);
        }

        string sourceNamespace = source.SourceNamespace.Trim();
        string sourceEventId = rawEvent.EventId.Trim();

        var deliveryEvent = new DeliveryEvent
        {
            EventId = $"{sourceNamespace}:{sourceEventId}",
            SchemaVersion = DeliveryEventSchemaVersion.Value,
            TenantId = receipt.Scope.Tenant.Value,
            MessageId = receipt.MessageId,
            RecipientId = receipt.RecipientId,
            AttemptId = receipt.AttemptId,
            RouteVersionId = receipt.RouteVersionId,
            Type = mappedType.Value,
            OccurredAt = occurredAt,
            ObservedAt = source.ObservedAt,
            ProvenanceClass = DeliveryProvenanceClass.TransportRemote,
            SourceNamespace = sourceNamespace,
            SourceEventId = sourceEventId,
            Quarantined = false,
            QuarantineReason = null,
            RawEventRef = source.RawEventRef
        };

        DeliveryEventInvariants.Validate(deliveryEvent);

        if (deduplicator is not null && !deduplicator.TryAdd(deliveryEvent))
        {
            return new SendGridNormalizationResult
            {
                Status = TransportNormalizationStatus.Duplicate,
                Event = null,
                Reason = DeliveryQuarantineReasons.DuplicateRejection
            };
        }

        return new SendGridNormalizationResult
        {
            Status = TransportNormalizationStatus.Normalized,
            Event = deliveryEvent
        };
    }

    private static bool HasValidProvenance(SendGridEventSource source) =>
        !source.Scope.Equals(default(Scope))
        && !string.IsNullOrWhiteSpace(source.SourceInstanceId)
        && !string.IsNullOrWhiteSpace(source.SourceNamespace);

    private static bool IsSuppressedEventType(string? eventType) =>
        !string.IsNullOrWhiteSpace(eventType)
        && eventType.Trim().ToLowerInvariant() is "processed";

    private static DeliveryEventType? MapEventType(string? eventType) =>
        string.IsNullOrWhiteSpace(eventType)
            ? null
            : eventType.Trim().ToLowerInvariant() switch
            {
                "delivered" => DeliveryEventType.RemoteAccepted,
                "deferred" => DeliveryEventType.Delay,
                "bounce" => DeliveryEventType.Bounce,
                "spamreport" => DeliveryEventType.Complaint,
                _ => null
            };

    private static SendGridCorrelatedReceipt? FindReceipt(
        IReadOnlyList<SendGridCorrelatedReceipt> receipts,
        string candidateReceiptId,
        SendGridEventSource source)
    {
        SendGridCorrelatedReceipt? fallbackMismatch = null;

        foreach (SendGridCorrelatedReceipt receipt in receipts)
        {
            if (!ReceiptMatchesMessageId(receipt.TransportReceiptId, candidateReceiptId))
            {
                continue;
            }

            if (receipt.Scope.Equals(source.Scope)
                && string.Equals(receipt.TransportInstanceId, source.SourceInstanceId?.Trim(), StringComparison.Ordinal))
            {
                return receipt;
            }

            fallbackMismatch ??= receipt;
        }

        return fallbackMismatch;
    }

    private static SendGridCorrelatedReceipt? ResolveNormalizedReceipt(
        string rawMessageId,
        Func<string, SendGridCorrelatedReceipt?> resolveReceipt)
    {
        string trimmed = rawMessageId.Trim();
        SendGridCorrelatedReceipt? exact = resolveReceipt(trimmed);
        if (exact is not null)
        {
            return exact;
        }

        int dotIndex = trimmed.IndexOf('.', StringComparison.Ordinal);
        if (dotIndex > 0)
        {
            string baseId = trimmed[..dotIndex];
            return resolveReceipt(baseId);
        }

        return null;
    }

    private static bool ReceiptMatchesMessageId(string transportReceiptId, string rawMessageId)
    {
        if (string.IsNullOrWhiteSpace(transportReceiptId) || string.IsNullOrWhiteSpace(rawMessageId))
        {
            return false;
        }

        string expected = transportReceiptId.Trim();
        string actual = rawMessageId.Trim();

        if (string.Equals(expected, actual, StringComparison.Ordinal))
        {
            return true;
        }

        int dotIndex = actual.IndexOf('.', StringComparison.Ordinal);
        return dotIndex > 0 && string.Equals(expected, actual[..dotIndex], StringComparison.Ordinal);
    }

    private static SendGridNormalizationResult Quarantined(
        SendGridWebhookEvent rawEvent,
        SendGridEventSource source,
        DateTimeOffset occurredAt,
        string reason,
        SendGridCorrelatedReceipt? mismatchedReceipt = null)
    {
        string sourceNamespace = string.IsNullOrWhiteSpace(source.SourceNamespace)
            ? "unknown"
            : source.SourceNamespace.Trim();
        string sourceEventId = rawEvent.EventId.Trim();
        string tenantId = !source.Scope.Equals(default(Scope))
            ? source.Scope.Tenant.Value
            : "unknown";

        var quarantinedEvent = new DeliveryEvent
        {
            EventId = $"{sourceNamespace}:{sourceEventId}",
            SchemaVersion = DeliveryEventSchemaVersion.Value,
            TenantId = tenantId,
            MessageId = mismatchedReceipt?.MessageId ?? "unknown",
            RecipientId = mismatchedReceipt?.RecipientId ?? "unknown",
            AttemptId = null,
            RouteVersionId = mismatchedReceipt?.RouteVersionId ?? "unknown",
            Type = MapEventType(rawEvent.EventType) ?? DeliveryEventType.Bounce,
            OccurredAt = occurredAt,
            ObservedAt = source.ObservedAt,
            ProvenanceClass = DeliveryProvenanceClass.TransportRemote,
            SourceNamespace = sourceNamespace,
            SourceEventId = sourceEventId,
            Quarantined = true,
            QuarantineReason = reason,
            RawEventRef = source.RawEventRef
        };

        DeliveryEventInvariants.Validate(quarantinedEvent);

        return new SendGridNormalizationResult
        {
            Status = TransportNormalizationStatus.Quarantined,
            Event = quarantinedEvent,
            Reason = reason
        };
    }
}
