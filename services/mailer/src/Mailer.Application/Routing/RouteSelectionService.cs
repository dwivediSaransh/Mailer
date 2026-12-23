using System;
using System.Collections.Generic;
using System.Linq;
using Mailer.Domain.Routing;
using Mailer.Domain.Tenancy;
using Mailer.Ports;

namespace Mailer.Application.Routing;

/// <summary>
/// Why a per-attempt route selection was refused. Every denial is a refusal: it never licenses
/// selecting a different route or a caller-chosen transport.
/// </summary>
public enum RouteSelectionDenial
{
    /// <summary>No denial; the default member of this enum. Never returned for a refused selection.</summary>
    None = 0,

    /// <summary>The pinned tenancy scope is default or missing.</summary>
    ScopeNotPinned,

    /// <summary>The pinned sender identity is default or missing.</summary>
    IdentityNotPinned,

    /// <summary>No eligible route version matches the requested scope and sender identity.</summary>
    NotFound,

    /// <summary>More than one eligible route version matches; ambiguity is never resolved by choosing.</summary>
    Ambiguous,

    /// <summary>The eligible route is disabled and must not be used.</summary>
    Disabled,

    /// <summary>The eligible route is suspended until re-verified.</summary>
    Suspended,

    /// <summary>The eligible route has not been verified for its transport instance.</summary>
    Unverified,

    /// <summary>The eligible route has no usable credential or options reference.</summary>
    MissingSecretReference,

    /// <summary>The capability report does not describe the pinned transport instance.</summary>
    CapabilityInstanceMismatch,

    /// <summary>The report does not declare the submit capability.</summary>
    CapabilityUndeclared,

    /// <summary>The report declares submit but the transport does not support it.</summary>
    CapabilityUnsupported,

    /// <summary>The report cannot determine whether submit is supported, or no report was supplied.</summary>
    CapabilityUnknown,

    /// <summary>The pinned route is paused by an operator until it is resumed.</summary>
    Paused,

    /// <summary>The pinned route's circuit is open and the recovery window has not elapsed.</summary>
    CircuitOpen,

    /// <summary>The pinned route's circuit is half-open and a probe attempt is already outstanding.</summary>
    CircuitProbeInFlight,

    /// <summary>The attempt is already terminal (accepted or unknown) and must keep its old route.</summary>
    AttemptIsTerminal,

    /// <summary>A terminal attempt has no prior route to preserve; nothing was selected.</summary>
    TerminalAttemptWithoutPriorRoute,

    /// <summary>The attempt was already pinned to a route and a different route is eligible; re-selection is not authorized.</summary>
    AttemptAlreadyPinned,
}

/// <summary>
/// The lifecycle of the attempt being routed. Only a new attempt that has never been handed to a
/// transport may be pinned to an eligible route; accepted and unknown attempts are terminal and
/// must remain on the old route.
/// </summary>
public enum AttemptRouteLifecycle
{
    /// <summary>The attempt is new and has not been handed off; a safe, unsent attempt.</summary>
    NewUnsent = 0,

    /// <summary>The transport accepted the handoff; terminal and never requeued or failed over.</summary>
    AcceptedByTransport = 1,

    /// <summary>The handoff is ambiguous; terminal and quarantined, never requeued or failed over.</summary>
    Unknown = 2,
}

/// <summary>
/// Inputs for pinning one attempt to one immutable route version. Only ids, scope, identity and the
/// pinned parts cross here; no recipient, content or credential value is carried.
/// </summary>
public sealed record AttemptRouteSelectionRequest(
    IReadOnlyCollection<RouteVersion> Versions,
    Scope Scope,
    SenderIdentity Identity,
    TransportCapabilities Capabilities,
    RouteHealthService Health,
    RoutePauseService Pauses,
    AttemptRouteLifecycle Lifecycle,
    RouteVersion? PriorRoute = null);

