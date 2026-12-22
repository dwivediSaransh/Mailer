using System;
using System.Collections.Generic;
using System.Linq;
using Mailer.Contracts;
using Mailer.Domain.Messages;

namespace Mailer.Application.Feedback;

/// <summary>
/// Per-recipient projection of the trusted delivery facts for one message. The status is the latest
/// submission outcome for the recipient (or <see langword="null"/> when no submission outcome was
/// observed), while every trusted remote fact is retained separately: a remote acceptance, delay,
/// bounce or complaint is evidence about what a transport reported and never overwrites the local
/// submission outcome. A transport acceptance is not inbox delivery, and a late fact cannot erase a
/// fact that was already recorded.
/// </summary>
public sealed record RecipientProjection(
    string MessageId,
    string RecipientId,
    SendAttemptStatus? Status,
    string? LastAttemptId,
    DateTimeOffset UpdatedAt,
    bool HasSubmission,
    IReadOnlyList<DeliveryEvent> RemoteFacts,
    bool HasRemoteAcceptance,
    bool HasComplaint,
    bool HasBounce,
    int QuarantinedCount,
    IReadOnlyList<string> QuarantineReasons)
{
    /// <summary>True when at least one row for this recipient was quarantined instead of applied.</summary>
    public bool HasQuarantine => QuarantinedCount > 0;
}

/// <summary>
/// The projection of one message: one immutable entry per recipient that appears in the facts,
/// the number of facts read and the number retained as quarantined evidence. It is a pure function
/// of the facts, so the same set always projects the same way regardless of append or arrival order.
/// </summary>
public sealed record MessageProjection(
    string MessageId,
    IReadOnlyList<RecipientProjection> Recipients,
    int EventCount,
    int QuarantinedCount);

/// <summary>
/// Projects normalized delivery events into per-recipient status and retained feedback.
///
/// Rules, all derived from the delivery contract:
/// <list type="number">
/// <item>Quarantined rows are evidence only: they are counted and their reasons reported, but they
/// never contribute a status, a remote fact or an acceptance.</item>
/// <item>The status is the latest submission outcome by fact time, so a late or out-of-order arrival
/// cannot regress an earlier, later-occurred outcome.</item>
/// <item>A trusted <see cref="DeliveryEventType.AcceptedByTransport"/> is terminal for the recipient:
/// any other submission fact, however late, does not regress it.</item>
/// <item>Remote facts (<see cref="DeliveryEventType.RemoteAccepted"/>,
/// <see cref="DeliveryEventType.Delay"/>, <see cref="DeliveryEventType.Bounce"/>,
/// <see cref="DeliveryEventType.Complaint"/>) are retained and reported separately; they never change
/// the status. A remote acceptance is transport acceptance, not inbox delivery, and a remote fact
/// alone never fabricates a submission outcome.</item>
/// </list>
/// The projection is deterministic: equal fact sets project equally, so replaying the same facts
/// yields the same result instead of a moving target.
/// </summary>
public static class StatusProjector
{
    /// <summary>
    /// Projects the facts of exactly one message. The order of the input sequence is irrelevant: the
    /// result depends only on the facts and their fact times.
    /// </summary>
    /// <param name="events">Normalized facts for one message; must not be empty.</param>
    /// <returns>The per-recipient projection, ordered by recipient id.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="events"/> is null.</exception>
    /// <exception cref="ArgumentException">The collection is empty or mixes message ids.</exception>
    public static MessageProjection Project(IReadOnlyCollection<DeliveryEvent> events)
    {
        if (events is null)
        {
            throw new ArgumentNullException(nameof(events));
        }

        if (events.Count == 0)
        {
            throw new ArgumentException("At least one delivery event is required.", nameof(events));
        }

        string messageId = events.First().MessageId;

        if (events.Any(event_ => !string.Equals(event_.MessageId, messageId, StringComparison.Ordinal)))
        {
            throw new ArgumentException("All events must belong to the same message.", nameof(events));
        }

        List<RecipientProjection> recipients = events
            .GroupBy(event_ => event_.RecipientId, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => ProjectRecipient(messageId, group.ToList()))
            .ToList();

        return new MessageProjection(
            messageId,
            recipients,
            events.Count,
            events.Count(event_ => event_.Quarantined));
    }

