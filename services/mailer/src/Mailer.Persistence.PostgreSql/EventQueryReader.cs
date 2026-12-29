using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Contracts;
using Mailer.Domain.Tenancy;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mailer.Persistence.PostgreSql;

/// <summary>
/// Opaque, URL-safe keyset cursor for paging <see cref="DeliveryEventQueryRow"/> results by
/// <c>(occurred_at, event_id)</c> ascending.
/// </summary>
public sealed record EventQueryCursor
{
    private const string TokenVersion = "v1";

    private EventQueryCursor(DateTimeOffset occurredAt, string eventId)
    {
        OccurredAt = occurredAt;
        EventId = eventId;
    }

    /// <summary>The UTC-normalized event occurrence timestamp at the page boundary.</summary>
    public DateTimeOffset OccurredAt { get; }

    /// <summary>The unique event identifier used to break tied timestamps.</summary>
    public string EventId { get; }

    /// <summary>
    /// Creates a validated cursor from an occurrence timestamp and event identifier.
    /// </summary>
    public static EventQueryCursor Create(DateTimeOffset occurredAt, string eventId)
    {
        if (occurredAt == default)
        {
            throw new ArgumentException("A cursor requires a non-default timestamp.", nameof(occurredAt));
        }

        if (string.IsNullOrWhiteSpace(eventId) || !string.Equals(eventId, eventId.Trim(), StringComparison.Ordinal))
        {
            throw new ArgumentException("A cursor requires a trimmed, non-empty event identifier.", nameof(eventId));
        }

        return new EventQueryCursor(occurredAt.ToUniversalTime(), eventId);
    }

