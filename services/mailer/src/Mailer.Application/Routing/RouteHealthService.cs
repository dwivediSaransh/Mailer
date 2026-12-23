using System;
using System.Collections.Generic;
using Mailer.Domain.Routing;

namespace Mailer.Application.Routing;

/// <summary>
/// The three states of one route's circuit. Closed routes are usable; Open routes refuse every
/// attempt until the recovery window elapses; HalfOpen admits exactly one probe so the breaker
/// re-closes on evidence instead of reopening on a timer alone.
/// </summary>
public enum RouteCircuitState
{
    /// <summary>The route is usable and failures are being counted.</summary>
    Closed = 0,

    /// <summary>The circuit is open: attempts are refused until the recovery window elapses.</summary>
    Open = 1,

    /// <summary>The recovery window elapsed: a single probe is allowed before a verdict.</summary>
    HalfOpen = 2
}

/// <summary>
/// One recorded outcome for one route version. Only the route id, whether the attempt succeeded,
/// when it was observed and a stable reason cross the boundary; no recipient, content or credential
/// is carried.
/// </summary>
public sealed record RouteHealthObservation(
    string RouteVersionId,
    bool Succeeded,
    DateTimeOffset ObservedAt,
    string? Reason);

/// <summary>
/// The current circuit state and admission verdict for one route version. <see cref="IsAdmissible"/>
/// is false for an open circuit and while a half-open probe is in flight, so a caller cannot use
/// the route during either state. The decision is a pure read: recording outcomes is the only
/// thing that changes state.
/// </summary>
public sealed record RouteHealthDecision(
    RouteCircuitState State,
    string RouteVersionId,
    bool IsAdmissible,
    int ConsecutiveFailures,
    int FailureThreshold,
    bool ProbeInFlight,
    DateTimeOffset? OpensAt,
    DateTimeOffset? ReopensAt,
    string AuditReason)
{
    /// <summary>True when the circuit is open and refuses attempts.</summary>
    public bool IsOpen => State == RouteCircuitState.Open;

    /// <summary>True when the recovery window elapsed and one probe is outstanding.</summary>
    public bool IsHalfOpen => State == RouteCircuitState.HalfOpen;
}

/// <summary>
/// Bounded circuit configuration. The threshold is the number of consecutive failures that opens
/// the circuit; the recovery window is how long the circuit stays open before one probe is allowed.
/// Both are explicit, so a default or zero value can never silently mean unlimited.
/// </summary>
public sealed class RouteHealthOptions
{
    /// <summary>Three consecutive failures opens the circuit for 30 seconds.</summary>
    public static RouteHealthOptions Default { get; } = new(3, TimeSpan.FromSeconds(30));

    /// <summary>
    /// Creates the options. A threshold below one or a non-positive recovery window is rejected.
    /// </summary>
    /// <param name="failureThreshold">Consecutive failures that open the circuit; at least one.</param>
    /// <param name="recoveryWindow">How long the circuit stays open before one probe; positive.</param>
    /// <exception cref="ArgumentException">A bound is zero, negative or otherwise invalid.</exception>
    public RouteHealthOptions(int failureThreshold, TimeSpan recoveryWindow)
    {
        if (failureThreshold < 1)
        {
            throw new ArgumentException("The failure threshold must be at least one.", nameof(failureThreshold));
        }

        if (recoveryWindow <= TimeSpan.Zero)
        {
            throw new ArgumentException("The recovery window must be positive.", nameof(recoveryWindow));
        }

        FailureThreshold = failureThreshold;
        RecoveryWindow = recoveryWindow;
    }

    /// <summary>Consecutive failures that open the circuit; never zero.</summary>
    public int FailureThreshold { get; }

    /// <summary>How long the circuit stays open before a single probe is allowed.</summary>
    public TimeSpan RecoveryWindow { get; }
}

