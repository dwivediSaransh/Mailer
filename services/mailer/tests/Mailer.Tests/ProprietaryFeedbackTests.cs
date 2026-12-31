using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Feedback;
using Mailer.Contracts;
using Mailer.Domain.Messages;
using Mailer.Domain.Tenancy;
using Mailer.Ports;
using Mailer.Tests.Fixtures.ProprietaryMta;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// MLR-0242: Focused tests for <see cref="ProprietaryEventNormalizer"/> normalizing
/// scoped authenticated proprietary MTA facts at the existing trust boundary,
/// quarantining missing/mismatched correlation, enforcing idempotency, preserving
/// unavailable outcomes, and keeping all implementations in the test assembly.
/// </summary>
public sealed class ProprietaryFeedbackTests
{
    private const string FixtureSender = "bounce@mailer-sender.invalid";
    private const string TransportInstanceId = ProprietaryEmailTransport.DefaultTransportInstanceId;
    private const string SourceNamespace = "proprietary-mta:local-fixture";
    private const string MessageId = "message_local_fixture";
    private const string RecipientId = "recipient_local_fixture";
    private const string AttemptId = "attempt_local_fixture";
    private const string RouteVersionId = "route_local_v1";
    private const string ReceiptId = "pmta_tenant_local_fixture_app_local_fixture_transactional_spool_001";

    private static readonly DateTimeOffset OccurredAt =
        DateTimeOffset.Parse("2026-12-31T10:00:00Z", null, System.Globalization.DateTimeStyles.RoundtripKind);

    private static readonly DateTimeOffset ObservedAt = OccurredAt.AddMinutes(1);

    private static Scope CreateScope(
        string tenant = "tenant_local_fixture",
        string app = "app_local_fixture",
        string stream = "transactional") => Scope.Create(
        TenantId.Create(tenant),
        AppId.Create(app),
        StreamId.Create(stream));

    private static ProprietaryFeedbackSource TrustedSource(
        Scope? scope = null,
        string? sourceInstanceId = null,
        string? sourceNamespace = null,
        bool sourceTrusted = true,
        string? untrustedReason = null) => new()
    {
        Scope = scope ?? CreateScope(),
        SourceInstanceId = sourceInstanceId ?? TransportInstanceId,
        SourceNamespace = sourceNamespace ?? SourceNamespace,
        ObservedAt = ObservedAt,
        SourceTrusted = sourceTrusted,
        UntrustedReason = untrustedReason,
        RawEventRef = "fixture://proprietary-mta/events/1"
    };

    private static ProprietaryCorrelatedReceipt CorrelatedReceipt(
        Scope? scope = null,
        string? transportInstanceId = null,
        string? receiptId = null,
        string? messageId = null) => new()
    {
        Scope = scope ?? CreateScope(),
        TransportInstanceId = transportInstanceId ?? TransportInstanceId,
        TransportReceiptId = receiptId ?? ReceiptId,
        MessageId = messageId ?? MessageId,
        RecipientId = RecipientId,
        AttemptId = AttemptId,
        RouteVersionId = RouteVersionId
    };

    private static ProprietaryFeedbackEvent FeedbackEvent(
        string eventId,
        string eventType,
        string? transportReceiptId = ReceiptId,
        string? tenantId = null,
        string? messageId = null) => new()
    {
        EventId = eventId,
        EventType = eventType,
        OccurredAt = OccurredAt,
        TransportReceiptId = transportReceiptId,
        TenantId = tenantId,
        MessageId = messageId
    };

