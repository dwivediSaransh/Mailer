using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Contracts;
using Mailer.Domain.Routing;
using Mailer.Domain.Suppression;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Mailer.Persistence.PostgreSql;

public enum CallbackWriteStatus { Recorded, Duplicate, Unmatched, Conflict, Rejected }

/// <summary>
/// Appends authenticated, normalized feedback against an immutable server handoff.
/// The route and namespaces are server configuration, never callback request configuration.
/// Source authentication belongs to the adapter before this store is called. No method sends,
/// requeues, changes a terminal lease, or selects a replacement route.
/// </summary>
public sealed class CallbackCorrelationStore(
    MailerDbContext context, RouteVersion route, string handoffNamespace,
    string callbackNamespace, TimeProvider clock)
{
    private const string Columns = "event_id, tenant_id, message_id, recipient_id, attempt_id, route_version_id, event_type, occurred_at, observed_at, provenance_class, source_namespace, source_event_id";

    public Task<CallbackWriteStatus> RecordHandoffAsync(DeliveryEvent handoff, CancellationToken cancellationToken = default) =>
        AppendAsync(handoff, isCallback: false, suppressionReason: null, cancellationToken);

    internal Task<CallbackWriteStatus> MatchOrRecordHandoffInTransactionAsync(
        DeliveryEvent handoff, bool replayOnly, CancellationToken cancellationToken) =>
        AppendAsync(handoff, isCallback: false, suppressionReason: null, cancellationToken,
            useExistingTransaction: true, replayOnly: replayOnly);

    public Task<CallbackWriteStatus> RecordCallbackAsync(DeliveryEvent callback, CancellationToken cancellationToken = default) =>
        AppendAsync(callback, isCallback: true, suppressionReason: null, cancellationToken);

    public Task<CallbackWriteStatus> RecordCallbackAsync(
        DeliveryEvent callback,
        SuppressionReason? suppressionReason,
        CancellationToken cancellationToken = default) =>
        AppendAsync(callback, isCallback: true, suppressionReason, cancellationToken);

    /// <summary>Resolves an opaque SES attempt only after its exact provider receipt is committed.</summary>
    public async Task<(Guid MessageId, Guid RecipientId)?> ResolveAcceptedReceiptAsync(
        Guid attemptId, string providerReceiptId, string destinationAddress, CancellationToken cancellationToken)
    {
        if (attemptId == Guid.Empty || string.IsNullOrEmpty(providerReceiptId) || string.IsNullOrEmpty(destinationAddress))
        {
            return null;
        }

        string sourceId;
        try
        {
            sourceId = AttemptHandoffStore.AcceptedReceiptSourceId(attemptId, providerReceiptId);
        }
        catch (EncoderFallbackException)
        {
            return null;
        }

        await context.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var connection = (NpgsqlConnection)context.Database.GetDbConnection();
            await using var command = new NpgsqlCommand("""
                SELECT e.message_id, e.recipient_id, r.address
                FROM mailer_delivery_events e
                JOIN mailer_messages m ON m.id = e.message_id AND m.tenant_id = e.tenant_id
                JOIN mailer_recipients r ON r.message_id = m.id AND r.id = e.recipient_id
                WHERE e.attempt_id = @attempt
                  AND e.tenant_id = @tenant AND m.app_id = @app AND m.stream_id = @stream
                  AND e.route_version_id = @route
                  AND e.provenance_class = @observed AND e.event_type = @accepted AND NOT e.quarantined
                  AND e.source_namespace = @handoff AND e.source_event_id = @source
                  AND NOT EXISTS (
                      SELECT 1 FROM mailer_delivery_events other
                      WHERE other.attempt_id = e.attempt_id AND other.id <> e.id
                        AND other.provenance_class = @observed AND NOT other.quarantined
                        AND other.event_type IN (@accepted, @unknown)
                  )
                """, connection);
            command.Parameters.AddWithValue("attempt", attemptId);
            command.Parameters.AddWithValue("tenant", route.Scope.Tenant.Value);
            command.Parameters.AddWithValue("app", route.Scope.App.Value);
            command.Parameters.AddWithValue("stream", route.Scope.Stream.Value);
            command.Parameters.AddWithValue("route", route.Id.Value);
            command.Parameters.AddWithValue("observed", (int)DeliveryProvenanceClass.ServerObserved);
            command.Parameters.AddWithValue("accepted", (int)DeliveryEventType.AcceptedByTransport);
            command.Parameters.AddWithValue("unknown", (int)DeliveryEventType.Unknown);
            command.Parameters.AddWithValue("handoff", handoffNamespace);
            command.Parameters.AddWithValue("source", sourceId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                || !string.Equals(reader.GetString(2), destinationAddress, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return (reader.GetGuid(0), reader.GetGuid(1));
        }
        finally
        {
            await context.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    private async Task<CallbackWriteStatus> AppendAsync(
        DeliveryEvent input,
        bool isCallback,
        SuppressionReason? suppressionReason,
        CancellationToken token,
        bool useExistingTransaction = false,
        bool replayOnly = false)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(route);
        ArgumentNullException.ThrowIfNull(clock);
        if (!ValidSource(handoffNamespace) || !ValidSource(callbackNamespace) || handoffNamespace == callbackNamespace)
            throw new ArgumentException("Distinct trusted handoff and callback namespaces are required.");
        if (input.Quarantined || input.TenantId != route.Scope.Tenant.Value || input.RouteVersionId != route.Id.Value
            || input.SourceNamespace != (isCallback ? callbackNamespace : handoffNamespace)
            || !Guid.TryParse(input.MessageId, out Guid message) || !Guid.TryParse(input.RecipientId, out Guid recipient)
            || !Guid.TryParse(input.AttemptId, out Guid attempt) || !ValidSource(input.SourceEventId, 200))
            return CallbackWriteStatus.Rejected;
        if (isCallback ? input.ProvenanceClass != DeliveryProvenanceClass.TransportRemote
                || input.Type is not (DeliveryEventType.RemoteAccepted or DeliveryEventType.Delay or DeliveryEventType.Bounce or DeliveryEventType.Complaint)
            : input.ProvenanceClass != DeliveryProvenanceClass.ServerObserved
                || input.Type is not (DeliveryEventType.AcceptedByTransport or DeliveryEventType.Unknown))
            return CallbackWriteStatus.Rejected;
        if (suppressionReason is not null && (!isCallback
            || (suppressionReason == SuppressionReason.Complaint && input.Type != DeliveryEventType.Complaint)
            || (suppressionReason == SuppressionReason.InvalidRecipient && input.Type != DeliveryEventType.Bounce)
            || !Enum.IsDefined(suppressionReason.Value)))
            return CallbackWriteStatus.Rejected;

        DateTimeOffset now = clock.GetUtcNow();
        // Receipt time is owned here; an untrusted observation timestamp cannot make a future event valid.
        long ticks = input.OccurredAt.UtcTicks;
        DeliveryEvent fact = input with
        {
            EventId = EventId(input.SourceNamespace, input.SourceEventId), ObservedAt = now,
            OccurredAt = new DateTimeOffset(ticks - ticks % 10, TimeSpan.Zero)
        };
        try { DeliveryEventInvariants.Validate(fact); }
        catch (ArgumentException) { return CallbackWriteStatus.Rejected; }

        await using var ownedTransaction = useExistingTransaction
            ? null : await context.Database.BeginTransactionAsync(token).ConfigureAwait(false);
        var transaction = ownedTransaction ?? context.Database.CurrentTransaction
            ?? throw new InvalidOperationException("A caller-owned handoff transaction is required.");
        var connection = (NpgsqlConnection)context.Database.GetDbConnection();
        var sqlTransaction = (NpgsqlTransaction)transaction.GetDbTransaction();

        // Serialize all facts for an attempt against the existing durable terminal fence.
        // Even a remote acceptance must not reopen an Unknown lease or authorize a resend.
        // Resolve the narrowly scoped lock routine in the deployment schema when installed;
        // preserve direct table locking for existing callers that have not applied 018.
        string? lockRoutineSchema = await ResolveAttemptLockSchemaAsync(connection, sqlTransaction, token).ConfigureAwait(false);
        string lockSql = lockRoutineSchema is not null
            ? $"SELECT state, terminal_outcome FROM {QuoteIdentifier(lockRoutineSchema)}.mailer_lock_feedback_attempt(@attempt)"
            : "SELECT state, terminal_outcome FROM mailer_attempt_leases WHERE attempt_id = @attempt FOR UPDATE";

        short terminalOutcome;
        await using (var lease = new NpgsqlCommand(lockSql, connection, sqlTransaction))
        {
            lease.Parameters.AddWithValue("attempt", attempt);
            await using var reader = await lease.ExecuteReaderAsync(token).ConfigureAwait(false);
            if (!await reader.ReadAsync(token).ConfigureAwait(false)) return CallbackWriteStatus.Unmatched;
            if (reader.GetInt16(0) != 1 || reader.IsDBNull(1)) return CallbackWriteStatus.Rejected;
            terminalOutcome = reader.GetInt16(1);
            if (terminalOutcome is not (0 or 2)) return CallbackWriteStatus.Rejected;
            if (!isCallback && terminalOutcome != (input.Type == DeliveryEventType.AcceptedByTransport ? 0 : 2))
                return CallbackWriteStatus.Conflict;
        }

        string? recipientAddress;
        await using (var owned = new NpgsqlCommand("SELECT r.address FROM mailer_messages m JOIN mailer_recipients r ON r.message_id=m.id WHERE m.id=@message AND r.id=@recipient AND m.tenant_id=@tenant AND m.app_id=@app AND m.stream_id=@stream", connection, sqlTransaction))
        {
            owned.Parameters.AddWithValue("message", message);
            owned.Parameters.AddWithValue("recipient", recipient);
            owned.Parameters.AddWithValue("tenant", route.Scope.Tenant.Value);
            owned.Parameters.AddWithValue("app", route.Scope.App.Value);
            owned.Parameters.AddWithValue("stream", route.Scope.Stream.Value);
            recipientAddress = await owned.ExecuteScalarAsync(token).ConfigureAwait(false) as string;
            if (recipientAddress is null) return CallbackWriteStatus.Unmatched;
        }

        List<DeliveryEvent> originals = await ReadAsync(connection, sqlTransaction,
            "attempt_id=@attempt AND provenance_class=0 AND event_type IN (2,6) AND NOT quarantined",
            command => command.Parameters.AddWithValue("attempt", attempt), token).ConfigureAwait(false);
        if (originals.Count > 1) return CallbackWriteStatus.Conflict;
        DeliveryEvent? original = originals.Count == 1 ? originals[0] : null;
        if (isCallback)
        {
            if (original is null) return CallbackWriteStatus.Unmatched;
            if (!SameBinding(original, fact) || original.SourceNamespace != handoffNamespace
                || terminalOutcome != (original.Type == DeliveryEventType.AcceptedByTransport ? 0 : 2))
                return CallbackWriteStatus.Conflict;
        }
        else if (original is not null)
        {
            return SameEvidence(original, fact) ? CallbackWriteStatus.Duplicate : CallbackWriteStatus.Conflict;
        }

        if (replayOnly) return CallbackWriteStatus.Unmatched;

        // The existing global source-identity index arbitrates concurrent callbacks, including
        // collisions involving another attempt. Conflict does not rewrite the earlier evidence.
        await using var insert = new NpgsqlCommand($"""
            INSERT INTO mailer_delivery_events (id, {Columns}, schema_version, quarantined, created_at)
            VALUES (@id, @event, @tenant, @message, @recipient, @attempt, @route, @type, @occurred, @observed, @provenance, @namespace, @source, '1', false, @observed)
            ON CONFLICT (source_namespace, source_event_id) WHERE quarantined=false DO NOTHING RETURNING id
            """, connection, sqlTransaction);
        insert.Parameters.AddWithValue("id", Guid.NewGuid());
        insert.Parameters.AddWithValue("event", fact.EventId);
        insert.Parameters.AddWithValue("tenant", fact.TenantId);
        insert.Parameters.AddWithValue("message", message);
        insert.Parameters.AddWithValue("recipient", recipient);
        insert.Parameters.AddWithValue("attempt", attempt);
        insert.Parameters.AddWithValue("route", fact.RouteVersionId);
        insert.Parameters.AddWithValue("type", (int)fact.Type);
        insert.Parameters.AddWithValue("occurred", fact.OccurredAt.ToUniversalTime());
        insert.Parameters.AddWithValue("observed", now.ToUniversalTime());
        insert.Parameters.AddWithValue("provenance", (int)fact.ProvenanceClass);
        insert.Parameters.AddWithValue("namespace", fact.SourceNamespace);
        insert.Parameters.AddWithValue("source", fact.SourceEventId);
        bool added = await insert.ExecuteScalarAsync(token).ConfigureAwait(false) is not null;
        CallbackWriteStatus resultStatus;
        if (!added)
        {
            List<DeliveryEvent> prior = await ReadAsync(connection, sqlTransaction,
                "source_namespace=@namespace AND source_event_id=@source AND NOT quarantined", command =>
                {
                    command.Parameters.AddWithValue("namespace", fact.SourceNamespace);
                    command.Parameters.AddWithValue("source", fact.SourceEventId);
                }, token).ConfigureAwait(false);
            if (prior.Count != 1 || !SameEvidence(prior[0], fact))
                return CallbackWriteStatus.Conflict;
            resultStatus = CallbackWriteStatus.Duplicate;
        }
        else
        {
            resultStatus = CallbackWriteStatus.Recorded;
        }

        if (isCallback && suppressionReason is SuppressionReason reason)
        {
            SuppressionRecord suppression;
            try
            {
                suppression = SuppressionRecord.Create(
                    route.Scope,
                    recipientAddress,
                    reason,
                    fact.SourceNamespace,
                    fact.SourceEventId,
                    now);
            }
            catch (ArgumentException)
            {
                return CallbackWriteStatus.Rejected;
            }

            SuppressionWriteResult suppressionWrite = await new SuppressionStore(context)
                .RecordAsync(suppression, token)
                .ConfigureAwait(false);
            if (suppressionWrite.Status == SuppressionWriteStatus.Rejected)
                return CallbackWriteStatus.Rejected;
        }

        if (ownedTransaction is not null)
            await ownedTransaction.CommitAsync(token).ConfigureAwait(false);
        return resultStatus;
    }

    private static bool SameBinding(DeliveryEvent a, DeliveryEvent b) =>
        a.TenantId == b.TenantId && Guid.Parse(a.MessageId) == Guid.Parse(b.MessageId)
        && Guid.Parse(a.RecipientId) == Guid.Parse(b.RecipientId) && a.AttemptId is not null && b.AttemptId is not null
        && Guid.Parse(a.AttemptId) == Guid.Parse(b.AttemptId) && a.RouteVersionId == b.RouteVersionId;

    private static bool SameEvidence(DeliveryEvent a, DeliveryEvent b) => SameBinding(a, b)
        && a.SourceNamespace == b.SourceNamespace && a.SourceEventId == b.SourceEventId
        && a.Type == b.Type && a.ProvenanceClass == b.ProvenanceClass && a.OccurredAt == b.OccurredAt;

    private static bool ValidSource(string? value, int limit = 100) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= limit && value == value.Trim()
        && !System.Linq.Enumerable.Any(value, char.IsControl);

    private static async Task<string?> ResolveAttemptLockSchemaAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken token)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT n.nspname
            FROM pg_catalog.pg_proc p
            JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace
            WHERE n.nspname = pg_catalog.current_schema()
              AND p.proname = 'mailer_lock_feedback_attempt'
              AND p.pronargs = 1
              AND p.proargtypes[0] = 'pg_catalog.uuid'::regtype
            LIMIT 1
            """,
            connection,
            transaction);
        return await command.ExecuteScalarAsync(token).ConfigureAwait(false) as string;
    }

    private static string QuoteIdentifier(string identifier) =>
        "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private static string EventId(string sourceNamespace, string sourceId) => "evt-" + Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(sourceNamespace.Length + ":" + sourceNamespace + sourceId))).ToLowerInvariant();

    private static async Task<List<DeliveryEvent>> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string where, Action<NpgsqlCommand> parameters, CancellationToken token)
    {
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM mailer_delivery_events WHERE {where} LIMIT 2", connection, transaction);
        parameters(command);
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        var events = new List<DeliveryEvent>();
        while (await reader.ReadAsync(token).ConfigureAwait(false))
            events.Add(new DeliveryEvent
            {
                EventId = reader.GetString(0), TenantId = reader.GetString(1), MessageId = reader.GetGuid(2).ToString("D"),
                RecipientId = reader.GetGuid(3).ToString("D"), AttemptId = reader.IsDBNull(4) ? null : reader.GetGuid(4).ToString("D"),
                RouteVersionId = reader.GetString(5), Type = (DeliveryEventType)reader.GetInt32(6),
                OccurredAt = reader.GetFieldValue<DateTimeOffset>(7), ObservedAt = reader.GetFieldValue<DateTimeOffset>(8),
                ProvenanceClass = (DeliveryProvenanceClass)reader.GetInt32(9), SourceNamespace = reader.GetString(10),
                SourceEventId = reader.GetString(11), Quarantined = false
            });
        return events;
    }
}
