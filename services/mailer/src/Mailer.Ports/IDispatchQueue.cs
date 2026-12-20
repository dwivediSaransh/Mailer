using System;
using System.Threading;
using System.Threading.Tasks;

namespace Mailer.Ports;

/// <summary>
/// Outcome of enqueueing one dispatch attempt. The queue carries ids only: no message body,
/// recipient address or provider value crosses this port.
/// </summary>
public enum DispatchEnqueueStatus
{
    Enqueued,
    AlreadyEnqueued,
    Rejected,
    QueueUnavailable
}

/// <summary>One dispatch request to persist. The key makes retries of the enqueue idempotent.</summary>
public sealed record DispatchEnqueueRequest
{
    /// <summary>Idempotency key derived by the caller from tenant, message, attempt and route version.</summary>
    public required string DispatchKey { get; init; }

    public required string TenantId { get; init; }

    public required string MessageId { get; init; }

    public required string AttemptId { get; init; }

    /// <summary>Immutable route version this attempt must use; the queue never reroutes silently.</summary>
    public required string RouteVersionId { get; init; }

    public required string RecipientId { get; init; }

    public required string ContentHash { get; init; }

    /// <summary>Earliest time the dispatch may be claimed; a future value yields no lease.</summary>
    public required DateTimeOffset NotBefore { get; init; }
}

/// <summary>Result of an enqueue. A repeat key is not an error and must return the same id.</summary>
public sealed record DispatchEnqueueResult
{
    public required DispatchEnqueueStatus Status { get; init; }

    public required string DispatchId { get; init; }

    public string? Reason { get; init; }
}

/// <summary>Outcome of claiming one dispatch for a leased worker.</summary>
public enum DispatchClaimStatus
{
    Claimed,
    LeaseUnavailable,
    QueueUnavailable,
    Rejected
}

/// <summary>A fenced, expiring lease on exactly one dispatch. The fencing token guards completion.</summary>
public sealed record DispatchLease
{
    public required string DispatchId { get; init; }

    public required string LeaseId { get; init; }

    /// <summary>Monotonic per dispatch; a completion with an older token is fenced off.</summary>
    public required long FencingToken { get; init; }

    public required string AttemptId { get; init; }

    public required string RouteVersionId { get; init; }

    public required DateTimeOffset ExpiresAt { get; init; }
}

/// <summary>Result of a claim. No lease means the dispatch is not available to this worker.</summary>
public sealed record DispatchClaimResult
{
    public required DispatchClaimStatus Status { get; init; }

    public DispatchLease? Lease { get; init; }

    public string? Reason { get; init; }
}

/// <summary>Outcome of completing a leased dispatch.</summary>
public enum DispatchCompletionStatus
{
    Recorded,
    AlreadyCompleted,
    LeaseFenced,
    Rejected,
    QueueUnavailable
}

/// <summary>Completion evidence for one leased dispatch. The outcome is typed, never a bool.</summary>
public sealed record DispatchCompletionRequest
{
    public required string DispatchId { get; init; }

    public required string LeaseId { get; init; }

    public required long FencingToken { get; init; }

    public required SubmissionOutcome Outcome { get; init; }

    /// <summary>Opaque transport receipt, only for AcceptedByTransport.</summary>
    public string? TransportReceiptId { get; init; }

    public string? ProviderDiagnostic { get; init; }
}

/// <summary>Result of a completion. Unknown is terminal for the lease and never requeues blindly.</summary>
public sealed record DispatchCompletionResult
{
    public required DispatchCompletionStatus Status { get; init; }

    public required string DispatchId { get; init; }

    public string? Reason { get; init; }
}

/// <summary>
/// At-least-once dispatch queue with ids only, a durable fenced lease and immutable route
/// versions. The queue must not hold payloads and must not decide policy, admission or
/// delivery: the worker performs the final admission checks before one transport call.
///
/// Semantics an adapter must implement:
/// <list type="number">
/// <item>Enqueue is idempotent per <see cref="DispatchEnqueueRequest.DispatchKey"/>; a repeat
/// returns the original <c>DispatchId</c> with <see cref="DispatchEnqueueStatus.AlreadyEnqueued"/>.</item>
/// <item>A claim is exclusive for its lease duration and carries a monotonic fencing token.
/// A completion with a stale token or lease is fenced, never applied.</item>
/// <item>A crash or timeout after a possible handoff surfaces as
/// <see cref="SubmissionOutcome.Unknown"/>; completing with Unknown records the ambiguity,
/// does not requeue the dispatch and does not authorize a blind resend or failover.</item>
/// <item>Only proven preacceptance transient outcomes may be retried, and only under caps
/// and the attempt expiry; the queue itself never retries.</item>
/// </list>
/// </summary>
public interface IDispatchQueue
{
    /// <summary>Persists one dispatch attempt idempotently. Returns the existing id on a repeat key.</summary>
    Task<DispatchEnqueueResult> EnqueueAsync(
        DispatchEnqueueRequest request,
        CancellationToken cancellationToken);

    /// <summary>
    /// Claims the next available dispatch for this owner, fencing out expired leases and
    /// dispatches disabled by their <c>NotBefore</c> time. Returns no lease when nothing is
    /// claimable; it never skips a dispatch by guessing an attempt.
    /// </summary>
    Task<DispatchClaimResult> ClaimAsync(
        string tenantId,
        string leaseOwner,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken);

    /// <summary>
    /// Records the typed outcome against the fenced lease. A stale lease is fenced off;
    /// Unknown is recorded as ambiguous and terminal for that dispatch.
    /// </summary>
    Task<DispatchCompletionResult> CompleteAsync(
        DispatchCompletionRequest request,
        CancellationToken cancellationToken);
}