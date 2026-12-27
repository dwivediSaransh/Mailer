using System;
using System.Collections.Generic;
using System.Linq;
using Mailer.Application.Feedback;
using Mailer.Contracts;
using Mailer.Domain.Routing;
using Mailer.Domain.Tenancy;
using Mailer.Domain.Messages;
using Mailer.Ports;
using Xunit;

using App = Mailer.Application.Routing;
using RouteSelectionDenial = Mailer.Application.Routing.RouteSelectionDenial;
using SendAttemptStatus = Mailer.Domain.Messages.SendAttemptStatus;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for MLR-0110: a two-namespace route-switch fixture. A new, safe, unsent
/// attempt is pinned to the single eligible route of its own namespace (so it may follow a
/// route-version advance), while an accepted or unknown attempt is terminal and keeps the old
/// route even when a newer route is eligible elsewhere. A late callback accepted from the old
/// route is one immutable fact, attributed to that old attempt and route, and never re-routes,
/// re-duplicates or fabricates anything on the new route. Local fixture only: no transport,
/// database, SES, DNS or real recipient is used.
/// </summary>
public sealed class RouteVersionSwitchTests
{
    private const string NewTenantText = "tenant_switch_fixture";
    private const string NewAppText = "app_switch_fixture";
    private const string NewStreamText = "stream_switch_fixture";

    private const string OldTenantText = "tenant_old_route_fixture";
    private const string OldAppText = "app_old_route_fixture";
    private const string OldStreamText = "stream_old_route_fixture";

    private const string OldVersionText = "vision-tx-r1";
    private const string NewVersionText = "vision-tx-r2";
    private const string OldInstanceId = "old-instance-1";
    private const string NewInstanceId = "new-instance-1";
    private const string OldSecretRef = "vault/vision/ses-old";
    private const string NewSecretRef = "vault/vision/ses-new";
    private const string OldOptionsRef = "ses/vision-old";
    private const string NewOptionsRef = "ses/vision-new";
    private const string VerificationMethod = "dkim-dns";
    private const string Operator = "ops-oncall";
    private const string PauseReason = "receiving-domain-suspicion";

    private const string MessageId = "message_fixture";
    private const string RecipientId = "recipient_fixture";
    private const string OldAttemptId = "attempt-old-1";
    private const string NewAttemptId = "attempt-new-1";

    private const string OldSourceNamespace = "provider:old-route-instance-1";
    private const string NewSourceNamespace = "provider:new-route-instance-1";

