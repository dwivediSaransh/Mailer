using System;
using System.Collections.Generic;
using System.Linq;
using Mailer.Domain.Routing;
using Mailer.Domain.Tenancy;

namespace Mailer.Application.Routing;

/// <summary>
/// Why a pinned route is refused for the next attempt. Every denial is a refusal, never a
/// permission to select a different transport or a caller-chosen provider.
/// </summary>
public enum RoutePauseDenial
{
    /// <summary>No denial; the default member of this enum. Never returned as a refusal.</summary>
    None = 0,

    /// <summary>The route version is paused by an operator until it is resumed.</summary>
    Paused = 1,

    /// <summary>The route's circuit is open and the recovery window has not elapsed.</summary>
    CircuitOpen = 2,

    /// <summary>The route's circuit is half-open and a probe attempt is already outstanding.</summary>
    CircuitProbeInFlight = 3
}

/// <summary>
/// One audited manual pause or resume event for one route version. <see cref="ChangedAt"/> is when
/// this event happened and <see cref="PausedAt"/> is the original pause start, set only on a resume
/// event so the audit line quotes both. Operator, reason and scope are the evidence a human can
/// quote; the credential reference never appears.
/// </summary>
public sealed record RoutePauseRecord(
    string RouteVersionId,
    string ScopeDescription,
    string Operator,
    string Reason,
    DateTimeOffset ChangedAt,
    DateTimeOffset? PausedAt)
{
    /// <summary>True when this event resumes a pause rather than starting one.</summary>
    public bool IsResumed => PausedAt is not null;

    /// <summary>Canonical audit line for the event.</summary>
    public string Audit => IsResumed
        ? $"route_resumed route={RouteVersionId} scope={ScopeDescription} " +
          $"paused_at={PausedAt:O} resumed_at={ChangedAt:O} operator={Operator} reason={Reason}"
        : $"route_paused route={RouteVersionId} scope={ScopeDescription} " +
          $"paused_at={ChangedAt:O} operator={Operator} reason={Reason}";
}

/// <summary>
/// The verdict for the pinned route on its next attempt. <see cref="IsAllowed"/> is true only when
/// the route is neither paused nor refusing at its circuit; a denial carries the pinned route id,
/// the active pause record when there is one and the health decision that justified the refusal.
/// The gate never returns or consults a second route.
/// </summary>
public sealed record RoutePauseDecision(
    bool IsAllowed,
    string RouteVersionId,
    RoutePauseDenial Denial,
    RoutePauseRecord? Pause,
    RouteHealthDecision? Health,
    string AuditReason)
{
    /// <summary>True when the pinned route must not be used for the next attempt.</summary>
    public bool IsBlocked => !IsAllowed;
}

/// <summary>
/// Manual pause and resume of one route version, with an append-only audit of every pause and
/// resume event. Pausing refuses the pinned route immediately and resuming restores it; a pause
/// never opens or closes the circuit, and a circuit never pauses the route, so each refusal is
/// attributable to exactly one cause. The store is in memory and therefore lost with the process;
/// the audit is the evidence for this runtime, not a durable history.
/// </summary>
public sealed class RoutePauseService
{
    private readonly TimeProvider _clock;
    private readonly List<PauseEntry> _audit = new();
    private readonly Dictionary<string, PauseEntry> _active = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    /// <summary>
    /// Creates the pause service. The clock is injected so audit timestamps and the resume boundary
    /// are deterministic under test.
    /// </summary>
    /// <param name="clock">The injected clock used when an event timestamp is not supplied.</param>
    /// <exception cref="ArgumentNullException">The clock is null.</exception>
    public RoutePauseService(TimeProvider clock)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    /// <summary>
    /// Pauses the route version and records the audit event. A second pause while already paused
    /// appends a new event that supersedes the previous pause for admission purposes.
    /// </summary>
    /// <param name="route">The route version to pause; its id is the audit key.</param>
    /// <param name="operatorName">The acting operator or system identity; required.</param>
    /// <param name="reason">The reason for the pause; required.</param>
    /// <param name="at">When the pause took effect; defaults to the injected clock.</param>
    /// <returns>The pause event, with a null pause start on the resume side.</returns>
    /// <exception cref="ArgumentNullException">The route is null.</exception>
    /// <exception cref="ArgumentException">The operator or reason is empty or malformed.</exception>
    public RoutePauseRecord PauseRoute(
        RouteVersion route,
        string operatorName,
        string reason,
        DateTimeOffset? at = null)
    {
        ValidateRoute(route);
        ValidateOperator(operatorName);
        ValidateReason(reason);

        var entry = new PauseEntry
        {
            RouteVersionId = route.Id.Value,
            ScopeDescription = DescribeScope(route.Scope),
            Operator = operatorName.Trim(),
            Reason = reason.Trim(),
            ChangedAt = at ?? _clock.GetUtcNow(),
            PausedAt = null
        };

        lock (_gate)
        {
            _audit.Add(entry);
            _active[entry.RouteVersionId] = entry;
        }

        return ToRecord(entry);
    }

