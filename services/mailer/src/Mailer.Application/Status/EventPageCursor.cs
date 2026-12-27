using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Mailer.Contracts;

namespace Mailer.Application.Status;

/// <summary>
/// Pure ordering and continuation value for an already-scoped local event projection.
/// Orders events deterministically by UTC timestamp ascending and breaks ties by the unique
/// event identifier using ordinal string comparison.
/// </summary>
/// <remarks>
/// This value carries no tenant/app scope, authorization, storage, billing, transport, or
/// public API access; callers must enforce scope before projecting or paginating events.
/// </remarks>
public sealed record EventPageCursor : IComparable<EventPageCursor>
{
    private const string TokenVersion = "v1";

    /// <summary>Default page size when no limit is specified.</summary>
    public const int DefaultPageSize = 50;

    /// <summary>Maximum allowed page size for a single projection page.</summary>
    public const int MaxPageSize = 200;

    private EventPageCursor(DateTimeOffset timestamp, string eventId)
    {
        Timestamp = timestamp;
        EventId = eventId;
    }

    /// <summary>The UTC-normalized event timestamp at the page boundary.</summary>
    public DateTimeOffset Timestamp { get; }

    /// <summary>The unique event identifier used to break tied timestamps.</summary>
    public string EventId { get; }

    /// <summary>
    /// Creates a validated cursor from a timestamp and unique event identifier.
    /// </summary>
    /// <param name="timestamp">The event timestamp. Must not be <see langword="default"/>.</param>
    /// <param name="eventId">The unique event identifier. Must not be null or whitespace.</param>
    /// <returns>A normalized <see cref="EventPageCursor"/>.</returns>
    /// <exception cref="ArgumentException">The timestamp is default or <paramref name="eventId"/> is empty/whitespace.</exception>
    public static EventPageCursor Create(DateTimeOffset timestamp, string eventId)
    {
        if (timestamp == default)
        {
            throw new ArgumentException("A cursor requires a non-default timestamp.", nameof(timestamp));
        }

        if (string.IsNullOrWhiteSpace(eventId))
        {
            throw new ArgumentException("A cursor requires a non-empty event identifier.", nameof(eventId));
        }

        if (!string.Equals(eventId, eventId.Trim(), StringComparison.Ordinal))
        {
            throw new ArgumentException("Event identifier must not have leading or trailing whitespace.", nameof(eventId));
        }

        return new EventPageCursor(timestamp.ToUniversalTime(), eventId);
    }

    /// <summary>
    /// Creates a cursor from a normalized <see cref="DeliveryEvent"/> using its
    /// <see cref="DeliveryEvent.OccurredAt"/> timestamp and <see cref="DeliveryEvent.EventId"/>.
    /// </summary>
    public static EventPageCursor FromEvent(DeliveryEvent deliveryEvent)
    {
        ArgumentNullException.ThrowIfNull(deliveryEvent);
        return Create(deliveryEvent.OccurredAt, deliveryEvent.EventId);
    }

    /// <summary>
    /// Validates and resolves a requested page limit against <see cref="DefaultPageSize"/> and
    /// <see cref="MaxPageSize"/>.
    /// </summary>
    /// <param name="limit">Optional requested page size.</param>
    /// <returns>The validated page size in [1, <see cref="MaxPageSize"/>].</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="limit"/> is less than 1 or greater than <see cref="MaxPageSize"/>.</exception>
    public static int ResolveLimit(int? limit)
    {
        if (limit is null)
        {
            return DefaultPageSize;
        }

        if (limit.Value < 1 || limit.Value > MaxPageSize)
        {
            throw new ArgumentOutOfRangeException(
                nameof(limit),
                limit.Value,
                $"Page limit must be between 1 and {MaxPageSize}.");
        }

        return limit.Value;
    }