    /// <summary>
    /// Encodes the cursor as an opaque URL-safe token.
    /// </summary>
    public string Encode()
    {
        string payload = string.Create(
            CultureInfo.InvariantCulture,
            $"{TokenVersion}|{OccurredAt.UtcTicks}|{EventId}");

        return Convert.ToBase64String(Encoding.UTF8.GetBytes(payload))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    /// <summary>
    /// Parses an opaque cursor token, throwing <see cref="ArgumentException"/> when malformed.
    /// </summary>
    public static EventQueryCursor Parse(string token)
    {
        if (!TryParse(token, out var cursor) || cursor is null)
        {
            throw new ArgumentException("The event query cursor is malformed.", nameof(token));
        }

        return cursor;
    }

    /// <summary>
    /// Attempts to parse an opaque URL-safe cursor token.
    /// </summary>
    public static bool TryParse(string? token, out EventQueryCursor? cursor)
    {
        cursor = null;
        if (string.IsNullOrWhiteSpace(token) || !TryDecodeBase64Url(token, out var bytes) || bytes is null)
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

        if (!string.Equals(payload[..firstSep], TokenVersion, StringComparison.Ordinal))
        {
            return false;
        }

        int secondSep = payload.IndexOf('|', firstSep + 1);
        if (secondSep <= firstSep + 1 || secondSep >= payload.Length - 1)
        {
            return false;
        }

        if (!long.TryParse(payload[(firstSep + 1)..secondSep], NumberStyles.None, CultureInfo.InvariantCulture, out long utcTicks)
            || utcTicks <= DateTimeOffset.MinValue.UtcTicks
            || utcTicks > DateTimeOffset.MaxValue.UtcTicks)
        {
            return false;
        }

        string eventId = payload[(secondSep + 1)..];
        if (string.IsNullOrWhiteSpace(eventId) || !string.Equals(eventId, eventId.Trim(), StringComparison.Ordinal))
        {
            return false;
        }

        cursor = new EventQueryCursor(new DateTimeOffset(utcTicks, TimeSpan.Zero), eventId);
        return true;
    }

    private static bool TryDecodeBase64Url(string token, out byte[]? bytes)
    {
        bytes = null;
        if (token.Contains('+') || token.Contains('/') || token.Contains('='))
        {
            return false;
        }

        int mod = token.Length % 4;
        if (mod == 1)
        {
            return false;
        }

        string padded = token.Replace('-', '+').Replace('_', '/');
        if (mod == 2)
        {
            padded += "==";
        }
        else if (mod == 3)
        {
            padded += "=";
        }

        try
        {
            bytes = Convert.FromBase64String(padded);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

/// <summary>
/// Validated tenant/app-scoped delivery event query.
/// </summary>
public sealed record EventQuery
{
    private EventQuery(
        TenantId tenant,
        AppId app,
        Guid? messageId,
        Guid? recipientId,
        EventQueryCursor? cursor,
        int limit)
    {
        Tenant = tenant;
        App = app;
        MessageId = messageId;
        RecipientId = recipientId;
        Cursor = cursor;
        Limit = limit;
    }

    public TenantId Tenant { get; }

    public AppId App { get; }

    public Guid? MessageId { get; }

    public Guid? RecipientId { get; }

    public EventQueryCursor? Cursor { get; }

    public int Limit { get; }

    /// <summary>
    /// Creates and validates a scoped event query.
    /// </summary>
    public static EventQuery Create(
        TenantId tenant,
        AppId app,
        Guid? messageId = null,
        Guid? recipientId = null,
        string? cursorToken = null,
        int? limit = null)
    {
        if (tenant == default)
        {
            throw new ArgumentException("An event query requires a non-default tenant.", nameof(tenant));
        }

        if (app == default)
        {
            throw new ArgumentException("An event query requires a non-default application.", nameof(app));
        }

        if (messageId == Guid.Empty)
        {
            throw new ArgumentException("Message filter must not be an empty GUID.", nameof(messageId));
        }

        if (recipientId == Guid.Empty)
        {
            throw new ArgumentException("Recipient filter must not be an empty GUID.", nameof(recipientId));
        }

        int resolvedLimit = limit ?? EventQueryReader.DefaultPageSize;
        if (resolvedLimit < 1 || resolvedLimit > EventQueryReader.MaxPageSize)
        {
            throw new ArgumentOutOfRangeException(
                nameof(limit),
                resolvedLimit,
                $"Page limit must be between 1 and {EventQueryReader.MaxPageSize}.");
        }

        EventQueryCursor? parsedCursor = cursorToken is null
            ? null
            : EventQueryCursor.Parse(cursorToken);

        return new EventQuery(tenant, app, messageId, recipientId, parsedCursor, resolvedLimit);
    }
}

/// <summary>
/// Masked, tenant-scoped delivery event projection. Carries internal identifiers, normalized
/// event state, provenance and timestamps only; recipient addresses, source provenance ids, raw
/// event references, route versions and quarantine diagnostics are never selected or returned.
/// </summary>
public sealed record DeliveryEventQueryRow(
    string EventId,
    Guid MessageId,
    Guid RecipientId,
    Guid? AttemptId,
    DeliveryEventType Type,
    DateTimeOffset OccurredAt,
    DateTimeOffset ObservedAt,
    DeliveryProvenanceClass ProvenanceClass,
    string StreamId);

/// <summary>
/// Bounded page of scoped delivery events with an opaque continuation cursor when more rows exist.
/// </summary>
public sealed record EventQueryPage(
    IReadOnlyList<DeliveryEventQueryRow> Items,
    string? NextCursor,
    bool HasMore,
    int Limit);

/// <summary>
/// Scoped PostgreSQL reader for applied (non-quarantined) delivery events. Enforces tenant and
/// application isolation via bound parameters, orders deterministically by
/// <c>(occurred_at ASC, event_id COLLATE "C" ASC)</c>, and paginates with bounded keyset cursors.
/// </summary>
public sealed class EventQueryReader
{
    /// <summary>Default page size when no limit is specified.</summary>
    public const int DefaultPageSize = 50;

    /// <summary>Maximum allowed page size for a single query.</summary>
    public const int MaxPageSize = 200;

    private const string BaseSelectSql = """
        SELECT
            e.event_id,
            e.message_id,
            e.recipient_id,
            e.attempt_id,
            e.event_type,
            e.occurred_at,
            e.observed_at,
            e.provenance_class,
            m.stream_id
        FROM mailer_delivery_events e
        JOIN mailer_messages m ON m.id = e.message_id
        WHERE e.tenant_id = @tenantId
          AND m.tenant_id = @tenantId
          AND m.app_id = @appId
          AND e.quarantined = false
        """;

    private readonly MailerDbContext _context;

    /// <summary>
    /// Creates the reader over the supplied persistence context. The context is not owned by the reader.
    /// </summary>
    public EventQueryReader(MailerDbContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
    }

    /// <summary>
    /// Reads one bounded, deterministically ordered page of applied delivery events within the
    /// caller's tenant and application scope.
    /// </summary>
    public async Task<EventQueryPage> ReadAsync(
        EventQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        var sql = new StringBuilder(BaseSelectSql);
        if (query.MessageId.HasValue)
        {
            sql.Append("\n  AND e.message_id = @messageId");
        }

        if (query.RecipientId.HasValue)
        {
            sql.Append("\n  AND e.recipient_id = @recipientId");
        }

        if (query.Cursor is not null)
        {
            sql.Append("""

                  AND (
                      e.occurred_at > @cursorOccurredAt
                      OR (e.occurred_at = @cursorOccurredAt AND e.event_id COLLATE "C" > @cursorEventId)
                  )
                """);
        }

        sql.Append("""

            ORDER BY e.occurred_at ASC, e.event_id COLLATE "C" ASC
            LIMIT @limitPlusOne
            """);

        await _context.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        var connection = (NpgsqlConnection)_context.Database.GetDbConnection();
        await using var command = new NpgsqlCommand(sql.ToString(), connection);
        command.Parameters.AddWithValue("tenantId", query.Tenant.Value);
        command.Parameters.AddWithValue("appId", query.App.Value);
        command.Parameters.AddWithValue("limitPlusOne", query.Limit + 1);

        if (query.MessageId.HasValue)
        {
            command.Parameters.AddWithValue("messageId", query.MessageId.Value);
        }

        if (query.RecipientId.HasValue)
        {
            command.Parameters.AddWithValue("recipientId", query.RecipientId.Value);
        }

        if (query.Cursor is not null)
        {
            command.Parameters.AddWithValue("cursorOccurredAt", query.Cursor.OccurredAt.ToUniversalTime());
            command.Parameters.AddWithValue("cursorEventId", query.Cursor.EventId);
        }

        var rows = new List<DeliveryEventQueryRow>(query.Limit + 1);
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(new DeliveryEventQueryRow(
                    reader.GetString(0),
                    reader.GetGuid(1),
                    reader.GetGuid(2),
                    reader.IsDBNull(3) ? null : reader.GetGuid(3),
                    (DeliveryEventType)reader.GetInt32(4),
                    reader.GetFieldValue<DateTimeOffset>(5).ToUniversalTime(),
                    reader.GetFieldValue<DateTimeOffset>(6).ToUniversalTime(),
                    (DeliveryProvenanceClass)reader.GetInt32(7),
                    reader.GetString(8)));
            }
        }

        bool hasMore = rows.Count > query.Limit;
        if (hasMore)
        {
            rows.RemoveAt(query.Limit);
        }

        string? nextCursor = hasMore && rows.Count > 0
            ? EventQueryCursor.Create(rows[^1].OccurredAt, rows[^1].EventId).Encode()
            : null;

        return new EventQueryPage(rows, nextCursor, hasMore, query.Limit);
    }
}
