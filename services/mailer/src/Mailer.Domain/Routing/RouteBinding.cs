using System;
using System.Collections.Generic;
using Mailer.Domain.Tenancy;

namespace Mailer.Domain.Routing;

/// <summary>
/// Why a route binding cannot be used for an attempt. A denial is a reason to refuse, never a
/// permission to fall back to another transport.
/// </summary>
public enum RouteBindingDenial
{
    /// <summary>The route is disabled or suspended and must not be used.</summary>
    Disabled,

    /// <summary>The route is suspended until re-verified.</summary>
    Suspended,

    /// <summary>The route has not been verified for its transport instance.</summary>
    Unverified,

    /// <summary>The pinned tenancy scope is default or missing.</summary>
    ScopeNotPinned,

    /// <summary>The pinned sender identity is default or missing.</summary>
    IdentityNotPinned,

    /// <summary>The credential reference or a required reference is missing or malformed.</summary>
    MissingSecretReference,

    /// <summary>No route version matches the requested scope and sender identity.</summary>
    NotFound,

    /// <summary>More than one route version matches; the adapter must not be selected by ambiguity.</summary>
    Ambiguous
}

/// <summary>
/// The outcome of resolving a route binding for one attempt: allowed with the single immutable
/// version, or denied with every applicable reason. A denied decision never carries a route, so
/// a caller cannot accidentally use an unsafe path.
/// </summary>
public sealed record RouteBindingDecision(bool IsAllowed, IReadOnlyList<RouteBindingDenial> Denials, RouteVersion? Route)
{
    /// <summary>Builds an allowed decision for the single route that was resolved.</summary>
    public static RouteBindingDecision Allow(RouteVersion version) => new(true, Array.Empty<RouteBindingDenial>(), version);

    /// <summary>Builds a denied decision with at least one reason.</summary>
    public static RouteBindingDecision Deny(params RouteBindingDenial[] denials)
    {
        var reasons = denials is { Length: > 0 } ? denials : new[] { RouteBindingDenial.NotFound };
        return new RouteBindingDecision(false, Array.AsReadOnly(reasons), null);
    }

    /// <summary>Canonical log form that never includes credential material.</summary>
    public override string ToString() =>
        IsAllowed ? "allowed" : $"denied ({string.Join(", ", Denials)})";
}

/// <summary>
/// An immutable binding between one route version and the tenancy scope and sender identity it
/// serves. The binding pins the version id, the tenant/app/stream scope, the logical sender
/// identity and the transport instance; all of them are read-only after construction.
/// </summary>
public sealed class RouteBinding
{
    /// <summary>The pinned immutable route version. Never null once created through
    /// <see cref="Create"/>.</summary>
    public RouteVersion Version { get; }

    /// <summary>The pinned route version id.</summary>
    public RouteVersionId RouteVersionId => Version.Id;

    /// <summary>The pinned tenancy scope (tenant/app/stream).</summary>
    public Scope Scope => Version.Scope;

    /// <summary>The pinned logical sender identity.</summary>
    public SenderIdentity Identity => Version.Identity;

    /// <summary>The neutral transport key that selects the adapter family.</summary>
    public string TransportKey => Version.TransportKey;

    /// <summary>The transport instance that selects one adapter endpoint or account.</summary>
    public string InstanceId => Version.InstanceId;

    /// <summary>
    /// A reference to the credentials for this route, never a secret value. The binding exposes
    /// the reference only; the secret itself is resolved by the adapter from the composition root.
    /// </summary>
    public string SecretRef => Version.SecretRef;

    internal RouteBinding(RouteVersion version) => Version = version;

    /// <summary>
    /// Creates a binding for an already valid route version. A null version is rejected so a
    /// binding can never be produced without its pinned parts.
    /// </summary>
    /// <param name="version">The immutable route version to bind.</param>
    /// <returns>The immutable binding.</returns>
    /// <exception cref="ArgumentNullException">The version is null.</exception>
    public static RouteBinding Create(RouteVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return new RouteBinding(version);
    }

