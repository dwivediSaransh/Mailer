using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Mailer.Application.Feedback;
using Mailer.Contracts;
using Mailer.Domain.Messages;
using Mailer.Domain.Tenancy;
using Mailer.Ports;
using Mailer.Tests.Fixtures.Incumbent;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for MLR-0185: normalizing synthetic SendGrid delivery events with source
/// instance and scoped receipt correlation, deduplication, quarantine on missing or mismatched
/// provenance, distinct normalized outcomes, and preservation of provider feedback availability
/// semantics. Local fixtures only; no real SendGrid account, network, or live email.
/// </summary>
public sealed class IncumbentEventTests
{
    private const string SourceInstanceId = "sendgrid-local-fixture";
    private const string SourceNamespace = "sendgrid:sendgrid-local-fixture";
    private const string MessageId = "msg_sg_fixture_001";
    private const string RecipientId = "rcpt_sg_fixture_001";
    private const string AttemptId = "att_sg_fixture_001";
    private const string RouteVersionId = "route_sg_v1";
    private const string ReceiptId = "sg_msg_synthetic_001";

    private static readonly DateTimeOffset OccurredAt = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset ObservedAt = OccurredAt.AddSeconds(5);

    private static Scope PrimaryScope() => Scope.Create(
        TenantId.Create("tenant_sg_fixture"),
        AppId.Create("app_sg_fixture"),
        StreamId.Create("transactional"));

    private static Scope OtherTenantScope() => Scope.Create(
        TenantId.Create("tenant_other_fixture"),
        AppId.Create("app_sg_fixture"),
        StreamId.Create("transactional"));

    private static SendGridEventSource TrustedSource(
        Scope? scope = null,
        string? sourceInstanceId = SourceInstanceId,
        string? sourceNamespace = SourceNamespace,
        bool sourceTrusted = true,
        string? untrustedReason = null) => new()
    {
        Scope = scope ?? PrimaryScope(),
        SourceInstanceId = sourceInstanceId!,
        SourceNamespace = sourceNamespace!,
        ObservedAt = ObservedAt,
        SourceTrusted = sourceTrusted,
        UntrustedReason = untrustedReason,
        RawEventRef = "raw://sendgrid/fixture/001"
    };

    private static SendGridCorrelatedReceipt CorrelatedReceipt(
        Scope? scope = null,
        string transportInstanceId = SourceInstanceId,
        string transportReceiptId = ReceiptId)
    {
        var scopedReceipt = new SendGridScopedReceipt(
            scope ?? PrimaryScope(),
            AttemptId,
            new SubmissionResult
            {
                Outcome = SubmissionOutcome.AcceptedByTransport,
                TransportInstanceId = transportInstanceId,
                TransportReceiptId = transportReceiptId,
                PhaseEvidence = "sendgrid_v3_202_accepted"
            });

        return SendGridCorrelatedReceipt.FromScopedReceipt(
            scopedReceipt,
            MessageId,
            RecipientId,
            RouteVersionId);
    }

    private static SendGridWebhookEvent WebhookEvent(
        string eventId,
        string eventType,
        string? messageId = $"{ReceiptId}.filter-001") =>
        new(
            eventId,
            eventType,
            OccurredAt.ToUnixTimeSeconds(),
            "recipient@example.invalid",
            messageId);

    [Theory]
    [InlineData("delivered", DeliveryEventType.RemoteAccepted)]
    [InlineData("deferred", DeliveryEventType.Delay)]
    [InlineData("bounce", DeliveryEventType.Bounce)]
    [InlineData("spamreport", DeliveryEventType.Complaint)]
    public void Normalize_Maps_Distinct_SendGrid_Outcomes_With_Scoped_Receipt_Correlation(
        string sendGridEventType,
        DeliveryEventType expectedType)
    {
        SendGridCorrelatedReceipt receipt = CorrelatedReceipt();
        SendGridWebhookEvent raw = WebhookEvent($"sg_evt_{sendGridEventType}", sendGridEventType);

        SendGridNormalizationResult result = SendGridEventNormalizer.Normalize(
            raw,
            TrustedSource(),
            [receipt]);

        Assert.Equal(TransportNormalizationStatus.Normalized, result.Status);
        Assert.False(result.IsSuppressed);
        Assert.NotNull(result.Event);
        Assert.False(result.Event.Quarantined);
        Assert.Null(result.Event.QuarantineReason);
        Assert.Equal(expectedType, result.Event.Type);
        Assert.Equal(DeliveryProvenanceClass.TransportRemote, result.Event.ProvenanceClass);
        Assert.Equal(PrimaryScope().Tenant.Value, result.Event.TenantId);
        Assert.Equal(MessageId, result.Event.MessageId);
        Assert.Equal(RecipientId, result.Event.RecipientId);
        Assert.Equal(AttemptId, result.Event.AttemptId);
        Assert.Equal(RouteVersionId, result.Event.RouteVersionId);
        Assert.Equal(SourceNamespace, result.Event.SourceNamespace);
        Assert.Equal($"sg_evt_{sendGridEventType}", result.Event.SourceEventId);
        Assert.False(DeliveryEventFacts.IsSubmissionOutcome(result.Event));
        Assert.Equal(
            expectedType == DeliveryEventType.RemoteAccepted,
            DeliveryEventFacts.IsRemoteAcceptance(result.Event));
    }

