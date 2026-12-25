using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AppRouting = Mailer.Application.Routing;
using DomainRouting = Mailer.Domain.Routing;
using Mailer.Application.Dispatch;
using Mailer.Application.Feedback;
using Mailer.Contracts;
using Mailer.Domain.Messages;
using Mailer.Domain.Suppression;
using Mailer.Domain.Tenancy;
using Mailer.Infrastructure;
using Mailer.Ports;
using MimeKit;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused conformance traces for MLR-0100: normalized feedback replay/order (C08), foreign or
/// forged events (C09), route migration (C10), provider header mutation (C14), late
/// bounce/complaint (C16), unsupported telemetry (C17) and backup restore/reconcile (C20).
/// The facts are local fixtures built from the delivery contract plus the pure routing and
/// suppression policies; no transport, database, real provider or real recipient is used. Real
/// seed/restore evidence and the adapter-side ingestion scoping are recorded as pending in the
/// story evidence because they need a live seed/restore path this local lane does not provide.
/// </summary>
public sealed class FeedbackConformanceTests
{
    private const string TenantText = "tenant_feedback_fixture";
    private const string AppText = "app_feedback_fixture";
    private const string StreamText = "stream_feedback_fixture";
    private const string MessageId = "message_feedback_fixture";
    private const string SecretRef = "vault/feedback/ses";
    private const string OptionsRef = "ses/feedback";
    private const string TransportKey = "ses-v2";
    private const string Operator = "ops-oncall";
    private const string PauseReason = "receiving-domain-suspicion";

    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse(
        "2026-12-24T00:00:00Z",
        null,
        System.Globalization.DateTimeStyles.RoundtripKind);

    // ---------------------------------------------------------------------------------------------
    // C08 - event replay/order: duplicate and late accepted following delivery
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void C08_Replay_Ordering_And_Provenance_Are_Preserved_Without_Status_Regression()
    {
        var accepted = Make(
            "rcp_a",
            "atm_a1",
            DeliveryEventType.AcceptedByTransport,
            T0.AddMinutes(5),
            "srv_accept");
        var lateFailure = Make(
            "rcp_a",
            "atm_a0",
            DeliveryEventType.NotAcceptedPermanent,
            T0.AddMinutes(1),
            "srv_late_failure");
        var remoteAccepted = Make(
            "rcp_a",
            "atm_a1",
            DeliveryEventType.RemoteAccepted,
            T0.AddMinutes(6),
            "prov_accept",
            "provider:region-1");
        var remoteComplaint = Make(
            "rcp_a",
            "atm_a1",
            DeliveryEventType.Complaint,
            T0.AddMinutes(7),
            "prov_complaint",
            "provider:region-1");
        var otherRecipient = Make(
            "rcp_b",
            "atm_b1",
            DeliveryEventType.NotAcceptedTransient,
            T0.AddMinutes(2),
            "srv_b1");

        var facts = new[] { accepted, lateFailure, remoteAccepted, remoteComplaint, otherRecipient };
        var forward = new EventLedger(facts);

        // Replaying the same source identities with new ledger event ids must not write twice and
        // must not change the projection, regardless of the order the replay is applied in.
        var replay = new EventLedger(facts);
        foreach (var deliveryEvent in facts)
        {
            Assert.True(replay.Append(deliveryEvent with { EventId = "evt_replay_" + deliveryEvent.SourceEventId }).Duplicate);
        }

        Assert.Equal(forward.Count, replay.Count);
        Assert.Equal(forward.AppliedCount, replay.AppliedCount);
        Assert.Equal(forward.QuarantinedCount, replay.QuarantinedCount);
        Assert.Equal(Describe(StatusProjector.Project(forward)), Describe(StatusProjector.Project(replay)));

        // Provenance and immutability: every applied row keeps its own source identity and
        // provenance, the late failure stays present with its earlier fact time, and remote facts
        // never replace the local submission outcome.
        var snapshot = forward.Snapshot();
        Assert.Equal(5, snapshot.Count);
        Assert.Contains(snapshot, fact => fact.SourceEventId == "srv_late_failure"
                                         && fact.OccurredAt == T0.AddMinutes(1)
                                         && fact.ProvenanceClass == DeliveryProvenanceClass.ServerObserved
                                         && !fact.Quarantined);
        Assert.All(snapshot.Where(fact => DeliveryEventFacts.IsRemoteFact(fact)), fact =>
        {
            Assert.Equal(DeliveryProvenanceClass.TransportRemote, fact.ProvenanceClass);
            Assert.False(fact.Quarantined);
        });
        Assert.Contains(snapshot, fact => fact.SourceEventId == "prov_accept"
                                         && fact.ProvenanceClass == DeliveryProvenanceClass.TransportRemote);

        var recipient = Assert.Single(StatusProjector.Project(forward).Recipients, candidate => candidate.RecipientId == "rcp_a");
        Assert.Equal(SendAttemptStatus.AcceptedByTransport, recipient.Status);
        Assert.Equal("atm_a1", recipient.LastAttemptId);
        Assert.Equal(T0.AddMinutes(5), recipient.UpdatedAt);
        Assert.True(recipient.HasRemoteAcceptance);
        Assert.True(recipient.HasComplaint);
        Assert.Equal(new[] { "prov_accept", "prov_complaint" }, recipient.RemoteFacts.Select(fact => fact.SourceEventId).ToArray());

        // The dedupe key is namespace plus source event id: the same source id in another
        // namespace is a distinct fact and is retained with its own provenance.
        var otherNamespace = accepted with
        {
            EventId = "evt_accept_other_namespace",
            SourceNamespace = "provider:other-region",
        };
        Assert.True(forward.Append(otherNamespace).Appended);
        Assert.Equal(6, forward.Count);
        Assert.Equal(6, forward.AppliedCount);
        Assert.Contains(forward.Snapshot(), fact => fact.SourceNamespace == "provider:other-region"
                                                   && fact.SourceEventId == "srv_accept");
    }

