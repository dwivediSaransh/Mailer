using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Domain.Routing;
using Mailer.Domain.Tenancy;

namespace Mailer.Application.Domains;

/// <summary>
/// Abstraction for resolving DNS TXT records. Production and local test runs inject a private
/// resolver implementation; domain and application layers never call public system DNS directly.
/// </summary>
public interface IDnsTxtResolver
{
    /// <summary>
    /// Resolves TXT record values for the given DNS record name (e.g. <c>_mailer-challenge.example.invalid</c>).
    /// </summary>
    Task<IReadOnlyList<string>> ResolveTxtRecordsAsync(string recordName, CancellationToken cancellationToken = default);
}

/// <summary>
/// Result of evaluating a <see cref="DomainChallenge"/> against DNS TXT records.
/// When drift or verification failure occurs on an associated route, <see cref="UpdatedRoute"/>
/// is returned disabled (<see cref="RouteVersion.IsEnabled"/> == false,
/// <see cref="RouteVerificationState.Suspended"/>).
/// </summary>
public sealed record DomainVerificationOutcome(
    DomainChallenge Challenge,
    DomainVerificationStatus PreviousStatus,
    bool DriftDetected,
    bool RouteDisabled,
    RouteVersion? UpdatedRoute,
    string AuditReason);

/// <summary>
/// Coordinates domain ownership challenge issuance, token ownership enforcement, DNS TXT
/// verification via an injected <see cref="IDnsTxtResolver"/>, and route disabling on DNS drift.
/// </summary>
public sealed class DomainVerificationService
{
    private readonly IDnsTxtResolver _dnsResolver;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, DomainChallenge> _challenges = new();
    private readonly Dictionary<string, (Scope Scope, string Domain)> _tokenOwners = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, List<RouteVersionId>> _challengeRoutes = new();
    private readonly Dictionary<RouteVersionId, RouteVersion> _routes = new();