    [Fact]
    public void Normalize_Suppresses_Processed_Event_To_Preserve_Local_Submission_Outcome()
    {
        SendGridNormalizationResult result = SendGridEventNormalizer.Normalize(
            WebhookEvent("sg_evt_processed", "processed"),
            TrustedSource(),
            [CorrelatedReceipt()]);

        Assert.Equal(TransportNormalizationStatus.Normalized, result.Status);
        Assert.True(result.IsSuppressed);
        Assert.Null(result.Event);
    }

    [Fact]
    public void Normalize_Deduplicates_Replayed_Events_Per_Source_Namespace()
    {
        var deduplicator = new DeliveryEventDeduplicator();
        SendGridCorrelatedReceipt receipt = CorrelatedReceipt();
        SendGridWebhookEvent raw = WebhookEvent("sg_evt_dup_001", "delivered");

        SendGridNormalizationResult first = SendGridEventNormalizer.Normalize(
            raw,
            TrustedSource(),
            [receipt],
            deduplicator);

        SendGridNormalizationResult replay = SendGridEventNormalizer.Normalize(
            raw,
            TrustedSource(),
            [receipt],
            deduplicator);

        Assert.Equal(TransportNormalizationStatus.Normalized, first.Status);
        Assert.NotNull(first.Event);
        Assert.Equal(TransportNormalizationStatus.Duplicate, replay.Status);
        Assert.Null(replay.Event);
        Assert.Equal(DeliveryQuarantineReasons.DuplicateRejection, replay.Reason);
        Assert.Equal(1, deduplicator.Count);

        const string secondaryInstance = "sendgrid-local-secondary";
        const string secondaryNamespace = "sendgrid:sendgrid-local-secondary";
        SendGridCorrelatedReceipt secondaryReceipt = CorrelatedReceipt(transportInstanceId: secondaryInstance);

        SendGridNormalizationResult otherNamespace = SendGridEventNormalizer.Normalize(
            raw,
            TrustedSource(sourceInstanceId: secondaryInstance, sourceNamespace: secondaryNamespace),
            [secondaryReceipt],
            deduplicator);

        Assert.Equal(TransportNormalizationStatus.Normalized, otherNamespace.Status);
        Assert.Equal(2, deduplicator.Count);
    }

    [Theory]
    [InlineData(default(string), SourceNamespace, false)]
    [InlineData("", SourceNamespace, true)]
    [InlineData(SourceInstanceId, "", true)]
    public void Normalize_Quarantines_When_Source_Instance_Or_Namespace_Provenance_Is_Missing(
        string? sourceInstanceId,
        string sourceNamespace,
        bool usePrimaryScope)
    {
        SendGridEventSource source = new()
        {
            Scope = usePrimaryScope ? PrimaryScope() : default,
            SourceInstanceId = sourceInstanceId ?? string.Empty,
            SourceNamespace = sourceNamespace,
            ObservedAt = ObservedAt,
            SourceTrusted = true
        };

        SendGridNormalizationResult result = SendGridEventNormalizer.Normalize(
            WebhookEvent("sg_evt_missing_prov", "delivered"),
            source,
            [CorrelatedReceipt()]);

        Assert.Equal(TransportNormalizationStatus.Quarantined, result.Status);
        Assert.NotNull(result.Event);
        Assert.True(result.Event.Quarantined);
        Assert.Equal(DeliveryQuarantineReasons.UnknownSourceNamespace, result.Event.QuarantineReason);
        Assert.False(DeliveryEventFacts.IsTrustedFact(result.Event));
        Assert.False(DeliveryEventFacts.IsRemoteAcceptance(result.Event));
    }