    [Fact]
    public void C08_Late_Duplicate_And_Late_Failure_Do_Not_Regress_A_Terminal_Acceptance()
    {
        var ledger = new EventLedger();
        var accepted = Make("rcp_a", "atm_a1", DeliveryEventType.AcceptedByTransport, T0.AddMinutes(10), "srv_accept");
        Assert.True(ledger.Append(accepted).Appended);

        // A replay that arrives later in wall-clock time but carries the same source identity is a
        // duplicate: no new row, and the existing fact is not rewritten.
        var replay = accepted with
        {
            EventId = "evt_late_replay",
            ObservedAt = T0.AddMinutes(11),
        };
        Assert.True(ledger.Append(replay).Duplicate);
        Assert.Equal(1, ledger.Count);

        // A late-arriving failure with an earlier fact time cannot regress the acceptance.
        var lateFailure = Make("rcp_a", "atm_a0", DeliveryEventType.NotAcceptedPermanent, T0.AddMinutes(1), "srv_late_failure");
        Assert.True(ledger.Append(lateFailure with { ObservedAt = T0.AddMinutes(12) }).Appended);

        var recipient = Assert.Single(StatusProjector.Project(ledger).Recipients);
        Assert.Equal(SendAttemptStatus.AcceptedByTransport, recipient.Status);
        Assert.Equal("atm_a1", recipient.LastAttemptId);
        Assert.Equal(T0.AddMinutes(10), recipient.UpdatedAt);

        // The late failure remains immutable, traceable evidence rather than a status overwrite.
        Assert.Contains(ledger.Snapshot(), fact => fact.SourceEventId == "srv_late_failure"
                                                 && fact.OccurredAt == T0.AddMinutes(1)
                                                 && fact.ObservedAt == T0.AddMinutes(12)
                                                 && !fact.Quarantined);
    }

    // ---------------------------------------------------------------------------------------------
    // C09 - foreign or forged event: reject/quarantine; no accepted fact
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void C09_Forged_And_Unmatched_Events_Are_Rejected_Or_Quarantined_Not_Applied()
    {
        var ledger = new EventLedger();
        Assert.True(ledger.Append(Make("rcp_ok", "atm_ok1", DeliveryEventType.AcceptedByTransport, T0, "srv_ok")).Appended);

        // Forged: a remote-looking bounce claiming server-observed provenance is unusable.
        var forged = Make(
            "rcp_ok",
            "atm_ok1",
            DeliveryEventType.Bounce,
            T0.AddMinutes(1),
            "forged_bounce",
            provenance: DeliveryProvenanceClass.ServerObserved);
        var forgedResult = ledger.Append(forged);
        Assert.True(forgedResult.Rejected);
        Assert.Contains("provenance", forgedResult.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, ledger.Count);

        // Unmatched correlation: quarantined evidence with its reason, never a fact.
        var unmatched = Make(
            "rcp_lost",
            null,
            DeliveryEventType.Bounce,
            T0.AddMinutes(2),
            "unmatched_1",
            quarantined: true,
            quarantineReason: DeliveryQuarantineReasons.UnmatchedCorrelation);
        Assert.True(ledger.Append(unmatched).Appended);
        Assert.Equal(1, ledger.QuarantinedCount);

        // Unknown source namespace: quarantined with the namespace reason (a submission outcome
        // still requires an attempt id).
        var unknownNamespace = Make(
            "rcp_lost",
            "atm_lost",
            DeliveryEventType.NotAcceptedTransient,
            T0.AddMinutes(3),
            "unknown_namespace_1",
            sourceNamespace: "provider:unknown-instance",
            quarantined: true,
            quarantineReason: DeliveryQuarantineReasons.UnknownSourceNamespace);
        Assert.True(ledger.Append(unknownNamespace).Appended);
        Assert.Equal(2, ledger.QuarantinedCount);

        // A quarantined row without a reason is unusable and must not be written.
        var noReason = Make(
            "rcp_lost",
            null,
            DeliveryEventType.Bounce,
            T0.AddMinutes(4),
            "no_reason_1",
            quarantined: true,
            quarantineReason: null);
        Assert.True(ledger.Append(noReason).Rejected);
        Assert.Equal(2, ledger.QuarantinedCount);
        Assert.Equal(3, ledger.Count);

        var projection = StatusProjector.Project(ledger);
        Assert.Equal(2, projection.QuarantinedCount);

        var ok = Assert.Single(projection.Recipients, recipient => recipient.RecipientId == "rcp_ok");
        Assert.Equal(SendAttemptStatus.AcceptedByTransport, ok.Status);
        Assert.False(ok.HasQuarantine);

        var lost = Assert.Single(projection.Recipients, recipient => recipient.RecipientId == "rcp_lost");
        Assert.Null(lost.Status);
        Assert.False(lost.HasSubmission);
        Assert.Empty(lost.RemoteFacts);
        Assert.True(lost.HasQuarantine);
        Assert.Equal(2, lost.QuarantinedCount);
        Assert.Equal(
            new[] { DeliveryQuarantineReasons.UnknownSourceNamespace, DeliveryQuarantineReasons.UnmatchedCorrelation },
            lost.QuarantineReasons);
    }

