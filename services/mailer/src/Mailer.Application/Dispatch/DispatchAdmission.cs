using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Routing;
using Mailer.Domain.Routing;
using Mailer.Domain.Suppression;
using Mailer.Domain.Tenancy;

namespace Mailer.Application.Dispatch;

/// <summary>
/// Why one attempt was refused at final admission. Every denial is a refusal: it never licenses a
/// different route, a new fence or a requeue, and it never writes a terminal outcome.
/// </summary>
public enum AdmissionDenial
{
    /// <summary>No denial; the default member of this enum. Never returned for a refused admission.</summary>
    None = 0,

    /// <summary>An input is unusable, so the store was not read and nothing was written.</summary>
    RejectedInput,

    /// <summary>The attempt has no lease row; there is no fence to admit against.</summary>
    LeaseNotFound,

    /// <summary>The supplied owner or fence is not the current lease; a stale lease was refused.</summary>
    LeaseStale,

    /// <summary>The lease is expired at the evaluation time; a stale lease was refused.</summary>
    LeaseExpired,

    /// <summary>The lease is already terminal and must not be handed off again.</summary>
    AttemptTerminal,

    /// <summary>The route is missing, unpinned, disabled or belongs to a different scope.</summary>
    RouteNotPinned,

    /// <summary>The pinned route is disabled and must not be used.</summary>
    RouteDisabled,

    /// <summary>The pinned route is paused by an operator until it is resumed.</summary>
    RoutePaused,

    /// <summary>The pinned route's circuit is open and the recovery window has not elapsed.</summary>
    RouteCircuitOpen,

    /// <summary>The pinned route's circuit is half-open and a probe attempt is outstanding.</summary>
    RouteCircuitProbeInFlight,

    /// <summary>A confirmed suppression row blocks this recipient at this scope.</summary>
    RecipientSuppressed,

    /// <summary>The admission store could not be read; the admission fails closed.</summary>
    AdmissionUnavailable,
}

/// <summary>
/// Inputs for one final admission: the fenced attempt lease the worker holds, the immutable route
/// version it must use, the tenancy scope and the recipient. Only ids, the fence, the route version,
/// the scope and the recipient cross here; no content, credential or transport detail is carried.
/// </summary>
public sealed record AdmissionRequest(
    Guid AttemptId,
    string LeaseOwner,
    long Fence,
    RouteVersion Route,
    Scope Scope,
    string Recipient);

/// <summary>
/// The durable facts the admission decision needs: the locked lease row and the confirmed suppression
/// rows that apply to the recipient and scope. Both are read inside one transaction so the fence and
/// the suppression set are consistent with each other; the lease row lock is held until the snapshot
/// is committed.
/// </summary>
public sealed record AdmissionSnapshot(
    bool LeaseExists,
    string LeaseOwner,
    long Fence,
    DateTimeOffset LeaseExpiresAt,
    bool IsTerminal,
    IReadOnlyList<SuppressionRecord> SuppressionMatches);

