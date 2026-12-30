using System;
using System.Linq;
using System.Collections.Generic;
using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Domain.Suppression;
using Mailer.Domain.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;

namespace Mailer.Persistence.PostgreSql;

/// <summary>
/// Durable core suppression ledger over the versioned <c>mailer_suppressions</c> table.
/// A record is written exactly once per verified source event: the partial unique index on
/// (source_namespace, source_event_id) makes a replayed feedback event a no-op, so the ledger
/// cannot be inflated by retries. A lookup for a recipient considers global, tenant, app and
/// stream rows, so a narrow block never leaks into another app, stream or tenant while a broader
/// block still covers the scopes inside it. Only confirmed reasons are insertable; the domain
/// type has no transient member and this store rejects anything that does not round-trip through
/// <see cref="SuppressionRecord"/>. Runs against the local Postgres test instance; no live mail.
/// </summary>
public enum SuppressionWriteStatus
{
    Recorded,
    Duplicate,
    Rejected
}

/// <summary>Result of one suppression write. <see cref="Id"/> is the durable row only when recorded.</summary>
public sealed record SuppressionWriteResult(SuppressionWriteStatus Status, Guid Id, string? Reason);

/// <summary>Read-back evidence for a recipient at a scope: whether any row blocks it and which.</summary>
public sealed record SuppressionDecision(bool IsSuppressed, IReadOnlyList<SuppressionRecord> Matches);

/// <summary>Persisted audit entry for an authorized non-complaint, non-global suppression deletion.</summary>
public sealed record SuppressionDeletionAuditEntry(
    Guid Id,
    Guid SuppressionId,
    SuppressionScopeKind ScopeKind,
    string TenantId,
    string? AppId,
    string? StreamId,
    Scope CallerScope,
    string RecipientHash,
    SuppressionReason Reason,
    string ActorId,
    string DeletionReason,
    DateTimeOffset DeletedAt);

/// <summary>
/// Atomic suppression ledger: idempotent insertion of confirmed blocks and scoped lookups.
/// The unique source index arbitrates duplicates and the scope columns plus the lookup predicate
/// implement the scope chain. No network or provider call is made; a lookup is a single indexed
/// SELECT and a write a single idempotent INSERT.
/// </summary>
public sealed class SuppressionStore
{
    public const int DefaultQueryLimit = 500;
    public const int MaxQueryLimit = 1000;

    private readonly MailerDbContext _context;

    public SuppressionStore(MailerDbContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
    }

    /// <summary>
    /// Persists one confirmed suppression. A repeat of the same source event returns
    /// <see cref="SuppressionWriteStatus.Duplicate"/> and writes no new row; a programmatic block
    /// with no source event always inserts. Invalid input is rejected before any write and returns
    /// <see cref="SuppressionWriteStatus.Rejected"/> with the reason, so a caller can map it to a
    /// 4xx without touching the database.
    /// </summary>
    public async Task<SuppressionWriteResult> RecordAsync(
        SuppressionRecord record,
        CancellationToken cancellationToken = default)
    {
        if (record is null)
        {
            return new SuppressionWriteResult(SuppressionWriteStatus.Rejected, Guid.Empty, "record is required");
        }

        try
        {
            Validate(record);
        }
        catch (ArgumentException exception)
        {
            return new SuppressionWriteResult(SuppressionWriteStatus.Rejected, Guid.Empty, exception.Message);
        }

        var database = await GetOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var currentTransaction = _context.Database.CurrentTransaction?.GetDbTransaction() as NpgsqlTransaction;

        await using var command = new NpgsqlCommand(
            """
            INSERT INTO mailer_suppressions
                (id, scope_kind, tenant_id, app_id, stream_id, recipient, reason,
                 source_namespace, source_event_id, created_at)
            VALUES (@id, @scope_kind, @tenant_id, @app_id, @stream_id, @recipient, @reason,
                    @source_namespace, @source_event_id, @created_at)
            ON CONFLICT (source_namespace, source_event_id) WHERE source_event_id IS NOT NULL DO NOTHING
            RETURNING id
            """,
            database,
            currentTransaction);

        command.Parameters.Add("@id", NpgsqlDbType.Uuid).Value = record.Id;
        command.Parameters.Add("@scope_kind", NpgsqlDbType.Text).Value = record.ScopeKind.ToString().ToLowerInvariant();
        command.Parameters.Add("@tenant_id", NpgsqlDbType.Text).Value = Text(record.TenantId);
        command.Parameters.Add("@app_id", NpgsqlDbType.Text).Value = Text(record.AppId);
        command.Parameters.Add("@stream_id", NpgsqlDbType.Text).Value = Text(record.StreamId);
        command.Parameters.Add("@recipient", NpgsqlDbType.Text).Value = record.Recipient;
        command.Parameters.Add("@reason", NpgsqlDbType.Text).Value = ReasonText(record.Reason);
        command.Parameters.Add("@source_namespace", NpgsqlDbType.Text).Value = Text(record.SourceNamespace);
        command.Parameters.Add("@source_event_id", NpgsqlDbType.Text).Value = Text(record.SourceEventId);
        command.Parameters.Add("@created_at", NpgsqlDbType.TimestampTz).Value = record.CreatedAt;

        var inserted = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return inserted is Guid value
            ? new SuppressionWriteResult(SuppressionWriteStatus.Recorded, value, null)
            : new SuppressionWriteResult(SuppressionWriteStatus.Duplicate, Guid.Empty, null);
    }