    /// <summary>
    /// Decides whether this binding may be used: only an enabled, verified (not suspended) route
    /// with a well-formed credential reference is allowed. Every denial is explicit so a caller
    /// can log why the route was refused rather than guessing.
    /// </summary>
    /// <returns>The decision; allowed only when every condition holds.</returns>
    public RouteBindingDecision Decide()
    {
        if (!Version.IsEnabled)
        {
            return RouteBindingDecision.Deny(RouteBindingDenial.Disabled);
        }

        if (Version.Verification == RouteVerificationState.Suspended)
        {
            return RouteBindingDecision.Deny(RouteBindingDenial.Suspended);
        }

        if (Version.Verification != RouteVerificationState.Verified)
        {
            return RouteBindingDecision.Deny(RouteBindingDenial.Unverified);
        }

        if (!IsReference(Version.SecretRef))
        {
            return RouteBindingDecision.Deny(RouteBindingDenial.MissingSecretReference);
        }

        if (!IsReference(Version.OptionsRef))
        {
            return RouteBindingDecision.Deny(RouteBindingDenial.MissingSecretReference);
        }

        if (ScopeIsDefault(Version.Scope))
        {
            return RouteBindingDecision.Deny(RouteBindingDenial.ScopeNotPinned);
        }

        if (IdentityIsDefault(Version.Identity))
        {
            return RouteBindingDecision.Deny(RouteBindingDenial.IdentityNotPinned);
        }

        return RouteBindingDecision.Allow(Version);
    }

    /// <summary>
    /// Canonical log form. Deliberately omits the credential reference so secret references never
    /// appear in logs or diagnostics.
    /// </summary>
    public override string ToString() => $"{Version.Id} {Scope} {TransportKey}/{InstanceId}";

    private static bool ScopeIsDefault(Scope scope) => scope.Equals(default(Scope));

    private static bool IdentityIsDefault(SenderIdentity identity) => identity.Equals(default(SenderIdentity));

    private static bool IsReference(string? value)
    {
        if (value is null || value.Length == 0 || value.Length > RouteVersion.MaxReferenceLength)
        {
            return false;
        }

        if (!char.IsAsciiLetterOrDigit(value[0]))
        {
            return false;
        }

        foreach (char c in value)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-' or '/' or ':'))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// Resolves exactly one route binding for a tenancy scope and sender identity. The registry is
/// the single place where adapter selection happens per attempt: it refuses zero matches, refuses
/// ambiguity, and returns the binding's own denial when the single match is disabled,
/// suspended or unverified.
/// </summary>
public static class RouteBindingRegistry
{
    /// <summary>
    /// Resolves the one route binding that serves the requested scope and sender identity.
    /// </summary>
    /// <param name="versions">The available immutable route versions.</param>
    /// <param name="scope">The requested tenancy scope (tenant/app/stream).</param>
    /// <param name="identity">The requested logical sender identity.</param>
    /// <returns>The allowed decision, or a denied decision with every applicable reason.</returns>
    /// <exception cref="ArgumentNullException">The version collection is null.</exception>
    public static RouteBindingDecision Resolve(
        IReadOnlyCollection<RouteVersion> versions,
        Scope scope,
        SenderIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(versions);

        if (scope.Equals(default(Scope)))
        {
            return RouteBindingDecision.Deny(RouteBindingDenial.ScopeNotPinned);
        }

        if (identity.Equals(default(SenderIdentity)))
        {
            return RouteBindingDecision.Deny(RouteBindingDenial.IdentityNotPinned);
        }

        var matches = new List<RouteVersion>();
        foreach (var version in versions)
        {
            if (version.Scope == scope && version.Identity == identity)
            {
                matches.Add(version);
            }
        }

        if (matches.Count == 0)
        {
            return RouteBindingDecision.Deny(RouteBindingDenial.NotFound);
        }

        if (matches.Count > 1)
        {
            return RouteBindingDecision.Deny(RouteBindingDenial.Ambiguous);
        }

        return new RouteBinding(matches[0]).Decide();
    }
}