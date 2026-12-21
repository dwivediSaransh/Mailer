using System;
using Mailer.Domain.Routing;
using Mailer.Ports;

namespace Mailer.Application.Routing;

/// <summary>
/// Capability validation for one pinned route version. A transport may only be used when its
/// report describes the route's exact transport instance and explicitly declares submit as
/// Supported; Unsupported, Unknown and undeclared capabilities are denials, never support.
/// </summary>
public static class CapabilityPolicy
{
    /// <summary>
    /// True only when <paramref name="report"/> describes <paramref name="route"/>'s transport
    /// instance and declares submit as explicitly Supported. Throws for a malformed report
    /// (missing reasons, duplicate names, a reason on a Supported entry) instead of guessing.
    /// </summary>
    /// <param name="report">The capability report for the pinned transport instance.</param>
    /// <param name="route">The pinned immutable route version.</param>
    /// <param name="denial">The reason when the report is not usable; <see cref="TransportResolutionDenial.None"/> otherwise.</param>
    /// <returns>True only when the pinned transport explicitly supports submission.</returns>
    /// <exception cref="ArgumentNullException">The report or route is null.</exception>
    /// <exception cref="ArgumentException">The capability report is malformed.</exception>
    public static bool IsSubmittable(
        TransportCapabilities report,
        RouteVersion route,
        out TransportResolutionDenial denial)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(route);

        if (!string.Equals(report.TransportInstanceId, route.InstanceId, StringComparison.Ordinal))
        {
            denial = TransportResolutionDenial.CapabilityInstanceMismatch;
            return false;
        }

        if (!TransportCapabilityDecision.CanSubmit(report))
        {
            var submit = report.Find(TransportCapabilities.KnownCapabilityNames.Submit);
            denial = submit is null
                ? TransportResolutionDenial.CapabilityUndeclared
                : submit.State == TransportCapabilityState.Unsupported
                    ? TransportResolutionDenial.CapabilityUnsupported
                    : TransportResolutionDenial.CapabilityUnknown;
            return false;
        }

        denial = TransportResolutionDenial.None;
        return true;
    }
}