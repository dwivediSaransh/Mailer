using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Contracts;
using Mailer.Domain.Routing;
using Mailer.Domain.Suppression;
using Mailer.Infrastructure;
using Mailer.Persistence.PostgreSql;
using Mailer.Transport.Ses;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mailer.Feedback.Worker;

public enum SesFeedbackMessageOutcome
{
    RecordedAcknowledged = 1,
    DuplicateAcknowledged,
    SendIgnoredAcknowledged,
    RejectedUnacknowledged,
    QuarantinedUnacknowledged,
    ScopeMismatchUnacknowledged,
    UnmatchedUnacknowledged,
    PersistRejectedUnacknowledged,
}

/// <summary>
/// Scoped persistence boundary for one feedback message unit of work.
/// </summary>
public interface ISesFeedbackPersistence : IAsyncDisposable
{
    Task<CallbackWriteStatus> RecordCallbackAsync(DeliveryEvent callback, CancellationToken cancellationToken);

    Task<CallbackWriteStatus> RecordCallbackAsync(
        DeliveryEvent callback,
        SuppressionReason? suppressionReason,
        CancellationToken cancellationToken) =>
        RecordCallbackAsync(callback, cancellationToken);

    Task<(Guid MessageId, Guid RecipientId)?> ResolveAcceptedReceiptAsync(
        Guid attemptId, string providerReceiptId, string destinationAddress, CancellationToken cancellationToken) =>
        Task.FromResult<(Guid, Guid)?>(null);

    Task<bool> HasAuthoritativeHandoffAsync(
        string tenantId,
        Guid messageId,
        Guid recipientId,
        Guid attemptId,
        string routeVersionId,
        string handoffNamespace,
        CancellationToken cancellationToken);
}

/// <summary>
/// PostgreSQL persistence backed by <see cref="MailerDbContext"/> and <see cref="CallbackCorrelationStore"/>.
/// </summary>
public sealed class PostgresSesFeedbackPersistence : ISesFeedbackPersistence
{
    private readonly MailerDbContext _dbContext;
    private readonly CallbackCorrelationStore _store;

    public PostgresSesFeedbackPersistence(
        MailerDbContext dbContext,
        RouteVersion route,
        string handoffNamespace,
        string callbackNamespace,
        TimeProvider clock)
    {
        _dbContext = dbContext ?? throw new ArgumentNullException(nameof(dbContext));
        _store = new CallbackCorrelationStore(_dbContext, route, handoffNamespace, callbackNamespace, clock);
    }

    public static PostgresSesFeedbackPersistence Create(SesFeedbackWorkerOptions options, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(clock);

        DbContextOptions<MailerDbContext> dbOptions = new DbContextOptionsBuilder<MailerDbContext>()
            .UseNpgsql(options.ConnectionString)
            .Options;

        var dbContext = new MailerDbContext(dbOptions);
        return new PostgresSesFeedbackPersistence(
            dbContext,
            options.CreateRouteVersion(),
            options.HandoffNamespace,
            options.CallbackNamespace,
            clock);
    }

    public Task<CallbackWriteStatus> RecordCallbackAsync(DeliveryEvent callback, CancellationToken cancellationToken) =>
        _store.RecordCallbackAsync(callback, cancellationToken);

    public Task<CallbackWriteStatus> RecordCallbackAsync(
        DeliveryEvent callback,
        SuppressionReason? suppressionReason,
        CancellationToken cancellationToken) =>
        _store.RecordCallbackAsync(callback, suppressionReason, cancellationToken);

    public Task<(Guid MessageId, Guid RecipientId)?> ResolveAcceptedReceiptAsync(
        Guid attemptId, string providerReceiptId, string destinationAddress, CancellationToken cancellationToken) =>
        _store.ResolveAcceptedReceiptAsync(attemptId, providerReceiptId, destinationAddress, cancellationToken);

