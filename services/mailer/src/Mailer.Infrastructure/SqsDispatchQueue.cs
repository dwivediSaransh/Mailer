using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Ports;

namespace Mailer.Infrastructure;

/// <summary>
/// Adapter from <see cref="IDispatchQueue"/> onto an injected <see cref="ISqsQueueClient"/> seam.
/// It carries ids and hashes only: no message body, recipient address or provider value is built,
/// sent, received or logged. The seam owns provider semantics (deduplication, visibility, fencing);
/// this adapter owns the port mapping and the typed outcomes.
///
/// Semantics, per the port:
/// <list type="number">
/// <item>Enqueue is idempotent per <see cref="DispatchEnqueueRequest.DispatchKey"/>; the key is the
/// SQS deduplication id, so a repeat returns the original dispatch id with
/// <see cref="DispatchEnqueueStatus.AlreadyEnqueued"/> and does not create a second message.</item>
/// <item>A claim is exclusive for its visibility lease and carries the seam's fencing token. A
/// completion with a stale receipt handle or token is <see cref="DispatchCompletionStatus.LeaseFenced"/>
/// and never removes or overwrites anything.</item>
/// <item><see cref="SubmissionOutcome.Unknown"/> is acknowledged as terminal: the message is removed so
/// the queue never redelivers it and the worker never authorizes a blind resend or failover. The
/// ambiguity itself is recorded by the worker, not reinterpreted by this adapter.</item>
/// <item>The adapter never retries and never reroutes. A transient outcome is acknowledged; a retry is
/// a new attempt with a new dispatch key, which becomes a new message.</item>
/// </list>
/// </summary>
public sealed class SqsDispatchQueue : IDispatchQueue
{
    /// <summary>Bound on the number of messages requested in one receive; the adapter needs one.</summary>
    public const int MaxReceiveBatchSize = 1;

    private readonly ISqsQueueClient _client;
    private readonly string _queueUrl;

    /// <summary>
    /// Creates the adapter. The queue url is the only transport locator; it is never resolved,
    /// dialled or validated against a network by this constructor.
    /// </summary>
    public SqsDispatchQueue(ISqsQueueClient client, string queueUrl)
    {
        ArgumentNullException.ThrowIfNull(client);

        if (string.IsNullOrWhiteSpace(queueUrl))
        {
            throw new ArgumentException("A non-blank queue url is required.", nameof(queueUrl));
        }

        if (queueUrl.Any(char.IsWhiteSpace))
        {
            throw new ArgumentException("Queue url must not contain whitespace.", nameof(queueUrl));
        }

        _client = client;
        _queueUrl = queueUrl;
    }

    /// <summary>The injected seam, exposed for composition and tests; it performs no I/O itself.</summary>
    public ISqsQueueClient Client => _client;

    /// <summary>The configured queue locator, for composition and diagnostics.</summary>
    public string QueueUrl => _queueUrl;

    public async Task<DispatchEnqueueResult> EnqueueAsync(
        DispatchEnqueueRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        RequireId(request.DispatchKey, nameof(request.DispatchKey));
        RequireId(request.TenantId, nameof(request.TenantId));
        RequireId(request.MessageId, nameof(request.MessageId));
        RequireId(request.AttemptId, nameof(request.AttemptId));
        RequireId(request.RouteVersionId, nameof(request.RouteVersionId));
        RequireId(request.RecipientId, nameof(request.RecipientId));
        RequireId(request.ContentHash, nameof(request.ContentHash));

        SqsSendReceipt receipt;
        try
        {
            receipt = await _client.SendMessageAsync(
                new SqsSendRequest
                {
                    QueueUrl = _queueUrl,
                    Envelope = new SqsMessageEnvelope
                    {
                        DispatchKey = request.DispatchKey,
                        TenantId = request.TenantId,
                        MessageId = request.MessageId,
                        AttemptId = request.AttemptId,
                        RouteVersionId = request.RouteVersionId,
                        RecipientId = request.RecipientId,
                        ContentHash = request.ContentHash,
                        NotBefore = request.NotBefore
                    },
                    MessageDeduplicationId = request.DispatchKey
                },
                cancellationToken);
        }
        catch (SqsQueueUnavailableException)
        {
            // Fixed reason: no ids, no exception text, no request context can leak.
            return new DispatchEnqueueResult
            {
                Status = DispatchEnqueueStatus.QueueUnavailable,
                DispatchId = string.Empty,
                Reason = "The queue is unavailable; the dispatch was not enqueued."
            };
        }

        return new DispatchEnqueueResult
        {
            Status = receipt.IsDuplicate
                ? DispatchEnqueueStatus.AlreadyEnqueued
                : DispatchEnqueueStatus.Enqueued,
            DispatchId = receipt.MessageId,
            Reason = receipt.IsDuplicate
                ? "The dispatch key is already enqueued; the original id is returned unchanged."
                : null
        };
    }