/// <summary>
/// Per-route circuit breaker. Every attempt outcome for a route version is recorded once; the
/// circuit opens at the configured consecutive-failure threshold and stays open until the recovery
/// window elapses, then admits a single probe that closes it on success or re-opens it on failure.
/// A successful observation below the threshold resets the consecutive count, so one good attempt
/// never erases an established pattern and one failure never opens the circuit early.
/// </summary>
public sealed class RouteHealthService
{
    private readonly RouteHealthOptions _options;
    private readonly TimeProvider _clock;
    private readonly Dictionary<string, RouteHealthState> _states = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    /// <summary>
    /// Creates the breaker. The clock is injected so tests and hosts share one time source.
    /// </summary>
    /// <param name="clock">The injected clock used for recovery-window boundaries.</param>
    /// <param name="options">Circuit bounds; defaults to <see cref="RouteHealthOptions.Default"/>.</param>
    /// <exception cref="ArgumentNullException">The clock is null.</exception>
    public RouteHealthService(TimeProvider clock, RouteHealthOptions? options = null)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _options = options ?? RouteHealthOptions.Default;
    }

    /// <summary>The configured bounds in force.</summary>
    public RouteHealthOptions Options => _options;

    /// <summary>
    /// Records one attempt outcome and returns the resulting decision. Outcomes observed while the
    /// circuit is still open inside its recovery window are ignored, because the breaker, not the
    /// sample, decides until the window elapses.
    /// </summary>
    /// <param name="observation">The route id, verdict, timestamp and stable reason.</param>
    /// <returns>The decision after the observation was applied.</returns>
    /// <exception cref="ArgumentNullException">The observation is null.</exception>
    /// <exception cref="ArgumentException">The route id is empty or the timestamp is the default.</exception>
    public RouteHealthDecision RecordOutcome(RouteHealthObservation observation)
    {
        if (observation is null)
        {
            throw new ArgumentNullException(nameof(observation));
        }

        if (!IsValidRouteId(observation.RouteVersionId))
        {
            throw new ArgumentException(
                "A route health outcome requires a non-empty route version id.",
                nameof(observation));
        }

        if (observation.ObservedAt == default)
        {
            throw new ArgumentException("The observation timestamp is required.", nameof(observation));
        }

        lock (_gate)
        {
            var state = GetOrCreate(observation.RouteVersionId);
            var now = observation.ObservedAt;

            if (state.Circuit == RouteCircuitState.Open && state.ReopensAt is { } reopensAt && now < reopensAt)
            {
                // Still inside the open window: the breaker decides, the sample is ignored.
                return Build(observation.RouteVersionId, state, now);
            }

            if (state.Circuit == RouteCircuitState.HalfOpen)
            {
                if (observation.Succeeded)
                {
                    state.Circuit = RouteCircuitState.Closed;
                    state.ConsecutiveFailures = 0;
                    state.OpensAt = null;
                    state.ReopensAt = null;
                    state.ProbeInFlight = false;
                }
                else
                {
                    state.Circuit = RouteCircuitState.Open;
                    state.ConsecutiveFailures = _options.FailureThreshold;
                    state.OpensAt = now;
                    state.ReopensAt = now + _options.RecoveryWindow;
                    state.ProbeInFlight = false;
                }

                return Build(observation.RouteVersionId, state, now);
            }

            if (observation.Succeeded)
            {
                state.ConsecutiveFailures = 0;
            }
            else
            {
                state.ConsecutiveFailures++;

                if (state.ConsecutiveFailures >= _options.FailureThreshold)
                {
                    state.Circuit = RouteCircuitState.Open;
                    state.OpensAt = now;
                    state.ReopensAt = now + _options.RecoveryWindow;
                }
            }

            return Build(observation.RouteVersionId, state, now);
        }
    }

    /// <summary>Records one outcome for an already validated route version.</summary>
    /// <param name="route">The route version whose attempt was observed.</param>
    /// <param name="succeeded">True when the attempt completed without a transport failure.</param>
    /// <param name="observedAt">When it was observed; defaults to the injected clock.</param>
    /// <param name="reason">A stable, non-sensitive reason for the audit line.</param>
    /// <returns>The decision after the observation was applied.</returns>
    /// <exception cref="ArgumentNullException">The route is null.</exception>
    public RouteHealthDecision RecordOutcome(
        RouteVersion route,
        bool succeeded,
        DateTimeOffset? observedAt = null,
        string? reason = null)
    {
        if (route is null)
        {
            throw new ArgumentNullException(nameof(route));
        }

        return RecordOutcome(new RouteHealthObservation(
            route.Id.Value,
            succeeded,
            observedAt ?? _clock.GetUtcNow(),
            reason));
    }

    /// <summary>
    /// Returns the decision for a route, advancing an open circuit past its recovery window and
    /// issuing the single half-open probe. The call may change circuit state (the probe slot); use
    /// <see cref="Peek"/> when a read-only verdict is required. A half-open circuit with an
    /// outstanding probe refuses the route, so a probe cannot be multiplied into a traffic flood.
    /// </summary>
    /// <param name="route">The route version to inspect.</param>
    /// <returns>The current decision.</returns>
    /// <exception cref="ArgumentNullException">The route is null.</exception>
    public RouteHealthDecision IsAdmissible(RouteVersion route)
    {
        if (route is null)
        {
            throw new ArgumentNullException(nameof(route));
        }

        return Evaluate(route.Id.Value);
    }

    /// <summary>
    /// Returns the current decision for a route version id, advancing an open circuit to half-open
    /// once the recovery window has elapsed. The call itself does not record an outcome.
    /// </summary>
    /// <param name="routeVersionId">The pinned route version id.</param>
    /// <returns>The current decision.</returns>
    /// <exception cref="ArgumentException">The route version id is empty.</exception>
    public RouteHealthDecision Evaluate(string routeVersionId)
    {
        if (!IsValidRouteId(routeVersionId))
        {
            throw new ArgumentException("A route version id is required.", nameof(routeVersionId));
        }

        lock (_gate)
        {
            var state = GetOrCreate(routeVersionId);
            var now = _clock.GetUtcNow();
            var issuingProbe = false;

            if (state.Circuit == RouteCircuitState.Open && state.ReopensAt is { } reopensAt && now >= reopensAt)
            {
                state.Circuit = RouteCircuitState.HalfOpen;
                state.ProbeInFlight = true;
                issuingProbe = true;
            }

            // The call that opens the probe slot owns it and is admissible; any further call
            // before a verdict is refused, so one probe cannot be multiplied into traffic.
            return Build(routeVersionId, state, now, issuingProbe);
        }
    }

    /// <summary>
    /// Returns the current decision for a route version without changing state. Unlike Evaluate, an
    /// open circuit whose recovery window has elapsed is still reported as Open and not admissible,
    /// so a read (including a paused-route denial) cannot advance the breaker or issue a probe.
    /// </summary>
    /// <param name="routeVersionId">The pinned route version id.</param>
    /// <returns>The current decision.</returns>
    /// <exception cref="ArgumentException">The route version id is empty.</exception>
    public RouteHealthDecision Peek(string routeVersionId)
    {
        if (!IsValidRouteId(routeVersionId))
        {
            throw new ArgumentException("A route version id is required.", nameof(routeVersionId));
        }

        lock (_gate)
        {
            var state = GetOrCreate(routeVersionId);
            return Build(routeVersionId, state, _clock.GetUtcNow());
        }
    }

    /// <summary>Route versions whose circuit is open or probing, for diagnostics.</summary>
    public IReadOnlyCollection<string> OpenRoutes
    {
        get
        {
            lock (_gate)
            {
                var result = new List<string>();
                foreach (var pair in _states)
                {
                    if (pair.Value.Circuit is RouteCircuitState.Open or RouteCircuitState.HalfOpen)
                    {
                        result.Add(pair.Key);
                    }
                }

                return result.AsReadOnly();
            }
        }
    }

    private RouteHealthState GetOrCreate(string routeVersionId)
    {
        if (_states.TryGetValue(routeVersionId, out var existing))
        {
            return existing;
        }

        var created = new RouteHealthState { FailureThreshold = _options.FailureThreshold };
        _states[routeVersionId] = created;
        return created;
    }

    private RouteHealthDecision Build(
        string routeVersionId,
        RouteHealthState state,
        DateTimeOffset now,
        bool probeSlot = false)
    {
        var admissible = probeSlot
            || (state.Circuit != RouteCircuitState.Open
                && !(state.Circuit == RouteCircuitState.HalfOpen && state.ProbeInFlight));

        var audit = state.Circuit switch
        {
            RouteCircuitState.Closed =>
                $"route_health=closed route={routeVersionId} consecutive_failures={state.ConsecutiveFailures}/" +
                $"{state.FailureThreshold} admissible={admissible}",
            RouteCircuitState.Open =>
                $"route_health=open route={routeVersionId} consecutive_failures={state.ConsecutiveFailures}/" +
                $"{state.FailureThreshold} opens_at={state.OpensAt:O} reopens_at={state.ReopensAt:O} " +
                $"admissible={admissible}",
            _ =>
                $"route_health=half_open route={routeVersionId} probe_in_flight={state.ProbeInFlight} " +
                $"probe_slot={probeSlot} admissible={admissible} checked_at={now:O}"
        };

        return new RouteHealthDecision(
            state.Circuit,
            routeVersionId,
            admissible,
            state.ConsecutiveFailures,
            state.FailureThreshold,
            state.ProbeInFlight,
            state.OpensAt,
            state.ReopensAt,
            audit);
    }

    private static bool IsValidRouteId(string? routeVersionId) =>
        !string.IsNullOrWhiteSpace(routeVersionId)
        && routeVersionId == routeVersionId.Trim()
        && routeVersionId.Length <= RouteVersionId.MaxLength;

    private sealed class RouteHealthState
    {
        public RouteCircuitState Circuit { get; set; } = RouteCircuitState.Closed;

        public int ConsecutiveFailures { get; set; }

        public int FailureThreshold { get; init; } = 1;

        public DateTimeOffset? OpensAt { get; set; }

        public DateTimeOffset? ReopensAt { get; set; }

        public bool ProbeInFlight { get; set; }
    }
}