using System;
using System.Collections.Generic;
using System.Linq;
using Mailer.Domain.Routing;
using Mailer.Ports;

namespace Mailer.Worker.Hosting;

/// <summary>
/// The adapter family a composition root may bind for one pinned transport instance.
/// </summary>
public enum TransportAdapterKind
{
    /// <summary>In-memory fixture transport; never a provider and never a real client.</summary>
    Fake = 0,

    /// <summary>Injected local mock seam; local/test only, no real provider client.</summary>
    InjectedMock = 1,

    /// <summary>Real remote client; only after the nonlocal guard and only by the approved factory.</summary>
    RemoteApproved = 2,
}

/// <summary>
/// The exact parameters the approved adapter factory may use. The registration never constructs
/// a provider client itself: it resolves this request or refuses, and the composition root's
/// factory (the only party referencing the adapter projects) performs construction.
/// </summary>
public sealed record AdapterFactoryRequest(
    TransportAdapterKind Kind,
    string TransportInstanceId,
    string? Region,
    string? FromEmailAddress,
    string? ConfigurationSetName,
    string? WorkloadIdentity)
{
    public string? ProviderTenantName { get; init; }
    public RouteVersion? VerifiedRoute { get; init; }
}

/// <summary>
/// Builds the transport for an already-guarded request. Supplying the factory keeps the adapter
/// projects out of the composition root's core and lets tests substitute a mock factory.
/// </summary>
public delegate IEmailTransport TransportAdapterFactory(AdapterFactoryRequest request);

/// <summary>
/// Wires adapter factories behind the local/approved nonlocal guard.
///
/// Local/test (the default): the fixture transport, or the injected SES mock seam when
/// <c>Mailer:Ses:Mock=true</c> is stated explicitly. A local runtime may never carry an SES
/// region, because a region is exactly what configures a real endpoint.
///
/// Nonlocal: construction is permitted only when all of the following hold explicitly:
/// the runtime is Remote, the operator approved nonlocal construction,
/// the pinned route is enabled and Verified, the route is the SES v2 adapter, the configured
/// transport instance equals the verified route instance, and a region plus a scoped workload
/// identity and scoped sender/configuration-set references are present. Anything less refuses
/// before the factory is invoked; a denied request never carries a route or falls back.
/// </summary>
public static class TransportRegistration
{
    public const string KeyRuntimeMode = "Mailer:Transport:RuntimeMode";
    public const string KeyTransportInstanceId = "Mailer:Transport:InstanceId";
    public const string KeyNonlocalApproved = "Mailer:Transport:NonlocalApproved";
    public const string KeySesRegion = "Mailer:Ses:Region";
    public const string KeySesFromEmailAddress = "Mailer:Ses:FromEmailAddress";
    public const string KeySesConfigurationSet = "Mailer:Ses:ConfigurationSetName";
    public const string KeySesWorkloadIdentity = "Mailer:Ses:WorkloadIdentity";
    public const string KeySesMock = "Mailer:Ses:Mock";
    public const string KeySesRouteOptionsPrefix = "Mailer:Ses:RouteOptions:";

    /// <summary>Neutral transport key of the routed adapter, matching the routing contract.</summary>
    public const string RoutingTransportKey = "ses-v2";

    /// <summary>Fixture instance used when no route or configured instance pins one.</summary>
    public const string DefaultFakeInstanceId = "fake_transport_local";

