using System;

namespace Mailer.Contracts;

/// <summary>
/// Normalized kind of an applied transport fact: the neutral outcome a submission produced or
/// the remote report a transport/feedback source asserted. Queue lifecycle states
/// (<see cref="DeliveryEventType.Queued"/> and <see cref="DeliveryEventType.Leased"/>) describe
/// queue work, not delivery evidence, and never become facts.
/// </summary>
public enum TransportFactKind
{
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

/// <summary>Category and event-mapping helpers for <see cref="TransportFactKind"/>.</summary>
public static class TransportFactKinds
{
    private static readonly TransportFactKind[] SubmissionOutcomes =
    [
        TransportFactKind.AcceptedByTransport,
        TransportFactKind.NotAcceptedTransient,
        TransportFactKind.NotAcceptedPermanent,
        TransportFactKind.PolicyBlocked,
        TransportFactKind.Unknown
    ];

    private static readonly TransportFactKind[] RemoteFacts =
    [
        TransportFactKind.RemoteAccepted,
        TransportFactKind.Delay,
        TransportFactKind.Bounce,
        TransportFactKind.Complaint
    ];

    public static bool IsSubmissionOutcome(TransportFactKind kind) =>
        Array.IndexOf(SubmissionOutcomes, kind) >= 0;

    public static bool IsRemoteFact(TransportFactKind kind) =>
        Array.IndexOf(RemoteFacts, kind) >= 0;

    /// <summary>
    /// Maps a delivery event type to its fact kind, or null when the event is queue lifecycle
    /// work rather than delivery evidence.
    /// </summary>
    public static TransportFactKind? FromEvent(DeliveryEventType type) => type switch
    {
        DeliveryEventType.AcceptedByTransport => TransportFactKind.AcceptedByTransport,
        DeliveryEventType.NotAcceptedTransient => TransportFactKind.NotAcceptedTransient,
        DeliveryEventType.NotAcceptedPermanent => TransportFactKind.NotAcceptedPermanent,
        DeliveryEventType.PolicyBlocked => TransportFactKind.PolicyBlocked,
        DeliveryEventType.Unknown => TransportFactKind.Unknown,
        DeliveryEventType.RemoteAccepted => TransportFactKind.RemoteAccepted,
        DeliveryEventType.Delay => TransportFactKind.Delay,
        DeliveryEventType.Bounce => TransportFactKind.Bounce,
        DeliveryEventType.Complaint => TransportFactKind.Complaint,
        DeliveryEventType.Queued or DeliveryEventType.Leased => null,
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Unknown delivery event type.")
    };
}