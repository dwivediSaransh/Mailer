using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Contracts;
using Mailer.Domain.Messages;
using Mailer.Domain.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;

namespace Mailer.Persistence.PostgreSql;

/// <summary>
/// High-level outcome of a transactional encrypted-payload expiry attempt.
/// </summary>
public enum RetentionExpiryStatus
{
    /// <summary>The encrypted rendered payload was deleted and a redacted audit record was persisted in the same transaction.</summary>
    Expired = 0,

    /// <summary>A prior transaction already expired this payload within the same scope; no duplicate audit was written.</summary>
    AlreadyExpired = 1,

    /// <summary>The payload is still within the explicit TTL window and was preserved.</summary>
    Retained = 2,

    /// <summary>Fail-closed refusal: missing/invalid policy, scope mismatch, hold, active lease, unsettled recipient, or insufficient timestamps.</summary>
    Blocked = 3
}

/// <summary>
/// Specific reason code explaining why an expiry attempt succeeded, was retained, or failed closed.
/// </summary>
public enum RetentionExpiryBlockReason
{
    None = 0,
    NotYetExpired = 1,
    MissingPolicy = 2,
    InvalidPolicy = 3,
    InvalidMessageId = 4,
    PayloadNotFound = 5,
    ScopeMismatch = 6,
    HeldRecord = 7,
    ActiveLease = 8,
    InFlightOrUnsettled = 9,
    InsufficientTimestampEvidence = 10
}

/// <summary>
/// Redacted, append-only deletion audit record persisted in <c>mailer_retention_audit</c>.
/// Contains only opaque identifiers, scope, action, redacted reason, and UTC timestamps.
/// </summary>
public sealed record RetentionAuditRecord(
    Guid Id,
    Guid MessageId,
    Scope Scope,
    string Action,
    string Reason,
    DateTimeOffset? AnchorAt,
    DateTimeOffset CutoffAt,
    DateTimeOffset RecordedAt);

/// <summary>The stored ciphertext and its opaque key reference, retrieved within the message scope.</summary>
public sealed record EncryptedRenderedPayload(ReadOnlyMemory<byte> Ciphertext, string KeyId, DateTimeOffset RenderedAt);

/// <summary>
/// Result of one transactional <see cref="RetentionStore.ExpireEligiblePayloadAsync"/> call.
/// </summary>
public sealed record RetentionExpiryResult(
    RetentionExpiryStatus Status,
    RetentionExpiryBlockReason Reason,
    Guid MessageId,
    Scope Scope,
    DateTimeOffset EvaluatedAt,
    DateTimeOffset? AnchorTimestamp,
    DateTimeOffset? CutoffTimestamp,
    RetentionAuditRecord? Audit,
    string Detail);

/// <summary>
/// Transactional repository for encrypted rendered-payload expiry and redacted deletion auditing
/// on top of <c>mailer_rendered_payloads</c> and <c>mailer_retention_audit</c> (migration 010).
///
/// Revalidates scope, holds, active leases, settled terminal state for every recipient, and the
/// explicit caller-supplied TTL cutoff inside a single database transaction before deleting only
/// the encrypted payload row and inserting an append-only redacted audit row. Message headers,
/// recipients, outbox, idempotency keys, delivery events, and suppression facts are preserved.
/// </summary>
public sealed class RetentionStore
{
    public const string ExpiredPayloadAction = "payload_expired";

    private const string InsertPayloadSql = """
        INSERT INTO mailer_rendered_payloads (
            message_id, tenant_id, app_id, stream_id,
            encrypted_payload, key_id, rendered_at,
            is_held, hold_reason, created_at)
        SELECT m.id, m.tenant_id, m.app_id, m.stream_id,
            @encrypted_payload, @key_id, @rendered_at,
            @is_held, @hold_reason, @created_at
        FROM mailer_messages m
        WHERE m.id = @message_id AND m.tenant_id = @tenant_id
          AND m.app_id = @app_id AND m.stream_id = @stream_id
        FOR KEY SHARE OF m;
        """;

