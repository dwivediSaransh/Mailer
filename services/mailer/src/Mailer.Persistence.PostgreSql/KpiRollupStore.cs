using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Contracts;
using Mailer.Domain.Tenancy;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mailer.Persistence.PostgreSql;

/// <summary>
/// Validated tenant-scoped (and optionally app- and UTC-date-bounded) query for reading
/// persisted delivery events for recipient KPI rollups.
/// </summary>
public sealed record KpiRollupQuery
{
    private KpiRollupQuery(
        TenantId tenant,
        AppId? app,
        DateOnly? fromUtcDate,
        DateOnly? toUtcDate)
    {
        Tenant = tenant;
        App = app;
        FromUtcDate = fromUtcDate;
        ToUtcDate = toUtcDate;
    }

    public TenantId Tenant { get; }

    public AppId? App { get; }

    public DateOnly? FromUtcDate { get; }

    public DateOnly? ToUtcDate { get; }

    /// <summary>
    /// Creates and validates a KPI rollup event query.
    /// </summary>
    public static KpiRollupQuery Create(
        TenantId tenant,
        AppId? app = null,
        DateOnly? fromUtcDate = null,
        DateOnly? toUtcDate = null)
    {
        if (tenant == default)
        {
            throw new ArgumentException("A KPI rollup query requires a non-default tenant.", nameof(tenant));
        }

        if (app.HasValue && app.Value == default)
        {
            throw new ArgumentException("A KPI rollup query app filter must not be default.", nameof(app));
        }

        if (fromUtcDate.HasValue && toUtcDate.HasValue && fromUtcDate.Value > toUtcDate.Value)
        {
            throw new ArgumentException("FromUtcDate must not be greater than ToUtcDate.", nameof(fromUtcDate));
        }

        return new KpiRollupQuery(tenant, app, fromUtcDate, toUtcDate);
    }
}

/// <summary>
/// PostgreSQL-backed read path for recipient KPI rollups over <c>mailer_delivery_events</c>.
/// Reads both applied and quarantined rows within the caller's tenant (and optional app/UTC date
/// window) so downstream KPI rollup calculations preserve explicit unknown and partial coverage
/// whenever quarantined or incomplete facts are present.
/// </summary>
public sealed class KpiRollupStore
{
    private readonly MailerDbContext _context;

    /// <summary>
    /// Creates the store over the supplied persistence context. The context is not owned by the store.
    /// </summary>
    public KpiRollupStore(MailerDbContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
    }