    [Fact]
    public void Normalize_Quarantines_Untrusted_Source_And_Unknown_Event_Type()
    {
        SendGridNormalizationResult untrusted = SendGridEventNormalizer.Normalize(
            WebhookEvent("sg_evt_untrusted", "delivered"),
            TrustedSource(sourceTrusted: false, untrustedReason: DeliveryQuarantineReasons.UnknownSourceNamespace),
            [CorrelatedReceipt()]);

        Assert.Equal(TransportNormalizationStatus.Quarantined, untrusted.Status);
        Assert.True(untrusted.Event!.Quarantined);
        Assert.Equal(DeliveryQuarantineReasons.UnknownSourceNamespace, untrusted.Event.QuarantineReason);

        SendGridNormalizationResult unknownType = SendGridEventNormalizer.Normalize(
            WebhookEvent("sg_evt_open", "open"),
            TrustedSource(),
            [CorrelatedReceipt()]);

        Assert.Equal(TransportNormalizationStatus.Quarantined, unknownType.Status);
        Assert.True(unknownType.Event!.Quarantined);
        Assert.Equal(DeliveryQuarantineReasons.MalformedEvent, unknownType.Event.QuarantineReason);
    }

    [Fact]
    public void Normalize_Quarantines_When_Receipt_Correlation_Is_Missing_Or_Mismatched()
    {
        SendGridNormalizationResult missingMessageId = SendGridEventNormalizer.Normalize(
            WebhookEvent("sg_evt_no_msg_id", "delivered", messageId: null),
            TrustedSource(),
            [CorrelatedReceipt()]);

        Assert.Equal(TransportNormalizationStatus.Quarantined, missingMessageId.Status);
        Assert.Equal(DeliveryQuarantineReasons.UnmatchedCorrelation, missingMessageId.Event!.QuarantineReason);

        SendGridNormalizationResult unknownReceipt = SendGridEventNormalizer.Normalize(
            WebhookEvent("sg_evt_unknown_rcpt", "bounce", messageId: "sg_msg_other_999.filter-001"),
            TrustedSource(),
            [CorrelatedReceipt()]);

        Assert.Equal(TransportNormalizationStatus.Quarantined, unknownReceipt.Status);
        Assert.Equal(DeliveryQuarantineReasons.UnmatchedCorrelation, unknownReceipt.Event!.QuarantineReason);

        SendGridNormalizationResult mismatchedInstance = SendGridEventNormalizer.Normalize(
            WebhookEvent("sg_evt_wrong_instance", "delivered"),
            TrustedSource(),
            [CorrelatedReceipt(transportInstanceId: "sendgrid-other-instance")]);

        Assert.Equal(TransportNormalizationStatus.Quarantined, mismatchedInstance.Status);
        Assert.Equal(DeliveryQuarantineReasons.UnknownSourceNamespace, mismatchedInstance.Event!.QuarantineReason);

        SendGridNormalizationResult mismatchedScope = SendGridEventNormalizer.Normalize(
            WebhookEvent("sg_evt_wrong_scope", "delivered"),
            TrustedSource(),
            [CorrelatedReceipt(scope: OtherTenantScope())]);

        Assert.Equal(TransportNormalizationStatus.Quarantined, mismatchedScope.Status);
        Assert.Equal(DeliveryQuarantineReasons.UnmatchedCorrelation, mismatchedScope.Event!.QuarantineReason);
    }

