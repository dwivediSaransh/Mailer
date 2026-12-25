using System;
using System.Linq;
using Mailer.Domain.Routing;
using Mailer.Domain.Tenancy;
using Xunit;

using App = Mailer.Application.Routing;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for route health (MLR-0087): the circuit opens at the configured consecutive
/// failure threshold, admits a single probe after its recovery window, and closes on a successful
/// probe or re-opens on a failed one. The manual pause gate refuses the pinned route while paused,
/// audits every pause and resume with operator, reason, scope and timestamp, and never substitutes
/// an alternate route. Local fixture only: no transport, SES, database or real recipient is used.
/// </summary>
public sealed class RoutePauseTests
{
    private const string TenantText = "tenant_local_fixture";
    private const string AppText = "app_local_fixture";
    private const string StreamText = "stream_local_fixture";
    private const string VersionText = "vision-tx-r1";
    private const string SecondVersionText = "vision-tx-r2";
    private const string TransportKey = "ses-v2";
    private const string InstanceId = "ses-account-region-1";
    private const string SecondInstanceId = "ses-account-region-2";
    private const string SecretRef = "vault/vision/ses";
    private const string OptionsRef = "ses/vision";
    private const string Operator = "ops-oncall";
    private const string PauseReason = "receiving-domain-suspicion";
    private const string ResumeReason = "provider-confirmed-clean";

