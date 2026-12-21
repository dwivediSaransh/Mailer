using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Ports;

namespace Mailer.Infrastructure;

/// <summary>
/// In-process local implementation of <see cref="IDispatchQueue"/> for local and fake tests.
/// It carries ids, hashes and timestamps only: no message body, recipient address or provider
/// value is stored, so nothing can leak into a lease, a completion or a log.
///
/// Semantics, per the port:
/// <list type="number">
/// <item>Enqueue is idempotent per <see cref="DispatchEnqueueRequest.DispatchKey"/>; a repeat
/// returns the original <c>DispatchId</c> with <see cref="DispatchEnqueueStatus.AlreadyEnqueued"/>
/// and does not alter the stored dispatch.</item>
/// <item>A claim is exclusive for its lease duration and carries a monotonic fencing token.
/// An expired lease is released and re-claimed with a new token (at-least-once redelivery).</item>
/// <item>A completion with a stale lease or fencing token is
/// <see cref="DispatchCompletionStatus.LeaseFenced"/> and is never applied. A duplicate
/// acknowledgement of an already completed dispatch is
/// <see cref="DispatchCompletionStatus.AlreadyCompleted"/> and changes nothing.</item>
/// <item><see cref="SubmissionOutcome.Unknown"/> is recorded as ambiguous and is terminal for
/// that dispatch: the queue never requeues it and never authorizes a blind resend or failover.</item>
/// <item>The queue never retries and never reroutes. A transient outcome is recorded; a retry is
/// a new attempt with a new dispatch key, which becomes a new dispatch.</item>
/// </list>
/// </summary>
/// <remarks>
/// This is a local test double, so state lives in memory and is lost when the process exits.
/// It is deliberately not durable across restarts; durable queue storage belongs to the
/// persistence/worker implementation, which this story does not own.
/// </remarks>
public sealed class LocalDispatchQueue : IDispatchQueue
{
    private readonly object _gate = new();
    private readonly Func<DateTimeOffset> _clock;
    private readonly Dictionary<string, DispatchEntry> _entriesByKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DispatchEntry> _entriesById = new(StringComparer.Ordinal);
    private readonly List<string> _fifo = new();

    /// <summary>
    /// Creates a queue. The clock is injectable so lease expiry and <c>NotBefore</c> deferral can
    /// be tested deterministically instead of sleeping.
    /// </summary>
    public LocalDispatchQueue(Func<DateTimeOffset>? clock = null) =>
        _clock = clock ?? (() => DateTimeOffset.UtcNow);

    /// <summary>Number of dispatches enqueued, including completed and fenced ones.</summary>
    public int DispatchCount
    {
        get
        {
            lock (_gate)
            {
                return _fifo.Count;
            }
        }
    }

    public Task<DispatchEnqueueResult> EnqueueAsync(
        DispatchEnqueueRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);

        RequireId(request.DispatchKey, nameof(request.DispatchKey));
        RequireId(request.TenantId, nameof(request.TenantId));
        RequireId(request.MessageId, nameof(request.MessageId));
        RequireId(request.AttemptId, nameof(request.AttemptId));
        RequireId(request.RouteVersionId, nameof(request.RouteVersionId));
        RequireId(request.RecipientId, nameof(request.RecipientId));
        RequireId(request.ContentHash, nameof(request.ContentHash));

        string dispatchId = Guid.NewGuid().ToString("N");

