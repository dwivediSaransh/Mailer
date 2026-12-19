using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mailer.Contracts;

/// <summary>
/// Schema version of <c>delivery-event.v1.json</c>. Every normalized event carries this value.
/// </summary>
public static class DeliveryEventSchemaVersion
{
    public const string Value = "1";
}

/// <summary>
/// Normalized delivery fact. Submission outcomes describe the transport handoff;
/// remote facts describe a transport/feedback report. Neither kind is inbox delivery.
/// </summary>
public enum DeliveryEventType
{
    Queued,
    Leased,
    AcceptedByTransport,
    NotAcceptedTransient,
    NotAcceptedPermanent,
    PolicyBlocked,
    Unknown,
    RemoteAccepted,
    Delay,
    Bounce,
    Complaint
}

/// <summary>
/// Provenance of a fact: observed by the server locally, or reported remotely by a transport/feedback source.
/// </summary>
public enum DeliveryProvenanceClass
{
    ServerObserved,
    TransportRemote
}

/// <summary>Reasons an event can be quarantined instead of applied as a fact.</summary>
public static class DeliveryQuarantineReasons
{
    public const string UnmatchedCorrelation = "unmatched_correlation";
    public const string UnknownSourceNamespace = "unknown_source_namespace";
    public const string MalformedEvent = "malformed_event";
    public const string DuplicateRejection = "duplicate_rejection";
}

/// <summary>
/// Enum-to-string converter using the contract's snake_case wire values.
/// </summary>
internal sealed class SnakeCaseEnumConverter<TEnum> : JsonStringEnumConverter<TEnum>
    where TEnum : struct, Enum
{
    public SnakeCaseEnumConverter() : base(JsonNamingPolicy.SnakeCaseLower)
    {
    }
}

/// <summary>
/// Append-only normalized delivery event with internal correlation ids, source provenance and
/// separate source/observation timestamps. A quarantined event is never an accepted fact.
/// </summary>
public sealed record DeliveryEvent
{
    public required string EventId { get; init; }

    public string SchemaVersion { get; init; } = DeliveryEventSchemaVersion.Value;

    public required string TenantId { get; init; }

    public required string MessageId { get; init; }

    public required string RecipientId { get; init; }

    public required string? AttemptId { get; init; }

    public required string RouteVersionId { get; init; }

    [JsonConverter(typeof(SnakeCaseEnumConverter<DeliveryEventType>))]
    public required DeliveryEventType Type { get; init; }

    public required DateTimeOffset OccurredAt { get; init; }

    public required DateTimeOffset ObservedAt { get; init; }

    [JsonConverter(typeof(SnakeCaseEnumConverter<DeliveryProvenanceClass>))]
    public required DeliveryProvenanceClass ProvenanceClass { get; init; }

    public required string SourceNamespace { get; init; }

    public required string SourceEventId { get; init; }

    public required bool Quarantined { get; init; }

    public string? QuarantineReason { get; init; }

    public string? RawEventRef { get; init; }
}

public static class DeliveryEventFacts
{
    private static readonly DeliveryEventType[] SubmissionOutcomes =
    [
        DeliveryEventType.AcceptedByTransport,
        DeliveryEventType.NotAcceptedTransient,
        DeliveryEventType.NotAcceptedPermanent,
        DeliveryEventType.PolicyBlocked,
        DeliveryEventType.Unknown
    ];

    private static readonly DeliveryEventType[] RemoteFacts =
    [
        DeliveryEventType.RemoteAccepted,
        DeliveryEventType.Delay,
        DeliveryEventType.Bounce,
        DeliveryEventType.Complaint
    ];

    public static bool IsSubmissionOutcome(DeliveryEvent deliveryEvent) =>
        deliveryEvent is not null && Array.IndexOf(SubmissionOutcomes, deliveryEvent.Type) >= 0;

    public static bool IsRemoteFact(DeliveryEvent deliveryEvent) =>
        deliveryEvent is not null && Array.IndexOf(RemoteFacts, deliveryEvent.Type) >= 0;

    /// <summary>A non-quarantined event is an applied fact; a quarantined event is evidence only.</summary>
    public static bool IsTrustedFact(DeliveryEvent deliveryEvent) =>
        deliveryEvent is not null && !deliveryEvent.Quarantined;