    [Fact]
    public void C09_Quarantined_Lane_Does_Not_Coalesce_With_Applied_Facts_For_Same_Source_Identity()
    {
        var ledger = new EventLedger();
        var applied = Make("rcp_a", "atm_a1", DeliveryEventType.AcceptedByTransport, T0, "shared_source");
        var quarantined = Make(
            "rcp_a",
            "atm_a1",
            DeliveryEventType.NotAcceptedTransient,
            T0.AddMinutes(1),
            "shared_source",
            quarantined: true,
            quarantineReason: DeliveryQuarantineReasons.UnmatchedCorrelation);

        Assert.True(ledger.Append(applied).Appended);
        Assert.True(ledger.Append(quarantined).Appended);
        Assert.Equal(1, ledger.AppliedCount);
        Assert.Equal(1, ledger.QuarantinedCount);
        Assert.Equal(2, ledger.Count);

        // Each lane dedupes independently; the quarantined row is retained and never treated as
        // an applied fact for the same source identity.
        Assert.True(ledger.Append(applied with { EventId = "evt_applied_replay" }).Duplicate);
        Assert.True(ledger.Append(quarantined with { EventId = "evt_quarantined_replay" }).Duplicate);
        Assert.Equal(1, ledger.AppliedCount);
        Assert.Equal(1, ledger.QuarantinedCount);
        Assert.Equal(2, ledger.Count);

        var recipient = Assert.Single(StatusProjector.Project(ledger).Recipients);
        Assert.Equal(SendAttemptStatus.AcceptedByTransport, recipient.Status);
        Assert.Equal(1, recipient.QuarantinedCount);
        Assert.Equal(new[] { DeliveryQuarantineReasons.UnmatchedCorrelation }, recipient.QuarantineReasons);
    }