    private const string LockPayloadSql = """
        SELECT p.tenant_id, p.app_id, p.stream_id, p.rendered_at, p.is_held, p.hold_reason,
               m.tenant_id, m.app_id, m.stream_id
        FROM mailer_rendered_payloads p
        INNER JOIN mailer_messages m ON m.id = p.message_id
        WHERE p.message_id = @message_id
        FOR UPDATE OF p;
        """;

    private const string SelectExpiredAuditSql = """
        SELECT id, message_id, tenant_id, app_id, stream_id, action, reason, anchor_at, cutoff_at, recorded_at
        FROM mailer_retention_audit
        WHERE message_id = @message_id
          AND action = 'payload_expired'
        LIMIT 1;
        """;

    private const string SelectRecipientStatesSql = """
        SELECT r.id,
               o.state,
               o.lease_id,
               (
                   SELECT MAX(e.occurred_at)
                   FROM mailer_delivery_events e
                   WHERE e.message_id = r.message_id
                     AND e.recipient_id = r.id
                     AND e.tenant_id = @tenant_id
                     AND e.quarantined = false
                     AND (
                         (o.state = @sent_state AND e.event_type = @accepted_event_type)
                         OR (o.state = @failed_state AND e.event_type IN (@permanent_reject_event_type, @policy_blocked_event_type))
                     )
               ) AS terminal_at
        FROM mailer_recipients r
        LEFT JOIN mailer_outbox o
            ON o.message_id = r.message_id AND o.recipient_id = r.id
        WHERE r.message_id = @message_id
        ORDER BY r.sequence;
        """;

    private const string DeletePayloadSql = """
        DELETE FROM mailer_rendered_payloads
        WHERE message_id = @message_id
          AND tenant_id = @tenant_id
          AND app_id = @app_id
          AND stream_id = @stream_id;
        """;

    private const string InsertAuditSql = """
        INSERT INTO mailer_retention_audit (
            id, message_id, tenant_id, app_id, stream_id,
            action, reason, anchor_at, cutoff_at, recorded_at)
        VALUES (
            @id, @message_id, @tenant_id, @app_id, @stream_id,
            @action, @reason, @anchor_at, @cutoff_at, @recorded_at);
        """;

    private const string SelectAuditsByMessageSql = """
        SELECT id, message_id, tenant_id, app_id, stream_id, action, reason, anchor_at, cutoff_at, recorded_at
        FROM mailer_retention_audit
        WHERE message_id = @message_id
          AND tenant_id = @tenant_id
          AND app_id = @app_id
          AND stream_id = @stream_id
        ORDER BY recorded_at ASC, id ASC;
        """;

    private const string ScopedPayloadFilter = """
        FROM mailer_rendered_payloads p
        INNER JOIN mailer_messages m
          ON (m.id, m.tenant_id, m.app_id, m.stream_id) = (p.message_id, p.tenant_id, p.app_id, p.stream_id)
        WHERE p.message_id = @message_id AND p.tenant_id = @tenant_id
          AND p.app_id = @app_id AND p.stream_id = @stream_id
        """;

    private const string HasPayloadSql = "SELECT EXISTS (SELECT 1 " + ScopedPayloadFilter + ");";
    private const string ReadPayloadSql = "SELECT p.encrypted_payload, p.key_id, p.rendered_at " + ScopedPayloadFilter + ";";

    private readonly MailerDbContext _context;

    public RetentionStore(MailerDbContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
    }