    /// <summary>
    /// Remote acceptance is transport/mail-server acceptance, not inbox delivery. It also requires
    /// remote provenance and an applied (non-quarantined) fact.
    /// </summary>
    public static bool IsRemoteAcceptance(DeliveryEvent deliveryEvent) =>
        deliveryEvent is not null
        && !deliveryEvent.Quarantined
        && deliveryEvent.Type == DeliveryEventType.RemoteAccepted
        && deliveryEvent.ProvenanceClass == DeliveryProvenanceClass.TransportRemote;
}

public static class DeliveryEventInvariants
{
    public static void Validate(DeliveryEvent deliveryEvent)
    {
        ArgumentNullException.ThrowIfNull(deliveryEvent);

        RequireValue(deliveryEvent.EventId, nameof(deliveryEvent.EventId));
        RequireValue(deliveryEvent.TenantId, nameof(deliveryEvent.TenantId));
        RequireValue(deliveryEvent.MessageId, nameof(deliveryEvent.MessageId));
        RequireValue(deliveryEvent.RecipientId, nameof(deliveryEvent.RecipientId));
        RequireValue(deliveryEvent.RouteVersionId, nameof(deliveryEvent.RouteVersionId));
        RequireValue(deliveryEvent.SourceNamespace, nameof(deliveryEvent.SourceNamespace));
        RequireValue(deliveryEvent.SourceEventId, nameof(deliveryEvent.SourceEventId));

        if (deliveryEvent.SchemaVersion != DeliveryEventSchemaVersion.Value)
        {
            throw new ArgumentException(
                $"Unsupported schemaVersion '{deliveryEvent.SchemaVersion}'.",
                nameof(deliveryEvent));
        }

        if (deliveryEvent.ObservedAt < deliveryEvent.OccurredAt)
        {
            throw new ArgumentException(
                "observedAt cannot be earlier than occurredAt.",
                nameof(deliveryEvent));
        }

        if (deliveryEvent.Quarantined && string.IsNullOrWhiteSpace(deliveryEvent.QuarantineReason))
        {
            throw new ArgumentException(
                "A quarantined event requires a quarantineReason.",
                nameof(deliveryEvent));
        }

        if (!deliveryEvent.Quarantined && deliveryEvent.QuarantineReason is not null)
        {
            throw new ArgumentException(
                "A non-quarantined event must not carry a quarantineReason.",
                nameof(deliveryEvent));
        }

        if (DeliveryEventFacts.IsSubmissionOutcome(deliveryEvent) && string.IsNullOrWhiteSpace(deliveryEvent.AttemptId))
        {
            throw new ArgumentException(
                $"Submission outcome '{deliveryEvent.Type}' requires an attemptId.",
                nameof(deliveryEvent));
        }

        if (DeliveryEventFacts.IsRemoteFact(deliveryEvent)
            && deliveryEvent.ProvenanceClass != DeliveryProvenanceClass.TransportRemote)
        {
            throw new ArgumentException(
                $"Remote fact '{deliveryEvent.Type}' requires provenanceClass 'transportRemote'.",
                nameof(deliveryEvent));
        }

        if (deliveryEvent.ProvenanceClass == DeliveryProvenanceClass.ServerObserved
            && DeliveryEventFacts.IsRemoteFact(deliveryEvent))
        {
            throw new ArgumentException(
                $"Remote fact '{deliveryEvent.Type}' cannot have provenanceClass 'serverObserved'.",
                nameof(deliveryEvent));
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

/// <summary>Stable dedupe key: the source namespace plus the source event identifier.</summary>
public readonly record struct DeliveryEventKey(string SourceNamespace, string SourceEventId);

/// <summary>
/// At-least-once safe in-memory dedupe for normalized events. Applies the same contract
/// invariants before accepting a key, so malformed events never enter the ledger.
/// </summary>
public sealed class DeliveryEventDeduplicator
{
    private readonly HashSet<DeliveryEventKey> _keys = new();

    public int Count => _keys.Count;

    public bool TryAdd(DeliveryEvent deliveryEvent)
    {
        ArgumentNullException.ThrowIfNull(deliveryEvent);
        DeliveryEventInvariants.Validate(deliveryEvent);

        return _keys.Add(new DeliveryEventKey(
            deliveryEvent.SourceNamespace,
            deliveryEvent.SourceEventId));
    }
}