    /// <summary>
    /// Resolves the guarded factory request without constructing anything. Throws
    /// <see cref="InvalidOperationException"/> when the configuration cannot be used; the
    /// exception never contains credential or secret material.
    /// </summary>
    public static AdapterFactoryRequest Resolve(
        IReadOnlyDictionary<string, string?> settings,
        RouteVersion? route)
    {
        ArgumentNullException.ThrowIfNull(settings);

        string runtimeMode = settings.GetValueOrDefault(KeyRuntimeMode) ?? "Local";
        string? configuredInstance = settings.GetValueOrDefault(KeyTransportInstanceId);
        string instanceId = route?.InstanceId
            ?? configuredInstance
            ?? DefaultFakeInstanceId;

        if (!string.Equals(runtimeMode, "Remote", StringComparison.OrdinalIgnoreCase))
        {
            if (HasValue(settings, KeySesRegion))
            {
                throw new InvalidOperationException(
                    "Local/test runtime configures an SES region, which selects a real SES endpoint; "
                    + "use the injected local mock (Mailer:Ses:Mock=true) without a region or remove the region.");
            }

            if (IsTrue(settings.GetValueOrDefault(KeySesMock)))
            {
                return new AdapterFactoryRequest(
                    TransportAdapterKind.InjectedMock,
                    instanceId,
                    null,
                    null,
                    null,
                    null);
            }

            return new AdapterFactoryRequest(
                TransportAdapterKind.Fake,
                instanceId,
                null,
                null,
                null,
                null);
        }

        // --- Nonlocal: every precondition must be explicit and the route must be the verified
        // --- SES instance the composition root pinned. A denied request carries no fallback.
        if (route is null)
        {
            throw new InvalidOperationException(
                "Nonlocal SES construction refused: no pinned route version is supplied.");
        }

        if (!IsTrue(settings.GetValueOrDefault(KeyNonlocalApproved)))
        {
            throw new InvalidOperationException(
                "Nonlocal SES construction refused: Mailer:Transport:NonlocalApproved is not explicitly true.");
        }

        if (route.Verification != RouteVerificationState.Verified || !route.IsEnabled)
        {
            throw new InvalidOperationException(
                $"Nonlocal SES construction refused: route '{route.Id}' is not enabled and verified.");
        }

        if (!string.Equals(route.TransportKey, RoutingTransportKey, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Nonlocal SES construction refused: route '{route.Id}' uses transport key "
                + $"'{route.TransportKey}', not '{RoutingTransportKey}'.");
        }

        if (string.IsNullOrWhiteSpace(configuredInstance))
        {
            throw new InvalidOperationException(
                "Nonlocal SES construction refused: Mailer:Transport:InstanceId is required and must match the verified route.");
        }

        if (!string.Equals(configuredInstance, route.InstanceId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Nonlocal SES construction refused: configured instance '{configuredInstance}' does not match "
                + $"verified route instance '{route.InstanceId}'.");
        }

        string routeOptions = $"{KeySesRouteOptionsPrefix}{route.OptionsRef}:";
        string? region = settings.GetValueOrDefault(KeySesRegion);
        string? from = settings.GetValueOrDefault(routeOptions + "FromEmailAddress");
        string? configurationSet = settings.GetValueOrDefault(routeOptions + "ConfigurationSetName");
        string? workloadIdentity = settings.GetValueOrDefault(KeySesWorkloadIdentity);

        if (string.IsNullOrWhiteSpace(region))
        {
            throw new InvalidOperationException(
                "Nonlocal SES construction refused: Mailer:Ses:Region is required.");
        }

        if (string.IsNullOrWhiteSpace(workloadIdentity))
        {
            throw new InvalidOperationException(
                "Nonlocal SES construction refused: Mailer:Ses:WorkloadIdentity (scoped workload identity) is required.");
        }

        if (string.IsNullOrWhiteSpace(from))
        {
            throw new InvalidOperationException(
                "Nonlocal SES construction refused: the pinned route options require a sender address.");
        }

        if (string.IsNullOrWhiteSpace(configurationSet))
        {
            throw new InvalidOperationException(
                "Nonlocal SES construction refused: the pinned route options require a configuration set.");
        }

        string? tenantName = settings.GetValueOrDefault(routeOptions + "TenantName");
        if (string.IsNullOrEmpty(tenantName) || tenantName.Length > 64
            || tenantName.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_'))
        {
            throw new InvalidOperationException("Nonlocal SES construction refused: the pinned route options require a valid SES tenant name.");
        }

        RequireBareAddress(from.Trim(), "FromEmailAddress");
        RequireOpaque(configurationSet.Trim(), "ConfigurationSetName");

        // The approved factory performs the authoritative scoped-config validation (SesScopedConfig)
        // and client construction; this registration only guarantees the request is explicit and
        // the route is verified.
        return new AdapterFactoryRequest(
            TransportAdapterKind.RemoteApproved,
            route.InstanceId,
            region.Trim(),
            from.Trim(),
            configurationSet.Trim(),
            workloadIdentity.Trim())
        {
            ProviderTenantName = tenantName,
            VerifiedRoute = route
        };
    }

    /// <summary>
    /// Resolves the guard and asks the approved factory to build the transport. The factory is
    /// invoked only after every guard passes; a refusal throws before it is called.
    /// </summary>
    public static IEmailTransport Create(
        IReadOnlyDictionary<string, string?> settings,
        RouteVersion? route,
        TransportAdapterFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        return factory(Resolve(settings, route));
    }

    private static bool HasValue(IReadOnlyDictionary<string, string?> settings, string key) =>
        !string.IsNullOrWhiteSpace(settings.GetValueOrDefault(key));

    private static bool IsTrue(string? value) =>
        string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    private static void RequireBareAddress(string value, string label)
    {
        if (value.Any(char.IsWhiteSpace) || value.Any(char.IsControl)
            || value.Any(c => c is ',' or ';' or '<' or '>' or '"' or '\\'))
        {
            throw new InvalidOperationException(
                $"Nonlocal SES construction refused: {label} must be one bare address.");
        }

        int at = value.IndexOf('@');
        if (at <= 0 || at != value.LastIndexOf('@'))
        {
            throw new InvalidOperationException(
                $"Nonlocal SES construction refused: {label} must contain exactly one '@'.");
        }
    }

    private static void RequireOpaque(string value, string label)
    {
        if (value.Any(char.IsWhiteSpace) || value.Any(char.IsControl)
            || value.Any(c => c is ',' or ';' or '<' or '>' or '"' or '\\'))
        {
            throw new InvalidOperationException(
                $"Nonlocal SES construction refused: {label} must be one opaque reference without list or quoting syntax.");
        }
    }
}