    /// <summary>
    /// Persists an encrypted rendered payload for an existing intake message.
    /// </summary>
    public async Task StoreEncryptedPayloadAsync(
        Guid messageId,
        Scope scope,
        byte[] encryptedPayload,
        string keyId,
        DateTimeOffset renderedAt,
        bool isHeld = false,
        string? holdReason = null,
        CancellationToken cancellationToken = default)
    {
        if (messageId == Guid.Empty)
        {
            throw new ArgumentException("Message identifier cannot be empty.", nameof(messageId));
        }

        if (string.IsNullOrWhiteSpace(scope.Tenant.Value)
            || string.IsNullOrWhiteSpace(scope.App.Value)
            || string.IsNullOrWhiteSpace(scope.Stream.Value))
        {
            throw new ArgumentException("Scope must be initialized.", nameof(scope));
        }
        ArgumentNullException.ThrowIfNull(encryptedPayload);

        if (encryptedPayload.Length == 0)
        {
            throw new ArgumentException("Encrypted payload cannot be empty.", nameof(encryptedPayload));
        }

        if (string.IsNullOrWhiteSpace(keyId) || keyId.Trim() != keyId)
        {
            throw new ArgumentException("Encryption key identifier must be non-empty and trimmed.", nameof(keyId));
        }

        if (renderedAt == default || renderedAt.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("Rendered timestamp must be a non-default UTC timestamp.", nameof(renderedAt));
        }

        if (isHeld && string.IsNullOrWhiteSpace(holdReason))
        {
            throw new ArgumentException("Hold reason is required when isHeld is true.", nameof(holdReason));
        }

        if (!isHeld && holdReason is not null)
        {
            throw new ArgumentException("Hold reason must be null when isHeld is false.", nameof(holdReason));
        }

        var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var transaction = (NpgsqlTransaction?)_context.Database.CurrentTransaction?.GetDbTransaction();
        await using var cmd = new NpgsqlCommand(InsertPayloadSql, connection, transaction);
        cmd.Parameters.Add("@message_id", NpgsqlDbType.Uuid).Value = messageId;
        AddScopeParameters(cmd, scope);
        cmd.Parameters.Add("@encrypted_payload", NpgsqlDbType.Bytea).Value = encryptedPayload;
        cmd.Parameters.Add("@key_id", NpgsqlDbType.Text).Value = keyId;
        cmd.Parameters.Add("@rendered_at", NpgsqlDbType.TimestampTz).Value = renderedAt;
        cmd.Parameters.Add("@is_held", NpgsqlDbType.Boolean).Value = isHeld;
        cmd.Parameters.Add("@hold_reason", NpgsqlDbType.Text).Value = (object?)holdReason?.Trim() ?? DBNull.Value;
        cmd.Parameters.Add("@created_at", NpgsqlDbType.TimestampTz).Value = renderedAt;

        if (await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
        {
            throw new InvalidOperationException("The rendered payload has no message in the supplied scope.");
        }
    }

    /// <summary>
    /// Revalidates policy, scope, holds, active leases, recipient settlement, and TTL cutoff inside
    /// a single transaction, deleting only the encrypted payload and recording a redacted audit.
    /// </summary>
    public async Task<RetentionExpiryResult> ExpireEligiblePayloadAsync(
        Guid messageId,
        Scope expectedScope,
        TimeSpan? renderedContentTtl,
        TimeProvider clock,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(clock);

        DateTimeOffset now = clock.GetUtcNow();
        if (now == default || now.Offset != TimeSpan.Zero)
        {
            return Blocked(
                messageId,
                expectedScope,
                RetentionExpiryBlockReason.InsufficientTimestampEvidence,
                now,
                anchor: null,
                cutoff: null,
                "retention_blocked reason=invalid_clock_timestamp: supplied clock must return a non-default UTC timestamp.");
        }

        if (messageId == Guid.Empty)
        {
            return Blocked(
                messageId,
                expectedScope,
                RetentionExpiryBlockReason.InvalidMessageId,
                now,
                anchor: null,
                cutoff: null,
                "retention_blocked reason=invalid_message_id: message identifier cannot be empty.");
        }

        if (renderedContentTtl is null)
        {
            return Blocked(
                messageId,
                expectedScope,
                RetentionExpiryBlockReason.MissingPolicy,
                now,
                anchor: null,
                cutoff: null,
                "retention_blocked reason=missing_policy: explicit caller-supplied rendered-content TTL is required.");
        }

        TimeSpan ttl = renderedContentTtl.Value;
        if (ttl <= TimeSpan.Zero || ttl == TimeSpan.MaxValue || (now - DateTimeOffset.MinValue) < ttl)
        {
            return Blocked(
                messageId,
                expectedScope,
                RetentionExpiryBlockReason.InvalidPolicy,
                now,
                anchor: null,
                cutoff: null,
                $"retention_blocked reason=invalid_policy ttl={ttl}: rendered-content TTL must be strictly positive and finite.");
        }

        DateTimeOffset cutoff = now - ttl;
        var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        LockedPayloadRow? locked = await LockPayloadAsync(connection, tx, messageId, cancellationToken).ConfigureAwait(false);
        if (locked is null)
        {
            RetentionAuditRecord? existingAudit = await ReadExpiredAuditAsync(connection, tx, messageId, cancellationToken).ConfigureAwait(false);
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);

            if (existingAudit is not null)
            {
                if (!ScopeMatches(existingAudit.Scope, expectedScope))
                {
                    return Blocked(
                        messageId,
                        expectedScope,
                        RetentionExpiryBlockReason.ScopeMismatch,
                        now,
                        anchor: null,
                        cutoff: cutoff,
                        $"retention_blocked reason=scope_mismatch message_id={messageId}: expired audit belongs to a different scope.");
                }

                return new RetentionExpiryResult(
                    RetentionExpiryStatus.AlreadyExpired,
                    RetentionExpiryBlockReason.None,
                    messageId,
                    expectedScope,
                    now,
                    existingAudit.AnchorAt,
                    existingAudit.CutoffAt,
                    existingAudit,
                    $"retention_already_expired message_id={messageId}: encrypted rendered payload was already expired and audited.");
            }

            return Blocked(
                messageId,
                expectedScope,
                RetentionExpiryBlockReason.PayloadNotFound,
                now,
                anchor: null,
                cutoff: cutoff,
                $"retention_blocked reason=payload_not_found message_id={messageId}: no encrypted rendered payload exists.");
        }

        if (!ScopeMatches(locked.PayloadScope, expectedScope) || !ScopeMatches(locked.MessageScope, expectedScope))
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return Blocked(
                messageId,
                expectedScope,
                RetentionExpiryBlockReason.ScopeMismatch,
                now,
                anchor: null,
                cutoff: cutoff,
                $"retention_blocked reason=scope_mismatch message_id={messageId}: persisted scope does not match caller scope.");
        }