    /// <summary>
    /// Resumes the active pause of the route version and records the audit event. Resuming a route
    /// that is not paused is refused rather than silently accepted.
    /// </summary>
    /// <param name="route">The route version to resume.</param>
    /// <param name="operatorName">The acting operator or system identity; required.</param>
    /// <param name="reason">The reason for the resume; required.</param>
    /// <param name="at">When the resume took effect; defaults to the injected clock.</param>
    /// <returns>The resume event, carrying the original pause start.</returns>
    /// <exception cref="ArgumentNullException">The route is null.</exception>
    /// <exception cref="ArgumentException">The operator or reason is empty or malformed.</exception>
    /// <exception cref="InvalidOperationException">The route is not paused.</exception>
    public RoutePauseRecord ResumeRoute(
        RouteVersion route,
        string operatorName,
        string reason,
        DateTimeOffset? at = null)
    {
        ValidateRoute(route);
        ValidateOperator(operatorName);
        ValidateReason(reason);

        PauseEntry? active = null;
        lock (_gate)
        {
            if (!_active.TryGetValue(route.Id.Value, out active) || active.PausedAt is not null)
            {
                throw new InvalidOperationException(
                    $"Route {route.Id.Value} is not paused; nothing was resumed.");
            }

            var resumed = new PauseEntry
            {
                RouteVersionId = active.RouteVersionId,
                ScopeDescription = active.ScopeDescription,
                Operator = operatorName.Trim(),
                Reason = reason.Trim(),
                ChangedAt = at ?? _clock.GetUtcNow(),
                PausedAt = active.ChangedAt
            };

            _audit.Add(resumed);
            _active.Remove(route.Id.Value);
            return ToRecord(resumed);
        }
    }

    /// <summary>The active pause of a route version, or null when it is not paused.</summary>
    /// <param name="routeVersionId">The pinned route version id.</param>
    /// <returns>The active pause event, or null.</returns>
    /// <exception cref="ArgumentException">The route version id is empty.</exception>
    public RoutePauseRecord? GetPause(string routeVersionId)
    {
        if (!IsValidRouteId(routeVersionId))
        {
            throw new ArgumentException("A route version id is required.", nameof(routeVersionId));
        }

        lock (_gate)
        {
            return _active.TryGetValue(routeVersionId, out var active) && active.PausedAt is null
                ? ToRecord(active)
                : null;
        }
    }

    /// <summary>True when the route version is paused.</summary>
    /// <param name="routeVersionId">The pinned route version id.</param>
    /// <returns>True when an active pause exists.</returns>
    public bool IsPaused(string routeVersionId) => GetPause(routeVersionId) is not null;

    /// <summary>Every pause and resume event in chronological order, including superseded ones.</summary>
    /// <returns>An immutable snapshot of the audit list.</returns>
    public IReadOnlyList<RoutePauseRecord> GetAudit()
    {
        lock (_gate)
        {
            return _audit.Select(ToRecord).ToList().AsReadOnly();
        }
    }