    public async Task<bool> HasAuthoritativeHandoffAsync(
        string tenantId,
        Guid messageId,
        Guid recipientId,
        Guid attemptId,
        string routeVersionId,
        string handoffNamespace,
        CancellationToken cancellationToken)
    {
        var connection = (NpgsqlConnection)_dbContext.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var command = new NpgsqlCommand("""
            SELECT 1
            FROM mailer_delivery_events
            WHERE tenant_id = @tenant
              AND message_id = @message
              AND recipient_id = @recipient
              AND attempt_id = @attempt
              AND route_version_id = @route
              AND provenance_class = 0
              AND event_type IN (2, 6)
              AND source_namespace = @handoffNamespace
              AND NOT quarantined
            LIMIT 1
            """, connection);

        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("message", messageId);
        command.Parameters.AddWithValue("recipient", recipientId);
        command.Parameters.AddWithValue("attempt", attemptId);
        command.Parameters.AddWithValue("route", routeVersionId);
        command.Parameters.AddWithValue("handoffNamespace", handoffNamespace);

        object? scalar = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return scalar is not null;
    }

    public ValueTask DisposeAsync() => _dbContext.DisposeAsync();
}

/// <summary>
/// Standalone feedback-only worker that verifies queue policy, reads bounded SQS batches,
/// parses SNS/SES notifications via <see cref="SesSnsNotificationReader"/> and
/// <see cref="SesEventNormalizer"/>, commits correlated facts via <see cref="CallbackCorrelationStore"/>,
/// and acknowledges SQS messages only after durable commit or intentional Send-after-handoff ignore.
/// </summary>
public sealed class SesFeedbackWorker
{
    private readonly SesFeedbackWorkerOptions _options;
    private readonly ISesFeedbackQueue _queue;
    private readonly SesSnsNotificationReader _reader;
    private readonly Func<ISesFeedbackPersistence> _persistenceFactory;
    private readonly TimeProvider _clock;
    private readonly Action<string>? _log;

    public SesFeedbackWorker(
        SesFeedbackWorkerOptions options,
        ISesFeedbackQueue queue,
        Func<ISesFeedbackPersistence> persistenceFactory,
        TimeProvider? clock = null,
        Action<string>? log = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        _persistenceFactory = persistenceFactory ?? throw new ArgumentNullException(nameof(persistenceFactory));
        _clock = clock ?? TimeProvider.System;
        _reader = new SesSnsNotificationReader(_options.CreateReaderOptions());
        _log = log;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        await _queue.VerifyExclusiveSnsPolicyAsync(cancellationToken).ConfigureAwait(false);

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await PollAndProcessBatchAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    public async Task<IReadOnlyList<SesFeedbackMessageOutcome>> PollAndProcessBatchAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<SesFeedbackQueueMessage> messages = await _queue.ReceiveAsync(cancellationToken)
            .ConfigureAwait(false);

        if (messages.Count == 0)
        {
            return [];
        }

        var outcomes = new List<SesFeedbackMessageOutcome>(messages.Count);
        foreach (SesFeedbackQueueMessage message in messages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SesFeedbackMessageOutcome outcome = await ProcessMessageAsync(message, cancellationToken)
                .ConfigureAwait(false);
            outcomes.Add(outcome);
        }

        return outcomes;
    }

    public async Task<SesFeedbackMessageOutcome> ProcessMessageAsync(
        SesFeedbackQueueMessage message,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);

        SesSnsNotificationReadResult read = _reader.Read(message.Body, _clock.GetUtcNow());
        if (!read.IsAccepted)
        {
            _log?.Invoke($"Feedback message {message.MessageId} rejected ({read.RejectionReason}); leaving unacknowledged.");
            return SesFeedbackMessageOutcome.RejectedUnacknowledged;
        }

        if (_options.RuntimeMode == RuntimeMode.Remote
            && read.RawEvent?.Tags?.ContainsKey(SesRequestMapper.AttemptTagKey) != true)
        {
            _log?.Invoke($"Feedback message {read.SnsMessageId} lacks an opaque attempt tag; leaving unacknowledged.");
            return SesFeedbackMessageOutcome.RejectedUnacknowledged;
        }