        if (locked.IsHeld || !string.IsNullOrWhiteSpace(locked.HoldReason))
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return Blocked(
                messageId,
                expectedScope,
                RetentionExpiryBlockReason.HeldRecord,
                now,
                anchor: null,
                cutoff: cutoff,
                $"retention_blocked reason=held_record message_id={messageId}: record is under an active hold.");
        }

        if (locked.RenderedAt == default || locked.RenderedAt.Offset != TimeSpan.Zero || locked.RenderedAt > now)
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return Blocked(
                messageId,
                expectedScope,
                RetentionExpiryBlockReason.InsufficientTimestampEvidence,
                now,
                anchor: locked.RenderedAt,
                cutoff: cutoff,
                $"retention_blocked reason=invalid_rendered_at message_id={messageId}: rendered timestamp is missing or in the future.");
        }

        List<RecipientStateRow> recipients = await ReadRecipientStatesAsync(
            connection, tx, messageId, expectedScope, cancellationToken).ConfigureAwait(false);
        if (recipients.Count == 0)
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return Blocked(
                messageId,
                expectedScope,
                RetentionExpiryBlockReason.InFlightOrUnsettled,
                now,
                anchor: null,
                cutoff: cutoff,
                $"retention_blocked reason=missing_recipients message_id={messageId}: settled status is required for every recipient.");
        }

        DateTimeOffset anchor = locked.RenderedAt;
        foreach (RecipientStateRow recipient in recipients)
        {
            if (recipient.LeaseId is not null)
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return Blocked(
                    messageId,
                    expectedScope,
                    RetentionExpiryBlockReason.ActiveLease,
                    now,
                    anchor: null,
                    cutoff: cutoff,
                    $"retention_blocked reason=active_lease message_id={messageId} recipient_id={recipient.RecipientId}: active outbox lease prevents expiry.");
            }

            if (recipient.State is null || !IsSettledTerminalState(recipient.State.Value))
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return Blocked(
                    messageId,
                    expectedScope,
                    RetentionExpiryBlockReason.InFlightOrUnsettled,
                    now,
                    anchor: null,
                    cutoff: cutoff,
                    $"retention_blocked reason=unsettled_recipient message_id={messageId} recipient_id={recipient.RecipientId}: every recipient must be in a settled terminal state.");
            }

            if (recipient.TerminalAt is not DateTimeOffset terminalAt || terminalAt == default || terminalAt.Offset != TimeSpan.Zero)
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return Blocked(
                    messageId,
                    expectedScope,
                    RetentionExpiryBlockReason.InsufficientTimestampEvidence,
                    now,
                    anchor: null,
                    cutoff: cutoff,
                    $"retention_blocked reason=missing_recipient_terminal_at message_id={messageId} recipient_id={recipient.RecipientId}: trustworthy UTC terminal timestamp is required.");
            }

            if (terminalAt < locked.RenderedAt || terminalAt > now)
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return Blocked(
                    messageId,
                    expectedScope,
                    RetentionExpiryBlockReason.InsufficientTimestampEvidence,
                    now,
                    anchor: terminalAt,
                    cutoff: cutoff,
                    $"retention_blocked reason=contradictory_or_future_terminal_at message_id={messageId} recipient_id={recipient.RecipientId}: terminal timestamp must be between rendered_at and now.");
            }

            if (terminalAt > anchor)
            {
                anchor = terminalAt;
            }
        }

        if (anchor > cutoff)
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return new RetentionExpiryResult(
                RetentionExpiryStatus.Retained,
                RetentionExpiryBlockReason.NotYetExpired,
                messageId,
                expectedScope,
                now,
                anchor,
                cutoff,
                Audit: null,
                $"retention_retained message_id={messageId} anchor={anchor:O} cutoff={cutoff:O} ttl={ttl}: rendered payload is still within explicit TTL window.");
        }

        int deleted = await DeletePayloadAsync(connection, tx, messageId, expectedScope, cancellationToken).ConfigureAwait(false);
        if (deleted != 1)
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return Blocked(
                messageId,
                expectedScope,
                RetentionExpiryBlockReason.PayloadNotFound,
                now,
                anchor: anchor,
                cutoff: cutoff,
                $"retention_blocked reason=unexpected_delete_count count={deleted} message_id={messageId}: transaction aborted.");
        }

        string auditReason = $"retention_expired message_id={messageId} anchor={anchor:O} cutoff={cutoff:O} ttl={ttl}: encrypted rendered payload expired; minimal facts preserved.";
        var audit = new RetentionAuditRecord(
            Id: Guid.NewGuid(),
            MessageId: messageId,
            Scope: expectedScope,
            Action: ExpiredPayloadAction,
            Reason: auditReason,
            AnchorAt: anchor,
            CutoffAt: cutoff,
            RecordedAt: now);

        await InsertAuditAsync(connection, tx, audit, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);

        return new RetentionExpiryResult(
            RetentionExpiryStatus.Expired,
            RetentionExpiryBlockReason.None,
            messageId,
            expectedScope,
            now,
            anchor,
            cutoff,
            audit,
            auditReason);
    }

    /// <summary>
    /// Reads all retention audit records for a message within the expected scope.
    /// </summary>
    public async Task<IReadOnlyList<RetentionAuditRecord>> GetAuditForMessageAsync(
        Guid messageId,
        Scope expectedScope,
        CancellationToken cancellationToken = default)
    {
        var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(SelectAuditsByMessageSql, connection);
        cmd.Parameters.Add("@message_id", NpgsqlDbType.Uuid).Value = messageId;
        AddScopeParameters(cmd, expectedScope);

        var results = new List<RetentionAuditRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(ReadAuditRecord(reader));
        }

        return results;
    }

    /// <summary>
    /// Returns true when an encrypted rendered payload row currently exists for the message and scope.
    /// </summary>
    public async Task<bool> HasEncryptedPayloadAsync(
        Guid messageId,
        Scope expectedScope,
        CancellationToken cancellationToken = default)
    {
        if (messageId == Guid.Empty || expectedScope == default)
        {
            return false;
        }

        var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(HasPayloadSql, connection);
        cmd.Parameters.Add("@message_id", NpgsqlDbType.Uuid).Value = messageId;
        AddScopeParameters(cmd, expectedScope);

        object? scalar = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return scalar is true;
    }

    /// <summary>Reads the opaque encrypted payload only when both records match the supplied scope.</summary>
    public async Task<EncryptedRenderedPayload?> ReadEncryptedPayloadAsync(
        Guid messageId, Scope expectedScope, CancellationToken cancellationToken = default)
    {
        if (messageId == Guid.Empty || expectedScope == default)
        {
            return null;
        }

        var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(ReadPayloadSql, connection);
        cmd.Parameters.Add("@message_id", NpgsqlDbType.Uuid).Value = messageId;
        AddScopeParameters(cmd, expectedScope);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new EncryptedRenderedPayload(reader.GetFieldValue<byte[]>(0), reader.GetString(1),
                reader.GetFieldValue<DateTimeOffset>(2))
            : null;
    }

    private async Task<NpgsqlConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = (NpgsqlConnection)_context.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        return connection;
    }

    private static async Task<LockedPayloadRow?> LockPayloadAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction tx,
        Guid messageId,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(LockPayloadSql, connection, tx);
        cmd.Parameters.Add("@message_id", NpgsqlDbType.Uuid).Value = messageId;

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var payloadScope = Scope.Create(
            TenantId.Create(reader.GetString(0)),
            AppId.Create(reader.GetString(1)),
            StreamId.Create(reader.GetString(2)));
        DateTimeOffset renderedAt = reader.GetFieldValue<DateTimeOffset>(3).ToUniversalTime();
        bool isHeld = reader.GetBoolean(4);
        string? holdReason = reader.IsDBNull(5) ? null : reader.GetString(5);
        var messageScope = Scope.Create(
            TenantId.Create(reader.GetString(6)),
            AppId.Create(reader.GetString(7)),
            StreamId.Create(reader.GetString(8)));

        return new LockedPayloadRow(payloadScope, messageScope, renderedAt, isHeld, holdReason);
    }

    private static async Task<RetentionAuditRecord?> ReadExpiredAuditAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction tx,
        Guid messageId,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(SelectExpiredAuditSql, connection, tx);
        cmd.Parameters.Add("@message_id", NpgsqlDbType.Uuid).Value = messageId;

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return ReadAuditRecord(reader);
    }

    private static async Task<List<RecipientStateRow>> ReadRecipientStatesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction tx,
        Guid messageId,
        Scope scope,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(SelectRecipientStatesSql, connection, tx);
        cmd.Parameters.Add("@message_id", NpgsqlDbType.Uuid).Value = messageId;
        cmd.Parameters.Add("@tenant_id", NpgsqlDbType.Text).Value = scope.Tenant.Value;
        cmd.Parameters.Add("@sent_state", NpgsqlDbType.Integer).Value = (int)OutboxState.Sent;
        cmd.Parameters.Add("@failed_state", NpgsqlDbType.Integer).Value = (int)OutboxState.Failed;
        cmd.Parameters.Add("@accepted_event_type", NpgsqlDbType.Integer).Value = (int)DeliveryEventType.AcceptedByTransport;
        cmd.Parameters.Add("@permanent_reject_event_type", NpgsqlDbType.Integer).Value = (int)DeliveryEventType.NotAcceptedPermanent;
        cmd.Parameters.Add("@policy_blocked_event_type", NpgsqlDbType.Integer).Value = (int)DeliveryEventType.PolicyBlocked;

        var rows = new List<RecipientStateRow>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            Guid recipientId = reader.GetGuid(0);
            int? state = reader.IsDBNull(1) ? null : reader.GetInt32(1);
            Guid? leaseId = reader.IsDBNull(2) ? null : reader.GetGuid(2);
            DateTimeOffset? terminalAt = reader.IsDBNull(3)
                ? null
                : reader.GetFieldValue<DateTimeOffset>(3).ToUniversalTime();

            rows.Add(new RecipientStateRow(recipientId, state, leaseId, terminalAt));
        }

        return rows;
    }

    private static async Task<int> DeletePayloadAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction tx,
        Guid messageId,
        Scope scope,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(DeletePayloadSql, connection, tx);
        cmd.Parameters.Add("@message_id", NpgsqlDbType.Uuid).Value = messageId;
        AddScopeParameters(cmd, scope);

        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task InsertAuditAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction tx,
        RetentionAuditRecord audit,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(InsertAuditSql, connection, tx);
        cmd.Parameters.Add("@id", NpgsqlDbType.Uuid).Value = audit.Id;
        cmd.Parameters.Add("@message_id", NpgsqlDbType.Uuid).Value = audit.MessageId;
        AddScopeParameters(cmd, audit.Scope);
        cmd.Parameters.Add("@action", NpgsqlDbType.Text).Value = audit.Action;
        cmd.Parameters.Add("@reason", NpgsqlDbType.Text).Value = audit.Reason;
        cmd.Parameters.Add("@anchor_at", NpgsqlDbType.TimestampTz).Value = (object?)audit.AnchorAt ?? DBNull.Value;
        cmd.Parameters.Add("@cutoff_at", NpgsqlDbType.TimestampTz).Value = audit.CutoffAt;
        cmd.Parameters.Add("@recorded_at", NpgsqlDbType.TimestampTz).Value = audit.RecordedAt;

        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static RetentionAuditRecord ReadAuditRecord(NpgsqlDataReader reader)
    {
        var scope = Scope.Create(
            TenantId.Create(reader.GetString(2)),
            AppId.Create(reader.GetString(3)),
            StreamId.Create(reader.GetString(4)));

        return new RetentionAuditRecord(
            Id: reader.GetGuid(0),
            MessageId: reader.GetGuid(1),
            Scope: scope,
            Action: reader.GetString(5),
            Reason: reader.GetString(6),
            AnchorAt: reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7).ToUniversalTime(),
            CutoffAt: reader.GetFieldValue<DateTimeOffset>(8).ToUniversalTime(),
            RecordedAt: reader.GetFieldValue<DateTimeOffset>(9).ToUniversalTime());
    }

    private static bool IsSettledTerminalState(int state) =>
        state == (int)OutboxState.Sent || state == (int)OutboxState.Failed;

    private static void AddScopeParameters(NpgsqlCommand cmd, Scope scope)
    {
        cmd.Parameters.Add("@tenant_id", NpgsqlDbType.Text).Value = scope.Tenant.Value;
        cmd.Parameters.Add("@app_id", NpgsqlDbType.Text).Value = scope.App.Value;
        cmd.Parameters.Add("@stream_id", NpgsqlDbType.Text).Value = scope.Stream.Value;
    }

    private static bool ScopeMatches(Scope left, Scope right) => left.Equals(right);

    private static RetentionExpiryResult Blocked(
        Guid messageId,
        Scope scope,
        RetentionExpiryBlockReason reason,
        DateTimeOffset evaluatedAt,
        DateTimeOffset? anchor,
        DateTimeOffset? cutoff,
        string detail) =>
        new(
            RetentionExpiryStatus.Blocked,
            reason,
            messageId,
            scope,
            evaluatedAt,
            anchor,
            cutoff,
            Audit: null,
            detail);

    private sealed record LockedPayloadRow(
        Scope PayloadScope,
        Scope MessageScope,
        DateTimeOffset RenderedAt,
        bool IsHeld,
        string? HoldReason);

    private sealed record RecipientStateRow(
        Guid RecipientId,
        int? State,
        Guid? LeaseId,
        DateTimeOffset? TerminalAt);
}
