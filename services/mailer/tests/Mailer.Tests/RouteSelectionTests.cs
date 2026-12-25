using System;
using Mailer.Domain.Routing;
using Mailer.Domain.Tenancy;
using Mailer.Ports;
using Xunit;

using App = Mailer.Application.Routing;
using RouteSelectionDenial = Mailer.Application.Routing.RouteSelectionDenial;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for per-attempt route selection (MLR-0088): one eligible immutable route is
/// pinned for a new unsent attempt, a refusal never falls back to another route, and an accepted or
/// unknown attempt keeps its old route instead of being re-selected or failed over. Local fixture
/// only: no transport, SES, database or real recipient is used.
/// </summary>
public sealed class RouteSelectionTests
{
    private const string TenantText = "tenant_local_fixture";
    private const string AppText = "app_local_fixture";
    private const string StreamText = "stream_local_fixture";
    private const string VersionText = "vision-tx-r1";
    private const string SecondVersionText = "vision-tx-r2";
    private const string BackupVersionText = "vision-tx-backup";
    private const string TransportKey = "ses-v2";
    private const string InstanceId = "ses-account-region-1";
    private const string SecondInstanceId = "ses-account-region-2";
    private const string SecretRef = "vault/vision/ses";
    private const string OptionsRef = "ses/vision";
    private const string VerificationMethod = "dkim-dns";
    private const string Operator = "ops-oncall";
    private const string PauseReason = "receiving-domain-suspicion";