    public async Task<DispatchClaimResult> ClaimAsync(
        string tenantId,
        string leaseOwner,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            return RejectedClaim("tenantId is required.");
        }

        if (string.IsNullOrWhiteSpace(leaseOwner))
        {
            return RejectedClaim("leaseOwner is required.");
        }

        if (leaseDuration <= TimeSpan.Zero)
        {
            return RejectedClaim("leaseDuration must be positive.");
        }

        SqsReceivedMessage? message;
        try
        {
            IReadOnlyList<SqsReceivedMessage> received = await _client.ReceiveMessagesAsync(
                new SqsReceiveRequest
                {
                    QueueUrl = _queueUrl,
                    TenantId = tenantId,
                    MaxNumberOfMessages = MaxReceiveBatchSize,
                    VisibilityTimeout = leaseDuration
                },
                cancellationToken);

            message = received.Count > 0 ? received[0] : null;
        }
        catch (SqsQueueUnavailableException)
        {
            return new DispatchClaimResult
            {
                Status = DispatchClaimStatus.QueueUnavailable,
                Reason = "The queue is unavailable; no lease was granted."
            };
        }

        if (message is null)
        {
            return new DispatchClaimResult
            {
                Status = DispatchClaimStatus.LeaseUnavailable,
                Reason = "No dispatch is claimable for this tenant right now."
            };
        }

        // Defense in depth: the seam scopes by tenant, but a lease must never cross tenants.
        if (!string.Equals(message.Envelope.TenantId, tenantId, StringComparison.Ordinal))
        {
            return new DispatchClaimResult
            {
                Status = DispatchClaimStatus.LeaseUnavailable,
                Reason = "The claimed dispatch does not belong to this tenant."
            };
        }

        return new DispatchClaimResult
        {
            Status = DispatchClaimStatus.Claimed,
            Lease = new DispatchLease
            {
                DispatchId = message.MessageId,
                LeaseId = message.ReceiptHandle,
                FencingToken = message.FencingToken,
                AttemptId = message.Envelope.AttemptId,
                RouteVersionId = message.Envelope.RouteVersionId,
                ExpiresAt = message.ExpiresAt
            }
        };
    }

    public async Task<DispatchCompletionResult> CompleteAsync(
        DispatchCompletionRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        string dispatchId = request.DispatchId ?? string.Empty;

        if (string.IsNullOrWhiteSpace(dispatchId))
        {
            return new DispatchCompletionResult
            {
                Status = DispatchCompletionStatus.Rejected,
                DispatchId = dispatchId,
                Reason = "DispatchId is required."
            };
        }

        if (string.IsNullOrWhiteSpace(request.LeaseId))
        {
            return new DispatchCompletionResult
            {
                Status = DispatchCompletionStatus.Rejected,
                DispatchId = dispatchId,
                Reason = "LeaseId is required."
            };
        }

        if (request.FencingToken <= 0)
        {
            return new DispatchCompletionResult
            {
                Status = DispatchCompletionStatus.Rejected,
                DispatchId = dispatchId,
                Reason = "FencingToken must be positive."
            };
        }

        SqsDeleteReceipt receipt;
        try
        {
            receipt = await _client.DeleteMessageAsync(
                new SqsDeleteRequest
                {
                    QueueUrl = _queueUrl,
                    ReceiptHandle = request.LeaseId,
                    DispatchId = dispatchId,
                    FencingToken = request.FencingToken
                },
                cancellationToken);
        }
        catch (SqsQueueUnavailableException)
        {
            return new DispatchCompletionResult
            {
                Status = DispatchCompletionStatus.QueueUnavailable,
                DispatchId = dispatchId,
                Reason = "The queue is unavailable; the outcome was not recorded."
            };
        }

        if (receipt.Deleted)
        {
            // The typed outcome is the worker's record; the queue's durable fact is the terminal ack.
            return new DispatchCompletionResult
            {
                Status = DispatchCompletionStatus.Recorded,
                DispatchId = dispatchId
            };
        }

        if (receipt.AlreadyCompleted)
        {
            return new DispatchCompletionResult
            {
                Status = DispatchCompletionStatus.AlreadyCompleted,
                DispatchId = dispatchId,
                Reason = "The dispatch already has a recorded outcome; the duplicate acknowledgement was ignored."
            };
        }

        if (receipt.LeaseFenced)
        {
            return new DispatchCompletionResult
            {
                Status = DispatchCompletionStatus.LeaseFenced,
                DispatchId = dispatchId,
                Reason = "The lease or fencing token is stale; the outcome was not applied."
            };
        }

        return new DispatchCompletionResult
        {
            Status = DispatchCompletionStatus.Rejected,
            DispatchId = dispatchId,
            Reason = "Unknown dispatch or receipt handle."
        };
    }

    private static DispatchClaimResult RejectedClaim(string reason) =>
        new() { Status = DispatchClaimStatus.Rejected, Reason = reason };

    private static void RequireId(string? value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("A non-blank id is required.", parameterName);
        }
    }
}