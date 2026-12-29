using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mailer.Persistence.PostgreSql;

public enum WebhookDeliveryWriteStatus
{
    Recorded,
    AlreadyRecorded,
    Rejected
}

public sealed record WebhookDeliveryEnqueueRequest(
    Guid DeliveryId,
    string TenantId,
    string EndpointId,
    string EventId,
    string DestinationHost,
    int MaxAttempts,
    DateTimeOffset CreatedAt);

public sealed record WebhookDeliveryEnqueueResult(
    WebhookDeliveryWriteStatus Status,
    Guid DeliveryId,
    string? Reason,
    PersistedWebhookDelivery? Delivery);

public sealed record WebhookDeliveryAttemptUpdate(
    Guid DeliveryId,
    int AttemptNumber,
    string Outcome,
    int? StatusCode,
    string? Error,
    string NextStatus,
    DateTimeOffset? NextAttemptAt,
    string? DeadLetterReasonCode,
    DateTimeOffset? DeadLetteredAt,
    DateTimeOffset? ReplayExpiresAt,
    DateTimeOffset? DeliveredAt,
    DateTimeOffset UpdatedAt);

public enum WebhookAttemptUpdateStatus
{
    Updated,
    NotFound,
    Rejected
}

public sealed record WebhookAttemptUpdateResult(
    WebhookAttemptUpdateStatus Status,
    Guid DeliveryId,
    string? Reason,
    PersistedWebhookDelivery? Delivery);

public sealed record WebhookReplayAuditRequest(
    Guid AuditId,
    Guid DeliveryId,
    bool ReplayAuthorized,
    string Actor,
    string Reason,
    DateTimeOffset RequestedAt);

public enum WebhookReplayAuditDecision
{
    Authorized,
    Rejected,
    NotFound
}

public sealed record WebhookReplayAuditResult(
    WebhookReplayAuditDecision Decision,
    Guid DeliveryId,
    string Detail,
    PersistedWebhookDelivery? Delivery);

