using System;
using System.Collections.Generic;
using System.Linq;
using Mailer.Application.Dispatch;
using Mailer.Domain.Customers;
using Mailer.Domain.Routing;
using Mailer.Domain.Suppression;
using Mailer.Domain.Tenancy;
using Mailer.Domain.Usage;
using Mailer.Ports;

namespace Mailer.Application.Routing;

/// <summary>Deployment-owned mapping of a pinned route to its provider account and reputation tenant.</summary>
public sealed record ReputationRoute(RouteVersion Route, string Account, string? Tenant);

public sealed record ExternalReputationAttempt(
    CustomerProject Project,
    Scope Scope,
    SenderIdentity Sender,
    TransportCapabilities Capabilities,
    RouteHealthService Health,
    RoutePauseService Pauses,
    QuotaReservation? Reservation,
    string Recipient,
    IReadOnlyCollection<SuppressionRecord> Suppressions,
    bool PlatformAbuseHold,
    RouteVersion? PriorRoute = null);

public enum ExternalReputationDenial
{
    None,
    PlatformAbuseHold,
    ProjectDisabled,
    ScopeMismatch,
    SenderUnverified,
    RecipientSuppressed,
    QuotaMismatch,
    RouteUnavailable,
    UnsupportedTransport
}

public sealed record ExternalReputationDecision(ExternalReputationDenial Denial, RouteVersion? Route)
{
    public bool IsAllowed => Denial == ExternalReputationDenial.None && Route is not null;
}

/// <summary>
/// Admission policy for an unsent external attempt. Both route inventories come from trusted
/// deployment configuration. Inputs such as the reservation and suppression snapshot are loaded
/// by the caller from the durable ledgers for the attempt.
/// </summary>
public sealed class ExternalReputationPolicy
{
    private const string ApprovedTransport = "ses-v2";
    private static readonly StringComparer References = StringComparer.OrdinalIgnoreCase;
    private readonly RouteVersion[] _externalVersions;

    public ExternalReputationPolicy(IEnumerable<ReputationRoute> internalRoutes, IEnumerable<ReputationRoute> externalRoutes)
    {
        ArgumentNullException.ThrowIfNull(internalRoutes);
        ArgumentNullException.ThrowIfNull(externalRoutes);

        var internalInventory = internalRoutes.ToArray();
        var externalInventory = externalRoutes.ToArray();
        foreach (var route in internalInventory)
        {
            ValidateBinding(route);
        }

        foreach (var route in externalInventory)
        {
            ValidateBinding(route);
            if (!IsIdentifier(route.Tenant))
            {
                throw new ArgumentException("External routes require a dedicated reputation tenant.", nameof(externalRoutes));
            }
        }

        var routeIds = new HashSet<RouteVersionId>();
        foreach (var route in externalInventory)
        {
            if (!routeIds.Add(route.Route.Id))
            {
                throw new ArgumentException("External route versions require distinct identities.", nameof(externalRoutes));
            }
            if (internalInventory.Any(other => SharesInternalBoundary(route, other)))
            {
                throw new ArgumentException("An external route shares an internal reputation boundary.", nameof(externalRoutes));
            }

            if (externalInventory.Any(other => !SameProject(route.Route.Scope, other.Route.Scope)
                && (References.Equals(route.Route.InstanceId, other.Route.InstanceId)
                    || (References.Equals(route.Account, other.Account) && References.Equals(route.Tenant, other.Tenant)))))
            {
                throw new ArgumentException("External projects share a route or reputation tenant.", nameof(externalRoutes));
            }
        }

        _externalVersions = externalInventory.Select(binding => binding.Route).ToArray();
    }

    public ExternalReputationDecision Evaluate(ExternalReputationAttempt attempt)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        ArgumentNullException.ThrowIfNull(attempt.Project);

        if (attempt.PlatformAbuseHold)
            return Deny(ExternalReputationDenial.PlatformAbuseHold);

        if (!attempt.Project.IsActive || !attempt.Project.ExternalActivationEnabled)
            return Deny(ExternalReputationDenial.ProjectDisabled);

        if (attempt.Scope == default || attempt.Scope.Tenant != attempt.Project.Tenant
            || attempt.Scope.App != attempt.Project.Project || attempt.Sender.Scope != attempt.Scope)
            return Deny(ExternalReputationDenial.ScopeMismatch);

        if (attempt.Sender.Verification != SenderVerificationStatus.Verified)
            return Deny(ExternalReputationDenial.SenderUnverified);

        if (SuppressionPolicy.Evaluate(attempt.Scope, attempt.Recipient, attempt.Suppressions).IsBlocked)
            return Deny(ExternalReputationDenial.RecipientSuppressed);

        if (attempt.Reservation is not { Units: > 0 } quota || quota.Id == Guid.Empty || quota.Scope != attempt.Scope)
            return Deny(ExternalReputationDenial.QuotaMismatch);

        var binding = RouteBindingRegistry.Resolve(_externalVersions, attempt.Scope, attempt.Sender);
        if (!binding.IsAllowed || binding.Route is null)
            return Deny(ExternalReputationDenial.RouteUnavailable);

        if (!string.Equals(binding.Route.TransportKey, ApprovedTransport, StringComparison.Ordinal))
            return Deny(ExternalReputationDenial.UnsupportedTransport);

        try
        {
            TransportCapabilities.Invariants.Validate(attempt.Capabilities);
        }
        catch (ArgumentException)
        {
            return Deny(ExternalReputationDenial.RouteUnavailable);
        }

        var selection = RouteSelectionService.Select(new AttemptRouteSelectionRequest(
            new[] { binding.Route }, attempt.Scope, attempt.Sender, attempt.Capabilities,
            attempt.Health, attempt.Pauses, AttemptRouteLifecycle.NewUnsent, attempt.PriorRoute));

        return selection.IsAllowed
            ? new ExternalReputationDecision(ExternalReputationDenial.None, selection.Route)
            : Deny(ExternalReputationDenial.RouteUnavailable);
    }

    private static ExternalReputationDecision Deny(ExternalReputationDenial reason) => new(reason, null);

    private static bool SharesInternalBoundary(ReputationRoute exterior, ReputationRoute interior) =>
        References.Equals(exterior.Account, interior.Account)
        || References.Equals(exterior.Route.InstanceId, interior.Route.InstanceId)
        || References.Equals(exterior.Route.SecretRef, interior.Route.SecretRef)
        || References.Equals(exterior.Route.OptionsRef, interior.Route.OptionsRef)
        || exterior.Route.Id == interior.Route.Id
        || exterior.Route.Scope.Tenant == interior.Route.Scope.Tenant;

    private static bool SameProject(Scope left, Scope right) => left.Tenant == right.Tenant && left.App == right.App;

    private static void ValidateBinding(ReputationRoute binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(binding.Route);
        if (!IsIdentifier(binding.Account))
            throw new ArgumentException("Reputation routes require an account identifier.", nameof(binding));
    }

    private static bool IsIdentifier(string? value) =>
        value is { Length: > 0 and <= RouteVersion.MaxReferenceLength }
        && !value.Any(character => char.IsWhiteSpace(character) || char.IsControl(character));
}
