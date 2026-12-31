using System;
using System.Collections.Generic;
using Mailer.Contracts;
using Mailer.Domain.Tenancy;
using Mailer.Ports;

namespace Mailer.Tests.Fixtures.ProprietaryMta;

/// <summary>
/// Synthetic feedback event emitted by the in-process proprietary MTA fixture.
/// Kept strictly inside the test assembly.
/// </summary>
public sealed record ProprietaryFeedbackEvent
{
    public required string EventId { get; init; }

    public required string EventType { get; init; }

    public required DateTimeOffset OccurredAt { get; init; }

    public string? TransportReceiptId { get; init; }

    public string? TenantId { get; init; }

    public string? MessageId { get; init; }

    public string? RawEventRef { get; init; }
}

/// <summary>
/// Authenticated provenance context for a synthetic proprietary MTA feedback batch.
/// Binds events to a non-default <see cref="Scope"/>, <see cref="SourceInstanceId"/>,
/// and <see cref="SourceNamespace"/> at the local test trust boundary.
/// </summary>
public sealed record ProprietaryFeedbackSource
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
/// Scoped submission receipt record used to correlate proprietary MTA feedback back to
/// an internal message, recipient, attempt, and route version.
/// </summary>
public sealed record ProprietaryCorrelatedReceipt
{
    public required Scope Scope { get; init; }

    public required string TransportInstanceId { get; init; }

    public required string TransportReceiptId { get; init; }

    public required string MessageId { get; init; }

    public required string RecipientId { get; init; }

    public string? AttemptId { get; init; }

    public required string RouteVersionId { get; init; }

    public static ProprietaryCorrelatedReceipt FromScopedReceipt(
        ProprietaryScopedReceipt scopedReceipt,
        string recipientId)
    {
        ArgumentNullException.ThrowIfNull(scopedReceipt);
        SubmissionResult.Invariants.Validate(scopedReceipt.Result);

        if (string.IsNullOrWhiteSpace(scopedReceipt.Result.TransportReceiptId))
        {
            throw new ArgumentException(
                "Scoped receipt must carry a non-blank TransportReceiptId to correlate feedback events.",
                nameof(scopedReceipt));
        }

        if (string.IsNullOrWhiteSpace(recipientId))
        {
            throw new ArgumentException("RecipientId is required.", nameof(recipientId));
        }

        Scope scope = Scope.Create(
            TenantId.Create(scopedReceipt.TenantId),
            AppId.Create(scopedReceipt.AppId),
            StreamId.Create(scopedReceipt.StreamId));

        return new ProprietaryCorrelatedReceipt
        {
            Scope = scope,
            TransportInstanceId = scopedReceipt.Result.TransportInstanceId,
            TransportReceiptId = scopedReceipt.Result.TransportReceiptId,
            MessageId = scopedReceipt.MessageId.Trim(),
            RecipientId = recipientId.Trim(),
            AttemptId = scopedReceipt.AttemptId,
            RouteVersionId = scopedReceipt.RouteVersionId.Trim()
        };
    }
}

/// <summary>
/// Outcome of normalizing one synthetic proprietary MTA feedback event.
/// </summary>
public sealed record ProprietaryNormalizationResult
{
    public required TransportNormalizationStatus Status { get; init; }

    public bool IsSuppressed { get; init; }

    public bool IsUnavailable { get; init; }

    public DeliveryEvent? Event { get; init; }

    public string? Reason { get; init; }
}

/// <summary>
/// Normalizes synthetic <see cref="ProprietaryFeedbackEvent"/> items into neutral
/// <see cref="DeliveryEvent"/> facts or quarantined evidence at the existing trust boundary.
/// Enforces authenticated source provenance, scoped receipt correlation, source-namespace
/// deduplication, and preservation of unavailable submission outcomes.
/// Kept strictly inside the test assembly.
/// </summary>
public static class ProprietaryEventNormalizer
{
    public static ProprietaryNormalizationResult Normalize(
        ProprietaryFeedbackEvent rawEvent,
        ProprietaryFeedbackSource source,
        IReadOnlyList<ProprietaryCorrelatedReceipt> knownReceipts,
        DeliveryEventDeduplicator? deduplicator = null)
    {
        ArgumentNullException.ThrowIfNull(knownReceipts);

        return Normalize(
            rawEvent,
            source,
            receiptId => FindReceipt(knownReceipts, receiptId, source),
            deduplicator);
    }

    public static ProprietaryNormalizationResult Normalize(
        ProprietaryFeedbackEvent rawEvent,
        ProprietaryFeedbackSource source,
        Func<string, ProprietaryCorrelatedReceipt?>? resolveReceipt,
        DeliveryEventDeduplicator? deduplicator = null)
    {
        ArgumentNullException.ThrowIfNull(rawEvent);
        ArgumentNullException.ThrowIfNull(source);

        if (string.IsNullOrWhiteSpace(rawEvent.EventId))
        {
            throw new ArgumentException("Proprietary feedback event requires a non-blank EventId.", nameof(rawEvent));
        }

        if (rawEvent.OccurredAt == default)
        {
            throw new ArgumentException("Proprietary feedback event requires a valid OccurredAt.", nameof(rawEvent));
        }

        if (source.ObservedAt < rawEvent.OccurredAt)
        {
            throw new ArgumentException("ObservedAt cannot be earlier than OccurredAt.", nameof(source));
        }

        if (!HasValidProvenance(source))
        {
            return Quarantined(
                rawEvent,
                source,
                DeliveryQuarantineReasons.UnknownSourceNamespace);
        }

        if (!source.SourceTrusted)
        {
            string reason = string.IsNullOrWhiteSpace(source.UntrustedReason)
                ? DeliveryQuarantineReasons.UnknownSourceNamespace
                : source.UntrustedReason.Trim();

            return Quarantined(rawEvent, source, reason);
        }

        if (IsUnavailableEventType(rawEvent.EventType))
        {
            return new ProprietaryNormalizationResult
            {
                Status = TransportNormalizationStatus.Rejected,
                IsUnavailable = true,
                Event = null,
                Reason = "outcome_unavailable"
            };
        }

        if (IsSuppressedEventType(rawEvent.EventType))
        {
            return new ProprietaryNormalizationResult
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
                DeliveryQuarantineReasons.MalformedEvent);
        }

