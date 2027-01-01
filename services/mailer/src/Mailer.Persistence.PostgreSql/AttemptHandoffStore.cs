using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Contracts;
using Mailer.Domain.Routing;
using Mailer.Ports;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Dispatch = Mailer.Application.Dispatch;

namespace Mailer.Persistence.PostgreSql;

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
                var digest = SHA256.HashData(ReceiptEncoding.GetBytes(request.Result.TransportReceiptId));
                sourceId = $"{request.AttemptId:N}/{Convert.ToHexStringLower(digest)}";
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

    private static Dispatch.AttemptOutcomeWriteResult Rejected(Guid attemptId, string reason) =>
        new(Dispatch.AttemptOutcomeWriteStatus.Rejected, attemptId, reason, null);
}