        DeliveryEvent? normalized = read.NormalizedEvent;
        if (read.RawEvent is { Tags: { } tags } raw && tags.ContainsKey(SesRequestMapper.AttemptTagKey))
        {
            if (!Guid.TryParse(read.AttemptId, out Guid opaqueAttemptId) || opaqueAttemptId == Guid.Empty
                || tags.ContainsKey(SesEventNormalizer.TenantTagKey) || tags.ContainsKey(SesEventNormalizer.RouteVersionTagKey)
                || tags.ContainsKey(SesEventNormalizer.MessageTagKey) || tags.ContainsKey(SesEventNormalizer.RecipientTagKey))
            {
                _log?.Invoke($"Feedback message {read.SnsMessageId} supplied invalid opaque correlation; leaving unacknowledged.");
                return SesFeedbackMessageOutcome.RejectedUnacknowledged;
            }

            await using ISesFeedbackPersistence verifier = _persistenceFactory();
            var binding = await verifier.ResolveAcceptedReceiptAsync(opaqueAttemptId, read.ProviderMessageId!,
                read.DestinationAddress!, cancellationToken).ConfigureAwait(false);
            if (binding is null)
            {
                // Early callbacks can arrive before the provider response settles. SQS visibility
                // and redrive own the retry budget; do not acknowledge or persist an unproven fact.
                _log?.Invoke($"Feedback message {read.SnsMessageId} has no matching committed receipt; leaving unacknowledged.");
                return SesFeedbackMessageOutcome.UnmatchedUnacknowledged;
            }

            if (string.Equals(raw.EventType, "Send", StringComparison.OrdinalIgnoreCase))
            {
                await AcknowledgeWithRetryAsync(message.ReceiptHandle, cancellationToken).ConfigureAwait(false);
                return SesFeedbackMessageOutcome.SendIgnoredAcknowledged;
            }

            normalized = SesEventNormalizer.Normalize(raw, _ => new SesCorrelationContext(
                _options.TenantId, binding.Value.MessageId.ToString("D"), binding.Value.RecipientId.ToString("D"),
                opaqueAttemptId.ToString("D"), _options.RouteVersionId));
        }

        if (normalized is null)
        {
            if (read.RawEvent is not null
                && string.Equals(read.RawEvent.EventType, "Send", StringComparison.OrdinalIgnoreCase)
                && TryReadScopedCorrelation(read.RawEvent.Tags, out Guid msgId, out Guid rcpId, out Guid atmId))
            {
                await using ISesFeedbackPersistence sendPersistence = _persistenceFactory();
                bool hasHandoff = await sendPersistence.HasAuthoritativeHandoffAsync(
                    _options.TenantId,
                    msgId,
                    rcpId,
                    atmId,
                    _options.RouteVersionId,
                    _options.HandoffNamespace,
                    cancellationToken).ConfigureAwait(false);

                if (hasHandoff)
                {
                    await AcknowledgeWithRetryAsync(message.ReceiptHandle, cancellationToken).ConfigureAwait(false);
                    _log?.Invoke($"Feedback Send notification {read.SnsMessageId} ignored after authoritative handoff; acknowledged.");
                    return SesFeedbackMessageOutcome.SendIgnoredAcknowledged;
                }

                _log?.Invoke($"Feedback Send notification {read.SnsMessageId} has no authoritative handoff; leaving unacknowledged.");
                return SesFeedbackMessageOutcome.UnmatchedUnacknowledged;
            }

            _log?.Invoke($"Feedback message {read.SnsMessageId} produced no correlated event; leaving unacknowledged.");
            return SesFeedbackMessageOutcome.RejectedUnacknowledged;
        }

        if (normalized.Quarantined)
        {
            _log?.Invoke($"Feedback message {read.SnsMessageId} quarantined ({normalized.QuarantineReason}); leaving unacknowledged.");
            return SesFeedbackMessageOutcome.QuarantinedUnacknowledged;
        }