public sealed record PersistedWebhookDelivery(
    Guid DeliveryId,
    string TenantId,
    string EndpointId,
    string EventId,
    string DestinationHost,
    string Status,
    int AttemptCount,
    int MaxAttempts,
    string? LastOutcome,
    int? LastStatusCode,
    string? LastError,
    DateTimeOffset? NextAttemptAt,
    string? DeadLetterReasonCode,
    DateTimeOffset? DeadLetteredAt,
    DateTimeOffset? ReplayExpiresAt,
    DateTimeOffset? DeliveredAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record WebhookReplayAuditEntry(
    Guid AuditId,
    Guid DeliveryId,
    string TenantId,
    string Actor,
    string Reason,
    string Decision,
    string DecisionDetail,
    DateTimeOffset RequestedAt,
    DateTimeOffset? ReplayExpiresAt);

/// <summary>
/// Durable store for idempotent outbound webhook deliveries, capped retry/DLQ transitions,
/// and append-only replay audit records on top of migration 014_webhooks.sql.
/// </summary>
public sealed class WebhookDeliveryStore
{
    private const int MaxErrorLength = 512;
    private const int MaxActorLength = 255;
    private const int MaxReasonLength = 512;

    private const string InsertDeliverySql = """
        INSERT INTO mailer_webhook_deliveries (
            delivery_id, tenant_id, endpoint_id, event_id, destination_host,
            status, attempt_count, max_attempts, created_at, updated_at
        )
        VALUES (
            @deliveryId, @tenantId, @endpointId, @eventId, @destinationHost,
            'Pending', 0, @maxAttempts, @createdAt, @createdAt
        )
        ON CONFLICT (tenant_id, endpoint_id, event_id) DO NOTHING
        RETURNING delivery_id;
        """;

    private const string SelectByIdSql = """
        SELECT delivery_id, tenant_id, endpoint_id, event_id, destination_host,
               status, attempt_count, max_attempts, last_outcome, last_status_code,
               last_error, next_attempt_at, dead_letter_reason_code, dead_lettered_at,
               replay_expires_at, delivered_at, created_at, updated_at
        FROM mailer_webhook_deliveries
        WHERE delivery_id = @deliveryId;
        """;

    private const string SelectByKeySql = """
        SELECT delivery_id, tenant_id, endpoint_id, event_id, destination_host,
               status, attempt_count, max_attempts, last_outcome, last_status_code,
               last_error, next_attempt_at, dead_letter_reason_code, dead_lettered_at,
               replay_expires_at, delivered_at, created_at, updated_at
        FROM mailer_webhook_deliveries
        WHERE tenant_id = @tenantId AND endpoint_id = @endpointId AND event_id = @eventId;
        """;

    private const string SelectForUpdateSql = """
        SELECT delivery_id, tenant_id, endpoint_id, event_id, destination_host,
               status, attempt_count, max_attempts, last_outcome, last_status_code,
               last_error, next_attempt_at, dead_letter_reason_code, dead_lettered_at,
               replay_expires_at, delivered_at, created_at, updated_at
        FROM mailer_webhook_deliveries
        WHERE delivery_id = @deliveryId
        FOR UPDATE;
        """;

    private const string UpdateAttemptSql = """
        UPDATE mailer_webhook_deliveries
        SET status = @status,
            attempt_count = @attemptCount,
            last_outcome = @lastOutcome,
            last_status_code = @lastStatusCode,
            last_error = @lastError,
            next_attempt_at = @nextAttemptAt,
            dead_letter_reason_code = @deadLetterReasonCode,
            dead_lettered_at = @deadLetteredAt,
            replay_expires_at = @replayExpiresAt,
            delivered_at = @deliveredAt,
            updated_at = @updatedAt
        WHERE delivery_id = @deliveryId;
        """;

    private const string RequeueForReplaySql = """
        UPDATE mailer_webhook_deliveries
        SET status = 'Pending',
            max_attempts = GREATEST(max_attempts, attempt_count + 1),
            next_attempt_at = NULL,
            dead_letter_reason_code = NULL,
            dead_lettered_at = NULL,
            updated_at = @updatedAt
        WHERE delivery_id = @deliveryId;
        """;

    private const string InsertReplayAuditSql = """
        INSERT INTO mailer_webhook_replay_audit (
            audit_id, delivery_id, tenant_id, actor, reason,
            decision, decision_detail, requested_at, replay_expires_at
        )
        VALUES (
            @auditId, @deliveryId, @tenantId, @actor, @reason,
            @decision, @decisionDetail, @requestedAt, @replayExpiresAt
        );
        """;

    private const string SelectReplayAuditSql = """
        SELECT audit_id, delivery_id, tenant_id, actor, reason,
               decision, decision_detail, requested_at, replay_expires_at
        FROM mailer_webhook_replay_audit
        WHERE delivery_id = @deliveryId
        ORDER BY requested_at ASC, audit_id ASC;
        """;

    private readonly MailerDbContext _context;

    public WebhookDeliveryStore(MailerDbContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
    }

    public async Task<WebhookDeliveryEnqueueResult> EnqueueAsync(
        WebhookDeliveryEnqueueRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.DeliveryId == Guid.Empty)
        {
            return new(WebhookDeliveryWriteStatus.Rejected, request.DeliveryId, "Delivery ID is required.", null);
        }

        if (string.IsNullOrWhiteSpace(request.TenantId)
            || string.IsNullOrWhiteSpace(request.EndpointId)
            || string.IsNullOrWhiteSpace(request.EventId)
            || string.IsNullOrWhiteSpace(request.DestinationHost))
        {
            return new(
                WebhookDeliveryWriteStatus.Rejected,
                request.DeliveryId,
                "TenantId, EndpointId, EventId, and DestinationHost are required.",
                null);
        }

        if (request.MaxAttempts < 1)
        {
            return new(WebhookDeliveryWriteStatus.Rejected, request.DeliveryId, "MaxAttempts must be at least 1.", null);
        }

        Guid? insertedId = await ExecuteScalarGuidAsync(
            InsertDeliverySql,
            new Dictionary<string, object?>
            {
                ["deliveryId"] = request.DeliveryId,
                ["tenantId"] = request.TenantId.Trim(),
                ["endpointId"] = request.EndpointId.Trim(),
                ["eventId"] = request.EventId.Trim(),
                ["destinationHost"] = request.DestinationHost.Trim(),
                ["maxAttempts"] = request.MaxAttempts,
                ["createdAt"] = request.CreatedAt
            },
            cancellationToken).ConfigureAwait(false);

        if (insertedId.HasValue)
        {
            PersistedWebhookDelivery? created = await GetAsync(insertedId.Value, cancellationToken).ConfigureAwait(false);
            return new(WebhookDeliveryWriteStatus.Recorded, insertedId.Value, null, created);
        }

        PersistedWebhookDelivery? existing = await GetByKeyAsync(
            request.TenantId.Trim(),
            request.EndpointId.Trim(),
            request.EventId.Trim(),
            cancellationToken).ConfigureAwait(false);

        if (existing is null)
        {
            return new(
                WebhookDeliveryWriteStatus.Rejected,
                request.DeliveryId,
                "Insert reported a conflict, but the existing delivery could not be read.",
                null);
        }

        if (existing.DeliveryId == request.DeliveryId
            && string.Equals(existing.DestinationHost, request.DestinationHost.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return new(WebhookDeliveryWriteStatus.AlreadyRecorded, existing.DeliveryId, null, existing);
        }

        return new(
            WebhookDeliveryWriteStatus.Rejected,
            existing.DeliveryId,
            "Conflicting delivery already exists for this tenant, endpoint, and event.",
            existing);
    }

    public async Task<WebhookAttemptUpdateResult> RecordAttemptAsync(
        WebhookDeliveryAttemptUpdate update,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);

        if (update.DeliveryId == Guid.Empty)
        {
            return new(WebhookAttemptUpdateStatus.Rejected, update.DeliveryId, "DeliveryId is required.", null);
        }

        string? normalizedError = NormalizeBounded(update.Error, MaxErrorLength);

        var connection = _context.Database.GetDbConnection();
        bool shouldClose = connection.State != ConnectionState.Open;
        if (shouldClose)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
                .ConfigureAwait(false);

            PersistedWebhookDelivery? existing = await ReadOneWithTxAsync(
                connection,
                transaction,
                SelectForUpdateSql,
                new Dictionary<string, object?> { ["deliveryId"] = update.DeliveryId },
                cancellationToken).ConfigureAwait(false);

            if (existing is null)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return new(WebhookAttemptUpdateStatus.NotFound, update.DeliveryId, "Delivery not found.", null);
            }

            if (existing.Status is "Delivered" or "DeadLettered")
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return new(
                    WebhookAttemptUpdateStatus.Rejected,
                    update.DeliveryId,
                    $"Delivery is already in terminal status '{existing.Status}'.",
                    existing);
            }

            if (update.AttemptNumber != existing.AttemptCount + 1)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return new(
                    WebhookAttemptUpdateStatus.Rejected,
                    update.DeliveryId,
                    $"Expected attempt {existing.AttemptCount + 1}, got {update.AttemptNumber}.",
                    existing);
            }

            if (update.AttemptNumber > existing.MaxAttempts)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return new(
                    WebhookAttemptUpdateStatus.Rejected,
                    update.DeliveryId,
                    $"Attempt {update.AttemptNumber} exceeds max attempts ({existing.MaxAttempts}).",
                    existing);
            }

            await ExecuteNonQueryAsync(
                connection,
                transaction,
                UpdateAttemptSql,
                new Dictionary<string, object?>
                {
                    ["deliveryId"] = update.DeliveryId,
                    ["status"] = update.NextStatus,
                    ["attemptCount"] = update.AttemptNumber,
                    ["lastOutcome"] = update.Outcome,
                    ["lastStatusCode"] = update.StatusCode,
                    ["lastError"] = normalizedError,
                    ["nextAttemptAt"] = update.NextAttemptAt,
                    ["deadLetterReasonCode"] = update.DeadLetterReasonCode,
                    ["deadLetteredAt"] = update.DeadLetteredAt,
                    ["replayExpiresAt"] = update.ReplayExpiresAt,
                    ["deliveredAt"] = update.DeliveredAt,
                    ["updatedAt"] = update.UpdatedAt
                },
                cancellationToken).ConfigureAwait(false);

            PersistedWebhookDelivery? updated = await ReadOneWithTxAsync(
                connection,
                transaction,
                SelectByIdSql,
                new Dictionary<string, object?> { ["deliveryId"] = update.DeliveryId },
                cancellationToken).ConfigureAwait(false);

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new(WebhookAttemptUpdateStatus.Updated, update.DeliveryId, null, updated);
        }
        finally
        {
            if (shouldClose)
            {
                await connection.CloseAsync().ConfigureAwait(false);
            }
        }
    }

    public async Task<WebhookReplayAuditResult> AuthorizeReplayAsync(
        WebhookReplayAuditRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.AuditId == Guid.Empty || request.DeliveryId == Guid.Empty)
        {
            return new(WebhookReplayAuditDecision.Rejected, request.DeliveryId, "AuditId and DeliveryId are required.", null);
        }

        if (string.IsNullOrWhiteSpace(request.Actor) || request.Actor.Trim().Length > MaxActorLength)
        {
            return new(
                WebhookReplayAuditDecision.Rejected,
                request.DeliveryId,
                $"Replay actor must be between 1 and {MaxActorLength} characters.",
                null);
        }

        if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Trim().Length > MaxReasonLength)
        {
            return new(
                WebhookReplayAuditDecision.Rejected,
                request.DeliveryId,
                $"Replay reason must be between 1 and {MaxReasonLength} characters.",
                null);
        }

        string actor = request.Actor.Trim();
        string reason = request.Reason.Trim();

        var connection = _context.Database.GetDbConnection();
        bool shouldClose = connection.State != ConnectionState.Open;
        if (shouldClose)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
                .ConfigureAwait(false);

            PersistedWebhookDelivery? existing = await ReadOneWithTxAsync(
                connection,
                transaction,
                SelectForUpdateSql,
                new Dictionary<string, object?> { ["deliveryId"] = request.DeliveryId },
                cancellationToken).ConfigureAwait(false);

            if (existing is null)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return new(WebhookReplayAuditDecision.NotFound, request.DeliveryId, "Delivery not found.", null);
            }

            string? rejectDetail = GetReplayRejectionDetail(existing, request);
            bool authorized = rejectDetail is null;
            string detail = authorized ? "Replay authorized within open window." : rejectDetail!;

            await ExecuteNonQueryAsync(
                connection,
                transaction,
                InsertReplayAuditSql,
                new Dictionary<string, object?>
                {
                    ["auditId"] = request.AuditId,
                    ["deliveryId"] = existing.DeliveryId,
                    ["tenantId"] = existing.TenantId,
                    ["actor"] = actor,
                    ["reason"] = reason,
                    ["decision"] = authorized ? "Authorized" : "Rejected",
                    ["decisionDetail"] = NormalizeBounded(detail, MaxReasonLength)!,
                    ["requestedAt"] = request.RequestedAt,
                    ["replayExpiresAt"] = existing.ReplayExpiresAt
                },
                cancellationToken).ConfigureAwait(false);

            if (authorized)
            {
                await ExecuteNonQueryAsync(
                    connection,
                    transaction,
                    RequeueForReplaySql,
                    new Dictionary<string, object?>
                    {
                        ["deliveryId"] = existing.DeliveryId,
                        ["updatedAt"] = request.RequestedAt
                    },
                    cancellationToken).ConfigureAwait(false);
            }

            PersistedWebhookDelivery? latest = await ReadOneWithTxAsync(
                connection,
                transaction,
                SelectByIdSql,
                new Dictionary<string, object?> { ["deliveryId"] = existing.DeliveryId },
                cancellationToken).ConfigureAwait(false);

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new(
                authorized ? WebhookReplayAuditDecision.Authorized : WebhookReplayAuditDecision.Rejected,
                existing.DeliveryId,
                detail,
                latest);
        }
        finally
        {
            if (shouldClose)
            {
                await connection.CloseAsync().ConfigureAwait(false);
            }
        }
    }

    public async Task<PersistedWebhookDelivery?> GetAsync(Guid deliveryId, CancellationToken cancellationToken = default)
    {
        if (deliveryId == Guid.Empty)
        {
            throw new ArgumentException("DeliveryId is required.", nameof(deliveryId));
        }

        return await ReadOneAsync(SelectByIdSql, new Dictionary<string, object?> { ["deliveryId"] = deliveryId }, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<PersistedWebhookDelivery?> GetByKeyAsync(
        string tenantId,
        string endpointId,
        string eventId,
        CancellationToken cancellationToken = default)
    {
        return await ReadOneAsync(
            SelectByKeySql,
            new Dictionary<string, object?>
            {
                ["tenantId"] = tenantId,
                ["endpointId"] = endpointId,
                ["eventId"] = eventId
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<WebhookReplayAuditEntry>> GetReplayAuditAsync(
        Guid deliveryId,
        CancellationToken cancellationToken = default)
    {
        var entries = new List<WebhookReplayAuditEntry>();
        var connection = _context.Database.GetDbConnection();
        bool shouldClose = connection.State != ConnectionState.Open;
        if (shouldClose)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = SelectReplayAuditSql;
            AddParameter(command, "deliveryId", deliveryId);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                entries.Add(new WebhookReplayAuditEntry(
                    reader.GetGuid(0),
                    reader.GetGuid(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.GetString(5),
                    reader.GetString(6),
                    reader.GetFieldValue<DateTimeOffset>(7),
                    reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8)));
            }

            return entries;
        }
        finally
        {
            if (shouldClose)
            {
                await connection.CloseAsync().ConfigureAwait(false);
            }
        }
    }

    private static string? GetReplayRejectionDetail(PersistedWebhookDelivery delivery, WebhookReplayAuditRequest request)
    {
        if (!request.ReplayAuthorized)
        {
            return "Replay is not authorized.";
        }

        if (!string.Equals(delivery.Status, "DeadLettered", StringComparison.Ordinal))
        {
            return $"Only DeadLettered deliveries can be replayed; current status is '{delivery.Status}'.";
        }

        if (string.Equals(delivery.DeadLetterReasonCode, "SsrfBlocked", StringComparison.Ordinal))
        {
            return "SSRF-blocked webhook deliveries cannot be replayed.";
        }

        if (string.Equals(delivery.DeadLetterReasonCode, "PermanentRejection", StringComparison.Ordinal))
        {
            return "Permanently rejected webhook deliveries cannot be replayed.";
        }

        if (delivery.ReplayExpiresAt is not DateTimeOffset expiresAt || delivery.DeadLetteredAt is not DateTimeOffset deadLetteredAt)
        {
            return "No replay expiry window is recorded for this dead letter.";
        }

        if (request.RequestedAt < deadLetteredAt)
        {
            return "Replay request timestamp precedes the dead-letter timestamp.";
        }

        if (request.RequestedAt >= expiresAt)
        {
            return $"Replay window expired at {expiresAt:O}.";
        }

        return null;
    }

    private static string? NormalizeBounded(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }

    private async Task<Guid?> ExecuteScalarGuidAsync(
        string sql,
        Dictionary<string, object?> parameters,
        CancellationToken cancellationToken)
    {
        var connection = _context.Database.GetDbConnection();
        bool shouldClose = connection.State != ConnectionState.Open;
        if (shouldClose)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            foreach (var (key, value) in parameters)
            {
                AddParameter(command, key, value);
            }

            object? result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return result is Guid guid ? guid : null;
        }
        finally
        {
            if (shouldClose)
            {
                await connection.CloseAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task<PersistedWebhookDelivery?> ReadOneAsync(
        string sql,
        Dictionary<string, object?> parameters,
        CancellationToken cancellationToken)
    {
        var connection = _context.Database.GetDbConnection();
        bool shouldClose = connection.State != ConnectionState.Open;
        if (shouldClose)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            return await ReadOneWithTxAsync(connection, null, sql, parameters, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (shouldClose)
            {
                await connection.CloseAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task<PersistedWebhookDelivery?> ReadOneWithTxAsync(
        System.Data.Common.DbConnection connection,
        System.Data.Common.DbTransaction? transaction,
        string sql,
        Dictionary<string, object?> parameters,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (key, value) in parameters)
        {
            AddParameter(command, key, value);
        }

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new PersistedWebhookDelivery(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetInt32(6),
            reader.GetInt32(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetInt32(9),
            reader.IsDBNull(10) ? null : reader.GetString(10),
            reader.IsDBNull(11) ? null : reader.GetFieldValue<DateTimeOffset>(11),
            reader.IsDBNull(12) ? null : reader.GetString(12),
            reader.IsDBNull(13) ? null : reader.GetFieldValue<DateTimeOffset>(13),
            reader.IsDBNull(14) ? null : reader.GetFieldValue<DateTimeOffset>(14),
            reader.IsDBNull(15) ? null : reader.GetFieldValue<DateTimeOffset>(15),
            reader.GetFieldValue<DateTimeOffset>(16),
            reader.GetFieldValue<DateTimeOffset>(17));
    }

    private static async Task ExecuteNonQueryAsync(
        System.Data.Common.DbConnection connection,
        System.Data.Common.DbTransaction transaction,
        string sql,
        Dictionary<string, object?> parameters,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (key, value) in parameters)
        {
            AddParameter(command, key, value);
        }

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void AddParameter(System.Data.Common.DbCommand command, string name, object? value)
    {
        var parameter = new NpgsqlParameter(name, value ?? DBNull.Value);
        command.Parameters.Add(parameter);
    }
}