/// <summary>
/// The outcome of pinning one attempt to one route version. An allowed decision carries exactly one
/// immutable route; a denied decision carries no route at all, so a caller cannot accidentally use
/// an unsafe or fallback path. <see cref="IsTerminal"/> distinguishes attempts that must preserve
/// their old route from new unsent attempts that may be pinned to an eligible one.
/// </summary>
public sealed record RouteSelectionResult(
    bool IsAllowed,
    IReadOnlyList<RouteSelectionDenial> Denials,
    RouteVersion? Route,
    AttemptRouteLifecycle Lifecycle,
    RouteVersion? PriorRoute,
    string AuditReason)
{
    /// <summary>True when the attempt must not use the newly selected route.</summary>
    public bool IsBlocked => !IsAllowed;

    /// <summary>True when the attempt is already terminal and its old route is authoritative.</summary>
    public bool IsTerminal => Lifecycle != AttemptRouteLifecycle.NewUnsent;

    /// <summary>Builds an allowed decision for the single pinned route.</summary>
    public static RouteSelectionResult Allow(
        RouteVersion route,
        AttemptRouteLifecycle lifecycle,
        RouteVersion? priorRoute,
        string auditReason) =>
        new(true, Array.Empty<RouteSelectionDenial>(), route, lifecycle, priorRoute, auditReason);

    /// <summary>Builds a denied decision with at least one reason and no route.</summary>
    public static RouteSelectionResult Deny(
        AttemptRouteLifecycle lifecycle,
        RouteVersion? priorRoute,
        string auditReason,
        params RouteSelectionDenial[] denials)
    {
        var reasons = denials is { Length: > 0 } ? denials : new[] { RouteSelectionDenial.NotFound };
        return new RouteSelectionResult(
            false,
            Array.AsReadOnly(reasons),
            null,
            lifecycle,
            priorRoute,
            auditReason);
    }

    /// <summary>Canonical log form; never includes credential material.</summary>
    public override string ToString() =>
        IsAllowed
            ? $"allowed route={Route?.Id.Value} lifecycle={Lifecycle}"
            : $"denied ({string.Join(", ", Denials)}) lifecycle={Lifecycle}";
}

/// <summary>
/// Per-attempt route version selection. One eligible route is resolved for the attempt and pinned:
/// the route registry resolves exactly one immutable version for the tenancy scope and sender
/// identity, the capability report must describe that pinned transport instance and explicitly
/// support submit, and the pause/circuit gate must admit it. A refusal never falls back to another
/// route. A new unsent attempt may be pinned; an accepted or unknown attempt is terminal and keeps
/// its old route, so a route change can never be used to resend or fail over a settled attempt.
/// </summary>
public static class RouteSelectionService
{
    /// <summary>
    /// Pins one attempt to the single eligible route, or refuses the selection with every
    /// applicable reason. A terminal attempt returns its prior route without consulting any other
    /// route; a new unsent attempt resolves and gates one route and never selects an alternate.
    /// </summary>
    /// <param name="request">The attempt inputs, its lifecycle and any prior pinned route.</param>
    /// <returns>The allowed single route, or a denied decision with no route.</returns>
    /// <exception cref="ArgumentNullException">The request or a required dependency is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The lifecycle is not a defined attempt state.</exception>
    public static RouteSelectionResult Select(AttemptRouteSelectionRequest request)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        if (request.Versions is null)
        {
            throw new ArgumentNullException(nameof(request.Versions));
        }

        if (request.Health is null)
        {
            throw new ArgumentNullException(nameof(request.Health));
        }

        if (request.Pauses is null)
        {
            throw new ArgumentNullException(nameof(request.Pauses));
        }

        if (!IsDefinedLifecycle(request.Lifecycle))
        {
            throw new ArgumentOutOfRangeException(
                nameof(request.Lifecycle),
                request.Lifecycle,
                "Unknown attempt route lifecycle.");
        }