    /// <summary>
    /// Reports whether a recipient is suppressed at the exact scope, returning every matching row
    /// ordered by creation time. A global block matches any scope; tenant, app and stream blocks
    /// require their components to match. An empty recipient is rejected before any query.
    /// </summary>
    /// <exception cref="ArgumentException">The recipient is empty, padded or over the domain limit.</exception>
    public async Task<SuppressionDecision> IsSuppressedAsync(
        Scope scope,
        string recipient,
        CancellationToken cancellationToken = default)
    {
        if (scope == default)
        {
            throw new ArgumentException("A suppression lookup requires a non-default tenancy grant.", nameof(scope));
        }

        var normalized = NormalizeRecipient(recipient);

        var database = await GetOpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        await using var command = new NpgsqlCommand(
            """
            SELECT id, scope_kind, tenant_id, app_id, stream_id, recipient, reason,
                   source_namespace, source_event_id, created_at
            FROM mailer_suppressions
            WHERE recipient = @recipient
              AND (scope_kind = 'global'
                OR (scope_kind = 'tenant' AND tenant_id = @tenant_id)
                OR (scope_kind = 'app' AND tenant_id = @tenant_id AND app_id = @app_id)
                OR (scope_kind = 'stream' AND tenant_id = @tenant_id AND app_id = @app_id AND stream_id = @stream_id))
            ORDER BY created_at, id
            """,
            database);

        command.Parameters.Add("@recipient", NpgsqlDbType.Text).Value = normalized;
        AddScopeParameters(command, scope);

        var matches = await ReadRecordsAsync(command, cancellationToken).ConfigureAwait(false);
        return new SuppressionDecision(matches.Count > 0, matches);
    }

    /// <summary>
    /// Lists suppression records visible to <paramref name="scope"/> (tenant, app, and stream
    /// rows; global enforcement rows are excluded from tenant-scoped inventory), ordered
    /// deterministically by creation time and id, bounded by <paramref name="limit"/>.
    /// </summary>
    public Task<IReadOnlyList<SuppressionRecord>> ListAsync(
        Scope scope,
        int limit = DefaultQueryLimit,
        CancellationToken cancellationToken = default) =>
        ListPageAsync(scope, null, null, limit, cancellationToken);