    /// <summary>
    /// The single admission gate for the pinned route: paused routes are refused before the circuit
    /// is even consulted, and an open or probing circuit is refused only when no pause applies. The
    /// decision names the pinned route and never an alternate one, so a paused or open route cannot
    /// be dodged by selecting a different transport.
    /// </summary>
    /// <param name="route">The pinned route version for this attempt.</param>
    /// <param name="health">The circuit breaker that reports the route's health.</param>
    /// <returns>The admission decision with its audit reason.</returns>
    /// <exception cref="ArgumentNullException">The route or the health service is null.</exception>
    public RoutePauseDecision Evaluate(RouteVersion route, RouteHealthService health)
    {
        if (route is null)
        {
            throw new ArgumentNullException(nameof(route));
        }

        if (health is null)
        {
            throw new ArgumentNullException(nameof(health));
        }

        RoutePauseRecord? pause;
        lock (_gate)
        {
            pause = _active.TryGetValue(route.Id.Value, out var active) && active.PausedAt is null
                ? ToRecord(active)
                : null;
        }

        if (pause is not null)
        {
            // The pause is authoritative and wins before the circuit is consulted. Peek is a pure
            // read, so a paused route can never advance an open circuit to half-open and burn its
            // only probe; that would refuse the route permanently after the resume.
            var pausedHealth = health.Peek(route.Id.Value);
            return new RoutePauseDecision(
                false,
                route.Id.Value,
                RoutePauseDenial.Paused,
                pause,
                pausedHealth,
                $"route_denial=paused route={route.Id.Value} scope={DescribeScope(route.Scope)} " +
                $"operator={pause.Operator} reason={pause.Reason} paused_at={pause.ChangedAt:O}; " +
                "the pinned route is refused and no alternate route is considered");
        }

        var healthDecision = health.Evaluate(route.Id.Value);

        if (!healthDecision.IsAdmissible)
        {
            var denial = healthDecision.IsHalfOpen && healthDecision.ProbeInFlight
                ? RoutePauseDenial.CircuitProbeInFlight
                : RoutePauseDenial.CircuitOpen;

            return new RoutePauseDecision(
                false,
                route.Id.Value,
                denial,
                null,
                healthDecision,
                $"route_denial={DenialToken(denial)} " +
                $"route={route.Id.Value} consecutive_failures={healthDecision.ConsecutiveFailures}/" +
                $"{healthDecision.FailureThreshold} opens_at={healthDecision.OpensAt:O} " +
                $"reopens_at={healthDecision.ReopensAt:O}; the pinned route is refused and no alternate " +
                "route is considered");
        }

        return new RoutePauseDecision(
            true,
            route.Id.Value,
            RoutePauseDenial.None,
            null,
            healthDecision,
            $"route_admissible route={route.Id.Value} state={healthDecision.State} " +
            $"consecutive_failures={healthDecision.ConsecutiveFailures}/" +
            $"{healthDecision.FailureThreshold} pause=none");
    }

    private static string DenialToken(RoutePauseDenial denial) => denial switch
    {
        RoutePauseDenial.Paused => "paused",
        RoutePauseDenial.CircuitOpen => "circuit_open",
        RoutePauseDenial.CircuitProbeInFlight => "circuit_probe_in_flight",
        _ => "none"
    };

    private RoutePauseRecord ToRecord(PauseEntry entry) => new(
        entry.RouteVersionId,
        entry.ScopeDescription,
        entry.Operator,
        entry.Reason,
        entry.ChangedAt,
        entry.PausedAt);

    private static void ValidateRoute(RouteVersion route)
    {
        if (route is null)
        {
            throw new ArgumentNullException(nameof(route));
        }

        if (!IsValidRouteId(route.Id.Value))
        {
            throw new ArgumentException("A route version requires a non-empty route version id.", nameof(route));
        }
    }

    private static void ValidateOperator(string? operatorName)
    {
        if (string.IsNullOrWhiteSpace(operatorName))
        {
            throw new ArgumentException("An operator or system identity is required.", nameof(operatorName));
        }

        if (operatorName.Length > 255)
        {
            throw new ArgumentException("The operator must not exceed 255 characters.", nameof(operatorName));
        }
    }

    private static void ValidateReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new ArgumentException("A reason is required for every pause and resume event.", nameof(reason));
        }

        if (reason.Length > 512)
        {
            throw new ArgumentException("The reason must not exceed 512 characters.", nameof(reason));
        }
    }

    private static bool IsValidRouteId(string? routeVersionId) =>
        !string.IsNullOrWhiteSpace(routeVersionId)
        && routeVersionId == routeVersionId.Trim()
        && routeVersionId.Length <= RouteVersionId.MaxLength;

    private static string DescribeScope(Scope scope) =>
        $"tenant={scope.Tenant.Value} app={scope.App.Value} stream={scope.Stream.Value}";

    private sealed class PauseEntry
    {
        public string RouteVersionId { get; set; } = string.Empty;

        public string ScopeDescription { get; set; } = string.Empty;

        public string Operator { get; set; } = string.Empty;

        public string Reason { get; set; } = string.Empty;

        public DateTimeOffset ChangedAt { get; set; }

        public DateTimeOffset? PausedAt { get; set; }
    }
}