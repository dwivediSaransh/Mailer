using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Mailer.Infrastructure;

/// <summary>
/// Seam for exactly one SQS-shaped queue operation set used by the dispatch adapter. The seam is
/// provider-neutral on the caller side: it takes an id-only envelope and typed results, and owns
/// no AWS SDK type, HTTP client, credential or network I/O. The adapter owns the mapping from the
/// <see cref="Mailer.Ports.IDispatchQueue"/> port onto this seam; the transport implementation
/// (which may use the AWS SDK, credentials and a real endpoint) is injected here and is not part
/// of this story.
///
/// Semantics, per the port:
/// <list type="number">
/// <item>Send is idempotent per <c>MessageDeduplicationId</c>; a repeat returns the original
/// message id and <see cref="SqsSendReceipt.IsDuplicate"/> rather than a second message.</item>
/// <item>Receive hands out a visible message with a receipt handle and a fencing token; a message
/// whose visibility expired can be received again with a new handle and a higher token.</item>
/// <item>Delete acknowledges (acks) one message. A delete with a stale receipt handle or fencing
/// token is fenced and does not remove anything.</item>
/// <item>ChangeMessageVisibility extends or expires the visibility deadline of a leased message.</item>
/// </list>
/// The seam never holds message bodies, recipient addresses or provider values: the envelope is
/// ids, a content hash and timestamps only.
/// </summary>
public interface ISqsQueueClient
{
    /// <summary>Sends one id-only envelope, idempotently per deduplication id.</summary>
    Task<SqsSendReceipt> SendMessageAsync(SqsSendRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Receives up to the requested number of visible messages for one tenant, assigning each a
    /// receipt handle and fencing token and setting its visibility deadline.
    /// </summary>
    Task<IReadOnlyList<SqsReceivedMessage>> ReceiveMessagesAsync(
        SqsReceiveRequest request,
        CancellationToken cancellationToken);

    /// <summary>
    /// Acknowledges one leased message. Returns <c>Deleted</c> when the lease was still current and
    /// the message was removed, <c>AlreadyCompleted</c> for a duplicate acknowledgement, and
    /// <c>LeaseFenced</c> when the receipt handle or fencing token is stale.
    /// </summary>
    Task<SqsDeleteReceipt> DeleteMessageAsync(SqsDeleteRequest request, CancellationToken cancellationToken);

    /// <summary>Extends or expires the visibility deadline of one leased message.</summary>
    Task<bool> ChangeMessageVisibilityAsync(
        SqsVisibilityRequest request,
        CancellationToken cancellationToken);
}

/// <summary>
/// One queue message envelope. It carries the dispatch key and ids only: no body, recipient address
/// or provider value, so a lease, a receipt or a log cannot carry payload.
/// </summary>
public sealed record SqsMessageEnvelope
{
    public required string DispatchKey { get; init; }

    public required string TenantId { get; init; }

    public required string MessageId { get; init; }

    public required string AttemptId { get; init; }

    public required string RouteVersionId { get; init; }

    public required string RecipientId { get; init; }

    public required string ContentHash { get; init; }

    public required DateTimeOffset NotBefore { get; init; }
}

/// <summary>Request to send one id-only envelope.</summary>
public sealed record SqsSendRequest
{
    public required string QueueUrl { get; init; }

    public required SqsMessageEnvelope Envelope { get; init; }

    /// <summary>SQS FIFO deduplication key; the adapter passes the dispatch key.</summary>
    public required string MessageDeduplicationId { get; init; }
}

/// <summary>Result of one send. <see cref="MessageId"/> is the adapter's dispatch id.</summary>
public sealed record SqsSendReceipt
{
    public required string MessageId { get; init; }

    public required bool IsDuplicate { get; init; }

    public required DateTimeOffset SentAt { get; init; }
}

/// <summary>One message handed out by a receive, still under a visibility lease.</summary>
public sealed record SqsReceivedMessage
{
    public required string MessageId { get; init; }

    public required string ReceiptHandle { get; init; }

    /// <summary>Monotonic per dispatch; a delete or completion with an older token is fenced.</summary>
    public required long FencingToken { get; init; }

    public required SqsMessageEnvelope Envelope { get; init; }

    public required int ReceiveCount { get; init; }

    /// <summary>Deadline when this visibility lease expires; after it the message is redeliverable.</summary>
    public required DateTimeOffset ExpiresAt { get; init; }
}

/// <summary>Request to receive visible messages for one tenant.</summary>
public sealed record SqsReceiveRequest
{
    public required string QueueUrl { get; init; }

    public required string TenantId { get; init; }

    public required int MaxNumberOfMessages { get; init; }

    public required TimeSpan VisibilityTimeout { get; init; }
}

/// <summary>Result of one delete (acknowledgement).</summary>
public sealed record SqsDeleteReceipt
{
    public required string ReceiptHandle { get; init; }

    public required bool Deleted { get; init; }

    public required bool AlreadyCompleted { get; init; }

    public required bool LeaseFenced { get; init; }
}

/// <summary>Request to acknowledge one leased message, with the token that must still be current.</summary>
public sealed record SqsDeleteRequest
{
    public required string QueueUrl { get; init; }

    public required string ReceiptHandle { get; init; }

    public required string DispatchId { get; init; }

    public required long FencingToken { get; init; }
}

/// <summary>Request to change one leased message's visibility deadline.</summary>
public sealed record SqsVisibilityRequest
{
    public required string QueueUrl { get; init; }

    public required string ReceiptHandle { get; init; }

    public required long FencingToken { get; init; }

    public required TimeSpan VisibilityTimeout { get; init; }
}

/// <summary>
/// Raised when the transport cannot serve the operation (endpoint, credentials, throttling or a
/// provider failure). The adapter maps it to a typed <c>QueueUnavailable</c> result; the exception
/// text is never copied into a result or a log because it may contain request context.
/// </summary>
public sealed class SqsQueueUnavailableException : Exception
{
    public SqsQueueUnavailableException(string message)
        : base(message)
    {
    }
}