    /// <summary>
    /// Creates the domain verification service using an injected private DNS resolver and clock.
    /// </summary>
    public DomainVerificationService(IDnsTxtResolver dnsResolver, TimeProvider clock)
    {
        _dnsResolver = dnsResolver ?? throw new ArgumentNullException(nameof(dnsResolver));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    /// <summary>
    /// Registers a new <see cref="DomainVerificationStatus.Pending"/> challenge and binds the
    /// verification token exclusively to its <paramref name="scope"/> and <paramref name="domain"/>.
    /// </summary>
    public DomainChallenge IssueChallenge(
        Guid id,
        Scope scope,
        string domain,
        string verificationToken)
    {
        var challenge = DomainChallenge.CreatePending(
            id,
            scope,
            domain,
            verificationToken,
            _clock.GetUtcNow());

        lock (_gate)
        {
            if (_challenges.ContainsKey(challenge.Id))
            {
                throw new InvalidOperationException($"Challenge '{challenge.Id}' is already registered.");
            }

            if (_tokenOwners.TryGetValue(challenge.VerificationToken, out var existingOwner)
                && (existingOwner.Scope != challenge.Scope
                    || !string.Equals(existingOwner.Domain, challenge.Domain, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException(
                    $"Verification token is already owned by scope '{existingOwner.Scope}' and domain '{existingOwner.Domain}'.");
            }

            _challenges[challenge.Id] = challenge;
            _tokenOwners[challenge.VerificationToken] = (challenge.Scope, challenge.Domain);
        }

        return challenge;
    }

    /// <summary>
    /// Associates a <see cref="RouteVersion"/> with a registered <see cref="DomainChallenge"/> in
    /// the same tenancy scope so that DNS drift automatically disables the route.
    /// </summary>
    public void BindRoute(Guid challengeId, RouteVersion route)
    {
        ArgumentNullException.ThrowIfNull(route);

        lock (_gate)
        {
            if (!_challenges.TryGetValue(challengeId, out var challenge))
            {
                throw new KeyNotFoundException($"Domain challenge '{challengeId}' was not found.");
            }

            if (route.Scope != challenge.Scope)
            {
                throw new InvalidOperationException(
                    $"Route '{route.Id}' belongs to scope '{route.Scope}', which does not match challenge scope '{challenge.Scope}'.");
            }

            _routes[route.Id] = route;
            if (!_challengeRoutes.TryGetValue(challengeId, out var boundRoutes))
            {
                boundRoutes = new List<RouteVersionId>();
                _challengeRoutes[challengeId] = boundRoutes;
            }

            if (!boundRoutes.Contains(route.Id))
            {
                boundRoutes.Add(route.Id);
            }
        }
    }

    /// <summary>
    /// Returns the current stored challenge for <paramref name="challengeId"/>, or null if not registered.
    /// </summary>
    public DomainChallenge? GetChallenge(Guid challengeId)
    {
        lock (_gate)
        {
            return _challenges.TryGetValue(challengeId, out var challenge) ? challenge : null;
        }
    }

    /// <summary>
    /// Returns the current stored route version for <paramref name="routeId"/>, or null if not bound.
    /// </summary>
    public RouteVersion? GetRoute(RouteVersionId routeId)
    {
        lock (_gate)
        {
            return _routes.TryGetValue(routeId, out var route) ? route : null;
        }
    }

    /// <summary>
    /// Returns all bound route versions currently tracked by this service.
    /// </summary>
    public IReadOnlyCollection<RouteVersion> GetRoutes()
    {
        lock (_gate)
        {
            return new List<RouteVersion>(_routes.Values).AsReadOnly();
        }
    }

    /// <summary>
    /// Verifies a registered challenge against the injected DNS resolver, updating its state and
    /// disabling any bound routes if DNS drift is detected.
    /// </summary>
    public async Task<DomainVerificationOutcome> VerifyRegisteredAsync(
        Guid challengeId,
        CancellationToken cancellationToken = default)
    {
        DomainChallenge challenge;
        RouteVersion? primaryRoute = null;

        lock (_gate)
        {
            if (!_challenges.TryGetValue(challengeId, out challenge!))
            {
                throw new KeyNotFoundException($"Domain challenge '{challengeId}' was not found.");
            }

            if (_challengeRoutes.TryGetValue(challengeId, out var routeIds) && routeIds.Count > 0)
            {
                primaryRoute = _routes[routeIds[0]];
            }
        }

        var outcome = await VerifyAsync(challenge, primaryRoute, cancellationToken).ConfigureAwait(false);

        lock (_gate)
        {
            _challenges[challengeId] = outcome.Challenge;
            if (outcome.DriftDetected && _challengeRoutes.TryGetValue(challengeId, out var routeIds))
            {
                foreach (var routeId in routeIds)
                {
                    var current = _routes[routeId];
                    _routes[routeId] = DisableRoute(current);
                }

                if (primaryRoute is not null)
                {
                    outcome = outcome with { UpdatedRoute = _routes[primaryRoute.Id] };
                }
            }
        }

        return outcome;
    }

    /// <summary>
    /// Verifies a <see cref="DomainChallenge"/> against the injected private DNS resolver.
    /// If the challenge was previously <see cref="DomainVerificationStatus.Verified"/> and the
    /// expected TXT record is missing or owned by another scope/domain, marks the challenge
    /// <see cref="DomainVerificationStatus.Failed"/> and disables <paramref name="route"/>.
    /// </summary>
    public async Task<DomainVerificationOutcome> VerifyAsync(
        DomainChallenge challenge,
        RouteVersion? route = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(challenge);

        if (route is not null && route.Scope != challenge.Scope)
        {
            throw new InvalidOperationException(
                $"Route '{route.Id}' scope '{route.Scope}' does not match challenge scope '{challenge.Scope}'.");
        }

        var previousStatus = challenge.Status;
        var now = _clock.GetUtcNow();
        var records = await _dnsResolver
            .ResolveTxtRecordsAsync(challenge.ChallengeRecordName, cancellationToken)
            .ConfigureAwait(false);

        if (challenge.MatchesDnsTxtRecords(records))
        {
            if (HasForeignTokenOwnership(challenge))
            {
                var ownershipFailure = challenge.MarkFailed(now, "token_ownership_conflict");
                var disabledRoute = previousStatus == DomainVerificationStatus.Verified && route is not null
                    ? DisableRoute(route)
                    : route;

                return new DomainVerificationOutcome(
                    ownershipFailure,
                    previousStatus,
                    DriftDetected: previousStatus == DomainVerificationStatus.Verified,
                    RouteDisabled: previousStatus == DomainVerificationStatus.Verified && route is not null,
                    disabledRoute,
                    $"domain_verification_failed domain={challenge.Domain} reason=token_ownership_conflict");
            }

            var verified = challenge.MarkVerified(now);
            return new DomainVerificationOutcome(
                verified,
                previousStatus,
                DriftDetected: false,
                RouteDisabled: false,
                route,
                $"domain_verified domain={challenge.Domain} scope={challenge.Scope}");
        }

        var failureReason = BuildFailureReason(challenge, records);
        var failed = challenge.MarkFailed(now, failureReason);
        var isDrift = previousStatus == DomainVerificationStatus.Verified;
        var updatedRoute = isDrift && route is not null ? DisableRoute(route) : route;

        return new DomainVerificationOutcome(
            failed,
            previousStatus,
            DriftDetected: isDrift,
            RouteDisabled: isDrift && route is not null,
            updatedRoute,
            isDrift
                ? $"domain_drift_detected domain={challenge.Domain} reason={failureReason} route_disabled={route is not null}"
                : $"domain_verification_failed domain={challenge.Domain} reason={failureReason}");
    }

    private bool HasForeignTokenOwnership(DomainChallenge challenge)
    {
        lock (_gate)
        {
            return _tokenOwners.TryGetValue(challenge.VerificationToken, out var owner)
                && (owner.Scope != challenge.Scope
                    || !string.Equals(owner.Domain, challenge.Domain, StringComparison.Ordinal));
        }
    }

    private string BuildFailureReason(DomainChallenge challenge, IReadOnlyList<string>? records)
    {
        if (records is null || records.Count == 0)
        {
            return challenge.Status == DomainVerificationStatus.Verified
                ? "dns_drift_txt_record_missing"
                : "dns_txt_record_missing";
        }

        lock (_gate)
        {
            foreach (var record in records)
            {
                var trimmed = record?.Trim();
                if (!string.IsNullOrEmpty(trimmed)
                    && _tokenOwners.TryGetValue(trimmed, out var owner)
                    && (owner.Scope != challenge.Scope
                        || !string.Equals(owner.Domain, challenge.Domain, StringComparison.Ordinal)))
                {
                    return "token_ownership_mismatch";
                }
            }
        }

        return challenge.Status == DomainVerificationStatus.Verified
            ? "dns_drift_token_mismatch"
            : "dns_token_mismatch";
    }

    private static RouteVersion DisableRoute(RouteVersion route) =>
        RouteVersion.Create(
            route.Id,
            route.Scope,
            route.Identity,
            route.TransportKey,
            route.InstanceId,
            route.SecretRef,
            route.OptionsRef,
            route.Limits,
            RouteVerificationState.Suspended,
            isEnabled: false);
}