    private static readonly DateTimeOffset Start = new(2026, 12, 23, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Circuit_Stays_Closed_Below_The_Failure_Threshold()
    {
        var clock = new ManualClock(Start);
        var health = new App.RouteHealthService(clock, new App.RouteHealthOptions(3, TimeSpan.FromSeconds(30)));
        var route = Version();

        var first = health.RecordOutcome(route, succeeded: false, Start);
        var second = health.RecordOutcome(route, succeeded: false, Start.AddSeconds(1));

        Assert.Equal(App.RouteCircuitState.Closed, first.State);
        Assert.True(first.IsAdmissible);
        Assert.Equal(1, first.ConsecutiveFailures);
        Assert.Equal(3, first.FailureThreshold);
        Assert.Null(first.OpensAt);
        Assert.True(second.IsAdmissible);
        Assert.Equal(2, second.ConsecutiveFailures);
    }

    [Fact]
    public void Circuit_Opens_At_The_Failure_Threshold_And_Refuses_Until_The_Window_Elapses()
    {
        var clock = new ManualClock(Start);
        var health = new App.RouteHealthService(clock, new App.RouteHealthOptions(3, TimeSpan.FromSeconds(30)));
        var route = Version();

        health.RecordOutcome(route, succeeded: false, Start.AddSeconds(1));
        health.RecordOutcome(route, succeeded: false, Start.AddSeconds(2));
        var opened = health.RecordOutcome(route, succeeded: false, Start.AddSeconds(3));

        Assert.Equal(App.RouteCircuitState.Open, opened.State);
        Assert.False(opened.IsAdmissible);
        Assert.Equal(Start.AddSeconds(3), opened.OpensAt);
        Assert.Equal(Start.AddSeconds(33), opened.ReopensAt);
        Assert.Equal(3, opened.ConsecutiveFailures);
        Assert.Contains("route_health=open", opened.AuditReason);

        // The breaker, not the sample, decides while the window is open.
        var stillOpen = health.RecordOutcome(route, succeeded: true, Start.AddSeconds(10));
        Assert.Equal(App.RouteCircuitState.Open, stillOpen.State);
        Assert.False(stillOpen.IsAdmissible);
        Assert.Contains(route.Id.Value, health.OpenRoutes.ToArray());
    }

    [Fact]
    public void Circuit_HalfOpen_Admits_Exactly_One_Probe()
    {
        var clock = new ManualClock(Start);
        var health = new App.RouteHealthService(clock, new App.RouteHealthOptions(2, TimeSpan.FromSeconds(30)));
        var route = Version();

        health.RecordOutcome(route, succeeded: false, Start);
        health.RecordOutcome(route, succeeded: false, Start.AddSeconds(1));

        clock.Advance(TimeSpan.FromSeconds(29));
        var beforeWindow = health.IsAdmissible(route);
        Assert.Equal(App.RouteCircuitState.Open, beforeWindow.State);
        Assert.False(beforeWindow.IsAdmissible);

        clock.Advance(TimeSpan.FromSeconds(2));
        var probe = health.IsAdmissible(route);
        Assert.Equal(App.RouteCircuitState.HalfOpen, probe.State);
        Assert.True(probe.IsAdmissible);
        Assert.True(probe.ProbeInFlight);

        // A second probe is refused until the first verdict lands.
        var secondProbe = health.IsAdmissible(route);
        Assert.Equal(App.RouteCircuitState.HalfOpen, secondProbe.State);
        Assert.False(secondProbe.IsAdmissible);
        Assert.True(secondProbe.ProbeInFlight);
    }

    [Fact]
    public void Circuit_Closes_On_A_Success_After_The_HalfOpen_Probe()
    {
        var clock = new ManualClock(Start);
        var health = new App.RouteHealthService(clock, new App.RouteHealthOptions(2, TimeSpan.FromSeconds(30)));
        var route = Version();

        health.RecordOutcome(route, succeeded: false, Start);
        health.RecordOutcome(route, succeeded: false, Start.AddSeconds(1));
        clock.Advance(TimeSpan.FromSeconds(31));

        Assert.True(health.IsAdmissible(route).IsAdmissible);

        var closed = health.RecordOutcome(route, succeeded: true, Start.AddSeconds(32));

        Assert.Equal(App.RouteCircuitState.Closed, closed.State);
        Assert.True(closed.IsAdmissible);
        Assert.Equal(0, closed.ConsecutiveFailures);
        Assert.Null(closed.OpensAt);
        Assert.Null(closed.ReopensAt);
        Assert.DoesNotContain("route_health=open", closed.AuditReason);
    }

    [Fact]
    public void Circuit_Reopens_On_A_Failure_After_The_HalfOpen_Probe()
    {
        var clock = new ManualClock(Start);
        var health = new App.RouteHealthService(clock, new App.RouteHealthOptions(2, TimeSpan.FromSeconds(30)));
        var route = Version();

        health.RecordOutcome(route, succeeded: false, Start);
        health.RecordOutcome(route, succeeded: false, Start.AddSeconds(1));
        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.True(health.IsAdmissible(route).IsAdmissible);

        var reopened = health.RecordOutcome(route, succeeded: false, Start.AddSeconds(32));

        Assert.Equal(App.RouteCircuitState.Open, reopened.State);
        Assert.False(reopened.IsAdmissible);
        Assert.Equal(Start.AddSeconds(32), reopened.OpensAt);
        Assert.Equal(Start.AddSeconds(62), reopened.ReopensAt);
    }

    [Fact]
    public void Circuit_Success_Resets_The_Consecutive_Failure_Count()
    {
        var clock = new ManualClock(Start);
        var health = new App.RouteHealthService(clock, new App.RouteHealthOptions(3, TimeSpan.FromSeconds(30)));
        var route = Version();

        health.RecordOutcome(route, succeeded: false, Start);
        health.RecordOutcome(route, succeeded: false, Start.AddSeconds(1));
        var afterSuccess = health.RecordOutcome(route, succeeded: true, Start.AddSeconds(2));
        Assert.Equal(0, afterSuccess.ConsecutiveFailures);
        Assert.True(afterSuccess.IsAdmissible);

        var thirdFailure = health.RecordOutcome(route, succeeded: false, Start.AddSeconds(3));
        Assert.Equal(1, thirdFailure.ConsecutiveFailures);
        Assert.Equal(App.RouteCircuitState.Closed, thirdFailure.State);
        Assert.True(thirdFailure.IsAdmissible);
    }

    [Fact]
    public void Pause_Refuses_Route_Even_When_The_Circuit_Is_Closed()
    {
        var clock = new ManualClock(Start);
        var health = new App.RouteHealthService(clock, new App.RouteHealthOptions(3, TimeSpan.FromSeconds(30)));
        var pauses = new App.RoutePauseService(clock);
        var route = Version();

        pauses.PauseRoute(route, Operator, PauseReason, Start);
        var decision = pauses.Evaluate(route, health);

        Assert.False(decision.IsAllowed);
        Assert.True(decision.IsBlocked);
        Assert.Equal(App.RoutePauseDenial.Paused, decision.Denial);
        Assert.Equal(route.Id.Value, decision.RouteVersionId);
        Assert.NotNull(decision.Pause);
        Assert.True(decision.Health!.IsAdmissible);
        Assert.Contains("no alternate route is considered", decision.AuditReason, StringComparison.Ordinal);
    }

    [Fact]
    public void Pause_Is_Audited_With_Operator_Reason_Scope_And_Time()
    {
        var clock = new ManualClock(Start);
        var pauses = new App.RoutePauseService(clock);
        var route = Version();

        var record = pauses.PauseRoute(route, Operator, PauseReason, Start.AddMinutes(2));

        Assert.Equal(route.Id.Value, record.RouteVersionId);
        Assert.Equal(Operator, record.Operator);
        Assert.Equal(PauseReason, record.Reason);
        Assert.Equal(Start.AddMinutes(2), record.ChangedAt);
        Assert.Null(record.PausedAt);
        Assert.False(record.IsResumed);
        Assert.Contains("route_paused", record.Audit, StringComparison.Ordinal);
        Assert.Contains("tenant=" + TenantText, record.Audit, StringComparison.Ordinal);
        Assert.Contains("app=" + AppText, record.Audit, StringComparison.Ordinal);
        Assert.Contains("stream=" + StreamText, record.Audit, StringComparison.Ordinal);
        Assert.Contains(Operator, record.Audit, StringComparison.Ordinal);
        Assert.Contains(PauseReason, record.Audit, StringComparison.Ordinal);
        Assert.DoesNotContain(SecretRef, record.Audit, StringComparison.Ordinal);
        Assert.DoesNotContain("vault/", record.Audit, StringComparison.Ordinal);

        var audit = pauses.GetAudit();
        Assert.Single(audit);
        Assert.Equal(record.RouteVersionId, audit[0].RouteVersionId);
        Assert.Equal(record.Operator, audit[0].Operator);
        Assert.Equal(record.Reason, audit[0].Reason);
        Assert.Equal(record.ChangedAt, audit[0].ChangedAt);
        Assert.Null(audit[0].PausedAt);
    }

    [Fact]
    public void Resume_Restores_Use_And_Is_Audited()
    {
        var clock = new ManualClock(Start);
        var health = new App.RouteHealthService(clock, new App.RouteHealthOptions(3, TimeSpan.FromSeconds(30)));
        var pauses = new App.RoutePauseService(clock);
        var route = Version();

        pauses.PauseRoute(route, Operator, PauseReason, Start);
        Assert.False(pauses.Evaluate(route, health).IsAllowed);

        var resumed = pauses.ResumeRoute(route, Operator, ResumeReason, Start.AddMinutes(5));

        Assert.True(resumed.IsResumed);
        Assert.Equal(Start, resumed.PausedAt);
        Assert.Equal(Start.AddMinutes(5), resumed.ChangedAt);
        Assert.Contains("route_resumed", resumed.Audit, StringComparison.Ordinal);
        Assert.Contains(ResumeReason, resumed.Audit, StringComparison.Ordinal);

        var decision = pauses.Evaluate(route, health);
        Assert.True(decision.IsAllowed);
        Assert.Equal(App.RoutePauseDenial.None, decision.Denial);
        Assert.Null(decision.Pause);
        Assert.Equal(2, pauses.GetAudit().Count);
        Assert.False(pauses.IsPaused(route.Id.Value));
        Assert.Null(pauses.GetPause(route.Id.Value));
    }

    [Fact]
    public void Pause_Of_One_Route_Does_Not_Block_Another_Route()
    {
        var clock = new ManualClock(Start);
        var health = new App.RouteHealthService(clock, new App.RouteHealthOptions(3, TimeSpan.FromSeconds(30)));
        var pauses = new App.RoutePauseService(clock);
        var pausedRoute = Version(VersionText);
        var healthyRoute = Version(SecondVersionText, instanceId: SecondInstanceId);

        pauses.PauseRoute(pausedRoute, Operator, PauseReason, Start);

        Assert.False(pauses.Evaluate(pausedRoute, health).IsAllowed);
        var decision = pauses.Evaluate(healthyRoute, health);
        Assert.True(decision.IsAllowed);
        Assert.Equal(SecondVersionText, decision.RouteVersionId);
    }

    [Fact]
    public void Paused_Route_Is_Not_Replaced_By_A_Second_Route_For_The_Same_Scope()
    {
        var clock = new ManualClock(Start);
        var health = new App.RouteHealthService(clock, new App.RouteHealthOptions(3, TimeSpan.FromSeconds(30)));
        var pauses = new App.RoutePauseService(clock);
        var pinned = Version(VersionText);
        var alternate = Version(SecondVersionText, instanceId: SecondInstanceId);

        pauses.PauseRoute(pinned, Operator, PauseReason, Start);

        // The registry refuses ambiguity instead of picking the second route, so there is no
        // silent path from the paused route to the healthy one.
        var resolution = App.TransportResolver.Resolve(
            new[] { pinned, alternate },
            pinned.Scope,
            pinned.Identity,
            new Mailer.Ports.TransportCapabilities
            {
                TransportInstanceId = SecondInstanceId,
                Capabilities = new[]
                {
                    new Mailer.Ports.TransportCapability
                    {
                        Name = Mailer.Ports.TransportCapabilities.KnownCapabilityNames.Submit,
                        State = Mailer.Ports.TransportCapabilityState.Supported
                    }
                }
            });

        Assert.False(resolution.IsAllowed);
        Assert.Contains(App.TransportResolutionDenial.Ambiguous, resolution.Denials);
        Assert.Null(resolution.Route);

        var decision = pauses.Evaluate(pinned, health);
        Assert.False(decision.IsAllowed);
        Assert.Equal(App.RoutePauseDenial.Paused, decision.Denial);
        Assert.Equal(VersionText, decision.RouteVersionId);
        Assert.DoesNotContain(SecondVersionText, decision.AuditReason, StringComparison.Ordinal);
    }

    [Fact]
    public void Circuit_Open_Route_Is_Refused_By_The_Gate_When_Not_Paused()
    {
        var clock = new ManualClock(Start);
        var health = new App.RouteHealthService(clock, new App.RouteHealthOptions(2, TimeSpan.FromSeconds(30)));
        var pauses = new App.RoutePauseService(clock);
        var route = Version();

        health.RecordOutcome(route, succeeded: false, Start);
        health.RecordOutcome(route, succeeded: false, Start.AddSeconds(1));

        var decision = pauses.Evaluate(route, health);

        Assert.False(decision.IsAllowed);
        Assert.Equal(App.RoutePauseDenial.CircuitOpen, decision.Denial);
        Assert.Null(decision.Pause);
        Assert.False(decision.Health!.IsAdmissible);
        Assert.Contains("route_denial=circuit_open", decision.AuditReason, StringComparison.Ordinal);
    }

    [Fact]
    public void Circuit_HalfOpen_Probe_In_Flight_Is_Refused_By_The_Gate()
    {
        var clock = new ManualClock(Start);
        var health = new App.RouteHealthService(clock, new App.RouteHealthOptions(2, TimeSpan.FromSeconds(30)));
        var pauses = new App.RoutePauseService(clock);
        var route = Version();

        health.RecordOutcome(route, succeeded: false, Start);
        health.RecordOutcome(route, succeeded: false, Start.AddSeconds(1));
        clock.Advance(TimeSpan.FromSeconds(31));

        var probe = health.IsAdmissible(route);
        Assert.True(probe.IsAdmissible);
        Assert.True(probe.ProbeInFlight);

        var decision = pauses.Evaluate(route, health);
        Assert.False(decision.IsAllowed);
        Assert.Equal(App.RoutePauseDenial.CircuitProbeInFlight, decision.Denial);
    }

    [Fact]
    public void Evaluate_Does_Not_Change_Circuit_State_For_Closed_And_Inside_Window_Open()
    {
        var clock = new ManualClock(Start);
        var health = new App.RouteHealthService(clock, new App.RouteHealthOptions(3, TimeSpan.FromSeconds(30)));
        var pauses = new App.RoutePauseService(clock);
        var route = Version();

        health.RecordOutcome(route, succeeded: false, Start);
        health.RecordOutcome(route, succeeded: false, Start.AddSeconds(1));

        var first = pauses.Evaluate(route, health);
        var second = pauses.Evaluate(route, health);

        Assert.True(first.IsAllowed);
        Assert.True(second.IsAllowed);
        Assert.Equal(first.Health!.ConsecutiveFailures, second.Health!.ConsecutiveFailures);
        Assert.Equal(App.RouteCircuitState.Closed, second.Health!.State);
        Assert.Equal(2, second.Health!.ConsecutiveFailures);

        // Evaluating an open circuit does not record the probe outcome or open a second window.
        health.RecordOutcome(route, succeeded: false, Start.AddSeconds(2));
        var opened = pauses.Evaluate(route, health);
        Assert.Equal(App.RoutePauseDenial.CircuitOpen, opened.Denial);
        Assert.Equal(Start.AddSeconds(2) + TimeSpan.FromSeconds(30), opened.Health!.ReopensAt);
    }

    [Fact]
    public void Route_Evaluate_Advances_An_Elapsed_Open_Circuit_To_Its_Probe()
    {
        var clock = new ManualClock(Start);
        var health = new App.RouteHealthService(clock, new App.RouteHealthOptions(2, TimeSpan.FromSeconds(30)));
        var pauses = new App.RoutePauseService(clock);
        var route = Version();

        health.RecordOutcome(route, succeeded: false, Start);
        health.RecordOutcome(route, succeeded: false, Start.AddSeconds(1));
        clock.Advance(TimeSpan.FromSeconds(31));

        var probe = pauses.Evaluate(route, health);
        Assert.True(probe.IsAllowed);
        Assert.Equal(App.RouteCircuitState.HalfOpen, probe.Health!.State);
        Assert.True(probe.Health.ProbeInFlight);

        var second = pauses.Evaluate(route, health);
        Assert.False(second.IsAllowed);
        Assert.Equal(App.RoutePauseDenial.CircuitProbeInFlight, second.Denial);
    }

    [Fact]
    public void Repeated_Pause_Appends_A_New_Event_And_Supersedes_The_Active_Pause()
    {
        var clock = new ManualClock(Start);
        var pauses = new App.RoutePauseService(clock);
        var route = Version();

        var first = pauses.PauseRoute(route, Operator, "first-reason", Start);
        var second = pauses.PauseRoute(route, "ops-lead", "second-reason", Start.AddMinutes(1));

        Assert.Equal("first-reason", first.Reason);
        Assert.Equal("second-reason", second.Reason);
        Assert.Equal("ops-lead", second.Operator);
        Assert.Equal(2, pauses.GetAudit().Count);
        Assert.Equal(second.Operator, pauses.GetPause(route.Id.Value)!.Operator);
        Assert.Equal(second.Reason, pauses.GetPause(route.Id.Value)!.Reason);

        var decision = pauses.Evaluate(route, new App.RouteHealthService(clock));
        Assert.False(decision.IsAllowed);
        Assert.Equal(App.RoutePauseDenial.Paused, decision.Denial);
        Assert.Equal("ops-lead", decision.Pause!.Operator);
        Assert.Equal("second-reason", decision.Pause.Reason);
    }

    [Fact]
    public void Pause_And_Resume_Require_Non_Empty_Operator_And_Reason()
    {
        var clock = new ManualClock(Start);
        var pauses = new App.RoutePauseService(clock);
        var route = Version();

        Assert.Throws<ArgumentNullException>(() => pauses.PauseRoute(null!, Operator, PauseReason, Start));
        Assert.Throws<ArgumentException>(() => pauses.PauseRoute(route, "  ", PauseReason, Start));
        Assert.Throws<ArgumentException>(() => pauses.PauseRoute(route, Operator, "   ", Start));
        Assert.Throws<ArgumentException>(() => pauses.ResumeRoute(route, Operator, "", Start));

        Assert.Empty(pauses.GetAudit());
        Assert.False(pauses.IsPaused(route.Id.Value));
    }

    [Fact]
    public void Resume_Of_An_Unpaused_Route_Is_Refused()
    {
        var clock = new ManualClock(Start);
        var pauses = new App.RoutePauseService(clock);
        var route = Version();

        Assert.Throws<InvalidOperationException>(() => pauses.ResumeRoute(route, Operator, ResumeReason, Start));

        Assert.Empty(pauses.GetAudit());
    }

    [Fact]
    public void Audit_Is_Append_Only_And_Keeps_Pause_Then_Resume_Order()
    {
        var clock = new ManualClock(Start);
        var pauses = new App.RoutePauseService(clock);
        var route = Version();

        pauses.PauseRoute(route, Operator, PauseReason, Start);
        pauses.ResumeRoute(route, Operator, ResumeReason, Start.AddMinutes(1));

        var audit = pauses.GetAudit();
        Assert.Equal(2, audit.Count);
        Assert.False(audit[0].IsResumed);
        Assert.True(audit[1].IsResumed);
        Assert.Equal(route.Id.Value, audit[0].RouteVersionId);
        Assert.Equal(route.Id.Value, audit[1].RouteVersionId);
        Assert.Equal(Start, audit[0].ChangedAt);
        Assert.Null(audit[0].PausedAt);
        Assert.Equal(Start.AddMinutes(1), audit[1].ChangedAt);
        Assert.Equal(Start, audit[1].PausedAt);

        // Pausing again after the resume adds a third event and leaves the route paused again.
        var third = pauses.PauseRoute(route, Operator, "again", Start.AddMinutes(2));
        Assert.Equal(3, pauses.GetAudit().Count);
        Assert.Equal("again", pauses.GetPause(route.Id.Value)!.Reason);
        Assert.False(pauses.Evaluate(route, new App.RouteHealthService(clock)).IsAllowed);
    }

    [Fact]
    public void Paused_Route_With_Failures_Still_Resumes_To_A_Closed_Circuit()
    {
        var clock = new ManualClock(Start);
        var health = new App.RouteHealthService(clock, new App.RouteHealthOptions(3, TimeSpan.FromSeconds(30)));
        var pauses = new App.RoutePauseService(clock);
        var route = Version();

        pauses.PauseRoute(route, Operator, PauseReason, Start);
        health.RecordOutcome(route, succeeded: false, Start.AddSeconds(1));
        health.RecordOutcome(route, succeeded: false, Start.AddSeconds(2));

        // Failures recorded while paused do not open the circuit by themselves; the gate still
        // refuses the route, and a resume restores the pinned route under the same breaker state.
        var paused = pauses.Evaluate(route, health);
        Assert.False(paused.IsAllowed);
        Assert.Equal(App.RoutePauseDenial.Paused, paused.Denial);
        Assert.Equal(2, paused.Health!.ConsecutiveFailures);

        pauses.ResumeRoute(route, Operator, ResumeReason, Start.AddSeconds(3));
        var resumed = pauses.Evaluate(route, health);
        Assert.True(resumed.IsAllowed);
        Assert.Equal(App.RouteCircuitState.Closed, resumed.Health!.State);
    }

    [Fact]
    public void Paused_Route_With_Elapsed_Open_Circuit_Does_Not_Burn_The_Probe_After_Resume()
    {
        var clock = new ManualClock(Start);
        var health = new App.RouteHealthService(clock, new App.RouteHealthOptions(3, TimeSpan.FromSeconds(30)));
        var pauses = new App.RoutePauseService(clock);
        var route = Version();

        health.RecordOutcome(route, succeeded: false, Start);
        health.RecordOutcome(route, succeeded: false, Start.AddSeconds(1));
        var opened = health.RecordOutcome(route, succeeded: false, Start.AddSeconds(2));
        Assert.Equal(App.RouteCircuitState.Open, opened.State);
        Assert.Equal(Start.AddSeconds(32), opened.ReopensAt);

        pauses.PauseRoute(route, Operator, PauseReason, Start.AddSeconds(11));

        clock.Advance(TimeSpan.FromSeconds(35)); // t+35, past the recovery window

        var whilePaused = pauses.Evaluate(route, health);
        Assert.False(whilePaused.IsAllowed);
        Assert.Equal(App.RoutePauseDenial.Paused, whilePaused.Denial);
        Assert.Equal(App.RouteCircuitState.Open, whilePaused.Health!.State);
        Assert.False(whilePaused.Health.ProbeInFlight);
        Assert.Equal(Start.AddSeconds(32), whilePaused.Health.ReopensAt);

        pauses.ResumeRoute(route, Operator, ResumeReason, Start.AddSeconds(35));

        var afterResume = pauses.Evaluate(route, health);
        Assert.True(afterResume.IsAllowed);
        Assert.Equal(App.RouteCircuitState.HalfOpen, afterResume.Health!.State);
        Assert.True(afterResume.Health.ProbeInFlight);

        clock.Advance(TimeSpan.FromSeconds(1));
        var verdict = health.RecordOutcome(route, succeeded: true, clock.GetUtcNow());
        Assert.Equal(App.RouteCircuitState.Closed, verdict.State);
        Assert.True(verdict.IsAdmissible);
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now;

        public ManualClock(DateTimeOffset start) => _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan duration) => _now += duration;
    }

    private static Scope TenantScope() => Scope.Create(
        TenantId.Create(TenantText),
        AppId.Create(AppText),
        StreamId.Create(StreamText));

    private static SenderIdentity VerifiedIdentity() =>
        SenderIdentity.Create(TenantScope(), SenderVerificationStatus.Verified, "dkim-dns");

    private static RouteVersion Version(
        string? id = null,
        string instanceId = InstanceId,
        bool isEnabled = true) =>
        RouteVersion.Create(
            RouteVersionId.Create(id ?? VersionText),
            TenantScope(),
            VerifiedIdentity(),
            TransportKey,
            instanceId,
            SecretRef,
            OptionsRef,
            RouteLimits.Create(50, 1024 * 1024),
            RouteVerificationState.Verified,
            isEnabled);
}