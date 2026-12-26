using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Security;
using Mailer.Application.Status;
using Mailer.Contracts;

namespace Mailer.Application.Intake;

/// <summary>
/// Typed failure for a batch-level envelope rejection or an uncertain commit/readback that must
/// be retried with the same item keys rather than treated as a definite per-item rejection.
/// </summary>
public sealed record BatchIntakeFailure(
    int StatusCode,
    string ProblemType,
    string Detail,
    int RetryAfterSeconds = 0);

/// <summary>
/// Result of one batch intake submission. Either <see cref="Result"/> is populated (every item
/// reached a definite accepted or rejected state) or <see cref="Failure"/> is populated (an
/// envelope error or an uncertain commit/readback requiring same-key retry).
/// </summary>
public sealed record BatchIntakeOutcome(
    BatchMessageResultDto? Result,
    BatchIntakeFailure? Failure)
{
    public bool IsFailure => Failure is not null;
}

/// <summary>
/// Orchestrates bounded, per-item durable batch intake over <see cref="MessageIntakeService"/>.
/// Envelope bounds (item count, unique non-empty item keys) are validated before any item runs;
/// individual items are then awaited sequentially so a shared scoped DbContext is never accessed
/// concurrently. Each valid item commits atomically, invalid items enqueue and charge nothing,
/// same-key retries (including reordered batches) resolve idempotently without double-charging
/// quota, and uncertain commits or readbacks fail with 503 so the caller retries with the same
/// keys rather than treating an ambiguous write as a definite rejection.
/// </summary>
public sealed class BatchIntakeService
{
    private readonly MessageIntakeService _singleIntake;
    private readonly IMessageStatusReader _statusReader;
    private readonly BatchLimits _limits;

    public BatchIntakeService(
        MessageIntakeService singleIntake,
        IMessageStatusReader statusReader,
        BatchLimits? limits = null)
    {
        _singleIntake = singleIntake ?? throw new ArgumentNullException(nameof(singleIntake));
        _statusReader = statusReader ?? throw new ArgumentNullException(nameof(statusReader));
        _limits = limits ?? BatchLimits.Default;
    }