    // ---------------------------------------------------------------------------------------------
    // C10 - route migration: terminal attempts keep the old route, new attempts may move
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void C10_Route_Migration_Keeps_Terminal_Attributions_On_The_Old_Route_And_New_Attempts_On_The_New_Route()
    {
        var clock = new ManualClock(T0);
        var health = new AppRouting.RouteHealthService(clock);
        var pauses = new AppRouting.RoutePauseService(clock);
        var oldRoute = Route("route_v1", "instance-1");
        var newRoute = Route("route_v2", "instance-2");
        var newCapabilities = Report("instance-2");

        // An attempt that was already accepted on the old route keeps that route even when the
        // new route is the only eligible one: migration can never re-send or fail over a settled attempt.
        var accepted = AppRouting.RouteSelectionService.Select(new AppRouting.AttemptRouteSelectionRequest(
            new[] { newRoute },
            TenantScope(),
            VerifiedIdentity(),
            newCapabilities,
            health,
            pauses,
            AppRouting.AttemptRouteLifecycle.AcceptedByTransport,
            oldRoute));
        Assert.True(accepted.IsAllowed);
        Assert.True(accepted.IsTerminal);
        Assert.NotNull(accepted.Route);
        Assert.Equal(oldRoute.Id, accepted.Route!.Id);
        Assert.Same(oldRoute, accepted.Route);
        Assert.DoesNotContain("route_v2", accepted.AuditReason, StringComparison.Ordinal);

        // An ambiguous handoff (Unknown) is terminal for the same reason and keeps the old route.
        var unknown = AppRouting.RouteSelectionService.Select(new AppRouting.AttemptRouteSelectionRequest(
            new[] { newRoute },
            TenantScope(),
            VerifiedIdentity(),
            newCapabilities,
            health,
            pauses,
            AppRouting.AttemptRouteLifecycle.Unknown,
            oldRoute));
        Assert.True(unknown.IsAllowed);
        Assert.True(unknown.IsTerminal);
        Assert.Equal(oldRoute.Id, unknown.Route!.Id);

        // A genuinely new unsent attempt may be pinned to the new route.
        var newAttempt = AppRouting.RouteSelectionService.Select(new AppRouting.AttemptRouteSelectionRequest(
            new[] { newRoute },
            TenantScope(),
            VerifiedIdentity(),
            newCapabilities,
            health,
            pauses,
            AppRouting.AttemptRouteLifecycle.NewUnsent));
        Assert.True(newAttempt.IsAllowed);
        Assert.False(newAttempt.IsTerminal);
        Assert.Equal(newRoute.Id, newAttempt.Route!.Id);

        // A new attempt that is already pinned to the old route must not be silently re-pinned to
        // the new route even though the new route is eligible.
        var rePin = AppRouting.RouteSelectionService.Select(new AppRouting.AttemptRouteSelectionRequest(
            new[] { newRoute },
            TenantScope(),
            VerifiedIdentity(),
            newCapabilities,
            health,
            pauses,
            AppRouting.AttemptRouteLifecycle.NewUnsent,
            oldRoute));
        Assert.False(rePin.IsAllowed);
        Assert.Contains(AppRouting.RouteSelectionDenial.AttemptAlreadyPinned, rePin.Denials);
        Assert.Null(rePin.Route);
    }