/// <summary>
/// The port the admission service needs: one transactional read of the lease and the applicable
/// suppression rows. It has no write method, so an admission can never mutate the attempt or the
/// ledger by itself; the caller commits the handoff through its own fenced path.
/// </summary>
public interface IDispatchAdmissionStore
{
    Task<AdmissionSnapshot> ReadSnapshotAsync(
        AdmissionRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// The result of one final admission decision. An allowed decision carries exactly the pinned route
/// and the lease expiry the caller must not outlive; a denied decision carries no route and no lease
/// expiry, so a caller cannot accidentally use an allowed-looking result. <see cref="IsAllowed"/> is
/// true only when the lease is current, unexpired and open, the route is pinned and healthy, and no
/// confirmed suppression blocks the recipient.
/// </summary>
public sealed record AdmissionDecision(
    bool IsAllowed,
    Guid AttemptId,
    long Fence,
    RouteVersion? Route,
    string? LeaseOwner,
    DateTimeOffset? LeaseExpiresAt,
    AdmissionDenial Denial,
    string AuditReason)
{
    /// <summary>True when the attempt must not be handed to the pinned transport.</summary>
    public bool IsDenied => !IsAllowed;
}

/// <summary>
/// Atomic final admission for one attempt. The service reads the locked lease and the applicable
/// suppression rows through the store, then refuses a stale or expired lease, a terminal attempt, an
/// unpinned or disabled route, a paused or circuit-open route, and a suppressed recipient. The lease
/// row lock pins the fence for the duration of the check, so a concurrent takeover cannot slip in
/// between the fence check and the pause/suppression reads; the route version is immutable and the
/// decision uses exactly that route with no fallback. The transaction is read-only with respect to
/// application state and contains no transport or network call, so the worker can commit the snapshot
/// and then make the single recipient handoff outside the database transaction.
/// </summary>
public static class DispatchAdmission
{
    /// <summary>Audit prefix for a stale or expired lease refusal.</summary>
    public const string AuditLeaseStale = "lease_stale";

    /// <summary>Audit prefix for a route refusal.</summary>
    public const string AuditRouteDenied = "route_denied";

    /// <summary>Audit prefix for a suppression refusal.</summary>
    public const string AuditRecipientSuppressed = "recipient_suppressed";

    /// <summary>
    /// Evaluates one admission against the durable lease, the pinned route and the suppression ledger.
    /// The store is read exactly once; every denial returns no route and no lease expiry, and an
    /// unavailable store fails closed instead of allowing the handoff.
    /// </summary>
    /// <param name="request">The attempt, lease, route, scope and recipient to admit.</param>
    /// <param name="store">The transactional lease/suppression snapshot source.</param>
    /// <param name="pauses">The operator pause service for the pinned route.</param>
    /// <param name="health">The circuit breaker for the pinned route.</param>
    /// <param name="clock">The injected clock used for the expiry boundary and audit timestamps.</param>
    /// <param name="cancellationToken">Cancels the store read.</param>
    /// <returns>The allowed decision or a refusal with no route and no lease expiry.</returns>
    /// <exception cref="ArgumentNullException">The request, store, pause service, health service or clock is null.</exception>
    public static async Task<AdmissionDecision> EvaluateAsync(
        AdmissionRequest request,
        IDispatchAdmissionStore store,
        RoutePauseService pauses,
        RouteHealthService health,
        TimeProvider clock,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        if (store is null)
        {
            throw new ArgumentNullException(nameof(store));
        }

        if (pauses is null)
        {
            throw new ArgumentNullException(nameof(pauses));
        }

        if (health is null)
        {
            throw new ArgumentNullException(nameof(health));
        }

        if (clock is null)
        {
            throw new ArgumentNullException(nameof(clock));
        }

        var now = clock.GetUtcNow();

        if (request.AttemptId == Guid.Empty)
        {
            return Refused(request, AdmissionDenial.RejectedInput,
                "admission_rejected reason=attempt_id_required: the attempt id is required; the store was not read and nothing was written.");
        }

        if (!IsValidOwner(request.LeaseOwner))
        {
            return Refused(request, AdmissionDenial.RejectedInput,
                "admission_rejected reason=lease_owner_invalid: the lease owner is empty, padded, over the limit or contains whitespace; the store was not read and nothing was written.");
        }

        if (request.Fence <= 0)
        {
            return Refused(request, AdmissionDenial.RejectedInput,
                "admission_rejected reason=fence_invalid: the fence must be positive; the store was not read and nothing was written.");
        }

        if (request.Route is null || request.Route.Id.Equals(default(RouteVersionId)))
        {
            return Refused(request, AdmissionDenial.RejectedInput,
                "admission_rejected reason=route_not_pinned: a route version is required; the store was not read and nothing was written.");
        }

        if (request.Scope.Equals(default(Scope)))
        {
            return Refused(request, AdmissionDenial.RejectedInput,
                "admission_rejected reason=scope_not_pinned: a tenancy scope is required; the store was not read and nothing was written.");
        }

        if (!IsValidRecipient(request.Recipient))
        {
            return Refused(request, AdmissionDenial.RejectedInput,
                "admission_rejected reason=recipient_invalid: the recipient must be non-empty, trimmed, free of whitespace/control characters and contain an address separator; the store was not read and nothing was written.");
        }

        if (!request.Route.Scope.Equals(request.Scope))
        {
            return Refused(request, AdmissionDenial.RouteNotPinned,
                $"route_denied denial=route_scope_mismatch route={request.Route.Id.Value} scope={DescribeScope(request.Scope)}: the route is pinned to a different tenancy scope; no alternate route was considered.");
        }

        if (!request.Route.IsEnabled)
        {
            return Refused(request, AdmissionDenial.RouteDisabled,
                $"route_denied denial=route_disabled route={request.Route.Id.Value} scope={DescribeScope(request.Scope)}: the pinned route is disabled; no alternate route was considered.");
        }

        AdmissionSnapshot snapshot;
        try
        {
            snapshot = await store.ReadSnapshotAsync(request, now, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Fail closed: an unreadable lease or ledger must never become an allowed handoff.
            return Refused(request, AdmissionDenial.AdmissionUnavailable,
                $"admission_unavailable reason=store_read_failed:{exception.GetType().Name}: the lease or suppression snapshot could not be read; nothing was written and no handoff was released.");
        }

        if (!snapshot.LeaseExists)
        {
            return Refused(request, AdmissionDenial.LeaseNotFound,
                $"lease_missing attempt={request.AttemptId}: the attempt has no lease row, so there is no fence to admit against; nothing was written.");
        }

        if (snapshot.IsTerminal)
        {
            return Refused(request, AdmissionDenial.AttemptTerminal,
                $"lease_terminal attempt={request.AttemptId} fence={snapshot.Fence} owner={snapshot.LeaseOwner}: the attempt is already terminal and must not be handed off again; nothing was written.");
        }

        if (snapshot.Fence != request.Fence || !string.Equals(snapshot.LeaseOwner, request.LeaseOwner, StringComparison.Ordinal))
        {
            return Refused(request, AdmissionDenial.LeaseStale,
                $"{AuditLeaseStale} attempt={request.AttemptId} requested_fence={request.Fence} requested_owner={request.LeaseOwner} current_fence={snapshot.Fence} current_owner={snapshot.LeaseOwner}: the lease was superseded or the caller lost it; the stale lease was denied and no requeue or handoff was allowed.");
        }

        if (snapshot.LeaseExpiresAt <= now)
        {
            return Refused(request, AdmissionDenial.LeaseExpired,
                $"{AuditLeaseStale} attempt={request.AttemptId} fence={snapshot.Fence} lease_expires_at={snapshot.LeaseExpiresAt:O} now={now:O}: the lease expired, so it was denied as stale and no requeue or handoff was allowed.");
        }

        var gate = pauses.Evaluate(request.Route, health);
        if (!gate.IsAllowed)
        {
            return Refused(request, MapDenial(gate.Denial),
                $"{AuditRouteDenied} route={request.Route.Id.Value} denial={gate.Denial} scope={DescribeScope(request.Scope)}: {gate.AuditReason} No alternate route was considered.");
        }

        var suppression = SuppressionPolicy.Evaluate(request.Scope, request.Recipient, snapshot.SuppressionMatches);
        if (suppression.IsBlocked)
        {
            return Refused(request, AdmissionDenial.RecipientSuppressed,
                $"{AuditRecipientSuppressed} recipient={request.Recipient} scope={suppression.ScopeDescription} records={string.Join(",", suppression.Matches.Select(record => record.Id))}: {suppression.AuditReason} No alternate route was considered.");
        }

        return new AdmissionDecision(
            IsAllowed: true,
            AttemptId: request.AttemptId,
            Fence: request.Fence,
            Route: request.Route,
            LeaseOwner: request.LeaseOwner,
            LeaseExpiresAt: snapshot.LeaseExpiresAt,
            Denial: AdmissionDenial.None,
            AuditReason: $"admitted attempt={request.AttemptId} fence={request.Fence} route={request.Route.Id.Value} " +
                         $"scope={DescribeScope(request.Scope)} lease_expires_at={snapshot.LeaseExpiresAt:O} pause=none suppression=no_suppression_record");
    }

    private static AdmissionDecision Refused(
        AdmissionRequest request,
        AdmissionDenial denial,
        string auditReason) =>
        new(
            IsAllowed: false,
            AttemptId: request.AttemptId,
            Fence: request.Fence,
            Route: null,
            LeaseOwner: null,
            LeaseExpiresAt: null,
            Denial: denial,
            AuditReason: auditReason);

    private static AdmissionDenial MapDenial(RoutePauseDenial denial) => denial switch
    {
        RoutePauseDenial.None => AdmissionDenial.None,
        RoutePauseDenial.Paused => AdmissionDenial.RoutePaused,
        RoutePauseDenial.CircuitOpen => AdmissionDenial.RouteCircuitOpen,
        RoutePauseDenial.CircuitProbeInFlight => AdmissionDenial.RouteCircuitProbeInFlight,
        _ => AdmissionDenial.RouteNotPinned
    };

    private static bool IsValidOwner(string? owner) =>
        !string.IsNullOrWhiteSpace(owner)
        && owner.Length <= 255
        && owner == owner.Trim()
        && !owner.Any(char.IsWhiteSpace);

    private static bool IsValidRecipient(string? recipient)
    {
        if (recipient is null)
        {
            return false;
        }

        var normalized = recipient.Trim();
        if (normalized.Length is 0 or > SuppressionRecord.MaxRecipientLength)
        {
            return false;
        }

        if (normalized.Any(char.IsWhiteSpace) || normalized.Any(char.IsControl))
        {
            return false;
        }

        return normalized.Contains('@');
    }

    private static string DescribeScope(Scope scope) =>
        $"tenant={scope.Tenant.Value} app={scope.App.Value} stream={scope.Stream.Value}";
}