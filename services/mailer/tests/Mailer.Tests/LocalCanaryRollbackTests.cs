using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Dispatch;
using Mailer.Application.Feedback;
using Mailer.Application.Operations;
using Mailer.Application.Routing;
using Mailer.Contracts;
using Mailer.Domain.Messages;
using Mailer.Domain.Routing;
using Mailer.Domain.Tenancy;
using Mailer.Persistence.PostgreSql;
using Persist = Mailer.Persistence.PostgreSql;
using Mailer.Ports;
using Mailer.Tests.Fixtures;
using Mailer.Transport.Fake;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused rehearsal tests for MLR-0265: drives <see cref="LocalCanaryPolicy"/> together with
/// <see cref="RoutePauseService"/>, <see cref="RouteHealthService"/>,
/// <see cref="RouteSelectionService"/>, <see cref="DispatchAdmission"/>,
/// <see cref="EventLedger"/>, <see cref="StatusProjector"/>, <see cref="FakeEmailTransport"/>,
/// and the isolated PostgreSQL fixture (<see cref="IntakeMigrationFixture"/>).
/// Verifies that a canary stop prevents fresh admissions in scope, Accepted and Unknown attempts
/// are never resent or reassigned, a late callback retains original attribution, and a separately
/// verified exclusive route handles only new or provably unsent work.
/// </summary>
public sealed class LocalCanaryRollbackTests : IClassFixture<IntakeMigrationFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 28, 4, 0, 0, TimeSpan.Zero);

    private static readonly Scope CanaryScope = Scope.Create(
        TenantId.Create("canary-tenant"),
        AppId.Create("canary-app"),
        StreamId.Create("transactional"));

    private static readonly Scope ExclusiveScope = CanaryScope;

    private static readonly string[] CanarySlots =
    [
        $"slot-1@{FakeTransportFixture.AcceptedHost}",
        $"slot-2@{FakeTransportFixture.AmbiguousHost}",
        $"slot-3@{FakeTransportFixture.AcceptedHost}",
    ];

    private const string CanaryRouteId = "route-canary-fake-v1";
    private const string CanaryInstanceId = "fake-instance-canary-1";
    private const string ExclusiveRouteId = "route-exclusive-fake-v1";
    private const string ExclusiveInstanceId = "fake-instance-exclusive-1";
    private const string UnverifiedRouteId = "route-exclusive-unverified-v1";
    private const string UnverifiedInstanceId = "fake-instance-unverified-1";
    private const string TemplateId = "tpl-canary-v1";
    private const string CallbackSource = "fixture:canary-remote-callback";
    private const string LeaseOwner = "worker-canary-rehearsal";
    private const string OperatorName = "ops-oncall";

    private readonly IntakeMigrationFixture _fixture;

    public LocalCanaryRollbackTests(IntakeMigrationFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await _fixture.ResetAsync();

        if (!await TableExistsAsync("mailer_attempt_leases"))
        {
            await _fixture.ExecuteAsync(_fixture.ReadMigration("005_attempt_lease.sql"));
        }

        if (!await TableExistsAsync("mailer_templates"))
        {
            await _fixture.ExecuteAsync(_fixture.ReadMigration("006_templates.sql"));
        }

        if (!await TableExistsAsync("mailer_delivery_events"))
        {
            await _fixture.ExecuteAsync(_fixture.ReadMigration("007_events.sql"));
        }

        if (!await TableExistsAsync("mailer_suppressions"))
        {
            await _fixture.ExecuteAsync(_fixture.ReadMigration("008_suppression.sql"));
        }

        await _fixture.ExecuteAsync("TRUNCATE TABLE mailer_attempt_leases, mailer_delivery_events;");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Canary_Stop_Pauses_Route_And_Prevents_Fresh_Admissions_In_Scope()
    {
        var clock = new ManualClock(BaseTime);
        var health = new RouteHealthService(clock);
        var pauses = new RoutePauseService(clock);
        var transport = new FakeEmailTransport(CanaryInstanceId, clock: () => clock.GetUtcNow());
        var canaryRoute = CreateRoute(CanaryRouteId, CanaryScope, CanaryInstanceId, RouteVerificationState.Verified);

        // 1. Dispatch slot 1 (Accepted) and slot 2 (Unknown / ambiguous) through the fake transport.
        var msg1Id = Guid.NewGuid();
        var rec1Id = Guid.NewGuid();
        var attempt1Id = Guid.NewGuid();
        await SeedAttemptLeaseAsync(msg1Id, rec1Id, attempt1Id, CanaryScope, CanarySlots[0]);

        var sub1 = CreateSubmission(CanaryScope.Tenant.Value, msg1Id, rec1Id, attempt1Id, CanaryRouteId, CanarySlots[0], clock.GetUtcNow());
        var res1 = await transport.SubmitAsync(sub1, CancellationToken.None);
        Assert.Equal(SubmissionOutcome.AcceptedByTransport, res1.Outcome);

        clock.Advance(TimeSpan.FromSeconds(1));

        var msg2Id = Guid.NewGuid();
        var rec2Id = Guid.NewGuid();
        var attempt2Id = Guid.NewGuid();
        await SeedAttemptLeaseAsync(msg2Id, rec2Id, attempt2Id, CanaryScope, CanarySlots[1]);

        var sub2 = CreateSubmission(CanaryScope.Tenant.Value, msg2Id, rec2Id, attempt2Id, CanaryRouteId, CanarySlots[1], clock.GetUtcNow());
        var res2 = await transport.SubmitAsync(sub2, CancellationToken.None);
        Assert.Equal(SubmissionOutcome.Unknown, res2.Outcome);

        // 2. Pure canary evaluation detects the immediate stop condition (UnknownOutcome).
        var config = CreateCanaryConfig(CanaryScope, CanaryRouteId);
        var observations = new[]
        {
            ToObservation("s1", CanarySlots[0], CanaryScope, CanaryRouteId, BaseTime, res1.Outcome, reconciled: true, feedbackAt: BaseTime.AddSeconds(2)),
            ToObservation("s2", CanarySlots[1], CanaryScope, CanaryRouteId, BaseTime.AddSeconds(1), res2.Outcome, reconciled: false),
        };

        clock.Advance(TimeSpan.FromSeconds(2));
        var decision = LocalCanaryPolicy.Evaluate(config, new LocalCanaryWindowObservation(observations), clock);

        Assert.True(decision.ShouldStop);
        Assert.Equal(LocalCanaryStopReason.UnknownOutcome, decision.StopReason);

        // 3. Operator/controller pauses the canary route.
        var pauseRecord = pauses.PauseRoute(canaryRoute, OperatorName, $"canary_stop:{decision.StopReason}");
        Assert.Equal(CanaryRouteId, pauseRecord.RouteVersionId);

        // 4. Fresh admission in the canary scope is refused by both RouteSelectionService and DispatchAdmission.
        var freshSelection = RouteSelectionService.Select(new AttemptRouteSelectionRequest(
            new[] { canaryRoute },
            CanaryScope,
            CreateIdentity(CanaryScope),
            CreateCapabilities(CanaryInstanceId),
            health,
            pauses,
            AttemptRouteLifecycle.NewUnsent));

        Assert.False(freshSelection.IsAllowed);
        Assert.Null(freshSelection.Route);
        Assert.Contains(RouteSelectionDenial.Paused, freshSelection.Denials);

        var freshMsgId = Guid.NewGuid();
        var freshRecId = Guid.NewGuid();
        var freshAttemptId = Guid.NewGuid();
        await SeedAttemptLeaseAsync(freshMsgId, freshRecId, freshAttemptId, CanaryScope, CanarySlots[2]);

        await using var context = _fixture.CreateContext();
        var leaseStore = new AttemptLeaseStore(context);
        var claim = await leaseStore.ClaimAsync(freshAttemptId, LeaseOwner, TimeSpan.FromMinutes(2), clock.GetUtcNow());
        Assert.True(claim.IsClaimed);

        var admission = await DispatchAdmission.EvaluateAsync(
            new AdmissionRequest(freshAttemptId, LeaseOwner, claim.Lease!.Fence, canaryRoute, CanaryScope, CanarySlots[2]),
            new PostgresAdmissionStore(context),
            pauses,
            health,
            clock);

        Assert.True(admission.IsDenied);
        Assert.Null(admission.Route);
        Assert.Equal(AdmissionDenial.RoutePaused, admission.Denial);
        Assert.Equal(2, transport.ReceivedRequests.Count);
    }

    [Fact]
    public async Task Accepted_And_Unknown_Attempts_Are_Never_Resent_Or_Reassigned()
    {
        var clock = new ManualClock(BaseTime);
        var health = new RouteHealthService(clock);
        var pauses = new RoutePauseService(clock);
        var transport = new FakeEmailTransport(CanaryInstanceId, clock: () => clock.GetUtcNow());
        var canaryRoute = CreateRoute(CanaryRouteId, CanaryScope, CanaryInstanceId, RouteVerificationState.Verified);
        var exclusiveRoute = CreateRoute(ExclusiveRouteId, ExclusiveScope, ExclusiveInstanceId, RouteVerificationState.Verified);

        var acceptedAttemptId = Guid.NewGuid();
        var unknownAttemptId = Guid.NewGuid();
        var acceptedMessageId = Guid.NewGuid();
        var acceptedRecipientId = Guid.NewGuid();
        var unknownMessageId = Guid.NewGuid();
        var unknownRecipientId = Guid.NewGuid();
        await SeedAttemptLeaseAsync(acceptedMessageId, acceptedRecipientId, acceptedAttemptId, CanaryScope, CanarySlots[0]);
        await SeedAttemptLeaseAsync(unknownMessageId, unknownRecipientId, unknownAttemptId, CanaryScope, CanarySlots[1]);

        await using var context = _fixture.CreateContext();
        var leaseStore = new AttemptLeaseStore(context);
        var outcomeStore = new AttemptOutcomeStore(context);
        var admissionStore = new PostgresAdmissionStore(context);

        // Claim, submit, and persist terminal AcceptedByTransport.
        var acceptedClaim = await leaseStore.ClaimAsync(acceptedAttemptId, LeaseOwner, TimeSpan.FromMinutes(2), clock.GetUtcNow());
        Assert.True(acceptedClaim.IsClaimed);
        var acceptedSub = CreateSubmission(CanaryScope.Tenant.Value, acceptedMessageId, acceptedRecipientId, acceptedAttemptId, CanaryRouteId, CanarySlots[0], clock.GetUtcNow());
        var acceptedRes = await transport.SubmitAsync(acceptedSub, CancellationToken.None);
        Assert.Equal(SubmissionOutcome.AcceptedByTransport, acceptedRes.Outcome);
        var acceptedWrite = await outcomeStore.RecordOutcomeAsync(new Persist.AttemptOutcomeWriteRequest(
            acceptedAttemptId, acceptedClaim.Lease!.Fence, LeaseOwner, clock.GetUtcNow(), Persist.PersistedAttemptOutcome.AcceptedByTransport, acceptedRes));
        Assert.Equal(Persist.AttemptOutcomeWriteStatus.Recorded, acceptedWrite.Status);

        clock.Advance(TimeSpan.FromSeconds(1));

        // Claim, submit, and persist terminal Unknown.
        var unknownClaim = await leaseStore.ClaimAsync(unknownAttemptId, LeaseOwner, TimeSpan.FromMinutes(2), clock.GetUtcNow());
        Assert.True(unknownClaim.IsClaimed);
        var unknownSub = CreateSubmission(CanaryScope.Tenant.Value, unknownMessageId, unknownRecipientId, unknownAttemptId, CanaryRouteId, CanarySlots[1], clock.GetUtcNow());
        var unknownRes = await transport.SubmitAsync(unknownSub, CancellationToken.None);
        Assert.Equal(SubmissionOutcome.Unknown, unknownRes.Outcome);
        var unknownWrite = await outcomeStore.RecordOutcomeAsync(new Persist.AttemptOutcomeWriteRequest(
            unknownAttemptId, unknownClaim.Lease!.Fence, LeaseOwner, clock.GetUtcNow(), Persist.PersistedAttemptOutcome.Unknown, unknownRes));
        Assert.Equal(Persist.AttemptOutcomeWriteStatus.Recorded, unknownWrite.Status);

        // Pause the canary route and introduce the separately verified exclusive route.
        pauses.PauseRoute(canaryRoute, OperatorName, "canary_stop:UnknownOutcome");

        // Neither attempt can be re-leased in PostgreSQL.
        Assert.Equal(AttemptLeaseStatus.NotAvailable, (await leaseStore.ClaimAsync(acceptedAttemptId, LeaseOwner, TimeSpan.FromMinutes(2), clock.GetUtcNow())).Status);
        Assert.Equal(AttemptLeaseStatus.NotAvailable, (await leaseStore.ClaimAsync(unknownAttemptId, LeaseOwner, TimeSpan.FromMinutes(2), clock.GetUtcNow())).Status);

        // Neither attempt can be re-admitted by DispatchAdmission (even against the old fence).
        var acceptedReadmit = await DispatchAdmission.EvaluateAsync(
            new AdmissionRequest(acceptedAttemptId, LeaseOwner, acceptedClaim.Lease.Fence, canaryRoute, CanaryScope, CanarySlots[0]),
            admissionStore, pauses, health, clock);
        Assert.True(acceptedReadmit.IsDenied);
        Assert.Equal(AdmissionDenial.AttemptTerminal, acceptedReadmit.Denial);

        var unknownReadmit = await DispatchAdmission.EvaluateAsync(
            new AdmissionRequest(unknownAttemptId, LeaseOwner, unknownClaim.Lease.Fence, canaryRoute, CanaryScope, CanarySlots[1]),
            admissionStore, pauses, health, clock);
        Assert.True(unknownReadmit.IsDenied);
        Assert.Equal(AdmissionDenial.AttemptTerminal, unknownReadmit.Denial);

        // RouteSelectionService preserves the original canaryRoute for both terminal lifecycles and never reassigns to exclusiveRoute.
        var acceptedRouteSelect = RouteSelectionService.Select(new AttemptRouteSelectionRequest(
            new[] { canaryRoute, exclusiveRoute },
            CanaryScope,
            CreateIdentity(CanaryScope),
            CreateCapabilities(CanaryInstanceId),
            health,
            pauses,
            AttemptRouteLifecycle.AcceptedByTransport,
            PriorRoute: canaryRoute));
        Assert.True(acceptedRouteSelect.IsAllowed);
        Assert.True(acceptedRouteSelect.IsTerminal);
        Assert.Same(canaryRoute, acceptedRouteSelect.Route);

        var unknownRouteSelect = RouteSelectionService.Select(new AttemptRouteSelectionRequest(
            new[] { canaryRoute, exclusiveRoute },
            CanaryScope,
            CreateIdentity(CanaryScope),
            CreateCapabilities(CanaryInstanceId),
            health,
            pauses,
            AttemptRouteLifecycle.Unknown,
            PriorRoute: canaryRoute));
        Assert.True(unknownRouteSelect.IsAllowed);
        Assert.True(unknownRouteSelect.IsTerminal);
        Assert.Same(canaryRoute, unknownRouteSelect.Route);

        // Transport received only the original 2 submissions; neither was resent.
        Assert.Equal(2, transport.ReceivedRequests.Count);
    }

    [Fact]
    public async Task Late_Callback_Retains_Original_Attribution_In_Postgres_And_Ledger()
    {
        var clock = new ManualClock(BaseTime);
        var pauses = new RoutePauseService(clock);
        var transport = new FakeEmailTransport(CanaryInstanceId, clock: () => clock.GetUtcNow());
        var canaryRoute = CreateRoute(CanaryRouteId, CanaryScope, CanaryInstanceId, RouteVerificationState.Verified);

        var messageId = Guid.NewGuid();
        var recipientId = Guid.NewGuid();
        var attemptId = Guid.NewGuid();
        await SeedAttemptLeaseAsync(messageId, recipientId, attemptId, CanaryScope, CanarySlots[0]);

        var sub = CreateSubmission(CanaryScope.Tenant.Value, messageId, recipientId, attemptId, CanaryRouteId, CanarySlots[0], clock.GetUtcNow());
        await transport.SubmitAsync(sub, CancellationToken.None);
        var capture = Assert.Single(transport.Captures);

        // Persist the initial transport acceptance fact in PostgreSQL and the EventLedger.
        var ledger = new EventLedger();
        Assert.True(ledger.Append(capture.Event).Appended);
        await using (var handoffContext = _fixture.CreateContext())
        {
            var lease = await new AttemptLeaseStore(handoffContext).ClaimAsync(attemptId, LeaseOwner, TimeSpan.FromMinutes(2), clock.GetUtcNow());
            Assert.True(lease.IsClaimed);
            var outcome = await new AttemptOutcomeStore(handoffContext).RecordOutcomeAsync(new Persist.AttemptOutcomeWriteRequest(
                attemptId, lease.Lease!.Fence, LeaseOwner, clock.GetUtcNow(), Persist.PersistedAttemptOutcome.AcceptedByTransport, capture.Result));
            Assert.Equal(Persist.AttemptOutcomeWriteStatus.Recorded, outcome.Status);
            Assert.Equal(CallbackWriteStatus.Recorded, await Correlations(handoffContext, canaryRoute, clock).RecordHandoffAsync(capture.Event));
        }

        // Stop/pause the canary route and advance time before the late callback arrives.
        pauses.PauseRoute(canaryRoute, OperatorName, "canary_stop:rollback");
        clock.Advance(TimeSpan.FromMinutes(4));

        var lateCallback = new DeliveryEvent
        {
            EventId = $"late-cb-{attemptId:N}",
            TenantId = CanaryScope.Tenant.Value,
            MessageId = messageId.ToString("D"),
            RecipientId = recipientId.ToString("D"),
            AttemptId = attemptId.ToString("D"),
            RouteVersionId = CanaryRouteId,
            Type = DeliveryEventType.RemoteAccepted,
            OccurredAt = BaseTime.AddSeconds(30),
            ObservedAt = clock.GetUtcNow(),
            ProvenanceClass = DeliveryProvenanceClass.TransportRemote,
            SourceNamespace = CallbackSource,
            SourceEventId = $"late-src-{attemptId:N}",
            Quarantined = false
        };

        // Persist late callback to PostgreSQL and EventLedger.
        List<DeliveryEvent> persistedFacts = [];
        await using (var callbackContext = _fixture.CreateContext())
        {
            Assert.Equal(CallbackWriteStatus.Recorded,
                await Correlations(callbackContext, canaryRoute, clock).RecordCallbackAsync(lateCallback));
        }
        Assert.True(ledger.Append(lateCallback).Appended);

        // Verify attribution in PostgreSQL and projection.
        await using (var eventContext = CreateEventContext())
        {
            var rows = await eventContext.Events
                .AsNoTracking()
                .Where(e => e.AttemptId == attemptId)
                .OrderBy(e => e.CreatedAt)
                .ToListAsync();

            Assert.Equal(2, rows.Count);
            Assert.All(rows, row =>
            {
                Assert.Equal(attemptId, row.AttemptId);
                Assert.Equal(CanaryRouteId, row.RouteVersionId);
                Assert.Equal(row.Type == DeliveryEventType.RemoteAccepted
                    ? CallbackSource : FakeFeedback.SourceNamespace, row.SourceNamespace);
                Assert.Equal(messageId, row.MessageId);
                Assert.Equal(recipientId, row.RecipientId);
                Assert.NotEqual(ExclusiveRouteId, row.RouteVersionId);
            });
            persistedFacts.AddRange(rows.Select(row => row.ToDeliveryEvent()));
        }

        var projection = StatusProjector.Project(new EventLedger(persistedFacts));
        var recipient = Assert.Single(projection.Recipients);
        Assert.Equal(attemptId.ToString("D"), recipient.LastAttemptId);
        Assert.True(recipient.HasRemoteAcceptance);

        // Replay of the late callback is a duplicate in both EventLedger and PostgreSQL.
        var ledgerReplay = ledger.Append(lateCallback with { EventId = $"late-cb-replay-{attemptId:N}" });
        Assert.True(ledgerReplay.Duplicate);

        await using (var replayContext = _fixture.CreateContext())
        {
            Assert.Equal(CallbackWriteStatus.Duplicate, await Correlations(replayContext, canaryRoute, clock)
                .RecordCallbackAsync(lateCallback with { EventId = $"late-cb-replay-{attemptId:N}" }));
            Assert.Equal(AttemptLeaseStatus.NotAvailable,
                (await new AttemptLeaseStore(replayContext).ClaimAsync(attemptId, "restarted-worker", TimeSpan.FromMinutes(2), clock.GetUtcNow())).Status);
        }

        Assert.Equal(2L, await _fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_delivery_events;"));
    }

    [Fact]
    public async Task Separately_Verified_Exclusive_Route_Handles_Only_New_Or_Provably_Unsent_Work()
    {
        var clock = new ManualClock(BaseTime);
        var health = new RouteHealthService(clock);
        var pauses = new RoutePauseService(clock);
        var exclusiveTransport = new FakeEmailTransport(ExclusiveInstanceId, clock: () => clock.GetUtcNow());

        var canaryRoute = CreateRoute(CanaryRouteId, CanaryScope, CanaryInstanceId, RouteVerificationState.Verified);
        var unverifiedExclusiveRoute = CreateRoute(UnverifiedRouteId, ExclusiveScope, UnverifiedInstanceId, RouteVerificationState.Unverified);
        var verifiedExclusiveRoute = CreateRoute(ExclusiveRouteId, ExclusiveScope, ExclusiveInstanceId, RouteVerificationState.Verified);

        // Canary route is stopped and paused.
        pauses.PauseRoute(canaryRoute, OperatorName, "canary_stop:rollback");

        // 1. An unverified exclusive route is refused by RouteSelectionService and stopped by LocalCanaryPolicy.
        var unverifiedSelect = RouteSelectionService.Select(new AttemptRouteSelectionRequest(
            new[] { unverifiedExclusiveRoute },
            ExclusiveScope,
            CreateIdentity(ExclusiveScope),
            CreateCapabilities(UnverifiedInstanceId),
            health,
            pauses,
            AttemptRouteLifecycle.NewUnsent));

        Assert.False(unverifiedSelect.IsAllowed);
        Assert.Contains(RouteSelectionDenial.Unverified, unverifiedSelect.Denials);

        var unverifiedDecision = LocalCanaryPolicy.Evaluate(
            CreateCanaryConfig(ExclusiveScope, UnverifiedRouteId),
            new LocalCanaryWindowObservation([
                ToObservation("s-unverified", CanarySlots[0], ExclusiveScope, UnverifiedRouteId, BaseTime, SubmissionOutcome.AcceptedByTransport, reconciled: true, feedbackAt: BaseTime.AddSeconds(1)) with
                {
                    RouteExclusivityVerified = false
                }
            ]),
            clock);
        Assert.True(unverifiedDecision.ShouldStop);
        Assert.Equal(LocalCanaryStopReason.UnverifiedExclusiveDispatch, unverifiedDecision.StopReason);

        // A pause does not authorize choosing between two versions in one scope.
        var ambiguous = RouteSelectionService.Select(new AttemptRouteSelectionRequest(
            new[] { canaryRoute, verifiedExclusiveRoute },
            ExclusiveScope,
            CreateIdentity(ExclusiveScope),
            CreateCapabilities(ExclusiveInstanceId),
            health,
            pauses,
            AttemptRouteLifecycle.NewUnsent));
        Assert.False(ambiguous.IsAllowed);
        Assert.Contains(RouteSelectionDenial.Ambiguous, ambiguous.Denials);

        // 2. An explicitly replaced, independently verified registry contains only
        // the exclusive route for new work. Terminal attempts retain their old pin.
        var newUnsentSelect = RouteSelectionService.Select(new AttemptRouteSelectionRequest(
            new[] { verifiedExclusiveRoute },
            ExclusiveScope,
            CreateIdentity(ExclusiveScope),
            CreateCapabilities(ExclusiveInstanceId),
            health,
            pauses,
            AttemptRouteLifecycle.NewUnsent));

        Assert.True(newUnsentSelect.IsAllowed);
        Assert.Same(verifiedExclusiveRoute, newUnsentSelect.Route);

        var newMsgId = Guid.NewGuid();
        var newRecId = Guid.NewGuid();
        var newAttemptId = Guid.NewGuid();
        await SeedAttemptLeaseAsync(newMsgId, newRecId, newAttemptId, ExclusiveScope, CanarySlots[2]);

        await using var context = _fixture.CreateContext();
        var leaseStore = new AttemptLeaseStore(context);
        var claim = await leaseStore.ClaimAsync(newAttemptId, LeaseOwner, TimeSpan.FromMinutes(2), clock.GetUtcNow());
        Assert.True(claim.IsClaimed);

        var admission = await DispatchAdmission.EvaluateAsync(
            new AdmissionRequest(newAttemptId, LeaseOwner, claim.Lease!.Fence, verifiedExclusiveRoute, ExclusiveScope, CanarySlots[2]),
            new PostgresAdmissionStore(context),
            pauses,
            health,
            clock);

        Assert.True(admission.IsAllowed);
        Assert.Same(verifiedExclusiveRoute, admission.Route);

        var submission = CreateSubmission(ExclusiveScope.Tenant.Value, newMsgId, newRecId, newAttemptId, ExclusiveRouteId, CanarySlots[2], clock.GetUtcNow());
        var result = await exclusiveTransport.SubmitAsync(submission, CancellationToken.None);
        Assert.Equal(SubmissionOutcome.AcceptedByTransport, result.Outcome);
        Assert.Single(exclusiveTransport.ReceivedRequests);

        var exclusiveConfig = CreateCanaryConfig(ExclusiveScope, ExclusiveRouteId, slots: [CanarySlots[2]]);
        clock.Advance(TimeSpan.FromSeconds(5));
        var exclusiveDecision = LocalCanaryPolicy.Evaluate(
            exclusiveConfig,
            new LocalCanaryWindowObservation([
                ToObservation("s-exclusive", CanarySlots[2], ExclusiveScope, ExclusiveRouteId, BaseTime, result.Outcome, reconciled: true, feedbackAt: BaseTime.AddSeconds(2))
            ]),
            clock);

        Assert.True(exclusiveDecision.IsPassed);
        Assert.False(exclusiveDecision.ShouldStop);
    }

    [Theory]
    [InlineData("tenant")]
    [InlineData("message")]
    [InlineData("recipient")]
    [InlineData("attempt")]
    [InlineData("route")]
    [InlineData("source")]
    [InlineData("provenance")]
    [InlineData("future")]
    public async Task Durable_callback_refuses_unmatched_or_untrusted_correlation(string changed)
    {
        var clock = new ManualClock(BaseTime);
        var handoff = await PersistUnknownHandoffAsync(clock);
        DeliveryEvent callback = Callback(handoff.Event, clock.GetUtcNow());
        callback = changed switch
        {
            "tenant" => callback with { TenantId = "foreign-tenant" },
            "message" => callback with { MessageId = Guid.NewGuid().ToString("D") },
            "recipient" => callback with { RecipientId = Guid.NewGuid().ToString("D") },
            "attempt" => callback with { AttemptId = Guid.NewGuid().ToString("D") },
            "route" => callback with { RouteVersionId = ExclusiveRouteId },
            "source" => callback with { SourceNamespace = "untrusted-source" },
            "provenance" => callback with { ProvenanceClass = DeliveryProvenanceClass.ServerObserved },
            "future" => callback with { OccurredAt = clock.GetUtcNow().AddDays(1) },
            _ => throw new ArgumentOutOfRangeException(nameof(changed))
        };
        await using var context = _fixture.CreateContext();
        CallbackWriteStatus result = await Correlations(context, handoff.Route, clock).RecordCallbackAsync(callback);
        Assert.Contains(result, new[] { CallbackWriteStatus.Rejected, CallbackWriteStatus.Unmatched, CallbackWriteStatus.Conflict });
        Assert.Equal(1L, await _fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_delivery_events;"));
    }

    [Fact]
    public async Task Concurrent_callbacks_replay_once_and_conflicting_content_cannot_overwrite_original()
    {
        var clock = new ManualClock(BaseTime);
        var handoff = await PersistUnknownHandoffAsync(clock);
        DeliveryEvent callback = Callback(handoff.Event, clock.GetUtcNow());
        await using var first = _fixture.CreateContext();
        await using var second = _fixture.CreateContext();
        var results = await Task.WhenAll(
            Correlations(first, handoff.Route, clock).RecordCallbackAsync(callback),
            Correlations(second, handoff.Route, clock).RecordCallbackAsync(callback));
        Assert.Single(results, r => r == CallbackWriteStatus.Recorded);
        Assert.Single(results, r => r == CallbackWriteStatus.Duplicate);

        await using var restarted = _fixture.CreateContext();
        Assert.Equal(CallbackWriteStatus.Conflict, await Correlations(restarted, handoff.Route, clock)
            .RecordCallbackAsync(callback with { Type = DeliveryEventType.Complaint }));
        Assert.Equal(2L, await _fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_delivery_events;"));
        Assert.Equal(AttemptLeaseStatus.NotAvailable, (await new AttemptLeaseStore(restarted)
            .ClaimAsync(Guid.Parse(handoff.Event.AttemptId!), "worker-after-callback", TimeSpan.FromMinutes(2), clock.GetUtcNow())).Status);
    }

    [Fact]
    public async Task Replacement_route_and_sibling_app_cannot_claim_old_unknown_attempt()
    {
        var clock = new ManualClock(BaseTime);
        var handoff = await PersistUnknownHandoffAsync(clock);
        DeliveryEvent callback = Callback(handoff.Event, clock.GetUtcNow());
        var replacement = CreateRoute(ExclusiveRouteId, CanaryScope, ExclusiveInstanceId, RouteVerificationState.Verified);
        await using var context = _fixture.CreateContext();
        Assert.Equal(CallbackWriteStatus.Conflict, await Correlations(context, replacement, clock)
            .RecordCallbackAsync(callback with { RouteVersionId = ExclusiveRouteId }));

        var siblingScope = Scope.Create(CanaryScope.Tenant, AppId.Create("sibling-app"), CanaryScope.Stream);
        var sibling = CreateRoute(CanaryRouteId, siblingScope, CanaryInstanceId, RouteVerificationState.Verified);
        Assert.Equal(CallbackWriteStatus.Unmatched,
            await Correlations(context, sibling, clock).RecordCallbackAsync(callback));
        Assert.Equal(1L, await _fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_delivery_events;"));
    }

    [Fact]
    public async Task Callback_before_handoff_persistence_does_not_invent_correlation_and_can_be_retried()
    {
        var clock = new ManualClock(BaseTime);
        var handoff = await PersistUnknownHandoffAsync(clock, recordHandoff: false);
        DeliveryEvent callback = Callback(handoff.Event, clock.GetUtcNow());
        await using var context = _fixture.CreateContext();
        var store = Correlations(context, handoff.Route, clock);
        Assert.Equal(CallbackWriteStatus.Unmatched, await store.RecordCallbackAsync(callback));
        Assert.Equal(0L, await _fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_delivery_events;"));
        Assert.Equal(CallbackWriteStatus.Recorded, await store.RecordHandoffAsync(handoff.Event));
        Assert.Equal(CallbackWriteStatus.Recorded, await store.RecordCallbackAsync(callback));
        Assert.Equal(CallbackWriteStatus.Duplicate, await store.RecordHandoffAsync(handoff.Event));
    }

    [Fact]
    public async Task Remote_acceptance_can_precede_server_handoff_acknowledgement_without_resend()
    {
        var clock = new ManualClock(BaseTime);
        var handoff = await PersistUnknownHandoffAsync(clock);
        clock.Advance(TimeSpan.FromMinutes(2));
        DeliveryEvent callback = Callback(handoff.Event, clock.GetUtcNow()) with
        {
            OccurredAt = handoff.Event.OccurredAt.AddSeconds(-1)
        };
        await using var context = _fixture.CreateContext();
        Assert.Equal(CallbackWriteStatus.Recorded,
            await Correlations(context, handoff.Route, clock).RecordCallbackAsync(callback));
        Assert.Equal(CallbackWriteStatus.Duplicate,
            await Correlations(context, handoff.Route, clock).RecordCallbackAsync(callback));
        Assert.Equal(AttemptLeaseStatus.NotAvailable, (await new AttemptLeaseStore(context)
            .ClaimAsync(Guid.Parse(handoff.Event.AttemptId!), "worker-after-delayed-ack", TimeSpan.FromMinutes(2), clock.GetUtcNow())).Status);
        Assert.Equal(2L, await _fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_delivery_events;"));
    }

    private async Task<(DeliveryEvent Event, RouteVersion Route)> PersistUnknownHandoffAsync(ManualClock clock, bool recordHandoff = true)
    {
        var message = Guid.NewGuid();
        var recipient = Guid.NewGuid();
        var attempt = Guid.NewGuid();
        await SeedAttemptLeaseAsync(message, recipient, attempt, CanaryScope, CanarySlots[1]);
        var route = CreateRoute(CanaryRouteId, CanaryScope, CanaryInstanceId, RouteVerificationState.Verified);
        var transport = new FakeEmailTransport(CanaryInstanceId, clock: () => clock.GetUtcNow());
        var result = await transport.SubmitAsync(CreateSubmission(CanaryScope.Tenant.Value, message, recipient,
            attempt, CanaryRouteId, CanarySlots[1], clock.GetUtcNow()), CancellationToken.None);
        Assert.Equal(SubmissionOutcome.Unknown, result.Outcome);
        var capture = Assert.Single(transport.Captures);
        await using var context = _fixture.CreateContext();
        var claim = await new AttemptLeaseStore(context).ClaimAsync(attempt, LeaseOwner, TimeSpan.FromMinutes(2), clock.GetUtcNow());
        Assert.True(claim.IsClaimed);
        var written = await new AttemptOutcomeStore(context).RecordOutcomeAsync(new Persist.AttemptOutcomeWriteRequest(
            attempt, claim.Lease!.Fence, LeaseOwner, clock.GetUtcNow(), Persist.PersistedAttemptOutcome.Unknown, result));
        Assert.Equal(Persist.AttemptOutcomeWriteStatus.Recorded, written.Status);
        if (recordHandoff)
            Assert.Equal(CallbackWriteStatus.Recorded, await Correlations(context, route, clock).RecordHandoffAsync(capture.Event));
        return (capture.Event, route);
    }

    [Fact]
    public async Task Replayed_source_identity_cannot_be_rebound_to_another_attempt()
    {
        var clock = new ManualClock(BaseTime);
        var first = await PersistUnknownHandoffAsync(clock);
        var second = await PersistUnknownHandoffAsync(clock);
        DeliveryEvent callback = Callback(first.Event, clock.GetUtcNow());
        await using var originalContext = _fixture.CreateContext();
        Assert.Equal(CallbackWriteStatus.Recorded,
            await Correlations(originalContext, first.Route, clock).RecordCallbackAsync(callback));
        await using var conflictingContext = _fixture.CreateContext();
        Assert.Equal(CallbackWriteStatus.Conflict, await Correlations(conflictingContext, second.Route, clock)
            .RecordCallbackAsync(Callback(second.Event, clock.GetUtcNow()) with { SourceEventId = callback.SourceEventId }));
        Assert.Equal(3L, await _fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_delivery_events;"));
    }

    [Fact]
    public async Task Callback_replay_retains_microsecond_precision_and_original_terminal_route()
    {
        var clock = new ManualClock(BaseTime);
        var handoff = await PersistUnknownHandoffAsync(clock);
        DeliveryEvent callback = Callback(handoff.Event, clock.GetUtcNow()) with { OccurredAt = BaseTime.AddTicks(7) };
        clock.Advance(TimeSpan.FromMinutes(4));
        await using var first = _fixture.CreateContext();
        Assert.Equal(CallbackWriteStatus.Recorded,
            await Correlations(first, handoff.Route, clock).RecordCallbackAsync(callback));
        await using var restarted = _fixture.CreateContext();
        Assert.Equal(CallbackWriteStatus.Duplicate,
            await Correlations(restarted, handoff.Route, clock).RecordCallbackAsync(callback));
        var replacement = CreateRoute(ExclusiveRouteId, CanaryScope, ExclusiveInstanceId, RouteVerificationState.Verified);
        Assert.Equal(CallbackWriteStatus.Conflict, await Correlations(restarted, replacement, clock)
            .RecordHandoffAsync(handoff.Event with { RouteVersionId = ExclusiveRouteId }));
        Assert.Equal(2L, await _fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_delivery_events;"));
    }

    private static DeliveryEvent Callback(DeliveryEvent handoff, DateTimeOffset observedAt) => handoff with
    {
        EventId = "callback-placeholder",
        SourceNamespace = CallbackSource,
        SourceEventId = "callback-" + handoff.AttemptId,
        Type = DeliveryEventType.RemoteAccepted,
        OccurredAt = handoff.OccurredAt,
        ObservedAt = observedAt,
        ProvenanceClass = DeliveryProvenanceClass.TransportRemote
    };

    private async Task SeedAttemptLeaseAsync(
        Guid messageId,
        Guid recipientId,
        Guid attemptId,
        Scope scope,
        string address)
    {
        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();

        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO mailer_tenants (tenant_id, created_at)
            VALUES (@tenantId, @createdAt) ON CONFLICT DO NOTHING;
            INSERT INTO mailer_applications (tenant_id, app_id, created_at)
            VALUES (@tenantId, @appId, @createdAt) ON CONFLICT DO NOTHING;
            INSERT INTO mailer_streams (tenant_id, app_id, stream_id, created_at)
            VALUES (@tenantId, @appId, @streamId, @createdAt) ON CONFLICT DO NOTHING;

            INSERT INTO mailer_messages (id, tenant_id, app_id, stream_id, template_id, template_version, content_hash, variables, expires_at, created_at)
            VALUES (@messageId, @tenantId, @appId, @streamId, @templateId, 1, @contentHash, '{}', @expiresAt, @createdAt);

            INSERT INTO mailer_recipients (id, message_id, sequence, address, created_at)
            VALUES (@recipientId, @messageId, 0, @address, @createdAt);
            """;

        command.Parameters.AddWithValue("messageId", messageId);
        command.Parameters.AddWithValue("tenantId", scope.Tenant.Value);
        command.Parameters.AddWithValue("appId", scope.App.Value);
        command.Parameters.AddWithValue("streamId", scope.Stream.Value);
        command.Parameters.AddWithValue("templateId", TemplateId);
        command.Parameters.AddWithValue("contentHash", new string('a', 64));
        command.Parameters.AddWithValue("expiresAt", BaseTime.AddDays(1));
        command.Parameters.AddWithValue("createdAt", BaseTime);
        command.Parameters.AddWithValue("recipientId", recipientId);
        command.Parameters.AddWithValue("address", address);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<bool> TableExistsAsync(string tableName)
    {
        long count = await _fixture.ScalarAsync<long>(
            $"SELECT count(*) FROM information_schema.tables WHERE table_schema = current_schema() AND table_name = '{tableName}'");
        return count > 0;
    }

    private static LocalCanaryConfiguration CreateCanaryConfig(
        Scope scope,
        string routeId,
        IReadOnlyList<string>? slots = null) =>
        new(
            ApprovedScope: scope,
            PinnedRouteId: routeId,
            PinnedRouteVersion: routeId,
            ImmutableTemplateId: TemplateId,
            SyntheticSlots: slots ?? CanarySlots);

    private static LocalCanaryMessageObservation ToObservation(
        string scenarioId,
        string slotAddress,
        Scope scope,
        string routeId,
        DateTimeOffset dispatchedAt,
        SubmissionOutcome outcome,
        bool reconciled,
        DateTimeOffset? feedbackAt = null) =>
        new(
            ScenarioId: scenarioId,
            SlotAddress: slotAddress,
            Scope: scope,
            RouteId: routeId,
            RouteVersion: routeId,
            TemplateId: TemplateId,
            UsesFakeTransport: true,
            IsNonSecurityTransactional: true,
            HasAttachments: false,
            AuthorizationPassed: true,
            SuppressionPassed: true,
            QuotaPassed: true,
            IdempotencyPassed: true,
            RouteExclusivityVerified: true,
            IsDuplicateHandoff: false,
            DispatchedAt: dispatchedAt,
            ExpiresAt: dispatchedAt.AddMinutes(15),
            AcceptedAt: outcome == SubmissionOutcome.AcceptedByTransport ? dispatchedAt.AddMilliseconds(50) : null,
            SubmissionOutcome: outcome switch
            {
                SubmissionOutcome.AcceptedByTransport => TransportFactKind.AcceptedByTransport,
                SubmissionOutcome.Unknown => TransportFactKind.Unknown,
                _ => TransportFactKind.NotAcceptedPermanent
            },
            FeedbackOutcome: reconciled ? TransportFactKind.RemoteAccepted : null,
            FeedbackReceivedAt: feedbackAt,
            FeedbackReconciled: reconciled);

    private static SenderIdentity CreateIdentity(Scope scope) =>
        SenderIdentity.Create(scope, SenderVerificationStatus.Verified, "dkim-dns");

    private static RouteVersion CreateRoute(
        string id,
        Scope scope,
        string instanceId,
        RouteVerificationState verificationState) =>
        RouteVersion.Create(
            RouteVersionId.Create(id),
            scope,
            CreateIdentity(scope),
            "fake-transport",
            instanceId,
            $"vault/canary/{id}",
            $"options/canary/{id}",
            RouteLimits.Create(50, 1024 * 1024),
            verificationState,
            isEnabled: true);

    private static TransportCapabilities CreateCapabilities(string instanceId) =>
        new()
        {
            TransportInstanceId = instanceId,
            Capabilities =
            [
                new TransportCapability
                {
                    Name = TransportCapabilities.KnownCapabilityNames.Submit,
                    State = TransportCapabilityState.Supported
                }
            ]
        };

    private static TransportSubmission CreateSubmission(
        string tenantId,
        Guid messageId,
        Guid recipientId,
        Guid attemptId,
        string routeVersionId,
        string recipientAddress,
        DateTimeOffset now) =>
        new()
        {
            TenantId = tenantId,
            MessageId = messageId.ToString("D"),
            AttemptId = attemptId.ToString("D"),
            RouteVersionId = routeVersionId,
            SenderIdentityId = "sender-canary-fixture",
            Recipient = new TransportRecipient
            {
                RecipientId = recipientId.ToString("D"),
                Address = recipientAddress
            },
            ContentRef = $"content-{attemptId:N}",
            ContentHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
            RenderedMime = Encoding.UTF8.GetBytes("Subject: canary rehearsal\r\n\r\nsynthetic canary body"),
            // The transport envelope validates against wall time; policy observations
            // above retain their independent synthetic clock and expiry boundaries.
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(15),
            Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [TransportSubmission.TransportMetadataKeys.CorrelationId] = $"corr-{attemptId:N}"
            }
        };

    private CallbackEventDbContext CreateEventContext() =>
        new(new DbContextOptionsBuilder<CallbackEventDbContext>()
            .UseNpgsql(_fixture.ConnectionString)
            .Options);

    private static CallbackCorrelationStore Correlations(MailerDbContext context, RouteVersion route, TimeProvider clock) =>
        new(context, route, FakeFeedback.SourceNamespace, CallbackSource, clock);

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class CallbackEventDbContext(DbContextOptions<CallbackEventDbContext> options) : DbContext(options)
    {
        public DbSet<DeliveryEventRow> Events => Set<DeliveryEventRow>();

        protected override void OnModelCreating(ModelBuilder builder)
        {
            TenancyMapping.Apply(builder);
            MessageMapping.Apply(builder);
            EventMapping.Apply(builder);
        }
    }

    private sealed class PostgresAdmissionStore(MailerDbContext context) : IDispatchAdmissionStore
    {
        private readonly DispatchAdmissionStore _inner = new(context);

        public async Task<AdmissionSnapshot> ReadSnapshotAsync(
            AdmissionRequest request,
            DateTimeOffset now,
            CancellationToken cancellationToken = default)
        {
            var snapshot = await _inner.ReadSnapshotAsync(
                request.AttemptId,
                request.LeaseOwner,
                request.Fence,
                request.Scope,
                request.Recipient,
                now,
                cancellationToken);

            return new AdmissionSnapshot(
                snapshot.LeaseExists,
                snapshot.LeaseOwner,
                snapshot.Fence,
                snapshot.LeaseExpiresAt,
                snapshot.IsTerminal,
                snapshot.SuppressionMatches);
        }
    }
}