        return request.Lifecycle is AttemptRouteLifecycle.AcceptedByTransport or AttemptRouteLifecycle.Unknown
            ? SelectTerminal(request)
            : SelectNewUnsent(request);
    }

    private static RouteSelectionResult SelectTerminal(AttemptRouteSelectionRequest request)
    {
        if (request.PriorRoute is null)
        {
            return RouteSelectionResult.Deny(
                request.Lifecycle,
                null,
                "terminal_attempt lifecycle=" + request.Lifecycle +
                " route=none: a terminal attempt keeps its old route, but this attempt has no prior route to preserve; nothing was selected and no fallback was considered",
                RouteSelectionDenial.AttemptIsTerminal,
                RouteSelectionDenial.TerminalAttemptWithoutPriorRoute);
        }

        return RouteSelectionResult.Allow(
            request.PriorRoute,
            request.Lifecycle,
            request.PriorRoute,
            "terminal_attempt lifecycle=" + request.Lifecycle +
            " route=" + request.PriorRoute.Id.Value +
            ": the pinned route is authoritative and is never re-selected, swapped or failed over");
    }

    private static RouteSelectionResult SelectNewUnsent(AttemptRouteSelectionRequest request)
    {
        if (request.Scope.Equals(default(Scope)))
        {
            return RouteSelectionResult.Deny(
                request.Lifecycle,
                request.PriorRoute,
                "new_unsent_attempt route_denied denial=scope_not_pinned: a new unsent attempt requires a pinned tenancy scope; nothing was selected and no alternate route was considered",
                RouteSelectionDenial.ScopeNotPinned);
        }

        if (request.Identity.Equals(default(SenderIdentity)))
        {
            return RouteSelectionResult.Deny(
                request.Lifecycle,
                request.PriorRoute,
                "new_unsent_attempt route_denied denial=identity_not_pinned: a new unsent attempt requires a pinned sender identity; nothing was selected and no alternate route was considered",
                RouteSelectionDenial.IdentityNotPinned);
        }

        if (request.Capabilities is null)
        {
            return RouteSelectionResult.Deny(
                request.Lifecycle,
                request.PriorRoute,
                "new_unsent_attempt route_denied denial=capability_unknown: no capability report was supplied for the pinned transport instance; nothing was selected and no alternate route was considered",
                RouteSelectionDenial.CapabilityUnknown);
        }

        var resolved = TransportResolver.Resolve(
            request.Versions,
            request.Scope,
            request.Identity,
            request.Capabilities);

        if (!resolved.IsAllowed)
        {
            return RouteSelectionResult.Deny(
                request.Lifecycle,
                request.PriorRoute,
                "route_denied denials=" + string.Join(", ", resolved.Denials) +
                                ": the eligible route for this scope and identity was not usable; no alternate route was considered",
                                ToDenials(resolved.Denials).ToArray());
        }

        var route = resolved.Route!;

        if (request.PriorRoute is not null)
        {
            if (request.PriorRoute != route)
            {
                return RouteSelectionResult.Deny(
                    request.Lifecycle,
                    request.PriorRoute,
                    "route_switch_refused attempt_already_pinned prior=" + request.PriorRoute.Id.Value +
                    " eligible=" + route.Id.Value +
                    ": a non-new attempt may not be re-pinned to a different eligible route; no alternate route was chosen",
                    RouteSelectionDenial.AttemptAlreadyPinned);
            }

            var gate = request.Pauses.Evaluate(route, request.Health);
            if (!gate.IsAllowed)
            {
                return RouteSelectionResult.Deny(
                    request.Lifecycle,
                    request.PriorRoute,
                    "route_denied route=" + route.Id.Value +
                    " denial=" + gate.Denial +
                    ": the already pinned route is no longer admissible; the attempt keeps its old route and no alternate route was considered",
                    MapPauseDenial(gate.Denial));
            }

            return RouteSelectionResult.Allow(
                route,
                request.Lifecycle,
                request.PriorRoute,
                "route_unchanged lifecycle=new_unsent route=" + route.Id.Value +
                ": the attempt keeps its existing pinned route and no fallback was considered");
        }

        var admission = request.Pauses.Evaluate(route, request.Health);
        if (!admission.IsAllowed)
        {
            return RouteSelectionResult.Deny(
                request.Lifecycle,
                request.PriorRoute,
                "route_denied route=" + route.Id.Value +
                " denial=" + admission.Denial +
                ": the eligible route is not safe to use; no alternate route was considered",
                MapPauseDenial(admission.Denial));
        }

        return RouteSelectionResult.Allow(
            route,
            request.Lifecycle,
            null,
            "route_pinned lifecycle=new_unsent route=" + route.Id.Value +
            " scope=" + DescribeScope(request.Scope) +
            " transport=" + route.TransportKey + "/" + route.InstanceId +
            ": the eligible route is pinned for this attempt and no fallback was considered");
    }

    private static IReadOnlyList<RouteSelectionDenial> ToDenials(
        IReadOnlyList<TransportResolutionDenial> denials)
    {
        var result = new List<RouteSelectionDenial>(denials.Count);
        foreach (var denial in denials)
        {
            result.Add(denial switch
            {
                TransportResolutionDenial.None => RouteSelectionDenial.None,
                TransportResolutionDenial.ScopeNotPinned => RouteSelectionDenial.ScopeNotPinned,
                TransportResolutionDenial.IdentityNotPinned => RouteSelectionDenial.IdentityNotPinned,
                TransportResolutionDenial.NotFound => RouteSelectionDenial.NotFound,
                TransportResolutionDenial.Ambiguous => RouteSelectionDenial.Ambiguous,
                TransportResolutionDenial.Disabled => RouteSelectionDenial.Disabled,
                TransportResolutionDenial.Suspended => RouteSelectionDenial.Suspended,
                TransportResolutionDenial.Unverified => RouteSelectionDenial.Unverified,
                TransportResolutionDenial.MissingSecretReference => RouteSelectionDenial.MissingSecretReference,
                TransportResolutionDenial.CapabilityInstanceMismatch => RouteSelectionDenial.CapabilityInstanceMismatch,
                TransportResolutionDenial.CapabilityUndeclared => RouteSelectionDenial.CapabilityUndeclared,
                TransportResolutionDenial.CapabilityUnsupported => RouteSelectionDenial.CapabilityUnsupported,
                TransportResolutionDenial.CapabilityUnknown => RouteSelectionDenial.CapabilityUnknown,
                _ => throw new ArgumentOutOfRangeException(
                    nameof(denials),
                    denial,
                    "The route resolver returned a denial the selection policy does not model.")
            });
        }

        return result.AsReadOnly();
    }

    private static RouteSelectionDenial MapPauseDenial(RoutePauseDenial denial) => denial switch
    {
        RoutePauseDenial.None => RouteSelectionDenial.None,
        RoutePauseDenial.Paused => RouteSelectionDenial.Paused,
        RoutePauseDenial.CircuitOpen => RouteSelectionDenial.CircuitOpen,
        RoutePauseDenial.CircuitProbeInFlight => RouteSelectionDenial.CircuitProbeInFlight,
        _ => throw new ArgumentOutOfRangeException(
            nameof(denial),
            denial,
            "The pause gate returned a denial the selection policy does not model.")
    };

    private static bool IsDefinedLifecycle(AttemptRouteLifecycle lifecycle) =>
        lifecycle is AttemptRouteLifecycle.NewUnsent
            or AttemptRouteLifecycle.AcceptedByTransport
            or AttemptRouteLifecycle.Unknown;

    private static string DescribeScope(Scope scope) =>
        $"tenant={scope.Tenant.Value} app={scope.App.Value} stream={scope.Stream.Value}";
}