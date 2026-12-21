using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Ports;

namespace Mailer.Worker;

/// <summary>
/// Worker-side view of one durable outbox dispatch. The worker project must not reference the
/// PostgreSQL persistence assembly, so the relay depends on this narrow port; the composition
/// root adapts the durable store to it. All values are ids, timestamps and a hash only.
/// </summary>
public sealed record OutboxDispatch(
    Guid DispatchId,
    Guid MessageId,
    Guid RecipientId,
    int Sequence,
    DateTimeOffset AvailableAt);

/// <summary>A dispatch leased to one worker for a bounded window.</summary>
public sealed record OutboxClaim(
    OutboxDispatch Dispatch,
    string LeaseOwner,
    Guid LeaseId,
    DateTimeOffset LeaseExpiresAt);

public enum OutboxClaimStatus
{
    Claimed,
    NotAvailable,
    Rejected
}

/// <summary>Result of claiming one dispatch. A claim carries ids only.</summary>
public sealed record OutboxClaimResult(
    OutboxClaimStatus Status,
    OutboxClaim? Claim,
    string? Reason)
{
    public bool IsClaimed => Status == OutboxClaimStatus.Claimed && Claim is not null;
}

public enum OutboxCompletionStatus
{
    Recorded,
    AlreadyRecorded,
    LeaseLost,
    Rejected
}

/// <summary>Result of recording the sent outcome of a leased dispatch.</summary>
public sealed record OutboxCompletionResult(
    OutboxCompletionStatus Status,
    Guid DispatchId,
    string? Reason)
{
    public bool IsRecorded => Status == OutboxCompletionStatus.Recorded;
}

/// <summary>
/// The store operations the relay needs: claim one due dispatch and record its sent outcome
/// only after the queue acknowledged the publish. A duplicate or stale completion is reported,
/// never applied, and never authorizes a resend.
/// </summary>
public interface IOutboxDispatchStore
{
    Task<OutboxClaimResult> ClaimAsync(
        string tenantId,
        string leaseOwner,
        TimeSpan leaseDuration,
        DateTimeOffset now,
        CancellationToken cancellationToken = default);

    Task<OutboxCompletionResult> CompleteSentAsync(
        Guid dispatchId,
        Guid leaseId,
        DateTimeOffset now,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// One tick of the outbox relay: claim a due dispatch, publish its ids to the dispatch queue,
/// and only then mark the durable dispatch sent.
///
/// Ordering is the whole contract: the outbox row is claimed durably first, the queue receives
/// an id-only notification, and the completion write happens after that acknowledgement. A
/// crash after the publish but before the completion leaves the row in-progress with a live or
/// expired lease, so no second logical dispatch exists; a repeat publish with the same derived
/// key returns the original queue id instead of creating a second notification. The queue never
/// decides policy or delivery, and the relay never retries a published dispatch or requeues an
/// ambiguous outcome.
/// </summary>
public sealed class OutboxRelay
{
    private readonly IOutboxDispatchStore _store;
    private readonly IDispatchQueue _queue;
    private readonly string _tenantId;
    private readonly string _leaseOwner;
    private readonly TimeSpan _leaseDuration;
    private readonly string _routeVersionId;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Creates a relay for one tenant and worker lease.
    /// </summary>
    /// <param name="store">The durable claim/complete port, adapted by the composition root.</param>
    /// <param name="queue">The at-least-once id-only dispatch queue (SQS or local fake).</param>
    /// <param name="tenantId">The tenant scope this relay dispatches for.</param>
    /// <param name="leaseOwner">The stable owner name for this worker's leases.</param>
    /// <param name="leaseDuration">How long a claim stays exclusive; must be positive.</param>
    /// <param name="routeVersionId">The immutable route version every published attempt uses.</param>
    /// <exception cref="ArgumentException">A scope/owner/route value is blank or the lease is not positive.</exception>
    public OutboxRelay(
        IOutboxDispatchStore store,
        IDispatchQueue queue,
        string tenantId,
        string leaseOwner,
        TimeSpan leaseDuration,
        string routeVersionId,
        TimeProvider? timeProvider = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));

        if (string.IsNullOrWhiteSpace(tenantId))
        {
            throw new ArgumentException("A relay requires a non-empty tenant scope.", nameof(tenantId));
        }

        if (string.IsNullOrWhiteSpace(leaseOwner))
        {
            throw new ArgumentException("A relay requires a non-empty lease owner.", nameof(leaseOwner));
        }

        if (leaseDuration <= TimeSpan.Zero)
        {
            throw new ArgumentException("A relay lease duration must be positive.", nameof(leaseDuration));
        }

        if (string.IsNullOrWhiteSpace(routeVersionId))
        {
            throw new ArgumentException("A relay requires a non-empty route version.", nameof(routeVersionId));
        }

        _tenantId = tenantId;
        _leaseOwner = leaseOwner;
        _leaseDuration = leaseDuration;
        _routeVersionId = routeVersionId;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Runs one pass: claims one due dispatch, publishes it, and completes it only after the
    /// queue acknowledged the publish. Returns <see cref="OutboxRelayResult.Claimed"/> false
    /// when nothing was claimable, and reports a publish without a completion when the store
    /// refused the completion (duplicate acknowledgement, lost lease or unknown dispatch).
    /// </summary>
    public async Task<OutboxRelayResult> RunOnceAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var started = _timeProvider.GetTimestamp();
        var claimResult = await _store
            .ClaimAsync(_tenantId, _leaseOwner, _leaseDuration, now, cancellationToken)
            .ConfigureAwait(false);

        if (!claimResult.IsClaimed || claimResult.Claim is null)
        {
            return OutboxRelayResult.NoDispatch(claimResult.Reason);
        }

        var published = await PublishAsync(claimResult.Claim, cancellationToken).ConfigureAwait(false);

        if (published.Status is not (DispatchEnqueueStatus.Enqueued or DispatchEnqueueStatus.AlreadyEnqueued))
        {
            return OutboxRelayResult.PublishFailed(claimResult.Claim, published.Status, published.Reason);
        }

        var completion = await _store
            .CompleteSentAsync(claimResult.Claim.Dispatch.DispatchId, claimResult.Claim.LeaseId,
                now + _timeProvider.GetElapsedTime(started), cancellationToken)
            .ConfigureAwait(false);

        if (completion.IsRecorded)
        {
            return OutboxRelayResult.Succeeded(claimResult.Claim);
        }

        return OutboxRelayResult.PublishedNotCompleted(
            claimResult.Claim,
            $"The dispatch was published but the completion was {completion.Status}: {completion.Reason}");
    }