    private static readonly DateTimeOffset SwitchTime = new(2026, 12, 23, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void NewUnsent_Switches_To_The_Single_Eligible_Route_Of_Its_Namespace()
    {
        var clock = new ManualClock(SwitchTime);
        var health = new App.RouteHealthService(clock);
        var pauses = new App.RoutePauseService(clock);

        var newRoute = NewRoute();
        var oldRoute = OldRoute();

        // The registry holds both versions; only the new namespace owns the new route, so a new
        // unsent attempt there pins exactly one route and never picks by ambiguity.
        var result = App.RouteSelectionService.Select(Select(new[] { oldRoute, newRoute }, health, pauses));

        Assert.True(result.IsAllowed);
        Assert.Empty(result.Denials);
        Assert.NotNull(result.Route);
        Assert.Equal(NewVersionText, result.Route!.Id.Value);
        Assert.Equal(NewInstanceId, result.Route!.InstanceId);
        Assert.Same(newRoute, result.Route);
        Assert.Null(result.PriorRoute);
        Assert.Equal(App.AttemptRouteLifecycle.NewUnsent, result.Lifecycle);
        Assert.Contains("route_pinned", result.AuditReason);
        Assert.Contains(NewVersionText, result.AuditReason);
        Assert.DoesNotContain(OldVersionText, result.AuditReason);
    }

    [Fact]
    public void NewUnsent_In_Old_Namespace_Does_Not_Jump_To_The_New_Namespace_Route()
    {
        var clock = new ManualClock(SwitchTime);
        var health = new App.RouteHealthService(clock);
        var pauses = new App.RoutePauseService(clock);

        var oldRoute = OldRoute();
        var newRoute = NewRoute();

        // A new unsent attempt in the old namespace resolves only its own version; the presence of
        // an eligible new route elsewhere is not a fallback and is never selected.
        var result = App.RouteSelectionService.Select(
            Select(
                new[] { oldRoute, newRoute },
                health,
                pauses,
                scope: OldScope(),
                identity: OldIdentity(),
                instanceId: OldInstanceId));

        Assert.True(result.IsAllowed);
        Assert.NotNull(result.Route);
        Assert.Equal(OldVersionText, result.Route!.Id.Value);
        Assert.Equal(OldInstanceId, result.Route!.InstanceId);
        Assert.Same(oldRoute, result.Route);
        Assert.Contains("no fallback was considered", result.AuditReason);
        Assert.DoesNotContain(NewVersionText, result.AuditReason);
    }

    [Fact]
    public void Accepted_Attempt_Keeps_The_Old_Route_When_A_New_Route_Is_Eligible()
    {
        var clock = new ManualClock(SwitchTime.AddHours(1));
        var health = new App.RouteHealthService(clock);
        var pauses = new App.RoutePauseService(clock);

        var oldRoute = OldRoute();
        var newRoute = NewRoute();

        var result = App.RouteSelectionService.Select(
            Select(
                new[] { oldRoute, newRoute },
                health,
                pauses,
                lifecycle: App.AttemptRouteLifecycle.AcceptedByTransport,
                priorRoute: oldRoute));

        Assert.True(result.IsAllowed);
        Assert.True(result.IsTerminal);
        Assert.NotNull(result.Route);
        Assert.Equal(OldVersionText, result.Route!.Id.Value);
        Assert.Same(oldRoute, result.Route);
        Assert.Equal(oldRoute, result.PriorRoute);
        Assert.Contains("terminal_attempt", result.AuditReason);
        Assert.Contains("never re-selected", result.AuditReason);
        Assert.DoesNotContain(NewVersionText, result.AuditReason);
    }

    [Fact]
    public void Unknown_Attempt_Keeps_The_Old_Route_Even_When_It_Is_Paused_And_A_New_Route_Is_Eligible()
    {
        var clock = new ManualClock(SwitchTime.AddHours(1));
        var health = new App.RouteHealthService(clock);
        var pauses = new App.RoutePauseService(clock);

        var oldRoute = OldRoute();
        var newRoute = NewRoute();
        pauses.PauseRoute(oldRoute, Operator, PauseReason);

        var result = App.RouteSelectionService.Select(
            Select(
                new[] { oldRoute, newRoute },
                health,
                pauses,
                lifecycle: App.AttemptRouteLifecycle.Unknown,
                priorRoute: oldRoute));

        Assert.True(result.IsAllowed);
        Assert.True(result.IsTerminal);
        Assert.NotNull(result.Route);
        Assert.Equal(OldVersionText, result.Route!.Id.Value);
        Assert.Same(oldRoute, result.Route);
        Assert.Contains("terminal_attempt", result.AuditReason);
        Assert.DoesNotContain(PauseReason, result.AuditReason);

        // The same old route is refused for a new unsent attempt in the old namespace: terminality,
        // not the pause, is what preserves the old attempt; a fresh attempt still cannot use a
        // paused route.
        var newAttempt = App.RouteSelectionService.Select(
            Select(
                new[] { oldRoute, newRoute },
                health,
                pauses,
                scope: OldScope(),
                identity: OldIdentity(),
                instanceId: OldInstanceId));
        Assert.False(newAttempt.IsAllowed);
        Assert.Contains(RouteSelectionDenial.Paused, newAttempt.Denials);
        Assert.Null(newAttempt.Route);
    }

    [Fact]
    public void Late_Accepted_Callback_From_Old_Route_Is_One_Fact_Attributed_To_The_Old_Attempt()
    {
        var clock = new ManualClock(SwitchTime.AddHours(2));
        var health = new App.RouteHealthService(clock);
        var pauses = new App.RoutePauseService(clock);
        var ledger = new EventLedger();

        // The old attempt had a pre-acceptance transient fact; its transport acceptance arrives
        // late (occurred later than the new attempt, observed even later) on the old route.
        Assert.True(
            ledger.Append(Event(
                OldAttemptId,
                OldVersionText,
                DeliveryEventType.NotAcceptedTransient,
                SwitchTime.AddHours(-2),
                SwitchTime.AddHours(-2).AddSeconds(2),
                "old-transient",
                OldSourceNamespace)).Appended);

        Assert.True(
            ledger.Append(Event(
                NewAttemptId,
                NewVersionText,
                DeliveryEventType.Unknown,
                SwitchTime.AddMinutes(5),
                SwitchTime.AddMinutes(5).AddSeconds(2),
                "new-unknown",
                NewSourceNamespace)).Appended);

        Assert.True(
            ledger.Append(Event(
                OldAttemptId,
                OldVersionText,
                DeliveryEventType.AcceptedByTransport,
                SwitchTime.AddMinutes(20),
                SwitchTime.AddMinutes(40),
                "old-late-acceptance",
                OldSourceNamespace)).Appended);

        Assert.Equal(3, ledger.Count);
        Assert.Equal(3, ledger.AppliedCount);

        // The late acceptance is a single immutable fact for the old attempt and old route.
        DeliveryEvent late = Assert.Single(
            ledger.Snapshot(),
            e => e.Type == DeliveryEventType.AcceptedByTransport);
        Assert.Equal(OldAttemptId, late.AttemptId);
        Assert.Equal(OldVersionText, late.RouteVersionId);
        Assert.Equal(OldSourceNamespace, late.SourceNamespace);
        Assert.Equal(SwitchTime.AddMinutes(40), late.ObservedAt);

        // Per fact time the late acceptance decides the recipient, and it stays on the old attempt.
        MessageProjection projection = StatusProjector.Project(ledger);
        RecipientProjection recipient = Assert.Single(projection.Recipients);
        Assert.Equal(SendAttemptStatus.AcceptedByTransport, recipient.Status);
        Assert.Equal(OldAttemptId, recipient.LastAttemptId);
        Assert.Equal(SwitchTime.AddMinutes(20), recipient.UpdatedAt);
        Assert.True(recipient.HasSubmission);
        Assert.Empty(recipient.RemoteFacts);

        // The late old-route fact does not leak onto the new attempt: projected alone, the new
        // attempt keeps its own outcome and route.
        MessageProjection newOnly = StatusProjector.Project(
            new[] { ledger.Snapshot().Single(e => e.AttemptId == NewAttemptId) });
        RecipientProjection newRecipient = Assert.Single(newOnly.Recipients);
        Assert.Equal(SendAttemptStatus.Unknown, newRecipient.Status);
        Assert.Equal(NewAttemptId, newRecipient.LastAttemptId);

        // Routing is independent of the feedback ledger: the late fact does not re-pin anything.
        var newRoute = NewRoute();
        var reSelect = App.RouteSelectionService.Select(Select(new[] { OldRoute(), newRoute }, health, pauses));
        Assert.True(reSelect.IsAllowed);
        Assert.Equal(NewVersionText, reSelect.Route!.Id.Value);

        // A replay of the late callback with a new ledger id but the same source identity is a
        // duplicate: one fact, one row, no second acceptance and no re-routing.
        EventAppendResult replay = ledger.Append(
            late with { EventId = "old-late-acceptance-replay" });
        Assert.True(replay.Duplicate);
        Assert.NotNull(replay.Reason);
        Assert.Equal(3, ledger.Count);
        Assert.Equal(3, ledger.AppliedCount);

        MessageProjection afterReplay = StatusProjector.Project(ledger);
        RecipientProjection afterRecipient = Assert.Single(afterReplay.Recipients);
        Assert.Equal(OldAttemptId, afterRecipient.LastAttemptId);
        Assert.Equal(SendAttemptStatus.AcceptedByTransport, afterRecipient.Status);
    }

    private static App.AttemptRouteSelectionRequest Select(
        IReadOnlyCollection<RouteVersion> versions,
        App.RouteHealthService health,
        App.RoutePauseService pauses,
        App.AttemptRouteLifecycle lifecycle = App.AttemptRouteLifecycle.NewUnsent,
        RouteVersion? priorRoute = null,
        Scope? scope = null,
        SenderIdentity? identity = null,
        string? instanceId = null) =>
        new(
            versions,
            scope ?? NewScope(),
            identity ?? NewIdentity(),
            Report(instanceId ?? NewInstanceId),
            health,
            pauses,
            lifecycle,
            priorRoute);

    private static TransportCapabilities Report(string instanceId) =>
        new()
        {
            TransportInstanceId = instanceId,
            Capabilities = new[]
            {
                new TransportCapability
                {
                    Name = TransportCapabilities.KnownCapabilityNames.Submit,
                    State = TransportCapabilityState.Supported
                }
            }
        };

    private static Scope NewScope() => Scope.Create(
        TenantId.Create(NewTenantText),
        AppId.Create(NewAppText),
        StreamId.Create(NewStreamText));

    private static Scope OldScope() => Scope.Create(
        TenantId.Create(OldTenantText),
        AppId.Create(OldAppText),
        StreamId.Create(OldStreamText));

    private static SenderIdentity NewIdentity() =>
        SenderIdentity.Create(NewScope(), SenderVerificationStatus.Verified, VerificationMethod);

    private static SenderIdentity OldIdentity() =>
        SenderIdentity.Create(
            OldScope(),
            SenderVerificationStatus.Verified,
            VerificationMethod);

    private static RouteVersion NewRoute() => Route(
        NewVersionText,
        NewScope(),
        NewIdentity(),
        NewInstanceId,
        NewSecretRef,
        NewOptionsRef);

    private static RouteVersion OldRoute() => Route(
        OldVersionText,
        OldScope(),
        SenderIdentity.Create(
            OldScope(),
            SenderVerificationStatus.Verified,
            VerificationMethod),
        OldInstanceId,
        OldSecretRef,
        OldOptionsRef);

    private static RouteVersion Route(
        string id,
        Scope scope,
        SenderIdentity identity,
        string instanceId,
        string secretRef,
        string optionsRef) =>
        RouteVersion.Create(
            RouteVersionId.Create(id),
            scope,
            identity,
            "ses-v2",
            instanceId,
            secretRef,
            optionsRef,
            RouteLimits.Create(50, 1024 * 1024),
            RouteVerificationState.Verified,
            true);

    private static DeliveryEvent Event(
        string attemptId,
        string routeVersionId,
        DeliveryEventType type,
        DateTimeOffset occurredAt,
        DateTimeOffset observedAt,
        string sourceEventId,
        string sourceNamespace) =>
        new()
        {
            EventId = "evt_" + sourceEventId,
            TenantId = NewTenantText,
            MessageId = MessageId,
            RecipientId = RecipientId,
            AttemptId = attemptId,
            RouteVersionId = routeVersionId,
            Type = type,
            OccurredAt = occurredAt,
            ObservedAt = observedAt,
            ProvenanceClass = type is DeliveryEventType.RemoteAccepted
                or DeliveryEventType.Delay
                or DeliveryEventType.Bounce
                or DeliveryEventType.Complaint
                ? DeliveryProvenanceClass.TransportRemote
                : DeliveryProvenanceClass.ServerObserved,
            SourceNamespace = sourceNamespace,
            SourceEventId = sourceEventId,
            Quarantined = false
        };

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now;

        public ManualClock(DateTimeOffset start) => _now = start;

        public override DateTimeOffset GetUtcNow() => _now;
    }
}