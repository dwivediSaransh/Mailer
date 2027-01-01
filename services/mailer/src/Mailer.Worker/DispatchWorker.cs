using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Dispatch;
using Mailer.Application.Routing;
using Mailer.Domain.Routing;
using Mailer.Domain.Tenancy;
using Mailer.Ports;

namespace Mailer.Worker;

/// <summary>
/// The immutable attempt a worker may hand off: only ids, the pinned route and scope, the single
/// recipient and the rendered content cross here. No credential, provider configuration or
/// mutable state is carried; the snapshot is read once per attempt and never re-read for a second
/// handoff.
/// </summary>
public sealed record AttemptSnapshot(
    Guid AttemptId,
    string TenantId,
    string MessageId,
    string SenderIdentityId,
    string RecipientId,
    string Recipient,
    string ContentRef,
    string ContentHash,
    byte[] RenderedMime,
    DateTimeOffset ExpiresAt,
    RouteVersion Route,
    Scope Scope,
    int AttemptNumber,
    DateTimeOffset RetryExpiresAt);

/// <summary>Result of durably reserving an open lease immediately before transport submission.</summary>
public sealed record AttemptSubmitFenceResult(bool IsReserved, string? Reason = null);

/// <summary>
/// Durable pre-transport fence port. Reserving must commit outside any settlement transaction
/// before the transport boundary is crossed.
/// </summary>
public interface IAttemptSubmitFence
{
    Task<AttemptSubmitFenceResult> ReserveForSubmitAsync(
        Guid attemptId,
        string leaseOwner,
        long fence,
        DateTimeOffset now,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// The immutable snapshot port. The composition root adapts the durable attempt row to it; the
/// worker never reads the database directly and never re-reads the snapshot after a handoff.
/// </summary>
public interface IAttemptSnapshotStore
{
    Task<AttemptSnapshot?> LoadAsync(Guid attemptId, CancellationToken cancellationToken = default);
}

/// <summary>
/// One dispatch pass the worker may run: which attempt, whose lease, and how long the lease is
/// held for this pass. The lease owner and fence always come from the claim, never from the item.
/// </summary>
public sealed record DispatchWorkItem(
    Guid AttemptId,
    string LeaseOwner,
    TimeSpan LeaseDuration,
    DateTimeOffset? AbsoluteLeaseDeadline = null);

/// <summary>
/// The terminal state a dispatch pass reached. Every state except <see cref="NotLeased"/>,
/// <see cref="SnapshotUnavailable"/> and <see cref="Denied"/> reflects a typed persisted outcome
/// or an explicit decision that no reauthorization was granted.
/// </summary>
public enum DispatchWorkerStatus
{
    /// <summary>The input was unusable; nothing was claimed, read or written.</summary>
    Rejected = 0,

    /// <summary>No lease was granted, so nothing was handed off and nothing was written.</summary>
    NotLeased,

    /// <summary>The lease was held but no immutable snapshot existed; nothing was handed off.</summary>
    SnapshotUnavailable,

    /// <summary>Final admission refused the pinned route, lease or recipient; no transport call and no write.</summary>
    Denied,

    /// <summary>The transport accepted the handoff; the attempt is terminal and is never requeued.</summary>
    Accepted,

    /// <summary>The handoff is ambiguous; the attempt is quarantined as Unknown and is never requeued.</summary>
    Unknown,

    /// <summary>No reauthorization was granted; the attempt is settled or the budget is exhausted.</summary>
    DoNotRetry,

    /// <summary>The record was contradictory; escalate for review.</summary>
    EscalatedForReview,

    /// <summary>The typed outcome could not be persisted; the lease is fenced off and nothing is requeued.</summary>
    OutcomeNotPersisted,
}

/// <summary>
/// The outcome of one dispatch pass. <see cref="TransportCalls"/> is the number of transport
/// submissions actually made, so a caller can prove that exactly one happened on an attempt that
/// was handed off and zero on every refusal. <see cref="Transition"/> is the typed transition the
/// outcome service decided, and <see cref="Retry"/> is present only when that decision authorized
/// a next attempt (never produced by this worker, which never grants resend authorization).
/// <see cref="NewlyRecordedTransportReceiptId"/> is populated only when the current submission
/// produced a new matching durable Accepted outcome.
/// </summary>
public sealed record DispatchWorkerResult(
    DispatchWorkerStatus Status,
    Guid AttemptId,
    long? Fence,
    string? LeaseOwner,
    string Reason,
    int TransportCalls,
    AttemptTransitionKind? Transition = null,
    RetrySchedulePlan? Retry = null,
    PersistedAttemptEvidence? Evidence = null,
    string? NewlyRecordedTransportReceiptId = null)
{
    /// <summary>True when the transport was invoked at all.</summary>
    public bool TransportAttempted => TransportCalls > 0;

    /// <summary>True when the attempt is terminal and must not be leased or requeued again.</summary>
    public bool Terminal =>
        Status is DispatchWorkerStatus.Accepted
            or DispatchWorkerStatus.Unknown
            or DispatchWorkerStatus.DoNotRetry
            or DispatchWorkerStatus.EscalatedForReview;

    /// <summary>True when a next attempt was scheduled; never true for this worker's decisions.</summary>
    public bool ReauthorizationAllowed => Retry is not null && Retry.IsRetry;
}

/// <summary>
/// The dispatch worker handoff: claim the attempt lease, load its immutable snapshot, authorize
/// it exactly once, make exactly one transport submission, and persist the typed outcome.
///
/// The ordering is the contract:
/// <list type="number">
/// <item>The lease is claimed first with a fence; every later step uses that fence and owner, so a
/// takeover cannot interleave.</item>
/// <item>The immutable snapshot is loaded once. It supplies the pinned route, scope and recipient
/// used for admission and the submission; no other route or recipient is ever considered.</item>
/// <item>Admission is evaluated exactly once per pass. A denial returns no route and no lease
/// expiry from the admission port, so the worker cannot fall back, and it writes nothing: a refusal
/// is not a terminal outcome and never reauthorizes.</item>
/// <item>The transport is invoked at most once per pass. There is no retry loop, no second submission
/// and no requeue inside the worker.</item>
/// <item>The typed outcome is persisted through the outcome store, which closes the lease with the
/// same fence. <see cref="SubmissionOutcome.Unknown"/> and any ambiguous transport failure become a
/// terminal Unknown that is quarantined; <see cref="SubmissionOutcome.NotAcceptedTransient"/> without
/// explicit resend authorization becomes DoNotRetry. A resend flag is never set by the worker, so an
/// ambiguous handoff can never be retried by this path.</item>
/// </list>
/// A transport exception is not a proven preacceptance failure, so it is treated as ambiguous and
/// quarantined as Unknown rather than retried.
/// </summary>
public sealed class DispatchWorker
{
    private readonly IAttemptLeaseStore _leases;
    private readonly IAttemptSnapshotStore _snapshots;
    private readonly IDispatchAdmissionStore _admission;
    private readonly IEmailTransport _transport;
    private readonly IAttemptOutcomeStore _outcomes;
    private readonly RoutePauseService _pauses;
    private readonly RouteHealthService _health;
    private readonly TimeProvider _clock;
    private readonly IAttemptSubmitFence? _submitFence;

    /// <summary>
    /// Creates a worker for one composition root.
    /// </summary>
    /// <exception cref="ArgumentNullException">A dependency is null.</exception>
    public DispatchWorker(
        IAttemptLeaseStore leases,
        IAttemptSnapshotStore snapshots,
        IDispatchAdmissionStore admission,
        IEmailTransport transport,
        IAttemptOutcomeStore outcomes,
        RoutePauseService pauses,
        RouteHealthService health,
        TimeProvider clock,
        IAttemptSubmitFence? submitFence = null)
    {
        _leases = leases ?? throw new ArgumentNullException(nameof(leases));
        _snapshots = snapshots ?? throw new ArgumentNullException(nameof(snapshots));
        _admission = admission ?? throw new ArgumentNullException(nameof(admission));
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _outcomes = outcomes ?? throw new ArgumentNullException(nameof(outcomes));
        _pauses = pauses ?? throw new ArgumentNullException(nameof(pauses));
        _health = health ?? throw new ArgumentNullException(nameof(health));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _submitFence = submitFence;
    }

    /// <summary>
    /// Runs one handoff pass. Returns <see cref="DispatchWorkerStatus.NotLeased"/> when the lease
    /// was not granted, <see cref="DispatchWorkerStatus.SnapshotUnavailable"/> when the immutable
    /// snapshot is missing, <see cref="DispatchWorkerStatus.Denied"/> when admission refused, and
    /// otherwise the persisted typed outcome. No path submits twice and no path requeues.
    /// </summary>
    public async Task<DispatchWorkerResult> RunOnceAsync(
        DispatchWorkItem item,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);

        if (item.AttemptId == Guid.Empty)
        {
            return Rejected(item, "The attempt id is required; nothing was claimed, read or written.");
        }

        if (string.IsNullOrWhiteSpace(item.LeaseOwner) || item.LeaseOwner != item.LeaseOwner.Trim()
            || item.LeaseOwner.Any(char.IsWhiteSpace))
        {
            return Rejected(item, "The lease owner is empty, padded or contains whitespace; nothing was claimed, read or written.");
        }

        if (item.LeaseDuration <= TimeSpan.Zero)
        {
            return Rejected(item, "The lease duration must be positive; nothing was claimed, read or written.");
        }

        if (item.AbsoluteLeaseDeadline is { } explicitDeadline && explicitDeadline == default)
        {
            return Rejected(item, "The absolute lease deadline cannot be default; nothing was claimed, read or written.");
        }

        DateTimeOffset now = _clock.GetUtcNow();
        TimeSpan effectiveLeaseDuration = item.LeaseDuration;
        if (item.AbsoluteLeaseDeadline is { } absoluteDeadline)
        {
            TimeSpan remaining = absoluteDeadline - now;
            if (remaining <= TimeSpan.Zero)
            {
                return new DispatchWorkerResult(
                    DispatchWorkerStatus.NotLeased,
                    item.AttemptId,
                    null,
                    null,
                    "The absolute broker lease deadline has already elapsed; nothing was claimed, handed off or written.",
                    0);
            }

            if (remaining < effectiveLeaseDuration)
            {
                effectiveLeaseDuration = remaining;
            }
        }

        var claim = await _leases
            .ClaimAsync(item.AttemptId, item.LeaseOwner, effectiveLeaseDuration, now, cancellationToken)
            .ConfigureAwait(false);

        if (!claim.IsTaken || claim.Lease is null)
        {
            return new DispatchWorkerResult(
                DispatchWorkerStatus.NotLeased,
                item.AttemptId,
                null,
                null,
                claim.Reason ?? "The attempt lease was not granted; nothing was handed off or written.",
                0);
        }

        AttemptLeaseSnapshot lease = claim.Lease;

        AttemptSnapshot? snapshot = await _snapshots
            .LoadAsync(item.AttemptId, cancellationToken)
            .ConfigureAwait(false);

        if (snapshot is null)
        {
            // No immutable snapshot means the handoff cannot be authorized or built. The lease
            // stays with the worker until it expires; the recovery pass quarantines it if the
            // process dies, and no terminal outcome is invented here.
            return new DispatchWorkerResult(
                DispatchWorkerStatus.SnapshotUnavailable,
                item.AttemptId,
                lease.Fence,
                lease.LeaseOwner,
                "No immutable attempt snapshot was available, so nothing was handed off or written.",
                0);
        }

        AdmissionRequest admissionRequest = new(
            item.AttemptId,
            lease.LeaseOwner,
            lease.Fence,
            snapshot.Route,
            snapshot.Scope,
            snapshot.Recipient);

        AdmissionDecision admission = await DispatchAdmission
            .EvaluateAsync(admissionRequest, _admission, _pauses, _health, _clock, cancellationToken)
            .ConfigureAwait(false);

        if (!admission.IsAllowed || admission.Route is null)
        {
            return new DispatchWorkerResult(
                DispatchWorkerStatus.Denied,
                item.AttemptId,
                lease.Fence,
                lease.LeaseOwner,
                admission.AuditReason,
                0);
        }

        if (_submitFence is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();

            DateTimeOffset effectiveDeadline = EarliestDeadline(
                lease.LeaseExpiresAt,
                snapshot.ExpiresAt,
                snapshot.RetryExpiresAt,
                admission.LeaseExpiresAt,
                item.AbsoluteLeaseDeadline);

            DateTimeOffset beforeReserveNow = _clock.GetUtcNow();
            if (beforeReserveNow >= effectiveDeadline)
            {
                return new DispatchWorkerResult(
                    DispatchWorkerStatus.Denied,
                    item.AttemptId,
                    lease.Fence,
                    lease.LeaseOwner,
                    "The dispatch deadline or attempt eligibility expired before the durable submit fence could be reserved; nothing was sent.",
                    0);
            }

            AttemptSubmitFenceResult reservation = await _submitFence
                .ReserveForSubmitAsync(item.AttemptId, lease.LeaseOwner, lease.Fence, beforeReserveNow, cancellationToken)
                .ConfigureAwait(false);

            if (!reservation.IsReserved)
            {
                return new DispatchWorkerResult(
                    DispatchWorkerStatus.Denied,
                    item.AttemptId,
                    lease.Fence,
                    lease.LeaseOwner,
                    reservation.Reason ?? "The durable submit fence could not be reserved; nothing was sent.",
                    0);
            }

            cancellationToken.ThrowIfCancellationRequested();

            DateTimeOffset afterReserveNow = _clock.GetUtcNow();
            if (afterReserveNow >= effectiveDeadline)
            {
                return new DispatchWorkerResult(
                    DispatchWorkerStatus.Denied,
                    item.AttemptId,
                    lease.Fence,
                    lease.LeaseOwner,
                    "The dispatch deadline or attempt eligibility expired during submit-fence acknowledgement; transport was not started.",
                    0);
            }
        }

        TransportSubmission submission = BuildSubmission(snapshot, item.AttemptId);

        SubmissionResult result;
        try
        {
            result = await _transport.SubmitAsync(submission, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A throwing transport is not a proven preacceptance failure, so the handoff is
            // ambiguous. Quarantine it as Unknown instead of retrying or assuming success.
            result = new SubmissionResult
            {
                Outcome = SubmissionOutcome.Unknown,
                TransportInstanceId = admission.Route.InstanceId,
                ProviderDiagnostic = $"the transport threw {exception.GetType().Name} before a typed result; the handoff is ambiguous"
            };
        }

        AttemptOutcomeObservation observation = new(
            item.AttemptId,
            lease.Fence,
            lease.LeaseOwner,
            _clock.GetUtcNow(),
            snapshot.AttemptNumber,
            result,
            ResendAuthorized: false,
            snapshot.RetryExpiresAt);

        AttemptOutcomeTransition transition = await AttemptOutcomeService
            .ApplyAsync(observation, _outcomes, _clock, Random.Shared, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        return MapTransition(transition, item.AttemptId, lease, result);
    }

    private static DispatchWorkerResult MapTransition(
        AttemptOutcomeTransition transition,
        Guid attemptId,
        AttemptLeaseSnapshot lease,
        SubmissionResult result)
    {
        int calls = result is null ? 0 : 1;

        return transition.Kind switch
        {
            AttemptTransitionKind.PersistAccepted => new DispatchWorkerResult(
                DispatchWorkerStatus.Accepted,
                attemptId,
                lease.Fence,
                lease.LeaseOwner,
                transition.Reason,
                calls,
                AttemptTransitionKind.PersistAccepted,
                Evidence: transition.Evidence,
                NewlyRecordedTransportReceiptId: ResolveNewlyRecordedTransportReceiptId(transition, attemptId, lease)),

            AttemptTransitionKind.PersistUnknown => new DispatchWorkerResult(
                DispatchWorkerStatus.Unknown,
                attemptId,
                lease.Fence,
                lease.LeaseOwner,
                transition.Reason,
                calls,
                AttemptTransitionKind.PersistUnknown,
                Evidence: transition.Evidence),

            AttemptTransitionKind.Retry => new DispatchWorkerResult(
                DispatchWorkerStatus.DoNotRetry,
                attemptId,
                lease.Fence,
                lease.LeaseOwner,
                "The outcome service proposed a next attempt, but the worker never grants resend authorization, so no retry was performed and nothing was requeued.",
                calls,
                AttemptTransitionKind.Retry,
                Retry: transition.Retry),

            AttemptTransitionKind.DoNotRetry => new DispatchWorkerResult(
                DispatchWorkerStatus.DoNotRetry,
                attemptId,
                lease.Fence,
                lease.LeaseOwner,
                transition.Reason,
                calls,
                AttemptTransitionKind.DoNotRetry),

            AttemptTransitionKind.EscalateForReview => new DispatchWorkerResult(
                DispatchWorkerStatus.EscalatedForReview,
                attemptId,
                lease.Fence,
                lease.LeaseOwner,
                transition.Reason,
                calls,
                AttemptTransitionKind.EscalateForReview),

            _ => new DispatchWorkerResult(
                DispatchWorkerStatus.OutcomeNotPersisted,
                attemptId,
                lease.Fence,
                lease.LeaseOwner,
                transition.Reason,
                calls,
                AttemptTransitionKind.Rejected),
        };
    }

    private static string? ResolveNewlyRecordedTransportReceiptId(
        AttemptOutcomeTransition transition,
        Guid attemptId,
        AttemptLeaseSnapshot lease)
    {
        if (string.IsNullOrWhiteSpace(transition.NewlyRecordedTransportReceiptId)
            || transition.AttemptId != attemptId
            || transition.Fence != lease.Fence
            || transition.Evidence is null
            || transition.Evidence.Outcome != PersistedAttemptOutcome.AcceptedByTransport
            || transition.Evidence.AttemptId != attemptId
            || transition.Evidence.Fence != lease.Fence
            || transition.Result.Outcome != SubmissionOutcome.AcceptedByTransport
            || !string.Equals(transition.Result.TransportReceiptId, transition.NewlyRecordedTransportReceiptId, StringComparison.Ordinal))
        {
            return null;
        }

        return transition.NewlyRecordedTransportReceiptId;
    }

    private static DispatchWorkerResult Rejected(DispatchWorkItem item, string reason) =>
        new(DispatchWorkerStatus.Rejected, item.AttemptId, null, null, reason, 0);

    private static DateTimeOffset EarliestDeadline(
        DateTimeOffset leaseExpiresAt,
        DateTimeOffset payloadExpiresAt,
        DateTimeOffset retryExpiresAt,
        DateTimeOffset? admissionExpiresAt,
        DateTimeOffset? absoluteDeadline)
    {
        DateTimeOffset earliest = leaseExpiresAt;
        if (payloadExpiresAt < earliest)
        {
            earliest = payloadExpiresAt;
        }

        if (retryExpiresAt < earliest)
        {
            earliest = retryExpiresAt;
        }

        if (admissionExpiresAt is { } admission && admission < earliest)
        {
            earliest = admission;
        }

        if (absoluteDeadline is { } broker && broker < earliest)
        {
            earliest = broker;
        }

        return earliest;
    }

    private static TransportSubmission BuildSubmission(AttemptSnapshot snapshot, Guid attemptId) =>
        new()
        {
            TenantId = snapshot.TenantId,
            MessageId = snapshot.MessageId,
            AttemptId = attemptId.ToString("N", CultureInfo.InvariantCulture),
            RouteVersionId = snapshot.Route.Id.Value,
            SenderIdentityId = snapshot.SenderIdentityId,
            Recipient = new TransportRecipient
            {
                RecipientId = snapshot.RecipientId,
                Address = snapshot.Recipient
            },
            ContentRef = snapshot.ContentRef,
            ContentHash = snapshot.ContentHash,
            RenderedMime = snapshot.RenderedMime,
            ExpiresAt = snapshot.ExpiresAt,
            Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["correlation_id"] = attemptId.ToString("N", CultureInfo.InvariantCulture)
            }
        };
}