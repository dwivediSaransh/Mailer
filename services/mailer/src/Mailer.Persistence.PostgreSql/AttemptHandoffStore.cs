using System;
using System.Data;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using Mailer.Contracts;
using Mailer.Domain.Routing;
using Mailer.Ports;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Dispatch = Mailer.Application.Dispatch;

namespace Mailer.Persistence.PostgreSql;

/// <summary>Result classification for a read-only proof of committed terminal handoff.</summary>
public enum AttemptHandoffProofStatus
{
    Proven = 0,
    Unsettled = 1,
    Contradictory = 2,
    Rejected = 3
}

/// <summary>
/// Non-PII proof of a committed terminal <see cref="SubmissionOutcome.AcceptedByTransport"/> or
/// <see cref="SubmissionOutcome.Unknown"/> handoff for one scoped attempt.
/// </summary>
public sealed record CommittedAttemptHandoffProof(
    AttemptHandoffProofStatus Status,
    Guid AttemptId,
    SubmissionOutcome? Outcome,
    long? Fence,
    string? LeaseOwner,
    DateTimeOffset? ClaimedAt,
    DateTimeOffset? LeaseExpiresAt,
    DateTimeOffset? CompletedAt,
    Guid? MessageId,
    Guid? RecipientId,
    string? Reason)
{
    public bool IsProven =>
        Status == AttemptHandoffProofStatus.Proven
        && Outcome is SubmissionOutcome.AcceptedByTransport or SubmissionOutcome.Unknown;
}