    public async Task<IReadOnlyList<SuppressionRecord>> ListPageAsync(
        Scope scope,
        SuppressionReason? reason,
        (DateTimeOffset CreatedAt, Guid Id)? after,
        int limit,
        CancellationToken cancellationToken = default)
    {
        if (scope == default)
        {
            throw new ArgumentException("A suppression list query requires a non-default tenancy grant.", nameof(scope));
        }

        if (limit < 1 || limit > MaxQueryLimit)
        {
            throw new ArgumentOutOfRangeException(
                nameof(limit),
                limit,
                $"Query limit must be between 1 and {MaxQueryLimit}.");
        }

        var database = await GetOpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        await using var command = new NpgsqlCommand(
            """
            SELECT id, scope_kind, tenant_id, app_id, stream_id, recipient, reason,
                   source_namespace, source_event_id, created_at
            FROM mailer_suppressions
            WHERE ((scope_kind = 'tenant' AND tenant_id = @tenant_id)
               OR (scope_kind = 'app' AND tenant_id = @tenant_id AND app_id = @app_id)
               OR (scope_kind = 'stream' AND tenant_id = @tenant_id AND app_id = @app_id AND stream_id = @stream_id))
              AND (@reason IS NULL OR reason = @reason)
              AND (@after_time IS NULL OR (created_at, id) > (@after_time, @after_id))
            ORDER BY created_at, id
            LIMIT @limit
            """,
            database);

        AddScopeParameters(command, scope);
        command.Parameters.Add("@reason", NpgsqlDbType.Text).Value = reason is { } value ? ReasonText(value) : DBNull.Value;
        command.Parameters.Add("@after_time", NpgsqlDbType.TimestampTz).Value =
            after is { } position ? position.CreatedAt.ToUniversalTime() : DBNull.Value;
        command.Parameters.Add("@after_id", NpgsqlDbType.Uuid).Value = after is { } marker ? marker.Id : DBNull.Value;
        command.Parameters.Add("@limit", NpgsqlDbType.Integer).Value = limit;

        return await ReadRecordsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Finds a single suppression record by <paramref name="id"/> only if it is visible to
    /// <paramref name="scope"/>. Out-of-scope records return <c>null</c>.
    /// </summary>
    public async Task<SuppressionRecord?> FindByIdAsync(
        Guid id,
        Scope scope,
        CancellationToken cancellationToken = default)
    {
        if (scope == default)
        {
            throw new ArgumentException("A suppression lookup requires a non-default tenancy grant.", nameof(scope));
        }

        if (id == Guid.Empty)
        {
            return null;
        }

        var database = await GetOpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        await using var command = new NpgsqlCommand(
            """
            SELECT id, scope_kind, tenant_id, app_id, stream_id, recipient, reason,
                   source_namespace, source_event_id, created_at
            FROM mailer_suppressions
            WHERE id = @id
              AND ((scope_kind = 'tenant' AND tenant_id = @tenant_id)
                OR (scope_kind = 'app' AND tenant_id = @tenant_id AND app_id = @app_id)
                OR (scope_kind = 'stream' AND tenant_id = @tenant_id AND app_id = @app_id AND stream_id = @stream_id))
            LIMIT 1
            """,
            database);

        command.Parameters.Add("@id", NpgsqlDbType.Uuid).Value = id;
        AddScopeParameters(command, scope);

        var matches = await ReadRecordsAsync(command, cancellationToken).ConfigureAwait(false);
        return matches.Count > 0 ? matches[0] : null;
    }

    /// <summary>
    /// Persists a batch of suppression records atomically while enforcing scope + recipient hash
    /// deduplication via <c>mailer_suppression_import_dedupe</c> and source-event idempotency.
    /// Returns the number of newly inserted suppression rows.
    /// </summary>
    public async Task<int> AddImportRangeAsync(
        IReadOnlyList<SuppressionRecord> records,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (records.Count == 0)
        {
            return 0;
        }

        foreach (var record in records)
        {
            if (record is null)
            {
                throw new ArgumentException("Import records cannot contain null entries.", nameof(records));
            }

            Validate(record);
        }

        var database = await GetOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var insertedCount = 0;
        foreach (var record in records)
        {
            var normalizedRecipient = record.Recipient.Trim().ToLowerInvariant();
            var recipientHash = ComputeSha256Hex(normalizedRecipient);
            var dedupeHash = ComputeImportDedupeHash(
                record.ScopeKind,
                record.TenantId,
                record.AppId,
                record.StreamId,
                normalizedRecipient);

            await using var command = new NpgsqlCommand(
                """
                WITH ins_suppression AS (
                    INSERT INTO mailer_suppressions
                        (id, scope_kind, tenant_id, app_id, stream_id, recipient, reason,
                         source_namespace, source_event_id, created_at)
                    SELECT @id, @scope_kind, @tenant_id, @app_id, @stream_id, @recipient, @reason,
                           @source_namespace, @source_event_id, @created_at
                    WHERE NOT EXISTS (
                        SELECT 1 FROM mailer_suppression_import_dedupe WHERE dedupe_hash = @dedupe_hash
                    )
                    ON CONFLICT (source_namespace, source_event_id) WHERE source_event_id IS NOT NULL DO NOTHING
                    RETURNING id
                )
                INSERT INTO mailer_suppression_import_dedupe
                    (id, suppression_id, scope_kind, tenant_id, app_id, stream_id,
                     recipient_hash, dedupe_hash, source_namespace, source_event_id, created_at)
                SELECT @dedupe_id, ins_suppression.id, @scope_kind, @tenant_id, @app_id, @stream_id,
                       @recipient_hash, @dedupe_hash, @source_namespace, @source_event_id, @created_at
                FROM ins_suppression
                ON CONFLICT (dedupe_hash) DO NOTHING
                RETURNING suppression_id
                """,
                database,
                transaction);

            command.Parameters.Add("@id", NpgsqlDbType.Uuid).Value = record.Id;
            command.Parameters.Add("@dedupe_id", NpgsqlDbType.Uuid).Value = Guid.NewGuid();
            command.Parameters.Add("@scope_kind", NpgsqlDbType.Text).Value = record.ScopeKind.ToString().ToLowerInvariant();
            command.Parameters.Add("@tenant_id", NpgsqlDbType.Text).Value = Text(record.TenantId);
            command.Parameters.Add("@app_id", NpgsqlDbType.Text).Value = Text(record.AppId);
            command.Parameters.Add("@stream_id", NpgsqlDbType.Text).Value = Text(record.StreamId);
            command.Parameters.Add("@recipient", NpgsqlDbType.Text).Value = record.Recipient;
            command.Parameters.Add("@reason", NpgsqlDbType.Text).Value = ReasonText(record.Reason);
            command.Parameters.Add("@source_namespace", NpgsqlDbType.Text).Value = Text(record.SourceNamespace);
            command.Parameters.Add("@source_event_id", NpgsqlDbType.Text).Value = Text(record.SourceEventId);
            command.Parameters.Add("@created_at", NpgsqlDbType.TimestampTz).Value = record.CreatedAt;
            command.Parameters.Add("@recipient_hash", NpgsqlDbType.Text).Value = recipientHash;
            command.Parameters.Add("@dedupe_hash", NpgsqlDbType.Text).Value = dedupeHash;

            var inserted = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (inserted is Guid)
            {
                insertedCount++;
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return insertedCount;
    }

    /// <summary>
    /// Atomically deletes a non-complaint, non-global suppression visible to <paramref name="scope"/>
    /// and writes its immutable audit entry in <c>mailer_suppression_deletion_audits</c>.
    /// Confirmed complaints and global rows are never deleted.
    /// </summary>
    public async Task<bool> DeleteAsync(
        Guid id,
        Scope scope,
        string actorId,
        string deletionReason,
        DateTimeOffset deletedAt,
        CancellationToken cancellationToken = default)
    {
        if (scope == default)
        {
            throw new ArgumentException("A suppression deletion requires a non-default tenancy grant.", nameof(scope));
        }

        var trimmedActor = actorId?.Trim() ?? string.Empty;
        if (trimmedActor.Length is 0 or > 200)
        {
            throw new ArgumentException("ActorId must be between 1 and 200 characters.", nameof(actorId));
        }

        var trimmedReason = deletionReason?.Trim() ?? string.Empty;
        if (trimmedReason.Length is < 5 or > 500)
        {
            throw new ArgumentException("DeletionReason must be between 5 and 500 characters.", nameof(deletionReason));
        }

        if (id == Guid.Empty)
        {
            return false;
        }

        var database = await GetOpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        await using var command = new NpgsqlCommand(
            """
            WITH deleted AS (
                DELETE FROM mailer_suppressions
                WHERE id = @id
                  AND scope_kind <> 'global'
                  AND reason <> 'complaint'
                  AND (
                      (scope_kind = 'tenant' AND tenant_id = @tenant_id)
                      OR (scope_kind = 'app' AND tenant_id = @tenant_id AND app_id = @app_id)
                      OR (scope_kind = 'stream' AND tenant_id = @tenant_id AND app_id = @app_id AND stream_id = @stream_id)
                  )
                RETURNING id, scope_kind, tenant_id, app_id, stream_id, recipient, reason
            )
            INSERT INTO mailer_suppression_deletion_audits
                (id, suppression_id, scope_kind, tenant_id, app_id, stream_id,
                 caller_tenant_id, caller_app_id, caller_stream_id,
                 recipient_hash, reason, actor_id, deletion_reason, deleted_at)
            SELECT @audit_id, d.id, d.scope_kind, d.tenant_id, d.app_id, d.stream_id,
                   @tenant_id, @app_id, @stream_id,
                   encode(sha256(convert_to(lower(btrim(d.recipient)), 'UTF8')), 'hex'),
                   d.reason, @actor_id, @deletion_reason, @deleted_at
            FROM deleted d
            RETURNING suppression_id
            """,
            database);

        command.Parameters.Add("@id", NpgsqlDbType.Uuid).Value = id;
        command.Parameters.Add("@audit_id", NpgsqlDbType.Uuid).Value = Guid.NewGuid();
        AddScopeParameters(command, scope);
        command.Parameters.Add("@actor_id", NpgsqlDbType.Text).Value = trimmedActor;
        command.Parameters.Add("@deletion_reason", NpgsqlDbType.Text).Value = trimmedReason;
        command.Parameters.Add("@deleted_at", NpgsqlDbType.TimestampTz).Value = deletedAt;

        var deletedId = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return deletedId is Guid;
    }

    /// <summary>
    /// Lists deletion audit entries visible to <paramref name="scope"/>, ordered by deletion time
    /// and audit id.
    /// </summary>
    public async Task<IReadOnlyList<SuppressionDeletionAuditEntry>> ListDeletionAuditsAsync(
        Scope scope,
        int limit = DefaultQueryLimit,
        CancellationToken cancellationToken = default)
    {
        if (scope == default)
        {
            throw new ArgumentException("A deletion audit query requires a non-default tenancy grant.", nameof(scope));
        }

        if (limit < 1 || limit > MaxQueryLimit)
        {
            throw new ArgumentOutOfRangeException(
                nameof(limit),
                limit,
                $"Query limit must be between 1 and {MaxQueryLimit}.");
        }

        var database = await GetOpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        await using var command = new NpgsqlCommand(
            """
            SELECT id, suppression_id, scope_kind, tenant_id, app_id, stream_id,
                   caller_tenant_id, caller_app_id, caller_stream_id,
                   recipient_hash, reason, actor_id, deletion_reason, deleted_at
            FROM mailer_suppression_deletion_audits
            WHERE (scope_kind = 'tenant' AND tenant_id = @tenant_id)
               OR (scope_kind = 'app' AND tenant_id = @tenant_id AND app_id = @app_id)
               OR (scope_kind = 'stream' AND tenant_id = @tenant_id AND app_id = @app_id AND stream_id = @stream_id)
            ORDER BY deleted_at, id
            LIMIT @limit
            """,
            database);

        AddScopeParameters(command, scope);
        command.Parameters.Add("@limit", NpgsqlDbType.Integer).Value = limit;

        var audits = new List<SuppressionDeletionAuditEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            audits.Add(new SuppressionDeletionAuditEntry(
                reader.GetGuid(0),
                reader.GetGuid(1),
                ParseScope(reader.GetString(2)),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                Scope.Create(
                    TenantId.Create(reader.GetString(6)),
                    AppId.Create(reader.GetString(7)),
                    StreamId.Create(reader.GetString(8))),
                reader.GetString(9),
                ParseReason(reader.GetString(10)),
                reader.GetString(11),
                reader.GetString(12),
                reader.GetFieldValue<DateTimeOffset>(13)));
        }

        return audits;
    }

    private async Task<NpgsqlConnection> GetOpenConnectionAsync(CancellationToken cancellationToken)
    {
        var database = (NpgsqlConnection)_context.Database.GetDbConnection();
        if (database.State != ConnectionState.Open)
        {
            await database.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        return database;
    }

    private static void AddScopeParameters(NpgsqlCommand command, Scope scope)
    {
        command.Parameters.Add("@tenant_id", NpgsqlDbType.Text).Value = scope.Tenant.Value;
        command.Parameters.Add("@app_id", NpgsqlDbType.Text).Value = scope.App.Value;
        command.Parameters.Add("@stream_id", NpgsqlDbType.Text).Value = scope.Stream.Value;
    }

    private static async Task<List<SuppressionRecord>> ReadRecordsAsync(
        NpgsqlCommand command,
        CancellationToken cancellationToken)
    {
        var matches = new List<SuppressionRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            matches.Add(Map(reader));
        }

        return matches;
    }

    private static void Validate(SuppressionRecord record)
    {
        if (string.IsNullOrWhiteSpace(record.Recipient))
        {
            throw new ArgumentException("A suppression record requires a recipient address.", nameof(record));
        }

        if (record.Recipient.Length is > SuppressionRecord.MaxRecipientLength or 0)
        {
            throw new ArgumentException(
                $"A recipient must be between 1 and {SuppressionRecord.MaxRecipientLength} characters.",
                nameof(record));
        }

        if (record.Recipient.Any(char.IsWhiteSpace) || record.Recipient.Any(char.IsControl))
        {
            throw new ArgumentException("A recipient must not contain whitespace or control characters.", nameof(record));
        }

        if (!Enum.IsDefined(record.ScopeKind))
        {
            throw new ArgumentException($"Unknown suppression scope '{record.ScopeKind}'.", nameof(record));
        }

        if (!Enum.IsDefined(record.Reason))
        {
            throw new ArgumentException($"Unknown suppression reason '{record.Reason}'.", nameof(record));
        }

        if (record.ScopeKind == SuppressionScopeKind.Global
            && (record.TenantId is not null || record.AppId is not null || record.StreamId is not null))
        {
            throw new ArgumentException("A global block carries no tenancy components.", nameof(record));
        }

        if (record.ScopeKind == SuppressionScopeKind.Tenant && string.IsNullOrWhiteSpace(record.TenantId))
        {
            throw new ArgumentException("A tenant-scoped suppression requires a tenant identifier.", nameof(record));
        }

        if (record.ScopeKind is SuppressionScopeKind.App or SuppressionScopeKind.Stream)
        {
            if (string.IsNullOrWhiteSpace(record.TenantId) || string.IsNullOrWhiteSpace(record.AppId))
            {
                throw new ArgumentException("A scoped suppression requires tenant and app identifiers.", nameof(record));
            }

            if (record.ScopeKind == SuppressionScopeKind.Stream && string.IsNullOrWhiteSpace(record.StreamId))
            {
                throw new ArgumentException("A stream suppression requires a stream identifier.", nameof(record));
            }
        }

        if ((record.SourceNamespace is null) != (record.SourceEventId is null))
        {
            throw new ArgumentException("A sourced block requires both a namespace and an event id.", nameof(record));
        }
    }

    private static string NormalizeRecipient(string recipient)
    {
        if (string.IsNullOrWhiteSpace(recipient))
        {
            throw new ArgumentException("A suppression lookup requires a recipient address.", nameof(recipient));
        }

        var normalized = recipient.Trim();
        if (normalized.Length is 0 or > SuppressionRecord.MaxRecipientLength
            || normalized.Any(char.IsWhiteSpace)
            || normalized.Any(char.IsControl))
        {
            throw new ArgumentException("A recipient must be non-empty, trimmed and free of whitespace/control characters.", nameof(recipient));
        }

        return normalized;
    }

    private static SuppressionRecord Map(NpgsqlDataReader reader)
    {
        var scopeKind = reader.GetString(1);
        var reason = reader.GetString(6);

        return SuppressionRecord.Restore(
            reader.GetGuid(0),
            ParseScope(scopeKind),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.GetString(5),
            ParseReason(reason),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.GetFieldValue<DateTimeOffset>(9));
    }

    private static SuppressionScopeKind ParseScope(string text) => text switch
    {
        "global" => SuppressionScopeKind.Global,
        "tenant" => SuppressionScopeKind.Tenant,
        "app" => SuppressionScopeKind.App,
        "stream" => SuppressionScopeKind.Stream,
        _ => throw new InvalidOperationException($"Unknown stored suppression scope '{text}'.")
    };

    private static SuppressionReason ParseReason(string text) => text switch
    {
        "invalid_recipient" => SuppressionReason.InvalidRecipient,
        "complaint" => SuppressionReason.Complaint,
        _ => throw new InvalidOperationException($"Unknown stored suppression reason '{text}'.")
    };

    private static string ReasonText(SuppressionReason reason) => reason switch
    {
        SuppressionReason.InvalidRecipient => "invalid_recipient",
        SuppressionReason.Complaint => "complaint",
        _ => throw new ArgumentException($"Unknown suppression reason '{reason}'.", nameof(reason))
    };

    private static object? Text(string? value) => value is null ? DBNull.Value : (object)value;

    private static string ComputeImportDedupeHash(
        SuppressionScopeKind scopeKind,
        string? tenantId,
        string? appId,
        string? streamId,
        string normalizedRecipient)
    {
        var canonical = $"{scopeKind}|{tenantId ?? string.Empty}|{appId ?? string.Empty}|{streamId ?? string.Empty}|{normalizedRecipient}";
        return ComputeSha256Hex(canonical);
    }

    private static string ComputeSha256Hex(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexStringLower(bytes);
    }
}