    /// <summary>
    /// Encodes this cursor as an opaque URL-safe continuation token.
    /// </summary>
    public string Encode()
    {
        string payload = string.Create(
            CultureInfo.InvariantCulture,
            $"{TokenVersion}|{Timestamp.UtcTicks}|{EventId}");

        byte[] bytes = Encoding.UTF8.GetBytes(payload);
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    /// <summary>
    /// Parses an opaque continuation token into an <see cref="EventPageCursor"/>.
    /// </summary>
    /// <param name="token">The continuation token.</param>
    /// <returns>The decoded cursor.</returns>
    /// <exception cref="ArgumentException">The token is null, empty, or malformed.</exception>
    public static EventPageCursor Parse(string token)
    {
        if (!TryParse(token, out EventPageCursor? cursor) || cursor is null)
        {
            throw new ArgumentException("The event page cursor is malformed.", nameof(token));
        }

        return cursor;
    }

    /// <summary>
    /// Attempts to parse an opaque continuation token into an <see cref="EventPageCursor"/>.
    /// </summary>
    public static bool TryParse(string? token, out EventPageCursor? cursor)
    {
        cursor = null;
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        if (!TryDecodeBase64Url(token, out byte[]? bytes) || bytes is null)
        {
            return false;
        }

        string payload;
        try
        {
            payload = Encoding.UTF8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }

        int firstSep = payload.IndexOf('|');
        if (firstSep <= 0)
        {
            return false;
        }

        string version = payload[..firstSep];
        if (!string.Equals(version, TokenVersion, StringComparison.Ordinal))
        {
            return false;
        }

        int secondSep = payload.IndexOf('|', firstSep + 1);
        if (secondSep <= firstSep + 1 || secondSep >= payload.Length - 1)
        {
            return false;
        }

        string ticksText = payload[(firstSep + 1)..secondSep];
        if (!long.TryParse(ticksText, NumberStyles.None, CultureInfo.InvariantCulture, out long utcTicks))
        {
            return false;
        }

        if (utcTicks <= DateTimeOffset.MinValue.UtcTicks || utcTicks > DateTimeOffset.MaxValue.UtcTicks)
        {
            return false;
        }

        string eventId = payload[(secondSep + 1)..];
        if (string.IsNullOrWhiteSpace(eventId) || !string.Equals(eventId, eventId.Trim(), StringComparison.Ordinal))
        {
            return false;
        }

        cursor = new EventPageCursor(new DateTimeOffset(utcTicks, TimeSpan.Zero), eventId);
        return true;
    }

    /// <inheritdoc />
    public int CompareTo(EventPageCursor? other)
    {
        if (other is null)
        {
            return 1;
        }

        int timestampComparison = Timestamp.UtcTicks.CompareTo(other.Timestamp.UtcTicks);
        if (timestampComparison != 0)
        {
            return timestampComparison;
        }

        return string.Compare(EventId, other.EventId, StringComparison.Ordinal);
    }

    /// <summary>
    /// Orders and paginates an already-scoped sequence of <see cref="DeliveryEvent"/> items.
    /// </summary>
    public static EventPage<DeliveryEvent> Paginate(
        IEnumerable<DeliveryEvent> events,
        string? cursorToken = null,
        int? limit = null)
    {
        ArgumentNullException.ThrowIfNull(events);
        return Paginate(events, e => e.OccurredAt, e => e.EventId, cursorToken, limit);
    }

    /// <summary>
    /// Orders and paginates an already-scoped sequence of event items using the supplied timestamp
    /// and unique event identifier selectors.
    /// </summary>
    /// <typeparam name="T">The projected event item type.</typeparam>
    /// <param name="items">Already-scoped event items.</param>
    /// <param name="timestampSelector">Selects the item timestamp.</param>
    /// <param name="eventIdSelector">Selects the unique event identifier.</param>
    /// <param name="cursorToken">Optional opaque continuation token from a previous page; <see langword="null"/> starts at the beginning.</param>
    /// <param name="limit">Optional page size limit; defaults to <see cref="DefaultPageSize"/>.</param>
    /// <returns>A deterministic page with at most <paramref name="limit"/> items and a continuation token when more items remain.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="items"/>, <paramref name="timestampSelector"/>, or <paramref name="eventIdSelector"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="limit"/> is outside [1, <see cref="MaxPageSize"/>].</exception>
    /// <exception cref="ArgumentException"><paramref name="cursorToken"/> is malformed, an item has invalid key values, or duplicate event identifiers are present.</exception>
    public static EventPage<T> Paginate<T>(
        IEnumerable<T> items,
        Func<T, DateTimeOffset> timestampSelector,
        Func<T, string> eventIdSelector,
        string? cursorToken = null,
        int? limit = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(timestampSelector);
        ArgumentNullException.ThrowIfNull(eventIdSelector);

        int resolvedLimit = ResolveLimit(limit);
        EventPageCursor? after = cursorToken is null ? null : Parse(cursorToken);

        var keyed = new List<(EventPageCursor Cursor, T Item)>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (T item in items)
        {
            if (item is null)
            {
                throw new ArgumentException("Event sequence must not contain null items.", nameof(items));
            }

            EventPageCursor itemCursor = Create(timestampSelector(item), eventIdSelector(item));
            if (!seenIds.Add(itemCursor.EventId))
            {
                throw new ArgumentException(
                    $"Duplicate event identifier '{itemCursor.EventId}' encountered during cursor pagination.",
                    nameof(items));
            }

            keyed.Add((itemCursor, item));
        }

        keyed.Sort((left, right) => left.Cursor.CompareTo(right.Cursor));

        IEnumerable<(EventPageCursor Cursor, T Item)> filtered = after is null
            ? keyed
            : keyed.Where(entry => entry.Cursor.CompareTo(after) > 0);

        List<(EventPageCursor Cursor, T Item)> window = filtered.Take(resolvedLimit + 1).ToList();
        bool hasMore = window.Count > resolvedLimit;
        if (hasMore)
        {
            window.RemoveAt(resolvedLimit);
        }

        List<T> pageItems = window.Select(entry => entry.Item).ToList();
        string? nextCursor = hasMore ? window[^1].Cursor.Encode() : null;

        return new EventPage<T>(pageItems, nextCursor, hasMore, resolvedLimit);
    }

    private static bool TryDecodeBase64Url(string token, out byte[]? bytes)
    {
        bytes = null;
        if (token.Contains('+', StringComparison.Ordinal) ||
            token.Contains('/', StringComparison.Ordinal) ||
            token.Contains('=', StringComparison.Ordinal))
        {
            return false;
        }

        string padded = token.Replace('-', '+').Replace('_', '/');
        switch (padded.Length % 4)
        {
            case 0:
                break;
            case 2:
                padded += "==";
                break;
            case 3:
                padded += "=";
                break;
            default:
                return false;
        }

        try
        {
            bytes = Convert.FromBase64String(padded);
            return bytes.Length > 0;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

/// <summary>
/// A single deterministic page of an already-scoped local event projection.
/// </summary>
/// <typeparam name="T">The projected event item type.</typeparam>
public sealed record EventPage<T>(
    IReadOnlyList<T> Items,
    string? NextCursor,
    bool HasMore,
    int Limit);