/// <summary>Commits the terminal lease and its authoritative feedback binding together after submission.</summary>
public sealed class AttemptHandoffStore(
    MailerDbContext context, RouteVersion route, string handoffNamespace,
    string callbackNamespace, TimeProvider clock) : Dispatch.IAttemptOutcomeStore
{
    private static readonly UTF8Encoding ReceiptEncoding = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private const string BindingSql = """
        SELECT a.message_id, a.recipient_id
        FROM mailer_outbox_route_assignments a
        JOIN mailer_route_versions r
          ON (r.tenant_id, r.app_id, r.stream_id, r.sender_id, r.route_version_id)
           = (a.tenant_id, a.app_id, a.stream_id, a.sender_id, a.route_version_id)
        WHERE a.dispatch_id = @attempt AND a.tenant_id = @tenant AND a.app_id = @app
          AND a.stream_id = @stream AND a.route_version_id = @route AND r.instance_id = @instance;
        """;

    private const string ProofSql = """
        SELECT
            a.message_id,
            a.recipient_id,
            l.state,
            l.terminal_outcome,
            l.fence,
            l.lease_owner,
            l.claimed_at,
            l.lease_expires_at,
            l.completed_at,
            (
                SELECT count(*)::int
                FROM mailer_delivery_events ev
                WHERE ev.attempt_id = @attempt
                  AND NOT ev.quarantined
                  AND ev.provenance_class = @serverObserved
                  AND ev.event_type IN (@acceptedEvent, @unknownEvent)
            ) AS server_event_count,
            e.tenant_id AS event_tenant_id,
            e.message_id AS event_message_id,
            e.recipient_id AS event_recipient_id,
            e.route_version_id AS event_route_version_id,
            e.event_type,
            e.source_namespace,
            e.source_event_id,
            e.occurred_at,
            e.observed_at
        FROM mailer_outbox_route_assignments a
        JOIN mailer_route_versions r
          ON (r.tenant_id, r.app_id, r.stream_id, r.sender_id, r.route_version_id)
           = (a.tenant_id, a.app_id, a.stream_id, a.sender_id, a.route_version_id)
        LEFT JOIN mailer_attempt_leases l
          ON l.attempt_id = a.dispatch_id
        LEFT JOIN LATERAL (
            SELECT
                ev.tenant_id,
                ev.message_id,
                ev.recipient_id,
                ev.route_version_id,
                ev.event_type,
                ev.source_namespace,
                ev.source_event_id,
                ev.occurred_at,
                ev.observed_at
            FROM mailer_delivery_events ev
            WHERE ev.attempt_id = @attempt
              AND NOT ev.quarantined
              AND ev.provenance_class = @serverObserved
              AND ev.event_type IN (@acceptedEvent, @unknownEvent)
            LIMIT 1
        ) e ON true
        WHERE a.dispatch_id = @attempt
          AND a.tenant_id = @tenant
          AND a.app_id = @app
          AND a.stream_id = @stream
          AND a.route_version_id = @route
          AND r.instance_id = @instance;
        """;

    private readonly MailerDbContext _context = context ?? throw new ArgumentNullException(nameof(context));
    private readonly RouteVersion _route = route ?? throw new ArgumentNullException(nameof(route));
    private readonly TimeProvider _clock = clock ?? throw new ArgumentNullException(nameof(clock));

    public async Task<Dispatch.AttemptOutcomeWriteResult> RecordOutcomeAsync(
        Dispatch.AttemptOutcomeWriteRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        var terminal = request.Outcome switch
        {
            Dispatch.PersistedAttemptOutcome.AcceptedByTransport => SubmissionOutcome.AcceptedByTransport,
            Dispatch.PersistedAttemptOutcome.Unknown => SubmissionOutcome.Unknown,
            _ => (SubmissionOutcome?)null
        };
        if (request.AttemptId == Guid.Empty || request.Fence <= 0 || request.ObservedAt == default
            || request.ObservedAt > _clock.GetUtcNow() || string.IsNullOrWhiteSpace(request.LeaseOwner)
            || request.LeaseOwner.Length > 255 || request.LeaseOwner.Any(char.IsWhiteSpace)
            || request.Result is null || terminal != request.Result.Outcome
            || !string.Equals(request.Result.TransportInstanceId, _route.InstanceId, StringComparison.Ordinal))
        {
            return Rejected(request.AttemptId, "The handoff does not match the configured scope or terminal result.");
        }

        bool accepted = terminal == SubmissionOutcome.AcceptedByTransport;
        string sourceId = $"{request.AttemptId:N}/unknown";
        if (accepted)
        {
            if (string.IsNullOrWhiteSpace(request.Result.TransportReceiptId))
            {
                return Rejected(request.AttemptId, "The accepting transport supplied no receipt.");
            }

            try
            {
                sourceId = AcceptedReceiptSourceId(request.AttemptId, request.Result.TransportReceiptId);
            }
            catch (EncoderFallbackException)
            {
                return Rejected(request.AttemptId, "The accepting transport supplied a malformed receipt.");
            }
        }

        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var binding = await ReadBindingAsync(request.AttemptId, transaction, cancellationToken).ConfigureAwait(false);
        if (binding is null)
        {
            return Rejected(request.AttemptId, "No matching durable dispatch binding exists.");
        }

        var write = await new AttemptOutcomeStore(_context).RecordOutcomeAsync(new AttemptOutcomeWriteRequest(
            request.AttemptId, request.Fence, request.LeaseOwner, request.ObservedAt,
            accepted ? PersistedAttemptOutcome.AcceptedByTransport : PersistedAttemptOutcome.Unknown, request.Result),
            cancellationToken).ConfigureAwait(false);
        if (write.Status == AttemptOutcomeWriteStatus.LeaseLost)
        {
            return new(Dispatch.AttemptOutcomeWriteStatus.LeaseLost, request.AttemptId, write.Reason, null);
        }

        var evidence = write.Evidence;
        if (evidence is null || evidence.AttemptId != request.AttemptId || evidence.Fence != request.Fence
            || !string.Equals(evidence.LeaseOwner, request.LeaseOwner, StringComparison.Ordinal)
            || evidence.CompletedAt < evidence.ClaimedAt || evidence.CompletedAt >= evidence.LeaseExpiresAt
            || (evidence.Outcome == PersistedAttemptOutcome.AcceptedByTransport) != accepted)
        {
            return Rejected(request.AttemptId, "The durable outcome does not match the fenced observation.");
        }

        bool replay = write.Status == AttemptOutcomeWriteStatus.AlreadyRecorded;
        var handoff = new DeliveryEvent
        {
            EventId = sourceId,
            TenantId = _route.Scope.Tenant.Value,
            MessageId = binding.Value.Message.ToString("D"),
            RecipientId = binding.Value.Recipient.ToString("D"),
            AttemptId = request.AttemptId.ToString("D"),
            RouteVersionId = _route.Id.Value,
            Type = accepted ? DeliveryEventType.AcceptedByTransport : DeliveryEventType.Unknown,
            ProvenanceClass = DeliveryProvenanceClass.ServerObserved,
            SourceNamespace = handoffNamespace,
            SourceEventId = sourceId,
            OccurredAt = evidence.CompletedAt,
            ObservedAt = evidence.CompletedAt,
            Quarantined = false
        };
        var handoffStatus = await new CallbackCorrelationStore(_context, _route, handoffNamespace, callbackNamespace, _clock)
            .MatchOrRecordHandoffInTransactionAsync(handoff, replayOnly: replay, cancellationToken).ConfigureAwait(false);
        if (handoffStatus != (replay ? CallbackWriteStatus.Duplicate : CallbackWriteStatus.Recorded))
        {
            return Rejected(request.AttemptId, "The terminal outcome and authoritative handoff could not be reconciled.");
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new(replay ? Dispatch.AttemptOutcomeWriteStatus.AlreadyRecorded : Dispatch.AttemptOutcomeWriteStatus.Recorded,
            request.AttemptId, write.Reason, new Dispatch.PersistedAttemptEvidence(evidence.AttemptId, request.Outcome,
                evidence.Fence, evidence.LeaseOwner, evidence.ClaimedAt, evidence.LeaseExpiresAt, evidence.CompletedAt));
    }

    internal static string AcceptedReceiptSourceId(Guid attemptId, string receiptId)
    {
        byte[] digest = SHA256.HashData(ReceiptEncoding.GetBytes(receiptId));
        return $"{attemptId:N}/{Convert.ToHexStringLower(digest)}";
    }

    private async Task<(Guid Message, Guid Recipient)?> ReadBindingAsync(
        Guid attemptId, IDbContextTransaction transaction, CancellationToken cancellationToken)
    {
        var scope = _route.Scope;
        await using var command = new NpgsqlCommand(BindingSql, (NpgsqlConnection)_context.Database.GetDbConnection(),
            (NpgsqlTransaction)transaction.GetDbTransaction());
        command.Parameters.AddWithValue("attempt", attemptId);
        command.Parameters.AddWithValue("tenant", scope.Tenant.Value);
        command.Parameters.AddWithValue("app", scope.App.Value);
        command.Parameters.AddWithValue("stream", scope.Stream.Value);
        command.Parameters.AddWithValue("route", _route.Id.Value);
        command.Parameters.AddWithValue("instance", _route.InstanceId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? (reader.GetGuid(0), reader.GetGuid(1))
            : null;
    }

    /// <summary>
    /// Proves in one consistent committed read that <paramref name="attemptId"/> has an exact,
    /// committed terminal <see cref="SubmissionOutcome.AcceptedByTransport"/> or
    /// <see cref="SubmissionOutcome.Unknown"/> handoff matching the trusted scope, route,
    /// transport instance, message/recipient binding, and authoritative server observation.
    /// </summary>
    public async Task<CommittedAttemptHandoffProof> ProveCommittedHandoffAsync(
        Guid attemptId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(handoffNamespace)
            || string.IsNullOrWhiteSpace(callbackNamespace)
            || string.Equals(handoffNamespace, callbackNamespace, StringComparison.Ordinal))
        {
            throw new ArgumentException("Distinct trusted handoff and callback namespaces are required.");
        }

        if (attemptId == Guid.Empty)
        {
            return ProofRejected(attemptId, "A non-empty attempt id is required.");
        }

        if (Transaction.Current is not null || _context.Database.CurrentTransaction is not null)
        {
            return ProofRejected(attemptId, "Committed handoff proof refuses ambient or pre-existing transactions.");
        }

        var scope = _route.Scope;
        await _context.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = new NpgsqlCommand(ProofSql, (NpgsqlConnection)_context.Database.GetDbConnection());
            command.Parameters.AddWithValue("attempt", attemptId);
            command.Parameters.AddWithValue("tenant", scope.Tenant.Value);
            command.Parameters.AddWithValue("app", scope.App.Value);
            command.Parameters.AddWithValue("stream", scope.Stream.Value);
            command.Parameters.AddWithValue("route", _route.Id.Value);
            command.Parameters.AddWithValue("instance", _route.InstanceId);
            command.Parameters.AddWithValue("serverObserved", (int)DeliveryProvenanceClass.ServerObserved);
            command.Parameters.AddWithValue("acceptedEvent", (int)DeliveryEventType.AcceptedByTransport);
            command.Parameters.AddWithValue("unknownEvent", (int)DeliveryEventType.Unknown);

            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, cancellationToken)
                .ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return ProofUnsettled(attemptId, "No matching immutable outbox route assignment exists in the trusted scope.");
            }

            Guid messageId = reader.GetGuid(0);
            Guid recipientId = reader.GetGuid(1);
            int serverEventCount = reader.GetInt32(9);

            if (reader.IsDBNull(2))
            {
                return serverEventCount > 0
                    ? ProofContradictory(attemptId, "Authoritative handoff event exists without an attempt lease.")
                    : ProofUnsettled(attemptId, "The attempt has no durable lease.");
            }

            short state = reader.GetInt16(2);
            short? terminalOutcome = reader.IsDBNull(3) ? null : reader.GetInt16(3);
            long fence = reader.GetInt64(4);
            string leaseOwner = reader.GetString(5);
            DateTimeOffset claimedAt = reader.GetFieldValue<DateTimeOffset>(6).ToUniversalTime();
            DateTimeOffset leaseExpiresAt = reader.GetFieldValue<DateTimeOffset>(7).ToUniversalTime();
            DateTimeOffset? completedAt = reader.IsDBNull(8)
                ? null
                : reader.GetFieldValue<DateTimeOffset>(8).ToUniversalTime();

            if (state != 1)
            {
                return serverEventCount > 0
                    ? ProofContradictory(attemptId, "Authoritative handoff event exists while the attempt lease is still open.")
                    : ProofUnsettled(attemptId, "The attempt lease is not terminal.");
            }

            if (terminalOutcome is not (0 or 2))
            {
                return serverEventCount > 0
                    ? ProofContradictory(attemptId, "Authoritative handoff event conflicts with a non-handoff terminal lease outcome.")
                    : ProofUnsettled(attemptId, "The attempt lease did not settle as AcceptedByTransport or Unknown.");
            }

            if (fence <= 0
                || string.IsNullOrWhiteSpace(leaseOwner)
                || completedAt is null
                || completedAt.Value < claimedAt
                || completedAt.Value >= leaseExpiresAt)
            {
                return ProofContradictory(attemptId, "The terminal attempt lease metadata is inconsistent.");
            }

            if (serverEventCount == 0)
            {
                return ProofContradictory(attemptId, "Terminal attempt lease has no authoritative server-observed handoff event.");
            }

            if (serverEventCount != 1 || reader.IsDBNull(10))
            {
                return ProofContradictory(attemptId, "Multiple server-observed handoff events exist for the attempt.");
            }

            string eventTenantId = reader.GetString(10);
            Guid eventMessageId = reader.GetGuid(11);
            Guid eventRecipientId = reader.GetGuid(12);
            string eventRouteVersionId = reader.GetString(13);
            int eventType = reader.GetInt32(14);
            string sourceNamespace = reader.GetString(15);
            string sourceEventId = reader.GetString(16);
            DateTimeOffset occurredAt = reader.GetFieldValue<DateTimeOffset>(17).ToUniversalTime();
            DateTimeOffset observedAt = reader.GetFieldValue<DateTimeOffset>(18).ToUniversalTime();

            bool accepted = terminalOutcome == 0;
            DeliveryEventType expectedEventType = accepted ? DeliveryEventType.AcceptedByTransport : DeliveryEventType.Unknown;
            if (!string.Equals(eventTenantId, scope.Tenant.Value, StringComparison.Ordinal)
                || eventMessageId != messageId
                || eventRecipientId != recipientId
                || !string.Equals(eventRouteVersionId, _route.Id.Value, StringComparison.Ordinal)
                || !string.Equals(sourceNamespace, handoffNamespace, StringComparison.Ordinal)
                || eventType != (int)expectedEventType)
            {
                return ProofContradictory(attemptId, "The server-observed handoff event does not match the scoped binding, namespace, or outcome.");
            }

            if (accepted
                ? !IsCanonicalAcceptedSourceId(attemptId, sourceEventId)
                : !string.Equals(sourceEventId, $"{attemptId:N}/unknown", StringComparison.Ordinal))
            {
                return ProofContradictory(attemptId, "The server-observed handoff event has a non-canonical source identifier.");
            }

            long occurredMicros = TruncateToPostgresMicros(occurredAt);
            long completedMicros = TruncateToPostgresMicros(completedAt.Value);
            long observedMicros = TruncateToPostgresMicros(observedAt);
            if (occurredMicros != completedMicros || observedMicros < occurredMicros)
            {
                return ProofContradictory(attemptId, "The server-observed handoff timestamps do not match the terminal lease completion.");
            }

            return new CommittedAttemptHandoffProof(
                AttemptHandoffProofStatus.Proven,
                attemptId,
                accepted ? SubmissionOutcome.AcceptedByTransport : SubmissionOutcome.Unknown,
                fence,
                leaseOwner,
                claimedAt,
                leaseExpiresAt,
                completedAt,
                messageId,
                recipientId,
                null);
        }
        finally
        {
            await _context.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    private static bool IsCanonicalAcceptedSourceId(Guid attemptId, string sourceEventId)
    {
        string prefix = $"{attemptId:N}/";
        if (sourceEventId.Length != prefix.Length + 64 || !sourceEventId.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        for (int i = prefix.Length; i < sourceEventId.Length; i++)
        {
            char c = sourceEventId[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
            {
                return false;
            }
        }

        return true;
    }

    private static long TruncateToPostgresMicros(DateTimeOffset value)
    {
        long ticks = value.UtcTicks;
        return ticks - (ticks % 10);
    }

    private static CommittedAttemptHandoffProof ProofUnsettled(Guid attemptId, string reason) =>
        new(AttemptHandoffProofStatus.Unsettled, attemptId, null, null, null, null, null, null, null, null, reason);

    private static CommittedAttemptHandoffProof ProofContradictory(Guid attemptId, string reason) =>
        new(AttemptHandoffProofStatus.Contradictory, attemptId, null, null, null, null, null, null, null, null, reason);

    private static CommittedAttemptHandoffProof ProofRejected(Guid attemptId, string reason) =>
        new(AttemptHandoffProofStatus.Rejected, attemptId, null, null, null, null, null, null, null, null, reason);

    private static Dispatch.AttemptOutcomeWriteResult Rejected(Guid attemptId, string reason) =>
        new(Dispatch.AttemptOutcomeWriteStatus.Rejected, attemptId, reason, null);
}