        if (!string.Equals(normalized.TenantId, _options.TenantId, StringComparison.Ordinal)
            || !string.Equals(normalized.RouteVersionId, _options.RouteVersionId, StringComparison.Ordinal))
        {
            _log?.Invoke($"Feedback message {read.SnsMessageId} outside configured tenant/route scope; leaving unacknowledged.");
            return SesFeedbackMessageOutcome.ScopeMismatchUnacknowledged;
        }

        SuppressionReason? suppressionReason = ResolveSuppressionReason(normalized.Type, read.Bounce);

        CallbackWriteStatus status;
        await using (ISesFeedbackPersistence persistence = _persistenceFactory())
        {
            status = await persistence.RecordCallbackAsync(normalized, suppressionReason, cancellationToken).ConfigureAwait(false);
        }

        if (status is CallbackWriteStatus.Recorded or CallbackWriteStatus.Duplicate)
        {
            await AcknowledgeWithRetryAsync(message.ReceiptHandle, cancellationToken).ConfigureAwait(false);
            _log?.Invoke($"Feedback message {read.SnsMessageId} persisted ({status}); acknowledged.");
            return status == CallbackWriteStatus.Recorded
                ? SesFeedbackMessageOutcome.RecordedAcknowledged
                : SesFeedbackMessageOutcome.DuplicateAcknowledged;
        }

        _log?.Invoke($"Feedback message {read.SnsMessageId} persistence status {status}; leaving unacknowledged.");
        return status == CallbackWriteStatus.Unmatched
            ? SesFeedbackMessageOutcome.UnmatchedUnacknowledged
            : SesFeedbackMessageOutcome.PersistRejectedUnacknowledged;
    }

    private static SuppressionReason? ResolveSuppressionReason(
        DeliveryEventType eventType,
        SesBounceClassification? bounce) =>
        eventType switch
        {
            DeliveryEventType.Complaint => SuppressionReason.Complaint,
            DeliveryEventType.Bounce when bounce?.Category == SesBounceCategory.Permanent => SuppressionReason.InvalidRecipient,
            _ => null,
        };

    private bool TryReadScopedCorrelation(
        IReadOnlyDictionary<string, string>? tags,
        out Guid messageId,
        out Guid recipientId,
        out Guid attemptId)
    {
        messageId = Guid.Empty;
        recipientId = Guid.Empty;
        attemptId = Guid.Empty;

        if (tags is null
            || !tags.TryGetValue(SesEventNormalizer.TenantTagKey, out string? tenantId)
            || !tags.TryGetValue(SesEventNormalizer.RouteVersionTagKey, out string? routeVersionId)
            || !tags.TryGetValue(SesEventNormalizer.MessageTagKey, out string? rawMessageId)
            || !tags.TryGetValue(SesEventNormalizer.RecipientTagKey, out string? rawRecipientId)
            || !tags.TryGetValue(SesEventNormalizer.AttemptTagKey, out string? rawAttemptId))
        {
            return false;
        }

        return string.Equals(tenantId, _options.TenantId, StringComparison.Ordinal)
            && string.Equals(routeVersionId, _options.RouteVersionId, StringComparison.Ordinal)
            && Guid.TryParse(rawMessageId, out messageId)
            && Guid.TryParse(rawRecipientId, out recipientId)
            && Guid.TryParse(rawAttemptId, out attemptId);
    }

    private async Task AcknowledgeWithRetryAsync(string receiptHandle, CancellationToken cancellationToken)
    {
        Exception? lastError = null;
        for (int attempt = 1; attempt <= _options.AckRetryAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await _queue.AcknowledgeAsync(receiptHandle, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (attempt < _options.AckRetryAttempts)
            {
                lastError = ex;
            }
        }

        throw new InvalidOperationException(
            $"Failed to acknowledge SQS feedback message after {_options.AckRetryAttempts} attempts.",
            lastError);
    }
}
