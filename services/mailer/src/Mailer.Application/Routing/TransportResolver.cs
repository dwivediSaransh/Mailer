using System;
using System.Collections.Generic;
using System.Linq;
using Mailer.Domain.Routing;
using Mailer.Domain.Tenancy;
using Mailer.Ports;

namespace Mailer.Application.Routing;

/// <summary>
/// Why a resolved route cannot be used for an attempt. A denial is a reason to refuse, never a
/// permission to fall back to another transport or to a caller-selected provider.
/// </summary>
public enum TransportResolutionDenial
{
    /// <summary>No denial; the default member of this enum. Never returned as a refusal.</summary>
    None = 0,

    /// <summary>The pinned tenancy scope is default or missing.</summary>
    ScopeNotPinned,

    /// <summary>The pinned sender identity is default or missing.</summary>
    IdentityNotPinned,

    /// <summary>No route version matches the requested scope and sender identity.</summary>
    NotFound,

    /// <summary>More than one route version matches; the adapter must not be selected by ambiguity.</summary>
    Ambiguous,

    /// <summary>The route is disabled or paused and must not be used.</summary>
    Disabled,

    /// <summary>The route is suspended until re-verified.</summary>
    Suspended,

    /// <summary>The route has not been verified for its transport instance.</summary>
    Unverified,

    /// <summary>The route has no usable credential or options reference.</summary>
    MissingSecretReference,

    /// <summary>The capability report does not describe the pinned transport instance.</summary>
    CapabilityInstanceMismatch,

    /// <summary>The report does not declare the submit capability.</summary>
    CapabilityUndeclared,

    /// <summary>The report declares submit but the transport does not support it.</summary>
    CapabilityUnsupported,

    /// <summary>The report cannot determine whether submit is supported.</summary>
    CapabilityUnknown
}

/// <summary>
/// Outcome of resolving one route and validating its transport capabilities for an attempt:
/// allowed with the single immutable version, or denied with every applicable reason. A denied
/// decision never carries a route, so a caller cannot accidentally use an unsafe path.
/// </summary>
public sealed record TransportResolutionDecision(
    bool IsAllowed,
    IReadOnlyList<TransportResolutionDenial> Denials,
    RouteVersion? Route)
{
    /// <summary>Builds an allowed decision for the single route that was resolved.</summary>
    public static TransportResolutionDecision Allow(RouteVersion version) =>
        new(true, Array.Empty<TransportResolutionDenial>(), version);

    /// <summary>Builds a denied decision with at least one reason.</summary>
    public static TransportResolutionDecision Deny(params TransportResolutionDenial[] denials)
    {
        var reasons = denials is { Length: > 0 } ? denials : new[] { TransportResolutionDenial.NotFound };
        return new TransportResolutionDecision(false, Array.AsReadOnly(reasons), null);
    }

    /// <summary>Builds a denied decision with at least one reason from a collection.</summary>
    public static TransportResolutionDecision Deny(IReadOnlyList<TransportResolutionDenial> denials)
    {
        var array = denials is { Count: > 0 } ? denials.ToArray() : new[] { TransportResolutionDenial.NotFound };
        return new TransportResolutionDecision(false, Array.AsReadOnly(array), null);
    }

    /// <summary>Canonical log form; never includes credential material.</summary>
    public override string ToString() =>
        IsAllowed ? "allowed" : $"denied ({string.Join(", ", Denials)})";
}

/// <summary>
/// Core routing policy for one attempt: resolve exactly one immutable route from the registry
/// (registry lookup) and then validate the pinned transport's capability report (capability
/// validation). The caller supplies only the tenancy scope and sender identity; it never supplies
/// a transport key, instance or provider, and a denied route never falls back to another one.
/// </summary>
public static class TransportResolver
{
    /// <summary>
    /// Resolves the single immutable route for the requested scope and sender identity and
    /// requires its transport instance to explicitly support submission. Zero matches and
    /// ambiguity are refused, as are disabled, suspended, unverified, reference-less routes and
    /// capability reports that do not describe the pinned instance or do not explicitly support
    /// submission.
    /// </summary>
    /// <param name="versions">The available immutable route versions (the registry).</param>
    /// <param name="scope">The requested tenancy scope (tenant/app/stream).</param>
    /// <param name="identity">The requested logical sender identity.</param>
    /// <param name="capabilities">The capability report for the pinned transport instance.</param>
    /// <returns>The allowed decision, or a denied decision with every applicable reason and no route.</returns>
    /// <exception cref="ArgumentNullException">The versions or capabilities collection is null.</exception>
    /// <exception cref="ArgumentException">The capability report is malformed.</exception>
    public static TransportResolutionDecision Resolve(
        IReadOnlyCollection<RouteVersion> versions,
        Scope scope,
        SenderIdentity identity,
        TransportCapabilities capabilities)
    {
        ArgumentNullException.ThrowIfNull(versions);
        ArgumentNullException.ThrowIfNull(capabilities);

        var binding = RouteBindingRegistry.Resolve(versions, scope, identity);
        if (!binding.IsAllowed)
        {
            return TransportResolutionDecision.Deny(ToDenials(binding.Denials));
        }

        var route = binding.Route;
        if (route is null)
        {
            // Unreachable for an allowed decision; a denied decision must never carry a route.
            return TransportResolutionDecision.Deny(TransportResolutionDenial.NotFound);
        }

        if (!CapabilityPolicy.IsSubmittable(capabilities, route, out var denial))
        {
            return TransportResolutionDecision.Deny(denial);
        }

        return TransportResolutionDecision.Allow(route);
    }

    private static IReadOnlyList<TransportResolutionDenial> ToDenials(IReadOnlyList<RouteBindingDenial> denials)
    {
        var result = new List<TransportResolutionDenial>(denials.Count);
        foreach (var denial in denials)
        {
            result.Add(denial switch
            {
                RouteBindingDenial.ScopeNotPinned => TransportResolutionDenial.ScopeNotPinned,
                RouteBindingDenial.IdentityNotPinned => TransportResolutionDenial.IdentityNotPinned,
                RouteBindingDenial.NotFound => TransportResolutionDenial.NotFound,
                RouteBindingDenial.Ambiguous => TransportResolutionDenial.Ambiguous,
                RouteBindingDenial.Disabled => TransportResolutionDenial.Disabled,
                RouteBindingDenial.Suspended => TransportResolutionDenial.Suspended,
                RouteBindingDenial.Unverified => TransportResolutionDenial.Unverified,
                RouteBindingDenial.MissingSecretReference => TransportResolutionDenial.MissingSecretReference,
                _ => throw new ArgumentOutOfRangeException(
                    nameof(denial),
                    denial,
                    "The route registry returned a denial the routing policy does not model.")
            });
        }

        return result.AsReadOnly();
    }
}