    public async Task<BatchIntakeOutcome> SubmitAsync(
        BatchMessageIntakeDto request,
        RequestScope scope,
        DateTimeOffset keyExpiresAt,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(scope);

        if (scope.Scope == default)
        {
            return Fail(
                400,
                QuotaPolicy.InvalidRequestProblemType,
                "The request scope is missing a tenancy grant.");
        }

        BatchIntakeFailure? envelopeFailure = ValidateEnvelope(request);
        if (envelopeFailure is not null)
        {
            return new BatchIntakeOutcome(null, envelopeFailure);
        }

        var outcomes = new List<BatchItemOutcomeDto>(request.Items.Count);
        int acceptedCount = 0;
        int rejectedCount = 0;

        foreach (BatchMessageItemDto item in request.Items)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (item.Message is null)
            {
                outcomes.Add(RejectItem(
                    item.ItemKey,
                    "invalid_request",
                    $"Batch item '{item.ItemKey}' must include a message.",
                    "message"));
                rejectedCount++;
                continue;
            }

            IntakeOutcome itemOutcome;
            try
            {
                itemOutcome = await _singleIntake
                    .SubmitAsync(item.Message, scope, item.ItemKey, keyExpiresAt, now, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                return Fail(
                    503,
                    "urn:mailer:problem:precommit-unavailable",
                    "An item intake did not complete; retry the batch with the same item keys.",
                    retryAfterSeconds: 5);
            }

            if (itemOutcome.IsRejected)
            {
                IntakeFailure failure = itemOutcome.Failure!;
                if (failure.Kind == IntakeFailureKind.CommitFailed || failure.StatusCode == 503)
                {
                    return Fail(
                        503,
                        "urn:mailer:problem:precommit-unavailable",
                        "An item commit or quota reservation could not be confirmed; retry the batch with the same item keys.",
                        retryAfterSeconds: 5);
                }

                outcomes.Add(RejectItem(
                    item.ItemKey,
                    MapErrorCode(failure.Kind),
                    failure.Detail,
                    MapErrorField(failure.Kind)));
                rejectedCount++;
                continue;
            }

            MessageStatus? status;
            try
            {
                status = await _statusReader
                    .ReadAsync(
                        MessageStatusQuery.Create(itemOutcome.MessageId, scope.Scope.Tenant, scope.Scope.App),
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                return Fail(
                    503,
                    "urn:mailer:problem:precommit-unavailable",
                    "A committed item could not be read back; retry the batch with the same item keys.",
                    retryAfterSeconds: 5);
            }

            if (status is null)
            {
                return Fail(
                    503,
                    "urn:mailer:problem:precommit-unavailable",
                    "A committed item could not be read back in the credential's scope; retry the batch with the same item keys.",
                    retryAfterSeconds: 5);
            }

            var recipientIds = new List<string>(status.Recipients.Count);
            foreach (RecipientStatus recipient in status.Recipients)
            {
                recipientIds.Add(recipient.RecipientId.ToString("D"));
            }

            outcomes.Add(new BatchItemOutcomeDto
            {
                ItemKey = item.ItemKey,
                Status = BatchItemStatus.Accepted,
                Accepted = new MessageAcceptedDto
                {
                    MessageId = itemOutcome.MessageId.ToString("D"),
                    Status = "queued",
                    RecipientIds = recipientIds,
                    AcceptedAt = itemOutcome.AcceptedAt
                }
            });
            acceptedCount++;
        }

        var result = new BatchMessageResultDto
        {
            BatchId = $"bat_{Guid.NewGuid():N}",
            ProcessedAt = now,
            AcceptedCount = acceptedCount,
            RejectedCount = rejectedCount,
            Results = outcomes
        };

        BatchContractInvariants.ValidateResult(result, _limits);
        return new BatchIntakeOutcome(result, null);
    }

    private BatchIntakeFailure? ValidateEnvelope(BatchMessageIntakeDto request)
    {
        if (request.Items is null || request.Items.Count == 0)
        {
            return new BatchIntakeFailure(
                400,
                QuotaPolicy.InvalidRequestProblemType,
                "Batch must contain at least one item.");
        }

        if (request.Items.Count > _limits.MaxItems)
        {
            return new BatchIntakeFailure(
                400,
                QuotaPolicy.InvalidRequestProblemType,
                $"Batch item count {request.Items.Count} exceeds limit {_limits.MaxItems}.");
        }

        HashSet<string> seenKeys = new(StringComparer.Ordinal);
        for (int i = 0; i < request.Items.Count; i++)
        {
            BatchMessageItemDto? item = request.Items[i];
            if (item is null)
            {
                return new BatchIntakeFailure(
                    400,
                    QuotaPolicy.InvalidRequestProblemType,
                    $"Batch item at index {i} cannot be null.");
            }

            if (string.IsNullOrWhiteSpace(item.ItemKey))
            {
                return new BatchIntakeFailure(
                    400,
                    QuotaPolicy.InvalidRequestProblemType,
                    "itemKey is required.");
            }

            if (item.ItemKey.Length > _limits.MaxItemKeyLength)
            {
                return new BatchIntakeFailure(
                    400,
                    QuotaPolicy.InvalidRequestProblemType,
                    $"itemKey '{item.ItemKey}' exceeds max length {_limits.MaxItemKeyLength}.");
            }

            if (!seenKeys.Add(item.ItemKey))
            {
                return new BatchIntakeFailure(
                    400,
                    QuotaPolicy.InvalidRequestProblemType,
                    $"Duplicate batch itemKey '{item.ItemKey}'.");
            }
        }

        return null;
    }

    private static BatchIntakeOutcome Fail(
        int statusCode,
        string problemType,
        string detail,
        int retryAfterSeconds = 0) =>
        new(null, new BatchIntakeFailure(statusCode, problemType, detail, retryAfterSeconds));

    private static BatchItemOutcomeDto RejectItem(
        string itemKey,
        string code,
        string message,
        string? field = null) =>
        new()
        {
            ItemKey = itemKey,
            Status = BatchItemStatus.Rejected,
            Errors =
            [
                new BatchItemErrorDto
                {
                    Code = code,
                    Message = message,
                    Field = field
                }
            ]
        };

    private static string MapErrorCode(IntakeFailureKind kind) => kind switch
    {
        IntakeFailureKind.InvalidRequest => "invalid_request",
        IntakeFailureKind.UnauthenticatedSender => "unauthenticated_sender",
        IntakeFailureKind.ForbiddenSender => "forbidden_sender",
        IntakeFailureKind.InvalidHeader => "invalid_header",
        IntakeFailureKind.EmptyRecipients => "empty_recipients",
        IntakeFailureKind.InvalidRecipient => "invalid_recipient",
        IntakeFailureKind.RecipientInjection => "recipient_injection",
        IntakeFailureKind.RecipientLimitExceeded => "recipient_limit_exceeded",
        IntakeFailureKind.PayloadTooLarge => "payload_too_large",
        IntakeFailureKind.ComposedMessageTooLarge => "composed_message_too_large",
        IntakeFailureKind.Expired => "expired",
        IntakeFailureKind.ExpiryTooLong => "expiry_too_long",
        IntakeFailureKind.TemplateNotFound => "template_not_found",
        IntakeFailureKind.TemplateNotPublished => "template_not_published",
        IntakeFailureKind.TemplateRenderFailed => "template_render_failed",
        IntakeFailureKind.QuotaExceeded => "quota_exceeded",
        IntakeFailureKind.QuotaReservationMismatch => "quota_reservation_mismatch",
        IntakeFailureKind.IdempotencyConflict => "idempotency_conflict",
        IntakeFailureKind.CommitFailed => "commit_failed",
        _ => "internal_error"
    };

    private static string? MapErrorField(IntakeFailureKind kind) => kind switch
    {
        IntakeFailureKind.EmptyRecipients or
        IntakeFailureKind.InvalidRecipient or
        IntakeFailureKind.RecipientInjection or
        IntakeFailureKind.RecipientLimitExceeded => "message.recipients",
        IntakeFailureKind.UnauthenticatedSender or
        IntakeFailureKind.ForbiddenSender => "message.senderIdentityId",
        IntakeFailureKind.TemplateNotFound or
        IntakeFailureKind.TemplateNotPublished or
        IntakeFailureKind.TemplateRenderFailed => "message.templateId",
        IntakeFailureKind.Expired or
        IntakeFailureKind.ExpiryTooLong => "message.expiresAt",
        _ => null
    };
}