    [Fact]
    public void C10_Route_Migration_Never_Falls_Back_When_The_New_Route_Is_Unsafe()
    {
        var clock = new ManualClock(T0);
        var health = new AppRouting.RouteHealthService(clock);
        var pauses = new AppRouting.RoutePauseService(clock);

        var pausedRoute = Route("route_paused", "instance-paused");
        pauses.PauseRoute(pausedRoute, Operator, PauseReason);

        var backupScope = Scope.Create(
            TenantId.Create(TenantText),
            AppId.Create("app_backup_fixture"),
            StreamId.Create(StreamText));
        var backupIdentity = SenderIdentity.Create(backupScope, SenderVerificationStatus.Verified, "dkim-dns");
        var backup = DomainRouting.RouteVersion.Create(
            DomainRouting.RouteVersionId.Create("route_backup"),
            backupScope,
            backupIdentity,
            TransportKey,
            "instance-backup",
            SecretRef,
            OptionsRef,
            DomainRouting.RouteLimits.Create(50, 1024 * 1024),
            DomainRouting.RouteVerificationState.Verified,
            true);

        var result = AppRouting.RouteSelectionService.Select(new AppRouting.AttemptRouteSelectionRequest(
            new[] { pausedRoute, backup },
            TenantScope(),
            VerifiedIdentity(),
            Report("instance-paused"),
            health,
            pauses,
            AppRouting.AttemptRouteLifecycle.NewUnsent));

        Assert.False(result.IsAllowed);
        Assert.Contains(AppRouting.RouteSelectionDenial.Paused, result.Denials);
        Assert.Null(result.Route);
        Assert.DoesNotContain("route_backup", result.AuditReason, StringComparison.Ordinal);
        Assert.Contains("no alternate route was considered", result.AuditReason, StringComparison.Ordinal);

        // An unsupported submit capability on the migrated route is denied the same way, with no
        // fallback to another candidate.
        var unsupported = Route("route_v3", "instance-3");
        var unsupportedReport = new TransportCapabilities
        {
            TransportInstanceId = "instance-3",
            Capabilities = new[]
            {
                new TransportCapability
                {
                    Name = TransportCapabilities.KnownCapabilityNames.Submit,
                    State = TransportCapabilityState.Unsupported,
                    Reason = "adapter-not-configured",
                },
            },
        };

        var unsupportedResult = AppRouting.RouteSelectionService.Select(new AppRouting.AttemptRouteSelectionRequest(
            new[] { unsupported },
            TenantScope(),
            VerifiedIdentity(),
            unsupportedReport,
            health,
            pauses,
            AppRouting.AttemptRouteLifecycle.NewUnsent));

        Assert.False(unsupportedResult.IsAllowed);
        Assert.Contains(AppRouting.RouteSelectionDenial.CapabilityUnsupported, unsupportedResult.Denials);
        Assert.Null(unsupportedResult.Route);
        Assert.Contains("no alternate route was considered", unsupportedResult.AuditReason, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------------------------------------
    // C14 - provider header mutation: internal identity stays server-owned
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void C14_Provider_Header_Mutation_Does_Not_Change_The_Server_Owned_Identity()
    {
        var composer = new MimeComposer();
        var request = new MimeComposerRequest
        {
            From = "sender@example.invalid",
            EnvelopeFrom = "bounce@route.invalid",
            To = "recipient@example.invalid",
            Subject = "Header mutation fixture",
            PlainText = "plain body",
            HtmlText = "<p>html body</p>",
            Date = T0,
            MessageId = "server-owned-message-id@mailer.invalid",
        };

        ComposedMime composed = composer.Compose(request);
        using MimeMessage message = Load(composed);
        var messageIdHeaders = message.Headers
            .Where(header => header.Field.Equals("Message-ID", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        Assert.Single(messageIdHeaders);
        Assert.Contains("server-owned-message-id@mailer.invalid", messageIdHeaders[0].Value, StringComparison.Ordinal);

        string raw = Encoding.UTF8.GetString(composed.Bytes);
        Assert.DoesNotContain("Authentication-Results", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ARC-Seal", raw, StringComparison.OrdinalIgnoreCase);

        // A transport that rewrites headers or adds auth/signing evidence must not be able to
        // replace the server-owned Message-ID; the composer itself never fabricates verification.
        using var mutated = Load(composed);
        mutated.Headers.Add("X-Provider-Rewritten-Id", "provider-rewritten@mail.invalid");
        mutated.Headers.Add("Authentication-Results", "mail.invalid; spf=pass");
        using var buffer = new MemoryStream();
        mutated.WriteTo(buffer);
        string mutatedRaw = Encoding.UTF8.GetString(buffer.ToArray());
        Assert.Contains("server-owned-message-id@mailer.invalid", mutatedRaw, StringComparison.Ordinal);
        Assert.Contains("X-Provider-Rewritten-Id", mutatedRaw, StringComparison.Ordinal);

        // The ledger identity is the internal message/attempt/route triple, not the wire header.
        var ledger = new EventLedger();
        var delivered = Make("recipient@example.invalid", "atm_feedback", DeliveryEventType.AcceptedByTransport, T0, "srv_header");
        Assert.True(ledger.Append(delivered).Appended);

        var recipient = Assert.Single(StatusProjector.Project(ledger).Recipients);
        Assert.Equal(SendAttemptStatus.AcceptedByTransport, recipient.Status);
        Assert.Equal("atm_feedback", recipient.LastAttemptId);
        Assert.Equal(MessageId, Assert.Single(ledger.Snapshot()).MessageId);
        Assert.Equal("route_v1", Assert.Single(ledger.Snapshot()).RouteVersionId);
    }

    // ---------------------------------------------------------------------------------------------
    // C16 - late bounce/complaint: immutable facts, suppression applies to future sends
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void C16_Late_Bounce_And_Complaint_Remain_Immutable_And_Block_Future_Admission()
    {
        var ledger = new EventLedger();
        Assert.True(ledger.Append(Make("rcp_late", "atm_late1", DeliveryEventType.AcceptedByTransport, T0.AddMinutes(1), "srv_accept")).Appended);
        Assert.True(ledger.Append(Make("rcp_late", "atm_late1", DeliveryEventType.RemoteAccepted, T0.AddMinutes(2), "prov_accepted")).Appended);
        Assert.True(ledger.Append(Make("rcp_late", "atm_late1", DeliveryEventType.Bounce, T0.AddMinutes(3), "prov_bounce")).Appended);
        Assert.True(ledger.Append(Make("rcp_late", "atm_late1", DeliveryEventType.Complaint, T0.AddMinutes(4), "prov_complaint")).Appended);

        var recipient = Assert.Single(StatusProjector.Project(ledger).Recipients);
        Assert.Equal(SendAttemptStatus.AcceptedByTransport, recipient.Status);
        Assert.Equal("atm_late1", recipient.LastAttemptId);
        Assert.True(recipient.HasBounce);
        Assert.True(recipient.HasComplaint);
        Assert.Equal(
            new[] { "prov_accepted", "prov_bounce", "prov_complaint" },
            recipient.RemoteFacts.Select(fact => fact.SourceEventId).ToArray());
        Assert.All(recipient.RemoteFacts, fact =>
        {
            Assert.Equal(DeliveryProvenanceClass.TransportRemote, fact.ProvenanceClass);
            Assert.False(fact.Quarantined);
        });

        // The late complaint is a confirmed suppression for future admission; it does not rewrite
        // the earlier acceptance, which remains a fact.
        var scope = TenantScope();
        var complaintRecord = SuppressionRecord.Create(
            scope,
            "recipient@example.invalid",
            SuppressionReason.Complaint,
            "provider:region-1",
            "prov_complaint",
            T0.AddMinutes(4));
        var decision = SuppressionPolicy.Evaluate(scope, "recipient@example.invalid", new[] { complaintRecord });

        Assert.True(decision.IsBlocked);
        Assert.Contains("prov_complaint", decision.AuditReason, StringComparison.Ordinal);
        Assert.Single(decision.Matches);

        // The retained bounce fact alone does not create a suppression row: the policy consumes
        // confirmed ledger records, not arbitrary delivery facts, and only complaint/invalid-recipient
        // reasons block admission. With no such record the recipient stays admissible.
        var noSuppressionRecords = SuppressionPolicy.Evaluate(scope, "recipient@example.invalid", Array.Empty<SuppressionRecord>());
        Assert.True(noSuppressionRecords.IsAllowed);
        Assert.Empty(noSuppressionRecords.Matches);
    }

    // ---------------------------------------------------------------------------------------------
    // C17 - unsupported telemetry: reported unknown/unsupported, never synthesized success
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void C17_Unsupported_And_Unknown_Telemetry_Is_Reported_Not_Synthesized()
    {
        var route = Route("route_v1", "instance-1");

        var telemetryGaps = new TransportCapabilities
        {
            TransportInstanceId = "instance-1",
            Capabilities = new[]
            {
                new TransportCapability
                {
                    Name = TransportCapabilities.KnownCapabilityNames.Submit,
                    State = TransportCapabilityState.Supported,
                },
                new TransportCapability
                {
                    Name = TransportCapabilities.KnownCapabilityNames.AsyncBounce,
                    State = TransportCapabilityState.Unknown,
                    Reason = "adapter-does-not-query-bounce",
                },
                new TransportCapability
                {
                    Name = TransportCapabilities.KnownCapabilityNames.Complaint,
                    State = TransportCapabilityState.Unsupported,
                    Reason = "mailbox-complaint-data-not-available",
                },
                new TransportCapability
                {
                    Name = TransportCapabilities.KnownCapabilityNames.FeedbackWebhook,
                    State = TransportCapabilityState.Unsupported,
                    Reason = "no-webhook-endpoint",
                },
            },
        };

        // Submit is explicitly supported, so the route may be used; the telemetry gaps stay
        // Unknown/Unsupported and can never be read as success or zero complaints.
        Assert.True(AppRouting.CapabilityPolicy.IsSubmittable(telemetryGaps, route, out var denial));
        Assert.Equal(AppRouting.TransportResolutionDenial.None, denial);
        Assert.False(TransportCapabilityDecision.CanUse(telemetryGaps, TransportCapabilities.KnownCapabilityNames.AsyncBounce));
        Assert.False(TransportCapabilityDecision.CanUse(telemetryGaps, TransportCapabilities.KnownCapabilityNames.Complaint));
        Assert.False(TransportCapabilityDecision.CanUse(telemetryGaps, TransportCapabilities.KnownCapabilityNames.FeedbackWebhook));

        // A report that cannot determine submit is not submittable; undeclared telemetry is not
        // support, and an unsupported/unknown submit never falls back to an assumed success.
        var submitUnknown = new TransportCapabilities
        {
            TransportInstanceId = "instance-1",
            Capabilities = new[]
            {
                new TransportCapability
                {
                    Name = TransportCapabilities.KnownCapabilityNames.Submit,
                    State = TransportCapabilityState.Unknown,
                    Reason = "capability-not-reported",
                },
            },
        };
        Assert.False(AppRouting.CapabilityPolicy.IsSubmittable(submitUnknown, route, out var submitDenial));
        Assert.Equal(AppRouting.TransportResolutionDenial.CapabilityUnknown, submitDenial);
        Assert.False(TransportCapabilityDecision.CanSubmit(submitUnknown));

        var reportWithoutTelemetry = new TransportCapabilities
        {
            TransportInstanceId = "instance-1",
            Capabilities = new[]
            {
                new TransportCapability
                {
                    Name = TransportCapabilities.KnownCapabilityNames.Submit,
                    State = TransportCapabilityState.Supported,
                },
            },
        };
        Assert.Null(reportWithoutTelemetry.Find(TransportCapabilities.KnownCapabilityNames.Complaint));
        Assert.False(TransportCapabilityDecision.CanUse(reportWithoutTelemetry, TransportCapabilities.KnownCapabilityNames.Complaint));

        // A malformed report (a reason on a Supported capability) is rejected instead of guessed.
        var malformed = new TransportCapabilities
        {
            TransportInstanceId = "instance-1",
            Capabilities = new[]
            {
                new TransportCapability
                {
                    Name = TransportCapabilities.KnownCapabilityNames.Submit,
                    State = TransportCapabilityState.Supported,
                    Reason = "not-allowed",
                },
            },
        };
        Assert.Throws<ArgumentException>(() =>
        {
            _ = AppRouting.CapabilityPolicy.IsSubmittable(malformed, route, out _);
        });
    }

    // ---------------------------------------------------------------------------------------------
    // C20 - backup restore/reconcile: restored facts reconcile without re-selection or requeue
    // ---------------------------------------------------------------------

    [Fact]
    public void C20_Restored_Snapshot_Reconciles_In_Flight_Accepted_And_Unknown_Without_ReSelection()
    {
        // Simulated restored snapshot: durable rows loaded into a fresh ledger before any new
        // dispatch decision. Queued/Leased are in-flight facts; accepted/unknown are terminal.
        var snapshot = new[]
        {
            Make("rcp_in_flight", "atm_q1", DeliveryEventType.Queued, T0.AddMinutes(-10), "srv_restore_q1"),
            Make("rcp_in_flight", "atm_q2", DeliveryEventType.Leased, T0.AddMinutes(-9), "srv_restore_q2"),
            Make("rcp_accepted", "atm_a1", DeliveryEventType.AcceptedByTransport, T0.AddMinutes(-8), "srv_restore_accept"),
            Make("rcp_unknown", "atm_u1", DeliveryEventType.Unknown, T0.AddMinutes(-7), "srv_restore_unknown"),
            Make(
                "rcp_orphan",
                null,
                DeliveryEventType.Bounce,
                T0.AddMinutes(-6),
                "prov_restore_orphan",
                quarantined: true,
                quarantineReason: DeliveryQuarantineReasons.UnmatchedCorrelation),
        };

        var restored = new EventLedger(snapshot);
        var projection = StatusProjector.Project(restored);

        Assert.Equal(5, projection.EventCount);
        Assert.Equal(1, projection.QuarantinedCount);

        var inFlight = Assert.Single(projection.Recipients, recipient => recipient.RecipientId == "rcp_in_flight");
        Assert.Null(inFlight.Status);
        Assert.False(inFlight.HasSubmission);
        Assert.False(inFlight.HasQuarantine);
        Assert.Equal(T0.AddMinutes(-9), inFlight.UpdatedAt);

        var accepted = Assert.Single(projection.Recipients, recipient => recipient.RecipientId == "rcp_accepted");
        Assert.Equal(SendAttemptStatus.AcceptedByTransport, accepted.Status);
        Assert.Equal("atm_a1", accepted.LastAttemptId);

        var unknown = Assert.Single(projection.Recipients, recipient => recipient.RecipientId == "rcp_unknown");
        Assert.Equal(SendAttemptStatus.Unknown, unknown.Status);
        Assert.Equal("atm_u1", unknown.LastAttemptId);

        var orphan = Assert.Single(projection.Recipients, recipient => recipient.RecipientId == "rcp_orphan");
        Assert.Null(orphan.Status);
        Assert.False(orphan.HasSubmission);
        Assert.Empty(orphan.RemoteFacts);
        Assert.True(orphan.HasQuarantine);

        // Restore replay is idempotent: re-applying the same source identities adds no rows.
        var replay = new EventLedger(snapshot);
        foreach (var deliveryEvent in snapshot)
        {
            Assert.True(replay.Append(deliveryEvent with { EventId = "evt_restore_replay" }).Duplicate);
        }
        Assert.Equal(restored.Count, replay.Count);
        Assert.Equal(restored.AppliedCount, replay.AppliedCount);
        Assert.Equal(restored.QuarantinedCount, replay.QuarantinedCount);

        // Terminal restored attempts keep their old route; a genuinely new unsent attempt may use
        // the migrated route. This is the local no-requeue/no-failover trace; the real DB restore
        // and post-restore dispatch gate remain pending live seed/restore evidence.
        var clock = new ManualClock(T0);
        var health = new AppRouting.RouteHealthService(clock);
        var pauses = new AppRouting.RoutePauseService(clock);
        var oldRoute = Route("route_v1", "instance-1");
        var newRoute = Route("route_v2", "instance-2");
        var newCapabilities = Report("instance-2");

        var restoredAccepted = AppRouting.RouteSelectionService.Select(new AppRouting.AttemptRouteSelectionRequest(
            new[] { newRoute },
            TenantScope(),
            VerifiedIdentity(),
            newCapabilities,
            health,
            pauses,
            AppRouting.AttemptRouteLifecycle.AcceptedByTransport,
            oldRoute));
        Assert.True(restoredAccepted.IsAllowed);
        Assert.Equal(oldRoute.Id, restoredAccepted.Route!.Id);

        var restoredUnknown = AppRouting.RouteSelectionService.Select(new AppRouting.AttemptRouteSelectionRequest(
            new[] { newRoute },
            TenantScope(),
            VerifiedIdentity(),
            newCapabilities,
            health,
            pauses,
            AppRouting.AttemptRouteLifecycle.Unknown,
            oldRoute));
        Assert.True(restoredUnknown.IsAllowed);
        Assert.Equal(oldRoute.Id, restoredUnknown.Route!.Id);

        var newAfterRestore = AppRouting.RouteSelectionService.Select(new AppRouting.AttemptRouteSelectionRequest(
            new[] { newRoute },
            TenantScope(),
            VerifiedIdentity(),
            newCapabilities,
            health,
            pauses,
            AppRouting.AttemptRouteLifecycle.NewUnsent));
        Assert.True(newAfterRestore.IsAllowed);
        Assert.Equal(newRoute.Id, newAfterRestore.Route!.Id);
    }

    // ---------------------------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------------------------

    private static DeliveryEvent Make(
        string recipientId,
        string? attemptId,
        DeliveryEventType type,
        DateTimeOffset occurredAt,
        string sourceEventId,
        string sourceNamespace = "server:local-worker",
        DeliveryProvenanceClass? provenance = null,
        bool quarantined = false,
        string? quarantineReason = null)
    {
        var effectiveProvenance = provenance
            ?? (IsRemoteType(type)
                ? DeliveryProvenanceClass.TransportRemote
                : DeliveryProvenanceClass.ServerObserved);

        return new DeliveryEvent
        {
            EventId = "evt_" + sourceEventId,
            TenantId = TenantText,
            MessageId = MessageId,
            RecipientId = recipientId,
            AttemptId = attemptId,
            RouteVersionId = "route_v1",
            Type = type,
            OccurredAt = occurredAt,
            ObservedAt = occurredAt.AddSeconds(2),
            ProvenanceClass = effectiveProvenance,
            SourceNamespace = sourceNamespace,
            SourceEventId = sourceEventId,
            Quarantined = quarantined,
            QuarantineReason = quarantined ? quarantineReason : null,
            RawEventRef = quarantined ? "raw://fixture/" + sourceEventId : null,
        };
    }

    private static bool IsRemoteType(DeliveryEventType type) =>
        type is DeliveryEventType.RemoteAccepted
            or DeliveryEventType.Delay
            or DeliveryEventType.Bounce
            or DeliveryEventType.Complaint;

    private static string Describe(MessageProjection projection) =>
        $"{projection.MessageId}|{projection.EventCount}|{projection.QuarantinedCount}::" +
        string.Join(
            " || ",
            projection.Recipients.Select(recipient => string.Join(
                ";",
                $"status={recipient.Status?.ToString() ?? "none"}",
                $"last={recipient.LastAttemptId ?? "none"}",
                $"updated={recipient.UpdatedAt:O}",
                $"submission={recipient.HasSubmission}",
                $"remote={string.Join(",", recipient.RemoteFacts.Select(fact => fact.SourceEventId))}",
                $"accept={recipient.HasRemoteAcceptance}",
                $"complaint={recipient.HasComplaint}",
                $"bounce={recipient.HasBounce}",
                $"quarantined={recipient.QuarantinedCount}",
                $"reasons={string.Join(",", recipient.QuarantineReasons)}")));

    private static Scope TenantScope() => Scope.Create(
        TenantId.Create(TenantText),
        AppId.Create(AppText),
        StreamId.Create(StreamText));

    private static SenderIdentity VerifiedIdentity() =>
        SenderIdentity.Create(TenantScope(), SenderVerificationStatus.Verified, "dkim-dns");

    private static DomainRouting.RouteVersion Route(string id, string instanceId, bool enabled = true) =>
        DomainRouting.RouteVersion.Create(
            DomainRouting.RouteVersionId.Create(id),
            TenantScope(),
            VerifiedIdentity(),
            TransportKey,
            instanceId,
            SecretRef,
            OptionsRef,
            DomainRouting.RouteLimits.Create(50, 1024 * 1024),
            DomainRouting.RouteVerificationState.Verified,
            enabled);

    private static TransportCapabilities Report(string instanceId) => new()
    {
        TransportInstanceId = instanceId,
        Capabilities = new[]
        {
            new TransportCapability
            {
                Name = TransportCapabilities.KnownCapabilityNames.Submit,
                State = TransportCapabilityState.Supported,
            },
        },
    };

    private static MimeMessage Load(ComposedMime mime) =>
        MimeMessage.Load(new MemoryStream(mime.Bytes))
        ?? throw new InvalidOperationException("MIME parsing returned no message.");

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now;

        public ManualClock(DateTimeOffset start) => _now = start;

        public override DateTimeOffset GetUtcNow() => _now;
    }
}