    private static readonly DateTimeOffset Start = new(2026, 12, 23, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void NewUnsent_Pins_The_Single_Eligible_Route()
    {
        var clock = new ManualClock(Start);
        var health = new App.RouteHealthService(clock);
        var pauses = new App.RoutePauseService(clock);
        var route = Version();

        var result = App.RouteSelectionService.Select(Select(new[] { route }, health, pauses));

        Assert.True(result.IsAllowed);
        Assert.Empty(result.Denials);
        Assert.NotNull(result.Route);
        Assert.Equal(route.Id, result.Route!.Id);
        Assert.Equal(InstanceId, result.Route!.InstanceId);
        Assert.Equal(App.AttemptRouteLifecycle.NewUnsent, result.Lifecycle);
        Assert.Null(result.PriorRoute);
        Assert.Contains("route_pinned", result.AuditReason);
        Assert.Contains("no fallback was considered", result.AuditReason);
    }

    [Fact]
    public void NewUnsent_Pins_The_Route_For_The_Scope_And_Identity()
    {
        var clock = new ManualClock(Start);
        var health = new App.RouteHealthService(clock);
        var pauses = new App.RoutePauseService(clock);

        var otherScope = Scope.Create(
            TenantId.Create("tenant_other_fixture"),
            AppId.Create(AppText),
            StreamId.Create(StreamText));
        var otherIdentity = SenderIdentity.Create(
            otherScope,
            SenderVerificationStatus.Verified,
            VerificationMethod);
        var versions = new[]
        {
            Version(id: "vision-tx-r9", scope: otherScope, identity: otherIdentity, instanceId: "other-instance-1"),
            Version()
        };

        var result = App.RouteSelectionService.Select(Select(versions, health, pauses));

        Assert.True(result.IsAllowed);
        Assert.NotNull(result.Route);
        Assert.Equal(VersionText, result.Route!.Id.Value);
        Assert.Equal(InstanceId, result.Route!.InstanceId);
        Assert.NotEqual("other-instance-1", result.Route!.InstanceId);
    }

    [Fact]
    public void NewUnsent_Keeps_The_Pinned_Route_When_It_Is_Still_Eligible()
    {
        var clock = new ManualClock(Start);
        var health = new App.RouteHealthService(clock);
        var pauses = new App.RoutePauseService(clock);
        var route = Version();

        var result = App.RouteSelectionService.Select(
            Select(new[] { route }, health, pauses, priorRoute: route));

        Assert.True(result.IsAllowed);
        Assert.NotNull(result.Route);
        Assert.Equal(route.Id, result.Route!.Id);
        Assert.Same(route, result.Route);
        Assert.Equal(route, result.PriorRoute);
        Assert.Contains("route_unchanged", result.AuditReason);
        Assert.Contains("no fallback was considered", result.AuditReason);
    }

    [Fact]
    public void NewUnsent_Refuses_To_RePin_To_A_Different_Route()
    {
        var clock = new ManualClock(Start);
        var health = new App.RouteHealthService(clock);
        var pauses = new App.RoutePauseService(clock);
        var oldRoute = Version(id: VersionText, instanceId: InstanceId);
        var newRoute = Version(id: SecondVersionText, instanceId: InstanceId);

        var result = App.RouteSelectionService.Select(
            Select(new[] { newRoute }, health, pauses, priorRoute: oldRoute));

        Assert.False(result.IsAllowed);
        Assert.Contains(RouteSelectionDenial.AttemptAlreadyPinned, result.Denials);
        Assert.Null(result.Route);
        Assert.Contains("no alternate route was chosen", result.AuditReason);
    }

    [Fact]
    public void NewUnsent_RePinned_Route_Still_Requires_Admission()
    {
        var clock = new ManualClock(Start);
        var health = new App.RouteHealthService(clock);
        var pauses = new App.RoutePauseService(clock);
        var route = Version();
        pauses.PauseRoute(route, Operator, PauseReason);

        var result = App.RouteSelectionService.Select(
            Select(new[] { route }, health, pauses, priorRoute: route));

        Assert.False(result.IsAllowed);
        Assert.Contains(RouteSelectionDenial.Paused, result.Denials);
        Assert.Null(result.Route);
        Assert.Contains("no alternate route was considered", result.AuditReason);
    }

    [Fact]
    public void Accepted_Keeps_The_Old_Route_Even_When_A_New_Route_Is_Eligible()
    {
        var clock = new ManualClock(Start);
        var health = new App.RouteHealthService(clock);
        var pauses = new App.RoutePauseService(clock);
        var oldRoute = Version(id: VersionText, instanceId: InstanceId);
        var newRoute = Version(id: SecondVersionText, instanceId: SecondInstanceId);

        // Only the successor is eligible for the scope/identity, yet the settled attempt must
        // still report the route it was pinned to before the handoff.
        var result = App.RouteSelectionService.Select(
            Select(new[] { newRoute }, health, pauses, lifecycle: App.AttemptRouteLifecycle.AcceptedByTransport, priorRoute: oldRoute));

        Assert.True(result.IsAllowed);
        Assert.True(result.IsTerminal);
        Assert.NotNull(result.Route);
        Assert.Equal(oldRoute.Id, result.Route!.Id);
        Assert.Equal(oldRoute, result.Route);
        Assert.Same(oldRoute, result.Route);
        Assert.Contains("never re-selected", result.AuditReason);
        Assert.DoesNotContain(SecondVersionText, result.AuditReason);
    }

    [Fact]
    public void Unknown_Keeps_The_Old_Route_Even_When_The_Pinned_Route_Is_Paused()
    {
        var clock = new ManualClock(Start);
        var health = new App.RouteHealthService(clock);
        var pauses = new App.RoutePauseService(clock);
        var oldRoute = Version();
        pauses.PauseRoute(oldRoute, Operator, PauseReason);

        var result = App.RouteSelectionService.Select(
            Select(new[] { oldRoute }, health, pauses, lifecycle: App.AttemptRouteLifecycle.Unknown, priorRoute: oldRoute));

        Assert.True(result.IsAllowed);
        Assert.True(result.IsTerminal);
        Assert.NotNull(result.Route);
        Assert.Equal(oldRoute.Id, result.Route!.Id);
        Assert.Same(oldRoute, result.Route);
        Assert.Contains("terminal_attempt", result.AuditReason);

        // The same route is still refused for a new unsent attempt: terminality is what preserves it.
        var newAttempt = App.RouteSelectionService.Select(
            Select(new[] { oldRoute }, health, pauses));
        Assert.False(newAttempt.IsAllowed);
        Assert.Contains(RouteSelectionDenial.Paused, newAttempt.Denials);
        Assert.Null(newAttempt.Route);
    }

    [Theory]
    [InlineData(App.AttemptRouteLifecycle.AcceptedByTransport)]
    [InlineData(App.AttemptRouteLifecycle.Unknown)]
    public void Terminal_Attempt_Without_A_Prior_Route_Is_Denied(App.AttemptRouteLifecycle lifecycle)
    {
        var clock = new ManualClock(Start);
        var health = new App.RouteHealthService(clock);
        var pauses = new App.RoutePauseService(clock);

        var result = App.RouteSelectionService.Select(
            Select(new[] { Version() }, health, pauses, lifecycle: lifecycle));

        Assert.False(result.IsAllowed);
        Assert.Contains(RouteSelectionDenial.AttemptIsTerminal, result.Denials);
        Assert.Contains(RouteSelectionDenial.TerminalAttemptWithoutPriorRoute, result.Denials);
        Assert.Null(result.Route);
        Assert.Contains("nothing was selected", result.AuditReason);
    }

    [Fact]
    public void NewUnsent_Denies_When_The_Eligible_Route_Is_Paused_And_Never_Falls_Back_To_Another_Route()
    {
        var clock = new ManualClock(Start);
        var health = new App.RouteHealthService(clock);
        var pauses = new App.RoutePauseService(clock);

        var pausedRoute = Version(id: VersionText, instanceId: InstanceId);
        var backupScope = Scope.Create(
            TenantId.Create(TenantText),
            AppId.Create("app_backup_fixture"),
            StreamId.Create(StreamText));
        var backupIdentity = SenderIdentity.Create(
            backupScope,
            SenderVerificationStatus.Verified,
            VerificationMethod);
        var backup = Version(
            id: BackupVersionText,
            scope: backupScope,
            identity: backupIdentity,
            instanceId: SecondInstanceId);

        pauses.PauseRoute(pausedRoute, Operator, PauseReason);

        var result = App.RouteSelectionService.Select(
            Select(new[] { pausedRoute, backup }, health, pauses));

        Assert.False(result.IsAllowed);
        Assert.Contains(RouteSelectionDenial.Paused, result.Denials);
        Assert.Null(result.Route);
        Assert.DoesNotContain(BackupVersionText, result.AuditReason);
        Assert.Contains("no alternate route was considered", result.AuditReason);
    }

    [Fact]
    public void NewUnsent_Denies_When_The_Eligible_Route_Is_Circuit_Open_And_Never_Falls_Back()
    {
        var clock = new ManualClock(Start);
        var health = new App.RouteHealthService(clock, new App.RouteHealthOptions(3, TimeSpan.FromSeconds(30)));
        var pauses = new App.RoutePauseService(clock);

        var openRoute = Version(id: VersionText, instanceId: InstanceId);
        health.RecordOutcome(openRoute, succeeded: false, Start);
        health.RecordOutcome(openRoute, succeeded: false, Start.AddSeconds(1));
        health.RecordOutcome(openRoute, succeeded: false, Start.AddSeconds(2));

        var backupScope = Scope.Create(
            TenantId.Create(TenantText),
            AppId.Create("app_backup_fixture"),
            StreamId.Create(StreamText));
        var backupIdentity = SenderIdentity.Create(
            backupScope,
            SenderVerificationStatus.Verified,
            VerificationMethod);
        var backup = Version(
            id: BackupVersionText,
            scope: backupScope,
            identity: backupIdentity,
            instanceId: SecondInstanceId);

        var result = App.RouteSelectionService.Select(
            Select(new[] { openRoute, backup }, health, pauses));

        Assert.False(result.IsAllowed);
        Assert.Contains(RouteSelectionDenial.CircuitOpen, result.Denials);
        Assert.Null(result.Route);
        Assert.DoesNotContain(BackupVersionText, result.AuditReason);
        Assert.Contains("no alternate route was considered", result.AuditReason);
    }

    [Fact]
    public void NewUnsent_Denies_When_Capability_Is_Unsupported_And_Never_Falls_Back()
    {
        var clock = new ManualClock(Start);
        var health = new App.RouteHealthService(clock);
        var pauses = new App.RoutePauseService(clock);

        var result = App.RouteSelectionService.Select(
            Select(
                new[] { Version() },
                health,
                pauses,
                capabilities: Report(
                    InstanceId,
                    TransportCapabilityState.Unsupported,
                    "adapter-not-configured")));

        Assert.False(result.IsAllowed);
        Assert.Contains(RouteSelectionDenial.CapabilityUnsupported, result.Denials);
        Assert.Null(result.Route);
        Assert.Contains("no alternate route was considered", result.AuditReason);
    }

    [Fact]
    public void NewUnsent_Denies_When_Capability_Does_Not_Describe_The_Pinned_Instance()
    {
        var clock = new ManualClock(Start);
        var health = new App.RouteHealthService(clock);
        var pauses = new App.RoutePauseService(clock);

        var result = App.RouteSelectionService.Select(
            Select(
                new[] { Version() },
                health,
                pauses,
                capabilities: Report("other-instance-1")));

        Assert.False(result.IsAllowed);
        Assert.Contains(RouteSelectionDenial.CapabilityInstanceMismatch, result.Denials);
        Assert.Null(result.Route);
    }

    [Fact]
    public void NewUnsent_Denies_When_There_Is_No_Eligible_Route()
    {
        var clock = new ManualClock(Start);
        var health = new App.RouteHealthService(clock);
        var pauses = new App.RoutePauseService(clock);

        var result = App.RouteSelectionService.Select(
            Select(Array.Empty<RouteVersion>(), health, pauses));

        Assert.False(result.IsAllowed);
        Assert.Contains(RouteSelectionDenial.NotFound, result.Denials);
        Assert.Null(result.Route);
    }

    [Fact]
    public void NewUnsent_Denies_Ambiguous_Matches_Instead_Of_Choosing_One()
    {
        var clock = new ManualClock(Start);
        var health = new App.RouteHealthService(clock);
        var pauses = new App.RoutePauseService(clock);

        var versions = new[]
        {
            Version(id: VersionText, instanceId: InstanceId),
            Version(id: SecondVersionText, instanceId: SecondInstanceId)
        };

        var result = App.RouteSelectionService.Select(Select(versions, health, pauses));

        Assert.False(result.IsAllowed);
        Assert.Contains(RouteSelectionDenial.Ambiguous, result.Denials);
        Assert.Null(result.Route);
        Assert.Contains("no alternate route was considered", result.AuditReason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NewUnsent_Denies_When_Scope_Or_Identity_Is_Not_Pinned(bool defaultIdentity)
    {
        var clock = new ManualClock(Start);
        var health = new App.RouteHealthService(clock);
        var pauses = new App.RoutePauseService(clock);

        var scope = defaultIdentity ? TenantScope() : default(Scope);
        var identity = defaultIdentity ? default(SenderIdentity) : VerifiedIdentity();

        var result = App.RouteSelectionService.Select(
            Select(new[] { Version() }, health, pauses, scope: scope, identity: identity));

        Assert.False(result.IsAllowed);
        Assert.Equal(
            defaultIdentity ? RouteSelectionDenial.IdentityNotPinned : RouteSelectionDenial.ScopeNotPinned,
            Assert.Single(result.Denials));
        Assert.Null(result.Route);
    }

    [Fact]
    public void Select_Rejects_Null_Requests_And_Dependencies_And_Unknown_Lifecycles()
    {
        var clock = new ManualClock(Start);
        var health = new App.RouteHealthService(clock);
        var pauses = new App.RoutePauseService(clock);
        var route = Version();

        Assert.Throws<ArgumentNullException>(() => App.RouteSelectionService.Select(null!));

        Assert.Throws<ArgumentNullException>(() => App.RouteSelectionService.Select(
            new App.AttemptRouteSelectionRequest(
                null!,
                TenantScope(),
                VerifiedIdentity(),
                Report(InstanceId),
                health,
                pauses,
                App.AttemptRouteLifecycle.NewUnsent)));

        Assert.Throws<ArgumentNullException>(() => App.RouteSelectionService.Select(
            new App.AttemptRouteSelectionRequest(
                new[] { route },
                TenantScope(),
                VerifiedIdentity(),
                Report(InstanceId),
                null!,
                pauses,
                App.AttemptRouteLifecycle.NewUnsent)));

        Assert.Throws<ArgumentNullException>(() => App.RouteSelectionService.Select(
            new App.AttemptRouteSelectionRequest(
                new[] { route },
                TenantScope(),
                VerifiedIdentity(),
                Report(InstanceId),
                health,
                null!,
                App.AttemptRouteLifecycle.NewUnsent)));

        Assert.Throws<ArgumentOutOfRangeException>(() => App.RouteSelectionService.Select(
            new App.AttemptRouteSelectionRequest(
                new[] { route },
                TenantScope(),
                VerifiedIdentity(),
                Report(InstanceId),
                health,
                pauses,
                (App.AttemptRouteLifecycle)99)));
    }

    private static App.AttemptRouteSelectionRequest Select(
        IReadOnlyCollection<RouteVersion> versions,
        App.RouteHealthService health,
        App.RoutePauseService pauses,
        App.AttemptRouteLifecycle lifecycle = App.AttemptRouteLifecycle.NewUnsent,
        RouteVersion? priorRoute = null,
        Scope? scope = null,
        SenderIdentity? identity = null,
        TransportCapabilities? capabilities = null) =>
        new(
            versions,
            scope ?? TenantScope(),
            identity ?? VerifiedIdentity(),
            capabilities ?? Report(InstanceId),
            health,
            pauses,
            lifecycle,
            priorRoute);

    private static TransportCapabilities Report(
        string instanceId,
        TransportCapabilityState state = TransportCapabilityState.Supported,
        string? reason = null) =>
        new()
        {
            TransportInstanceId = instanceId,
            Capabilities = new[]
            {
                new TransportCapability
                {
                    Name = TransportCapabilities.KnownCapabilityNames.Submit,
                    State = state,
                    Reason = reason
                }
            }
        };

    private static Scope TenantScope() => Scope.Create(
        TenantId.Create(TenantText),
        AppId.Create(AppText),
        StreamId.Create(StreamText));

    private static SenderIdentity VerifiedIdentity() =>
        SenderIdentity.Create(TenantScope(), SenderVerificationStatus.Verified, VerificationMethod);

    private static RouteVersion Version(
        string? id = null,
        Scope? scope = null,
        SenderIdentity? identity = null,
        string instanceId = InstanceId,
        bool isEnabled = true,
        RouteVerificationState verification = RouteVerificationState.Verified) =>
        RouteVersion.Create(
            RouteVersionId.Create(id ?? VersionText),
            scope ?? TenantScope(),
            identity ?? VerifiedIdentity(),
            TransportKey,
            instanceId,
            SecretRef,
            OptionsRef,
            RouteLimits.Create(50, 1024 * 1024),
            verification,
            isEnabled);

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now;

        public ManualClock(DateTimeOffset start) => _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan duration) => _now += duration;
    }
}