    [Theory]
    [InlineData("remote_accepted", DeliveryEventType.RemoteAccepted)]
    [InlineData("delivered", DeliveryEventType.RemoteAccepted)]
    [InlineData("delay", DeliveryEventType.Delay)]
    [InlineData("deferred", DeliveryEventType.Delay)]
    [InlineData("bounce", DeliveryEventType.Bounce)]
    [InlineData("complaint", DeliveryEventType.Complaint)]
    public void Normalize_Maps_Scoped_Authenticated_Facts_With_TransportRemote_Provenance(
        string rawType,
        DeliveryEventType expectedType)
    {
        ProprietaryNormalizationResult result = ProprietaryEventNormalizer.Normalize(
            FeedbackEvent($"pmta_evt_{rawType}", rawType),
            TrustedSource(),
            [CorrelatedReceipt()]);

        Assert.Equal(TransportNormalizationStatus.Normalized, result.Status);
        Assert.False(result.IsSuppressed);
        Assert.False(result.IsUnavailable);
        Assert.NotNull(result.Event);
        Assert.False(result.Event!.Quarantined);
        Assert.Null(result.Event.QuarantineReason);
        Assert.Equal(expectedType, result.Event.Type);
        Assert.Equal(DeliveryProvenanceClass.TransportRemote, result.Event.ProvenanceClass);
        Assert.Equal("tenant_local_fixture", result.Event.TenantId);
        Assert.Equal(MessageId, result.Event.MessageId);
        Assert.Equal(RecipientId, result.Event.RecipientId);
        Assert.Equal(AttemptId, result.Event.AttemptId);
        Assert.Equal(RouteVersionId, result.Event.RouteVersionId);
        Assert.Equal(SourceNamespace, result.Event.SourceNamespace);
        Assert.Equal($"pmta_evt_{rawType}", result.Event.SourceEventId);
        Assert.False(DeliveryEventFacts.IsSubmissionOutcome(result.Event));
        Assert.Equal(
            expectedType == DeliveryEventType.RemoteAccepted,
            DeliveryEventFacts.IsRemoteAcceptance(result.Event));
    }

    [Fact]
    public async Task Accepted_Transport_Receipt_Correlates_With_Normalized_Remote_Feedback_In_Ledger()
    {
        using var scratch = new FixtureScratchDirectory("mlr0242-correlate");
        using var spool = new DurableSpool(new DurableSpoolOptions(scratch.FullPath));
        Scope scope = CreateScope();

        var adapter = new ProprietaryEmailTransport(scope, spool, FixtureSender, TransportInstanceId);
        var submission = new TransportSubmission
        {
            TenantId = scope.Tenant.Value,
            MessageId = MessageId,
            AttemptId = AttemptId,
            RouteVersionId = RouteVersionId,
            SenderIdentityId = "sender_local_fixture",
            Recipient = new TransportRecipient
            {
                RecipientId = RecipientId,
                Address = "user@accepted.invalid"
            },
            ContentRef = "content_local_fixture",
            ContentHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
            RenderedMime = Encoding.UTF8.GetBytes("Subject: proprietary feedback\r\n\r\nbody"),
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
        };

        SubmissionResult submitResult = await adapter.SubmitAsync(submission, CancellationToken.None);
        Assert.Equal(SubmissionOutcome.AcceptedByTransport, submitResult.Outcome);
        Assert.True(adapter.TryGetDurableReceipt(submitResult.TransportReceiptId!, scope, out ProprietaryScopedReceipt? scopedReceipt));

        ProprietaryCorrelatedReceipt correlated = ProprietaryCorrelatedReceipt.FromScopedReceipt(scopedReceipt!, RecipientId);

        var ledger = new EventLedger();
        var deduplicator = new DeliveryEventDeduplicator();

        Assert.True(ledger.Append(new DeliveryEvent
        {
            EventId = $"local:{AttemptId}",
            SchemaVersion = DeliveryEventSchemaVersion.Value,
            TenantId = scope.Tenant.Value,
            MessageId = MessageId,
            RecipientId = RecipientId,
            AttemptId = AttemptId,
            RouteVersionId = RouteVersionId,
            Type = DeliveryEventType.AcceptedByTransport,
            OccurredAt = OccurredAt.AddSeconds(-2),
            ObservedAt = OccurredAt.AddSeconds(-1),
            ProvenanceClass = DeliveryProvenanceClass.ServerObserved,
            SourceNamespace = TransportInstanceId,
            SourceEventId = AttemptId,
            Quarantined = false
        }).Appended);

        ProprietaryNormalizationResult normalized = ProprietaryEventNormalizer.Normalize(
            FeedbackEvent("pmta_evt_e2e_001", "remote_accepted", transportReceiptId: correlated.TransportReceiptId),
            TrustedSource(scope),
            [correlated],
            deduplicator);

        Assert.Equal(TransportNormalizationStatus.Normalized, normalized.Status);
        Assert.True(ledger.Append(normalized.Event!).Appended);

        MessageProjection projection = StatusProjector.Project(ledger);
        RecipientProjection recipient = Assert.Single(projection.Recipients);
        Assert.Equal(SendAttemptStatus.AcceptedByTransport, recipient.Status);
        Assert.True(recipient.HasRemoteAcceptance);
        Assert.False(recipient.HasQuarantine);
    }