    /// <summary>Counts applied remote reports Mailer observed during the selected stream's last 24 hours.</summary>
    public async Task<FeedbackObservationCounts> ReadFeedbackObservationsAsync(
        Scope scope,
        DateTimeOffset toExclusive,
        CancellationToken cancellationToken = default)
    {
        if (scope == default || toExclusive.Offset != TimeSpan.Zero)
            throw new ArgumentException("Feedback observations require an exact stream and a UTC window.");

        const string sql = """
            SELECT MAX(e.observed_at),
                   COUNT(*) FILTER (WHERE e.event_type = @remoteAccepted),
                   COUNT(*) FILTER (WHERE e.event_type = @delay),
                   COUNT(*) FILTER (WHERE e.event_type = @bounce),
                   COUNT(*) FILTER (WHERE e.event_type = @complaint)
            FROM mailer_messages m
            JOIN mailer_delivery_events e ON e.message_id = m.id AND e.tenant_id = m.tenant_id
            WHERE m.tenant_id = @tenantId AND m.app_id = @appId AND m.stream_id = @streamId
              AND e.observed_at >= @fromInclusive AND e.observed_at < @toExclusive
              AND NOT e.quarantined AND e.provenance_class = @remote
              AND e.event_type IN (@remoteAccepted, @delay, @bounce, @complaint)
            """;

        var fromInclusive = toExclusive.AddHours(-24);
        await _context.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var connection = (NpgsqlConnection)_context.Database.GetDbConnection();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("tenantId", scope.Tenant.Value);
        command.Parameters.AddWithValue("appId", scope.App.Value);
        command.Parameters.AddWithValue("streamId", scope.Stream.Value);
        command.Parameters.AddWithValue("fromInclusive", fromInclusive);
        command.Parameters.AddWithValue("toExclusive", toExclusive);
        command.Parameters.AddWithValue("remote", (int)DeliveryProvenanceClass.TransportRemote);
        command.Parameters.AddWithValue("remoteAccepted", (int)DeliveryEventType.RemoteAccepted);
        command.Parameters.AddWithValue("delay", (int)DeliveryEventType.Delay);
        command.Parameters.AddWithValue("bounce", (int)DeliveryEventType.Bounce);
        command.Parameters.AddWithValue("complaint", (int)DeliveryEventType.Complaint);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("Feedback observation query returned no aggregate row.");

        return new FeedbackObservationCounts(
            fromInclusive, toExclusive,
            reader.IsDBNull(0) ? null : reader.GetFieldValue<DateTimeOffset>(0).ToUniversalTime(),
            reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4));
    }

    public sealed record FeedbackObservationCounts(
        DateTimeOffset FromInclusive,
        DateTimeOffset ToExclusive,
        DateTimeOffset? LatestObservedAt,
        long RemoteAccepted,
        long Delays,
        long Bounces,
        long Complaints);

    /// <summary>
    /// Reads validated <see cref="DeliveryEvent"/> facts for the specified scope and optional UTC
    /// date range, ordered deterministically by <c>(occurred_at ASC, event_id COLLATE "C" ASC)</c>.
    /// </summary>
    public async Task<IReadOnlyList<DeliveryEvent>> ReadEventsAsync(
        KpiRollupQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        var sql = new StringBuilder("""
            SELECT
                e.event_id,
                e.schema_version,
                e.tenant_id,
                e.message_id,
                e.recipient_id,
                e.attempt_id,
                e.route_version_id,
                e.event_type,
                e.occurred_at,
                e.observed_at,
                e.provenance_class,
                e.source_namespace,
                e.source_event_id,
                e.quarantined,
                e.quarantine_reason,
                e.raw_event_ref
            FROM mailer_delivery_events e
            """);

        if (query.App.HasValue)
        {
            sql.Append("""

                JOIN mailer_messages m ON m.id = e.message_id AND m.tenant_id = e.tenant_id
                WHERE e.tenant_id = @tenantId
                  AND m.app_id = @appId
                """);
        }
        else
        {
            sql.Append("\nWHERE e.tenant_id = @tenantId");
        }

        if (query.FromUtcDate.HasValue)
        {
            sql.Append("\n  AND e.occurred_at >= @fromUtcInclusive");
        }

        if (query.ToUtcDate.HasValue)
        {
            sql.Append("\n  AND e.occurred_at < @toUtcExclusive");
        }

        sql.Append("\nORDER BY e.occurred_at ASC, e.event_id COLLATE \"C\" ASC");

        await _context.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        var connection = (NpgsqlConnection)_context.Database.GetDbConnection();
        await using var command = new NpgsqlCommand(sql.ToString(), connection);
        command.Parameters.AddWithValue("tenantId", query.Tenant.Value);

        if (query.App.HasValue)
        {
            command.Parameters.AddWithValue("appId", query.App.Value.Value);
        }

        if (query.FromUtcDate.HasValue)
        {
            var fromUtc = new DateTimeOffset(
                query.FromUtcDate.Value.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
            command.Parameters.AddWithValue("fromUtcInclusive", fromUtc);
        }

        if (query.ToUtcDate.HasValue)
        {
            var toUtcExclusive = new DateTimeOffset(
                query.ToUtcDate.Value.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
            command.Parameters.AddWithValue("toUtcExclusive", toUtcExclusive);
        }

        var events = new List<DeliveryEvent>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var row = new DeliveryEventRow
            {
                EventId = reader.GetString(0),
                SchemaVersion = reader.GetString(1),
                TenantId = reader.GetString(2),
                MessageId = reader.GetGuid(3),
                RecipientId = reader.GetGuid(4),
                AttemptId = reader.IsDBNull(5) ? null : reader.GetGuid(5),
                RouteVersionId = reader.GetString(6),
                Type = (DeliveryEventType)reader.GetInt32(7),
                OccurredAt = reader.GetFieldValue<DateTimeOffset>(8).ToUniversalTime(),
                ObservedAt = reader.GetFieldValue<DateTimeOffset>(9).ToUniversalTime(),
                ProvenanceClass = (DeliveryProvenanceClass)reader.GetInt32(10),
                SourceNamespace = reader.GetString(11),
                SourceEventId = reader.GetString(12),
                Quarantined = reader.GetBoolean(13),
                QuarantineReason = reader.IsDBNull(14) ? null : reader.GetString(14),
                RawEventRef = reader.IsDBNull(15) ? null : reader.GetString(15)
            };

            events.Add(row.ToDeliveryEvent());
        }

        return events;
    }
}