    /// <summary>
    /// Projects the current snapshot of an <see cref="EventLedger"/>. Equivalent to projecting the
    /// ledger's snapshot, so a ledger replay is idempotent at the projection level as well.
    /// </summary>
    /// <param name="ledger">The ledger to project; must not be empty.</param>
    /// <returns>The per-recipient projection.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="ledger"/> is null.</exception>
    /// <exception cref="ArgumentException">The ledger is empty or mixes message ids.</exception>
    public static MessageProjection Project(EventLedger ledger)
    {
        if (ledger is null)
        {
            throw new ArgumentNullException(nameof(ledger));
        }

        return Project(ledger.Snapshot());
    }

    private static RecipientProjection ProjectRecipient(
        string messageId,
        IReadOnlyList<DeliveryEvent> recipientEvents)
    {
        List<DeliveryEvent> trusted = recipientEvents
            .Where(event_ => DeliveryEventFacts.IsTrustedFact(event_))
            .ToList();
        List<DeliveryEvent> quarantined = recipientEvents
            .Where(event_ => event_.Quarantined)
            .ToList();

        List<DeliveryEvent> submissions = trusted
            .Where(DeliveryEventFacts.IsSubmissionOutcome)
            .ToList();
        List<DeliveryEvent> remote = trusted
            .Where(DeliveryEventFacts.IsRemoteFact)
            .ToList();

        // A transport acceptance is terminal: it wins over any other submission fact for the same
        // recipient, even one that arrived or occurred later. Without an acceptance, the latest
        // submission outcome by fact time decides, so out-of-order facts cannot move the status back.
        DeliveryEvent? accepted = submissions
            .Where(event_ => event_.Type == DeliveryEventType.AcceptedByTransport)
            .OrderByDescending(FactTime)
            .ThenByDescending(DeterministicOrder, StringComparer.Ordinal)
            .FirstOrDefault();

        DeliveryEvent? determining = accepted ?? submissions
            .OrderByDescending(FactTime)
            .ThenByDescending(DeterministicOrder, StringComparer.Ordinal)
            .FirstOrDefault();

        DateTimeOffset updatedAt = determining?.OccurredAt
            ?? remote.MaxBy(FactTime)?.OccurredAt
            ?? recipientEvents.MaxBy(FactTime)?.OccurredAt
            ?? DateTimeOffset.MinValue;

        return new RecipientProjection(
            messageId,
            recipientEvents[0].RecipientId,
            determining is null ? null : ToStatus(determining.Type),
            determining?.AttemptId,
            updatedAt,
            determining is not null,
            remote
                .OrderBy(FactTime)
                .ThenBy(DeterministicOrder, StringComparer.Ordinal)
                .ToList(),
            remote.Any(DeliveryEventFacts.IsRemoteAcceptance),
            remote.Any(event_ => event_.Type == DeliveryEventType.Complaint),
            remote.Any(event_ => event_.Type == DeliveryEventType.Bounce),
            quarantined.Count,
            quarantined
                .Select(event_ => event_.QuarantineReason ?? string.Empty)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(reason => reason, StringComparer.Ordinal)
                .ToList());
    }

    private static SendAttemptStatus ToStatus(DeliveryEventType type) => type switch
    {
        DeliveryEventType.AcceptedByTransport => SendAttemptStatus.AcceptedByTransport,
        DeliveryEventType.NotAcceptedTransient => SendAttemptStatus.NotAcceptedTransient,
        DeliveryEventType.NotAcceptedPermanent => SendAttemptStatus.NotAcceptedPermanent,
        DeliveryEventType.PolicyBlocked => SendAttemptStatus.PolicyBlocked,
        DeliveryEventType.Unknown => SendAttemptStatus.Unknown,
        _ => throw new InvalidOperationException(
            $"'{type}' is not a submission outcome and cannot determine a recipient status.")
    };

    private static DateTimeOffset FactTime(DeliveryEvent deliveryEvent) => deliveryEvent.OccurredAt;

    /// <summary>
    /// Deterministic tie-breaker for facts that share a fact time: source identity first, then the
    /// ledger event id, so equal fact sets always order their ambiguous ties the same way.
    /// </summary>
    private static string DeterministicOrder(DeliveryEvent deliveryEvent) =>
        string.Join(
            "\u001f",
            deliveryEvent.SourceNamespace,
            deliveryEvent.SourceEventId,
            deliveryEvent.EventId);
}