        if (string.IsNullOrWhiteSpace(rawEvent.TransportReceiptId) || resolveReceipt is null)
        {
            return Quarantined(
                rawEvent,
                source,
                DeliveryQuarantineReasons.UnmatchedCorrelation);
        }

        string candidateReceiptId = rawEvent.TransportReceiptId.Trim();
        ProprietaryCorrelatedReceipt? receipt = resolveReceipt(candidateReceiptId);
        if (receipt is null)
        {
            return Quarantined(
                rawEvent,
                source,
                DeliveryQuarantineReasons.UnmatchedCorrelation);
        }

        if (!string.Equals(receipt.TransportInstanceId, source.SourceInstanceId.Trim(), StringComparison.Ordinal))
        {
            return Quarantined(
                rawEvent,
                source,
                DeliveryQuarantineReasons.UnknownSourceNamespace,
                receipt);
        }

        if (!receipt.Scope.Equals(source.Scope)
            || !string.Equals(receipt.TransportReceiptId, candidateReceiptId, StringComparison.Ordinal)
            || (!string.IsNullOrWhiteSpace(rawEvent.TenantId)
                && !string.Equals(rawEvent.TenantId.Trim(), receipt.Scope.Tenant.Value, StringComparison.Ordinal))
            || (!string.IsNullOrWhiteSpace(rawEvent.MessageId)
                && !string.Equals(rawEvent.MessageId.Trim(), receipt.MessageId, StringComparison.Ordinal)))
        {
            return Quarantined(
                rawEvent,
                source,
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
            OccurredAt = rawEvent.OccurredAt,
            ObservedAt = source.ObservedAt,
            ProvenanceClass = DeliveryProvenanceClass.TransportRemote,
            SourceNamespace = sourceNamespace,
            SourceEventId = sourceEventId,
            Quarantined = false,
            QuarantineReason = null,
            RawEventRef = rawEvent.RawEventRef ?? source.RawEventRef
        };

        DeliveryEventInvariants.Validate(deliveryEvent);

        if (deduplicator is not null && !deduplicator.TryAdd(deliveryEvent))
        {
            return new ProprietaryNormalizationResult
            {
                Status = TransportNormalizationStatus.Duplicate,
                Event = null,
                Reason = DeliveryQuarantineReasons.DuplicateRejection
            };
        }

        return new ProprietaryNormalizationResult
        {
            Status = TransportNormalizationStatus.Normalized,
            Event = deliveryEvent
        };
    }

    private static bool HasValidProvenance(ProprietaryFeedbackSource source) =>
        !source.Scope.Equals(default(Scope))
        && !string.IsNullOrWhiteSpace(source.SourceInstanceId)
        && !string.IsNullOrWhiteSpace(source.SourceNamespace);

    private static bool IsUnavailableEventType(string? eventType) =>
        !string.IsNullOrWhiteSpace(eventType)
        && eventType.Trim().ToLowerInvariant() is "unavailable" or "unknown" or "indeterminate";

    private static bool IsSuppressedEventType(string? eventType) =>
        !string.IsNullOrWhiteSpace(eventType)
        && eventType.Trim().ToLowerInvariant() is "processed" or "queued";

    private static DeliveryEventType? MapEventType(string? eventType) =>
        string.IsNullOrWhiteSpace(eventType)
            ? null
            : eventType.Trim().ToLowerInvariant() switch
            {
                "remote_accepted" or "delivered" => DeliveryEventType.RemoteAccepted,
                "delay" or "deferred" => DeliveryEventType.Delay,
                "bounce" => DeliveryEventType.Bounce,
                "complaint" or "spamreport" => DeliveryEventType.Complaint,
                _ => null
            };

    private static ProprietaryCorrelatedReceipt? FindReceipt(
        IReadOnlyList<ProprietaryCorrelatedReceipt> receipts,
        string candidateReceiptId,
        ProprietaryFeedbackSource source)
    {
        ProprietaryCorrelatedReceipt? fallbackMismatch = null;

        foreach (ProprietaryCorrelatedReceipt receipt in receipts)
        {
            if (!string.Equals(receipt.TransportReceiptId, candidateReceiptId, StringComparison.Ordinal))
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

    private static ProprietaryNormalizationResult Quarantined(
        ProprietaryFeedbackEvent rawEvent,
        ProprietaryFeedbackSource source,
        string reason,
        ProprietaryCorrelatedReceipt? mismatchedReceipt = null)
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
            OccurredAt = rawEvent.OccurredAt,
            ObservedAt = source.ObservedAt,
            ProvenanceClass = DeliveryProvenanceClass.TransportRemote,
            SourceNamespace = sourceNamespace,
            SourceEventId = sourceEventId,
            Quarantined = true,
            QuarantineReason = reason,
            RawEventRef = rawEvent.RawEventRef ?? source.RawEventRef
        };

        DeliveryEventInvariants.Validate(quarantinedEvent);

        return new ProprietaryNormalizationResult
        {
            Status = TransportNormalizationStatus.Quarantined,
            Event = quarantinedEvent,
            Reason = reason
        };
    }
}