    [Fact]
    public void Missing_Or_Mismatched_Correlation_And_Untrusted_Provenance_Quarantine()
    {
        ProprietaryCorrelatedReceipt receipt = CorrelatedReceipt();
        ProprietaryFeedbackSource source = TrustedSource();

        ProprietaryNormalizationResult missingReceiptId = ProprietaryEventNormalizer.Normalize(
            FeedbackEvent("pmta_evt_missing_rcpt", "delivered", transportReceiptId: null),
            source,
            [receipt]);
        Assert.Equal(TransportNormalizationStatus.Quarantined, missingReceiptId.Status);
        Assert.Equal(DeliveryQuarantineReasons.UnmatchedCorrelation, missingReceiptId.Event!.QuarantineReason);

        ProprietaryNormalizationResult unknownReceiptId = ProprietaryEventNormalizer.Normalize(
            FeedbackEvent("pmta_evt_unknown_rcpt", "delivered", transportReceiptId: "pmta_unknown_receipt"),
            source,
            [receipt]);
        Assert.Equal(TransportNormalizationStatus.Quarantined, unknownReceiptId.Status);
        Assert.Equal(DeliveryQuarantineReasons.UnmatchedCorrelation, unknownReceiptId.Event!.QuarantineReason);

        ProprietaryNormalizationResult mismatchedScope = ProprietaryEventNormalizer.Normalize(
            FeedbackEvent("pmta_evt_wrong_scope", "delivered"),
            source,
            [CorrelatedReceipt(scope: CreateScope(tenant: "tenant_other_fixture"))]);
        Assert.Equal(TransportNormalizationStatus.Quarantined, mismatchedScope.Status);
        Assert.Equal(DeliveryQuarantineReasons.UnmatchedCorrelation, mismatchedScope.Event!.QuarantineReason);

        ProprietaryNormalizationResult mismatchedMessage = ProprietaryEventNormalizer.Normalize(
            FeedbackEvent("pmta_evt_wrong_msg", "bounce", messageId: "message_other_fixture"),
            source,
            [receipt]);
        Assert.Equal(TransportNormalizationStatus.Quarantined, mismatchedMessage.Status);
        Assert.Equal(DeliveryQuarantineReasons.UnmatchedCorrelation, mismatchedMessage.Event!.QuarantineReason);

        ProprietaryNormalizationResult mismatchedTenant = ProprietaryEventNormalizer.Normalize(
            FeedbackEvent("pmta_evt_wrong_tenant", "bounce", tenantId: "tenant_other_fixture"),
            source,
            [receipt]);
        Assert.Equal(TransportNormalizationStatus.Quarantined, mismatchedTenant.Status);
        Assert.Equal(DeliveryQuarantineReasons.UnmatchedCorrelation, mismatchedTenant.Event!.QuarantineReason);

        ProprietaryNormalizationResult mismatchedInstance = ProprietaryEventNormalizer.Normalize(
            FeedbackEvent("pmta_evt_wrong_inst", "bounce"),
            source,
            [CorrelatedReceipt(transportInstanceId: "proprietary_mta_other_instance")]);
        Assert.Equal(TransportNormalizationStatus.Quarantined, mismatchedInstance.Status);
        Assert.Equal(DeliveryQuarantineReasons.UnknownSourceNamespace, mismatchedInstance.Event!.QuarantineReason);

        ProprietaryNormalizationResult untrustedSource = ProprietaryEventNormalizer.Normalize(
            FeedbackEvent("pmta_evt_untrusted", "delivered"),
            TrustedSource(sourceTrusted: false, untrustedReason: "invalid_fixture_hmac"),
            [receipt]);
        Assert.Equal(TransportNormalizationStatus.Quarantined, untrustedSource.Status);
        Assert.Equal("invalid_fixture_hmac", untrustedSource.Event!.QuarantineReason);

        ProprietaryNormalizationResult unknownEventType = ProprietaryEventNormalizer.Normalize(
            FeedbackEvent("pmta_evt_malformed", "custom_unmapped"),
            source,
            [receipt]);
        Assert.Equal(TransportNormalizationStatus.Quarantined, unknownEventType.Status);
        Assert.Equal(DeliveryQuarantineReasons.MalformedEvent, unknownEventType.Event!.QuarantineReason);
    }