    [Fact]
    public void Verified_SendGrid_Events_Preserve_Provider_Feedback_Availability_Semantics_In_Projection()
    {
        using ECDsa keyPair = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var verifier = new SendGridEventVerifier(
            SendGridEventVerifierOptions.FromPem(keyPair.ExportSubjectPublicKeyInfoPem()));

        string timestampHeader = OccurredAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        byte[] rawBody = Encoding.UTF8.GetBytes(
            $$"""
            [
              {
                "email": "recipient@example.invalid",
                "timestamp": {{OccurredAt.ToUnixTimeSeconds()}},
                "event": "delivered",
                "sg_event_id": "sg_evt_e2e_001",
                "sg_message_id": "{{ReceiptId}}.filter-001"
              },
              {
                "email": "recipient@example.invalid",
                "timestamp": {{OccurredAt.AddSeconds(1).ToUnixTimeSeconds()}},
                "event": "deferred",
                "sg_event_id": "sg_evt_e2e_002",
                "sg_message_id": "{{ReceiptId}}.filter-001"
              }
            ]
            """);

        byte[] tsBytes = Encoding.UTF8.GetBytes(timestampHeader);
        byte[] signedPayload = new byte[tsBytes.Length + rawBody.Length];
        tsBytes.CopyTo(signedPayload, 0);
        rawBody.CopyTo(signedPayload, tsBytes.Length);
        string signature = Convert.ToBase64String(
            keyPair.SignData(signedPayload, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));

        SendGridEventVerificationResult verified = verifier.Verify(
            signature,
            timestampHeader,
            rawBody,
            ObservedAt);

        Assert.True(verified.IsValid);
        Assert.Equal(2, verified.Events.Count);

        var ledger = new EventLedger();
        var deduplicator = new DeliveryEventDeduplicator();
        SendGridCorrelatedReceipt receipt = CorrelatedReceipt();

        var localAccepted = new DeliveryEvent
        {
            EventId = $"local:{AttemptId}",
            SchemaVersion = DeliveryEventSchemaVersion.Value,
            TenantId = PrimaryScope().Tenant.Value,
            MessageId = MessageId,
            RecipientId = RecipientId,
            AttemptId = AttemptId,
            RouteVersionId = RouteVersionId,
            Type = DeliveryEventType.AcceptedByTransport,
            OccurredAt = OccurredAt.AddSeconds(-2),
            ObservedAt = OccurredAt.AddSeconds(-1),
            ProvenanceClass = DeliveryProvenanceClass.ServerObserved,
            SourceNamespace = SourceInstanceId,
            SourceEventId = AttemptId,
            Quarantined = false
        };
        Assert.True(ledger.Append(localAccepted).Appended);

        SendGridEventSource source = TrustedSource();
        foreach (SendGridWebhookEvent item in verified.Events)
        {
            SendGridNormalizationResult normalized = SendGridEventNormalizer.Normalize(
                item,
                source,
                [receipt],
                deduplicator);

            Assert.Equal(TransportNormalizationStatus.Normalized, normalized.Status);
            Assert.True(ledger.Append(normalized.Event!).Appended);
        }

        // Quarantined unmatched event is retained as evidence in the ledger.
        SendGridNormalizationResult quarantinedUnmatched = SendGridEventNormalizer.Normalize(
            WebhookEvent("sg_evt_e2e_quarantined", "bounce", messageId: "sg_msg_unmatched"),
            source,
            [receipt],
            deduplicator);
        Assert.Equal(TransportNormalizationStatus.Quarantined, quarantinedUnmatched.Status);
        Assert.True(ledger.Append(quarantinedUnmatched.Event!).Appended);

        // Quarantined mismatched-instance event for the same message is retained without altering status or bounce state.
        SendGridNormalizationResult quarantinedMismatched = SendGridEventNormalizer.Normalize(
            WebhookEvent("sg_evt_e2e_quarantined_msg", "bounce"),
            source,
            [CorrelatedReceipt(transportInstanceId: "sendgrid-other-instance")],
            deduplicator);
        Assert.Equal(TransportNormalizationStatus.Quarantined, quarantinedMismatched.Status);
        Assert.True(ledger.Append(quarantinedMismatched.Event!).Appended);

        var messageEvents = new List<DeliveryEvent>();
        foreach (DeliveryEvent item in ledger.Snapshot())
        {
            if (string.Equals(item.MessageId, MessageId, StringComparison.Ordinal))
            {
                messageEvents.Add(item);
            }
        }

        MessageProjection projection = StatusProjector.Project(messageEvents);
        Assert.Equal(3, ledger.AppliedCount);
        Assert.Equal(2, ledger.QuarantinedCount);
        Assert.Equal(1, projection.QuarantinedCount);

        RecipientProjection recipientProjection = Assert.Single(
            projection.Recipients,
            r => r.RecipientId == RecipientId);
        Assert.Equal(SendAttemptStatus.AcceptedByTransport, recipientProjection.Status);
        Assert.True(recipientProjection.HasRemoteAcceptance);
        Assert.False(recipientProjection.HasBounce);
        Assert.True(recipientProjection.HasQuarantine);
        Assert.Equal(2, recipientProjection.RemoteFacts.Count);
    }
}