        lock (_gate)
        {
            if (_entriesByKey.TryGetValue(request.DispatchKey, out DispatchEntry? existing))
            {
                return Task.FromResult(new DispatchEnqueueResult
                {
                    Status = DispatchEnqueueStatus.AlreadyEnqueued,
                    DispatchId = existing.DispatchId,
                    Reason = "The dispatch key is already enqueued; the original id is returned unchanged."
                });
            }

            DispatchEntry entry = new()
            {
                Request = request,
                DispatchId = dispatchId,
                NextFencingToken = 1
            };

            _entriesByKey[request.DispatchKey] = entry;
            _entriesById[dispatchId] = entry;
            _fifo.Add(dispatchId);

            return Task.FromResult(new DispatchEnqueueResult
            {
                Status = DispatchEnqueueStatus.Enqueued,
                DispatchId = dispatchId
            });
        }
    }

    public Task<DispatchClaimResult> ClaimAsync(
        string tenantId,
        string leaseOwner,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(tenantId))
        {
            return Task.FromResult<DispatchClaimResult>(RejectedClaim("tenantId is required."));
        }

        if (string.IsNullOrWhiteSpace(leaseOwner))
        {
            return Task.FromResult<DispatchClaimResult>(RejectedClaim("leaseOwner is required."));
        }

        if (leaseDuration <= TimeSpan.Zero)
        {
            return Task.FromResult<DispatchClaimResult>(RejectedClaim("leaseDuration must be positive."));
        }

        lock (_gate)
        {
            DateTimeOffset now = _clock();

            foreach (string dispatchId in _fifo)
            {
                DispatchEntry entry = _entriesById[dispatchId];

                // Terminal outcomes (including Unknown) are never requeued by the queue.
                if (entry.Completion is not null)
                {
                    continue;
                }

                if (!string.Equals(entry.Request.TenantId, tenantId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (entry.Request.NotBefore > now)
                {
                    continue;
                }

                // A live lease is exclusive; an expired one is released and re-claimed below.
                if (entry.Lease is { } current && current.ExpiresAt > now)
                {
                    continue;
                }

                DispatchLease lease = new()
                {
                    DispatchId = entry.DispatchId,
                    LeaseId = Guid.NewGuid().ToString("N"),
                    FencingToken = entry.NextFencingToken++,
                    AttemptId = entry.Request.AttemptId,
                    RouteVersionId = entry.Request.RouteVersionId,
                    ExpiresAt = now + leaseDuration
                };

                entry.Lease = lease;

                return Task.FromResult<DispatchClaimResult>(new DispatchClaimResult
                {
                    Status = DispatchClaimStatus.Claimed,
                    Lease = lease
                });
            }

            return Task.FromResult<DispatchClaimResult>(new DispatchClaimResult
            {
                Status = DispatchClaimStatus.LeaseUnavailable,
                Reason = "No dispatch is claimable for this tenant right now."
            });
        }
    }

    public Task<DispatchCompletionResult> CompleteAsync(
        DispatchCompletionRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);

        string dispatchId = request.DispatchId ?? string.Empty;

        if (string.IsNullOrWhiteSpace(dispatchId))
        {
            return Task.FromResult(new DispatchCompletionResult
            {
                Status = DispatchCompletionStatus.Rejected,
                DispatchId = dispatchId,
                Reason = "DispatchId is required."
            });
        }

        lock (_gate)
        {
            if (!_entriesById.TryGetValue(dispatchId, out DispatchEntry? entry))
            {
                return Task.FromResult(new DispatchCompletionResult
                {
                    Status = DispatchCompletionStatus.Rejected,
                    DispatchId = dispatchId,
                    Reason = "Unknown dispatch id."
                });
            }

            if (entry.Completion is not null)
            {
                return Task.FromResult(new DispatchCompletionResult
                {
                    Status = DispatchCompletionStatus.AlreadyCompleted,
                    DispatchId = dispatchId,
                    Reason = "The dispatch already has a recorded outcome; the duplicate acknowledgement was ignored."
                });
            }

            if (entry.Lease is not { } lease
                || lease.ExpiresAt <= _clock()
                || lease.LeaseId != request.LeaseId
                || lease.FencingToken != request.FencingToken)
            {
                return Task.FromResult(new DispatchCompletionResult
                {
                    Status = DispatchCompletionStatus.LeaseFenced,
                    DispatchId = dispatchId,
                    Reason = "The lease or fencing token is stale; the outcome was not applied."
                });
            }

            entry.Outcome = request.Outcome;
            entry.ReceiptId = request.TransportReceiptId;
            entry.Completion = DispatchCompletionStatus.Recorded;

            return Task.FromResult(new DispatchCompletionResult
            {
                Status = DispatchCompletionStatus.Recorded,
                DispatchId = dispatchId
            });
        }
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

    private sealed class DispatchEntry
    {
        public required DispatchEnqueueRequest Request { get; init; }

        public required string DispatchId { get; init; }

        public long NextFencingToken { get; set; } = 1;

        public DispatchLease? Lease { get; set; }

        public SubmissionOutcome? Outcome { get; set; }

        public string? ReceiptId { get; set; }

        public DispatchCompletionStatus? Completion { get; set; }
    }
}