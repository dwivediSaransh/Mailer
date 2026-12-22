using System;
using System.Collections.Generic;
using Mailer.Contracts;

namespace Mailer.Application.Feedback;

/// <summary>
/// Outcome of appending one normalized delivery event to <see cref="EventLedger"/>.
/// </summary>
public enum EventAppendStatus
{
    /// <summary>The event was appended once, as an applied fact or as quarantined evidence.</summary>
    Appended,

    /// <summary>
    /// The source namespace plus source event id was already present in the same lane (applied or
    /// quarantined). A replay is therefore idempotent: nothing was written and the existing row is
    /// unchanged.
    /// </summary>
    Duplicate,

    /// <summary>The event failed the contract invariants and was not appended; nothing was written.</summary>
    Rejected
}

/// <summary>
/// Result of one <see cref="EventLedger.Append"/> call, including the ledger counts after the call.
/// </summary>
public sealed record EventAppendResult(
    EventAppendStatus Status,
    DeliveryEvent? Event,
    string? Reason,
    int AppliedCount,
    int QuarantinedCount)
{
    /// <summary>True when the event was appended as a new row.</summary>
    public bool Appended => Status == EventAppendStatus.Appended;

    /// <summary>True when the event was already present in its lane and was not written again.</summary>
    public bool Duplicate => Status == EventAppendStatus.Duplicate;

    /// <summary>True when the event was unusable and was not written.</summary>
    public bool Rejected => Status == EventAppendStatus.Rejected;
}

/// <summary>
/// Append-only, in-memory projection of the delivery event ledger. The ledger is the record of
/// truth for normalized facts: rows are immutable after append, every row carries its own
/// provenance and quarantine flag, and a replay of the same source identity never writes twice.
///
/// Dedupe follows the 007 ledger arbitration exactly: applied facts dedupe on source namespace plus
/// source event id in one lane, quarantined rows dedupe on the same key in a separate lane, and the
/// two lanes are never compared with each other. A quarantined row is retained evidence, not an
/// accepted fact, so it can coexist with an applied fact for the same source identity.
///
/// Appends are thread-safe; the projected contents are read-only snapshots. The ledger never
/// interprets, rewrites or drops an event: normalization, quarantine decisions and scoping happen
/// before the append, and the ledger only records what it is given.
/// </summary>
public sealed class EventLedger
{
    private readonly object _gate = new();

    private readonly List<DeliveryEvent> _events = new();

    private readonly HashSet<DeliveryEventKey> _appliedKeys = new();

    private readonly HashSet<DeliveryEventKey> _quarantinedKeys = new();

    /// <summary>
    /// Creates an empty ledger, optionally seeded from already normalized events. Seed events go
    /// through the same validation and dedupe as later appends, so a seed can never introduce a
    /// malformed or duplicated fact.
    /// </summary>
    /// <param name="seed">Events to append in order; duplicates are ignored and malformed events throw.</param>
    /// <exception cref="ArgumentException">A seed event is unusable.</exception>
    public EventLedger(IEnumerable<DeliveryEvent>? seed = null)
    {
        if (seed is null)
        {
            return;
        }

        foreach (DeliveryEvent deliveryEvent in seed)
        {
            EventAppendResult result = Append(deliveryEvent);

            if (result.Rejected)
            {
                throw new ArgumentException($"A seed event was rejected: {result.Reason}", nameof(seed));
            }
        }
    }

    /// <summary>Total rows, including quarantined evidence.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _events.Count;
            }
        }
    }

    /// <summary>Rows that are applied facts (not quarantined).</summary>
    public int AppliedCount
    {
        get
        {
            lock (_gate)
            {
                return _appliedKeys.Count;
            }
        }
    }

    /// <summary>Rows retained as quarantined evidence (never facts).</summary>
    public int QuarantinedCount
    {
        get
        {
            lock (_gate)
            {
                return _quarantinedKeys.Count;
            }
        }
    }

    /// <summary>
    /// Appends one normalized event. The event is validated before anything is written; a duplicate
    /// source identity in the same lane returns <see cref="EventAppendStatus.Duplicate"/> and an
    /// unusable event returns <see cref="EventAppendStatus.Rejected"/>. Neither writes a row, so a
    /// replay or a rejected event can never leave a partial or duplicated fact behind.
    /// </summary>
    /// <param name="deliveryEvent">The normalized event to append.</param>
    /// <returns>The append outcome and the ledger counts after the attempt.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="deliveryEvent"/> is null.</exception>
    public EventAppendResult Append(DeliveryEvent deliveryEvent)
    {
        if (deliveryEvent is null)
        {
            throw new ArgumentNullException(nameof(deliveryEvent));
        }

        try
        {
            DeliveryEventInvariants.Validate(deliveryEvent);
        }
        catch (ArgumentException ex)
        {
            return Rejected(deliveryEvent, ex.Message);
        }

        DeliveryEventKey key = new(deliveryEvent.SourceNamespace, deliveryEvent.SourceEventId);

        lock (_gate)
        {
            HashSet<DeliveryEventKey> lane = deliveryEvent.Quarantined
                ? _quarantinedKeys
                : _appliedKeys;

            if (lane.Contains(key))
            {
                return new EventAppendResult(
                    EventAppendStatus.Duplicate,
                    deliveryEvent,
                    "The source namespace plus source event id is already present in this lane; " +
                    "the replay was discarded and the existing row is unchanged.",
                    _appliedKeys.Count,
                    _quarantinedKeys.Count);
            }

            _events.Add(deliveryEvent);
            lane.Add(key);

            return new EventAppendResult(
                EventAppendStatus.Appended,
                deliveryEvent,
                null,
                _appliedKeys.Count,
                _quarantinedKeys.Count);
        }
    }

    /// <summary>
    /// A copy of every row in append order. The returned sequence is detached from the ledger, so a
    /// caller cannot mutate or reorder the ledger through it and repeated snapshots are equal for
    /// an unchanged ledger.
    /// </summary>
    /// <returns>The snapshot; empty for an empty ledger.</returns>
    public IReadOnlyList<DeliveryEvent> Snapshot()
    {
        lock (_gate)
        {
            return _events.ToArray();
        }
    }

    private EventAppendResult Rejected(DeliveryEvent deliveryEvent, string reason) =>
        new(
            EventAppendStatus.Rejected,
            deliveryEvent,
            reason,
            AppliedCount,
            QuarantinedCount);
}