    [Fact]
    public void Duplicate_Events_Are_Idempotent_Per_Source_Namespace_In_Normalizer_And_Ledger()
    {
        var deduplicator = new DeliveryEventDeduplicator();
        var ledger = new EventLedger();
        ProprietaryCorrelatedReceipt receipt = CorrelatedReceipt();
        ProprietaryFeedbackEvent raw = FeedbackEvent("pmta_evt_dup_001", "delivered");

        ProprietaryNormalizationResult first = ProprietaryEventNormalizer.Normalize(
            raw,
            TrustedSource(),
            [receipt],
            deduplicator);

        Assert.Equal(TransportNormalizationStatus.Normalized, first.Status);
        Assert.True(ledger.Append(first.Event!).Appended);

        ProprietaryNormalizationResult replay = ProprietaryEventNormalizer.Normalize(
            raw,
            TrustedSource(),
            [receipt],
            deduplicator);

        Assert.Equal(TransportNormalizationStatus.Duplicate, replay.Status);
        Assert.Null(replay.Event);
        Assert.Equal(DeliveryQuarantineReasons.DuplicateRejection, replay.Reason);

        EventAppendResult ledgerReplay = ledger.Append(first.Event!);
        Assert.True(ledgerReplay.Duplicate);
        Assert.Equal(1, ledger.AppliedCount);
        Assert.Equal(1, ledger.Count);

        ProprietaryNormalizationResult otherNamespace = ProprietaryEventNormalizer.Normalize(
            raw,
            TrustedSource(sourceNamespace: "proprietary-mta:secondary-fixture"),
            [receipt],
            deduplicator);

        Assert.Equal(TransportNormalizationStatus.Normalized, otherNamespace.Status);
        Assert.True(ledger.Append(otherNamespace.Event!).Appended);
        Assert.Equal(2, ledger.AppliedCount);
    }

