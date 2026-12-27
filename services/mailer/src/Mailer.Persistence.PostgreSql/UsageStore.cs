using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Domain.Tenancy;
using Mailer.Domain.Usage;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Mailer.Persistence.PostgreSql;

/// <summary>
/// Outcome of recording a <see cref="UsageFact"/> in the recipient usage ledger.
/// </summary>
public enum UsageRecordDecision
{
    Recorded,
    Duplicate,
    Conflict
}

/// <summary>
/// Typed result of a <see cref="UsageStore.RecordAsync"/> call.
/// </summary>
public sealed record UsageRecordResult(
    UsageRecordDecision Decision,
    Guid FactId,
    UsageCategory StoredCategory,
    string StoredPayloadDigest)
{
    public bool IsRecorded => Decision == UsageRecordDecision.Recorded;

    public bool IsDuplicate => Decision == UsageRecordDecision.Duplicate;

    public bool IsConflict => Decision == UsageRecordDecision.Conflict;
}

/// <summary>
/// PostgreSQL-backed recipient usage ledger over <c>mailer_usage_facts</c>.
/// Enforces single metering per <c>(scope, source_namespace, source_event_id, recipient_key)</c>,
/// idempotent replay for identical facts, typed conflict detection when category or payload
/// digest differs, and separated accepted/rejected/suppressed event and distinct-recipient counts.
/// </summary>
public sealed class UsageStore
{
    private readonly MailerDbContext _context;

    public UsageStore(MailerDbContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
    }

    /// <summary>
    /// Appends one <see cref="UsageFact"/> atomically. An identical replay returns
    /// <see cref="UsageRecordDecision.Duplicate"/>; a replay for the same identity with a
    /// different category or payload digest returns <see cref="UsageRecordDecision.Conflict"/>
    /// without overwriting or metering a second time.
    /// </summary>
    public async Task<UsageRecordResult> RecordAsync(
        UsageFact fact,
        DateTimeOffset recordedAt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fact);

        if (recordedAt == default)
        {
            throw new ArgumentException("Recording a usage fact requires a non-default recordedAt timestamp.", nameof(recordedAt));
        }

        // Re-validate invariants in case a malformed instance was deserialized or constructed.
        var validated = UsageFact.Create(
            fact.Id,
            fact.Scope,
            fact.SourceNamespace,
            fact.SourceEventId,
            fact.RecipientKey,
            fact.Category,
            fact.PayloadDigest,
            fact.OccurredAt);