    /// <summary>
    /// Publishes one claimed dispatch to the queue as an id-only notification. The dispatch key
    /// is derived deterministically from the tenant, message, recipient and sequence, so a redelivery
    /// after a crash returns the original queue id instead of a second notification.
    /// </summary>
    public async Task<DispatchEnqueueResult> PublishAsync(
        OutboxClaim claim,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(claim);

        var request = BuildRequest(claim);
        return await _queue.EnqueueAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs the relay in a loop until the stopping token fires, pausing between passes.
    /// </summary>
    public async Task RunAsync(
        CancellationToken stoppingToken,
        TimeSpan pollInterval,
        CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, cancellationToken);

        while (!linked.IsCancellationRequested)
        {
            await RunOnceAsync(_timeProvider.GetUtcNow(), linked.Token).ConfigureAwait(false);

            try
            {
                await Task.Delay(pollInterval, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private DispatchEnqueueRequest BuildRequest(OutboxClaim claim)
    {
        var dispatch = claim.Dispatch;

        // Deterministic per logical dispatch: redelivery with the same claim cannot enqueue twice.
        var dispatchKey = string.Join(
            ':',
            _tenantId,
            dispatch.MessageId.ToString("N", CultureInfo.InvariantCulture),
            dispatch.RecipientId.ToString("N", CultureInfo.InvariantCulture),
            dispatch.Sequence.ToString(CultureInfo.InvariantCulture));

        // The outbox carries identity and scheduling only; this is a stable dispatch fingerprint,
        // never body content, and it stays identical across a crash and a redelivery.
        var fingerprint = SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join('|',
                _tenantId,
                dispatch.DispatchId.ToString("N", CultureInfo.InvariantCulture),
                dispatch.MessageId.ToString("N", CultureInfo.InvariantCulture),
                dispatch.RecipientId.ToString("N", CultureInfo.InvariantCulture),
                dispatch.Sequence.ToString(CultureInfo.InvariantCulture))));

        return new DispatchEnqueueRequest
        {
            DispatchKey = dispatchKey,
            TenantId = _tenantId,
            MessageId = dispatch.MessageId.ToString("N", CultureInfo.InvariantCulture),
            AttemptId = dispatch.DispatchId.ToString("N", CultureInfo.InvariantCulture),
            RouteVersionId = _routeVersionId,
            RecipientId = dispatch.RecipientId.ToString("N", CultureInfo.InvariantCulture),
            ContentHash = Convert.ToHexString(fingerprint),
            NotBefore = dispatch.AvailableAt
        };
    }
}

/// <summary>
/// Result of one relay pass. The claim is echoed so the caller can log or reconcile the exact
/// dispatch without guessing.
/// </summary>
public sealed record OutboxRelayResult(
    bool Claimed,
    bool Published,
    bool Completed,
    OutboxClaim? Claim,
    string? Reason)
{
    public static OutboxRelayResult NoDispatch(string? reason) =>
        new(false, false, false, null, reason);

    public static OutboxRelayResult PublishFailed(
        OutboxClaim claim,
        DispatchEnqueueStatus status,
        string? reason) =>
        new(true, false, false, claim, $"The queue did not acknowledge the dispatch ({status}): {reason}");

    public static OutboxRelayResult PublishedNotCompleted(OutboxClaim claim, string reason) =>
        new(true, true, false, claim, reason);

    public static OutboxRelayResult Succeeded(OutboxClaim claim) =>
        new(true, true, true, claim, null);
}