    [Fact]
    public void Unavailable_Outcomes_Remain_Unavailable_And_Are_Never_Promoted_To_Accepted()
    {
        ProprietaryCorrelatedReceipt receipt = CorrelatedReceipt();
        ProprietaryFeedbackSource source = TrustedSource();

        ProprietaryNormalizationResult unavailableFeedback = ProprietaryEventNormalizer.Normalize(
            FeedbackEvent("pmta_evt_unavail_001", "unavailable"),
            source,
            [receipt]);

        Assert.Equal(TransportNormalizationStatus.Rejected, unavailableFeedback.Status);
        Assert.True(unavailableFeedback.IsUnavailable);
        Assert.Null(unavailableFeedback.Event);
        Assert.Equal("outcome_unavailable", unavailableFeedback.Reason);

        // Local post-handoff Unknown submission outcome must remain Unknown even when remote facts arrive.
        var ledger = new EventLedger();
        Assert.True(ledger.Append(new DeliveryEvent
        {
            EventId = $"local:{AttemptId}:unknown",
            SchemaVersion = DeliveryEventSchemaVersion.Value,
            TenantId = "tenant_local_fixture",
            MessageId = MessageId,
            RecipientId = RecipientId,
            AttemptId = AttemptId,
            RouteVersionId = RouteVersionId,
            Type = DeliveryEventType.Unknown,
            OccurredAt = OccurredAt.AddSeconds(-2),
            ObservedAt = OccurredAt.AddSeconds(-1),
            ProvenanceClass = DeliveryProvenanceClass.ServerObserved,
            SourceNamespace = TransportInstanceId,
            SourceEventId = $"{AttemptId}:unknown",
            Quarantined = false
        }).Appended);

        ProprietaryNormalizationResult delayFeedback = ProprietaryEventNormalizer.Normalize(
            FeedbackEvent("pmta_evt_delay_001", "delay"),
            source,
            [receipt]);
        Assert.Equal(TransportNormalizationStatus.Normalized, delayFeedback.Status);
        Assert.True(ledger.Append(delayFeedback.Event!).Appended);

        MessageProjection projection = StatusProjector.Project(ledger);
        RecipientProjection recipient = Assert.Single(projection.Recipients);
        Assert.Equal(SendAttemptStatus.Unknown, recipient.Status);
        Assert.False(recipient.HasRemoteAcceptance);
        Assert.Single(recipient.RemoteFacts);

        // Missing local submission outcome also remains null (unavailable) when only remote feedback exists.
        var remoteOnlyLedger = new EventLedger();
        ProprietaryNormalizationResult remoteAccepted = ProprietaryEventNormalizer.Normalize(
            FeedbackEvent("pmta_evt_remote_only_001", "remote_accepted"),
            source,
            [receipt]);
        Assert.True(remoteOnlyLedger.Append(remoteAccepted.Event!).Appended);

        RecipientProjection remoteOnlyRecipient = Assert.Single(StatusProjector.Project(remoteOnlyLedger).Recipients);
        Assert.Null(remoteOnlyRecipient.Status);
        Assert.False(remoteOnlyRecipient.HasSubmission);
        Assert.True(remoteOnlyRecipient.HasRemoteAcceptance);
    }

    [Fact]
    public void Normalizer_Remains_Isolated_In_Test_Assembly_And_Out_Of_Deployable_Hosts()
    {
        Assembly testAssembly = typeof(ProprietaryFeedbackTests).Assembly;
        Assembly normalizerAssembly = typeof(ProprietaryEventNormalizer).Assembly;

        Assert.Equal(testAssembly, normalizerAssembly);
        Assert.NotEqual(typeof(ITransportEventNormalizer).Assembly, normalizerAssembly);

        Assembly[] deployableAssemblies =
        [
            typeof(Mailer.Api.Endpoints.MessageIntakeEndpoints).Assembly,
            typeof(Mailer.Worker.DispatchWorker).Assembly,
            typeof(Mailer.Feedback.Worker.FeedbackWorkerHost).Assembly
        ];

        foreach (Assembly hostAssembly in deployableAssemblies)
        {
            Assert.DoesNotContain(
                hostAssembly.GetReferencedAssemblies(),
                reference => string.Equals(reference.Name, testAssembly.GetName().Name, StringComparison.Ordinal));
            Assert.DoesNotContain(
                hostAssembly.GetTypes(),
                t => string.Equals(t.Name, nameof(ProprietaryEventNormalizer), StringComparison.Ordinal));
        }
    }
}