        var database = (NpgsqlConnection)_context.Database.GetDbConnection();
        if (database.State != ConnectionState.Open)
        {
            await database.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var transaction = await database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var scopeTransaction = (NpgsqlTransaction)transaction;
        var finished = false;

        try
        {
            var insertedId = await TryInsertAsync(validated, recordedAt, database, scopeTransaction, cancellationToken)
                .ConfigureAwait(false);

            if (insertedId is Guid id)
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                finished = true;
                return new UsageRecordResult(
                    UsageRecordDecision.Recorded,
                    id,
                    validated.Category,
                    validated.PayloadDigest);
            }

            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            finished = true;

            var existing = await ReadExistingAsync(validated, database, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException(
                    "The usage fact identity conflicted but no committed row is visible after rollback.");

            var matches = existing.Category == validated.Category
                && string.Equals(existing.PayloadDigest, validated.PayloadDigest, StringComparison.Ordinal);

            return new UsageRecordResult(
                matches ? UsageRecordDecision.Duplicate : UsageRecordDecision.Conflict,
                existing.Id,
                existing.Category,
                existing.PayloadDigest);
        }
        finally
        {
            if (!finished)
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Computes bounded event counts and distinct recipient counts for one tenancy scope,
    /// keeping accepted, rejected, and suppressed totals separate.
    /// </summary>
    public async Task<UsageSummary> GetSummaryAsync(
        Scope scope,
        DateTimeOffset? fromInclusive = null,
        DateTimeOffset? toExclusive = null,
        CancellationToken cancellationToken = default)
    {
        if (scope == default)
        {
            throw new ArgumentException("A usage summary requires a non-default tenancy scope.", nameof(scope));
        }

        Scope.Create(scope.Tenant, scope.App, scope.Stream);

        if (fromInclusive.HasValue && toExclusive.HasValue && fromInclusive.Value > toExclusive.Value)
        {
            throw new ArgumentException("fromInclusive must not be greater than toExclusive.", nameof(fromInclusive));
        }

        var database = (NpgsqlConnection)_context.Database.GetDbConnection();
        if (database.State != ConnectionState.Open)
        {
            await database.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var command = new NpgsqlCommand(
            """
            SELECT
                COUNT(*) FILTER (WHERE category = 'accepted')::bigint,
                COUNT(*) FILTER (WHERE category = 'rejected')::bigint,
                COUNT(*) FILTER (WHERE category = 'suppressed')::bigint,
                COUNT(*)::bigint,
                COUNT(DISTINCT recipient_key) FILTER (WHERE category = 'accepted')::bigint,
                COUNT(DISTINCT recipient_key) FILTER (WHERE category = 'rejected')::bigint,
                COUNT(DISTINCT recipient_key) FILTER (WHERE category = 'suppressed')::bigint,
                COUNT(DISTINCT recipient_key)::bigint
            FROM mailer_usage_facts
            WHERE tenant_id = @tenant_id
              AND app_id = @app_id
              AND stream_id = @stream_id
              AND (@from_inclusive IS NULL OR occurred_at >= @from_inclusive)
              AND (@to_exclusive IS NULL OR occurred_at < @to_exclusive)
            """,
            database);

        command.Parameters.Add("@tenant_id", NpgsqlDbType.Text).Value = scope.Tenant.Value;
        command.Parameters.Add("@app_id", NpgsqlDbType.Text).Value = scope.App.Value;
        command.Parameters.Add("@stream_id", NpgsqlDbType.Text).Value = scope.Stream.Value;
        command.Parameters.Add("@from_inclusive", NpgsqlDbType.TimestampTz).Value =
            fromInclusive.HasValue ? fromInclusive.Value : DBNull.Value;
        command.Parameters.Add("@to_exclusive", NpgsqlDbType.TimestampTz).Value =
            toExclusive.HasValue ? toExclusive.Value : DBNull.Value;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return new UsageSummary(scope, 0, 0, 0, 0, 0, 0, 0, 0);
        }

        return new UsageSummary(
            scope,
            reader.GetInt64(0),
            reader.GetInt64(1),
            reader.GetInt64(2),
            reader.GetInt64(3),
            reader.GetInt64(4),
            reader.GetInt64(5),
            reader.GetInt64(6),
            reader.GetInt64(7));
    }

    private static async Task<Guid?> TryInsertAsync(
        UsageFact fact,
        DateTimeOffset recordedAt,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO mailer_usage_facts
                (id, tenant_id, app_id, stream_id, source_namespace, source_event_id,
                 recipient_key, category, payload_digest, occurred_at, recorded_at)
            VALUES
                (@id, @tenant_id, @app_id, @stream_id, @source_namespace, @source_event_id,
                 @recipient_key, @category, @payload_digest, @occurred_at, @recorded_at)
            ON CONFLICT (tenant_id, app_id, stream_id, source_namespace, source_event_id, recipient_key)
            DO NOTHING
            RETURNING id
            """,
            connection,
            transaction);

        command.Parameters.Add("@id", NpgsqlDbType.Uuid).Value = fact.Id;
        command.Parameters.Add("@tenant_id", NpgsqlDbType.Text).Value = fact.Scope.Tenant.Value;
        command.Parameters.Add("@app_id", NpgsqlDbType.Text).Value = fact.Scope.App.Value;
        command.Parameters.Add("@stream_id", NpgsqlDbType.Text).Value = fact.Scope.Stream.Value;
        command.Parameters.Add("@source_namespace", NpgsqlDbType.Text).Value = fact.SourceNamespace;
        command.Parameters.Add("@source_event_id", NpgsqlDbType.Text).Value = fact.SourceEventId;
        command.Parameters.Add("@recipient_key", NpgsqlDbType.Text).Value = fact.RecipientKey;
        command.Parameters.Add("@category", NpgsqlDbType.Text).Value = ToDatabaseCategory(fact.Category);
        command.Parameters.Add("@payload_digest", NpgsqlDbType.Text).Value = fact.PayloadDigest;
        command.Parameters.Add("@occurred_at", NpgsqlDbType.TimestampTz).Value = fact.OccurredAt;
        command.Parameters.Add("@recorded_at", NpgsqlDbType.TimestampTz).Value = recordedAt;

        var scalar = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return scalar is Guid id ? id : null;
    }

    private static async Task<(Guid Id, UsageCategory Category, string PayloadDigest)?> ReadExistingAsync(
        UsageFact fact,
        NpgsqlConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT id, category, payload_digest
            FROM mailer_usage_facts
            WHERE tenant_id = @tenant_id
              AND app_id = @app_id
              AND stream_id = @stream_id
              AND source_namespace = @source_namespace
              AND source_event_id = @source_event_id
              AND recipient_key = @recipient_key
            """,
            connection);

        command.Parameters.Add("@tenant_id", NpgsqlDbType.Text).Value = fact.Scope.Tenant.Value;
        command.Parameters.Add("@app_id", NpgsqlDbType.Text).Value = fact.Scope.App.Value;
        command.Parameters.Add("@stream_id", NpgsqlDbType.Text).Value = fact.Scope.Stream.Value;
        command.Parameters.Add("@source_namespace", NpgsqlDbType.Text).Value = fact.SourceNamespace;
        command.Parameters.Add("@source_event_id", NpgsqlDbType.Text).Value = fact.SourceEventId;
        command.Parameters.Add("@recipient_key", NpgsqlDbType.Text).Value = fact.RecipientKey;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var id = reader.GetGuid(0);
        var category = FromDatabaseCategory(reader.GetString(1));
        var payloadDigest = reader.GetString(2);
        return (id, category, payloadDigest);
    }

    private static string ToDatabaseCategory(UsageCategory category) => category switch
    {
        UsageCategory.Accepted => "accepted",
        UsageCategory.Rejected => "rejected",
        UsageCategory.Suppressed => "suppressed",
        _ => throw new ArgumentOutOfRangeException(nameof(category), category, "Unknown usage category.")
    };

    private static UsageCategory FromDatabaseCategory(string value) => value switch
    {
        "accepted" => UsageCategory.Accepted,
        "rejected" => UsageCategory.Rejected,
        "suppressed" => UsageCategory.Suppressed,
        _ => throw new InvalidOperationException($"Unexpected usage category '{value}' in database.")
    };
}
