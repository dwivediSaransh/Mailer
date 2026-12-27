using System;
using System.Collections.Generic;
using Mailer.Application.Feedback;
using Mailer.Contracts;
using Mailer.Transport.Ses;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused tests for SES event normalization: mapping, suppression, internal tag correlation,
/// provider message id fallback, quarantine and ledger dedupe. Local fixture evidence only; no
/// live SES, SNS or SQS call and no real recipient is used.
/// </summary>
public sealed class SesEventNormalizerTests
{
    private static readonly DateTimeOffset OccurredAt =
        DateTimeOffset.Parse("2026-12-20T10:00:00Z", null, System.Globalization.DateTimeStyles.RoundtripKind);

    private static readonly DateTimeOffset ObservedAt =
        OccurredAt.AddMinutes(2);

    private static SesRawFeedbackEvent Raw(
        string eventType = "Delivery",
        bool sourceTrusted = true,
        IReadOnlyDictionary<string, string>? tags = null,
        string? providerMessageId = null,
        string? untrustedReason = null) =>
        new(
            eventType,
            "provider:ses-feedback",
            "sns_0001",
            providerMessageId,
            tags ?? Tags(),
            OccurredAt,
            ObservedAt,
            sourceTrusted,
            untrustedReason);

    private static Dictionary<string, string> Tags(
        string tenantId = "tenant_acme",
        string messageId = "msg_001",
        string recipientId = "rcp_001",
        string routeVersionId = "route_v1",
        string? attemptId = null)
    {
        var tags = new Dictionary<string, string>
        {
            [SesEventNormalizer.TenantTagKey] = tenantId,
            [SesEventNormalizer.MessageTagKey] = messageId,
            [SesEventNormalizer.RecipientTagKey] = recipientId,
            [SesEventNormalizer.RouteVersionTagKey] = routeVersionId
        };

        if (attemptId is not null)
        {
            tags[SesEventNormalizer.AttemptTagKey] = attemptId;
        }

        return tags;
    }

    [Fact]
    public void Delivery_Maps_To_RemoteAccepted_With_TransportProvenance()
    {
        DeliveryEvent? normalized = SesEventNormalizer.Normalize(Raw());

        Assert.NotNull(normalized);
        Assert.Equal(DeliveryEventType.RemoteAccepted, normalized!.Type);
        Assert.Equal(DeliveryProvenanceClass.TransportRemote, normalized.ProvenanceClass);
        Assert.True(DeliveryEventFacts.IsRemoteAcceptance(normalized));
        Assert.False(DeliveryEventFacts.IsSubmissionOutcome(normalized));
        Assert.Equal("tenant_acme", normalized.TenantId);
        Assert.Equal("msg_001", normalized.MessageId);
        Assert.Equal("rcp_001", normalized.RecipientId);
        Assert.Equal("route_v1", normalized.RouteVersionId);
        Assert.Equal(OccurredAt, normalized.OccurredAt);
        Assert.Equal(ObservedAt, normalized.ObservedAt);
        Assert.Equal("provider:ses-feedback:sns_0001", normalized.EventId);
        Assert.Equal("1", normalized.SchemaVersion);
        Assert.False(normalized.Quarantined);
        Assert.Null(normalized.QuarantineReason);
        Assert.Null(normalized.AttemptId);
    }

    [Theory]
    [InlineData("DeliveryDelay", DeliveryEventType.Delay)]
    [InlineData("delay", DeliveryEventType.Delay)]
    [InlineData("Bounce", DeliveryEventType.Bounce)]
    [InlineData("Complaint", DeliveryEventType.Complaint)]
    [InlineData("Reject", DeliveryEventType.NotAcceptedPermanent)]
    [InlineData("  BOUNCE  ", DeliveryEventType.Bounce)]
    public void Other_SES_Types_Map_To_RemoteFacts(string eventType, DeliveryEventType expected)
    {
        DeliveryEvent? normalized = SesEventNormalizer.Normalize(Raw(eventType));

        Assert.NotNull(normalized);
        Assert.Equal(expected, normalized!.Type);
        Assert.False(normalized.Quarantined);
        Assert.Equal(DeliveryProvenanceClass.TransportRemote, normalized.ProvenanceClass);
    }

    [Fact]
    public void Send_IsSuppressed_And_Produces_NoFact()
    {
        Assert.Null(SesEventNormalizer.Normalize(Raw("Send")));

        // Suppression must not depend on correlation metadata.
        Assert.Null(SesEventNormalizer.Normalize(Raw("send", tags: null, providerMessageId: "msg_unknown")));
    }

    [Fact]
    public void Suppressed_IsSuppressed_And_Produces_NoFact()
    {
        Assert.Null(SesEventNormalizer.Normalize(Raw("Suppressed")));
    }

    [Fact]
    public void UntrustedSource_IsQuarantined_With_Its_Reason()
    {
        DeliveryEvent normalized = SesEventNormalizer.Normalize(
            Raw(sourceTrusted: false, untrustedReason: "unknown_source_namespace"))!;

        Assert.True(normalized.Quarantined);
        Assert.Equal(DeliveryQuarantineReasons.UnknownSourceNamespace, normalized.QuarantineReason);
        Assert.Equal(DeliveryEventType.Unknown, normalized.Type);
        Assert.Equal("provider:ses-feedback:sns_0001", normalized.EventId);
        Assert.Equal("provider:ses-feedback", normalized.SourceNamespace);
        Assert.Equal("sns_0001", normalized.SourceEventId);
        Assert.False(DeliveryEventFacts.IsTrustedFact(normalized));
    }

    [Fact]
    public void UntrustedSource_WithoutReason_UsesUnknownSourceNamespace()
    {
        DeliveryEvent normalized = SesEventNormalizer.Normalize(Raw(sourceTrusted: false))!;

        Assert.True(normalized.Quarantined);
        Assert.Equal(DeliveryQuarantineReasons.UnknownSourceNamespace, normalized.QuarantineReason);
    }

    [Fact]
    public void Missing_Internal_Tags_AreQuarantined_AsUnmatchedCorrelation()
    {
        DeliveryEvent normalized = SesEventNormalizer.Normalize(
            Raw(tags: new Dictionary<string, string> { [SesEventNormalizer.TenantTagKey] = "tenant_acme" }))!;

        Assert.True(normalized.Quarantined);
        Assert.Equal(DeliveryQuarantineReasons.UnmatchedCorrelation, normalized.QuarantineReason);
        Assert.Equal("tenant_acme", normalized.TenantId);
        Assert.Equal("unknown", normalized.MessageId);
        Assert.Equal("unknown", normalized.RecipientId);
        Assert.Equal("unknown", normalized.RouteVersionId);
    }

    [Fact]
    public void Blank_Tag_Value_IsQuarantined_AsUnmatchedCorrelation()
    {
        Dictionary<string, string> tags = Tags();
        tags[SesEventNormalizer.RecipientTagKey] = "   ";

        DeliveryEvent normalized = SesEventNormalizer.Normalize(Raw(tags: tags))!;

        Assert.True(normalized.Quarantined);
        Assert.Equal(DeliveryQuarantineReasons.UnmatchedCorrelation, normalized.QuarantineReason);
    }

    [Fact]
    public void ProviderMessageId_Fallback_Correlates_WhenTagsAreIncomplete()
    {
        var tags = new Dictionary<string, string>
        {
            [SesEventNormalizer.TenantTagKey] = "tenant_acme",
            [SesEventNormalizer.MessageTagKey] = "msg_001"
        };

        SesCorrelationContext? correlation = new("tenant_acme", "msg_001", "rcp_001", "atm_001", "route_v1");

        DeliveryEvent normalized = SesEventNormalizer.Normalize(
            Raw(tags: tags, providerMessageId: "provider-msg-001"),
            providerMessageId => providerMessageId == "provider-msg-001" ? correlation : null)!;

        Assert.False(normalized.Quarantined);
        Assert.Equal("rcp_001", normalized.RecipientId);
        Assert.Equal("atm_001", normalized.AttemptId);
        Assert.Equal("route_v1", normalized.RouteVersionId);
        Assert.Equal(DeliveryEventType.RemoteAccepted, normalized.Type);
    }

    [Fact]
    public void Unmatched_ProviderMessageId_IsQuarantined()
    {
        SesRawFeedbackEvent raw = new(
            "Bounce",
            "provider:ses-feedback",
            "sns_0002",
            "provider-msg-unknown",
            null,
            OccurredAt,
            ObservedAt,
            SourceTrusted: true);

        DeliveryEvent normalized = SesEventNormalizer.Normalize(raw, providerMessageId => null)!;

        Assert.True(normalized.Quarantined);
        Assert.Equal(DeliveryQuarantineReasons.UnmatchedCorrelation, normalized.QuarantineReason);
    }

    [Fact]
    public void Unknown_Event_Type_IsQuarantined_AsMalformed()
    {
        DeliveryEvent normalized = SesEventNormalizer.Normalize(Raw("OpenClick"))!;

        Assert.True(normalized.Quarantined);
        Assert.Equal(DeliveryQuarantineReasons.MalformedEvent, normalized.QuarantineReason);
        Assert.Equal(DeliveryEventType.Unknown, normalized.Type);
    }

    [Fact]
    public void Blank_Event_Type_IsQuarantined_AsMalformed()
    {
        DeliveryEvent normalized = SesEventNormalizer.Normalize(Raw("   "))!;

        Assert.True(normalized.Quarantined);
        Assert.Equal(DeliveryQuarantineReasons.MalformedEvent, normalized.QuarantineReason);
    }

    [Fact]
    public void Null_Raw_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => SesEventNormalizer.Normalize(null!));
    }

    [Fact]
    public void Blank_Source_Event_Id_Throws()
    {
        SesRawFeedbackEvent raw = new(
            "Delivery",
            "provider:ses-feedback",
            "",
            null,
            null,
            OccurredAt,
            ObservedAt,
            SourceTrusted: true);

        Assert.Throws<ArgumentException>(() => SesEventNormalizer.Normalize(raw));
    }

    [Fact]
    public void Observation_Before_EventTime_Throws()
    {
        SesRawFeedbackEvent raw = Raw(tags: null, providerMessageId: null) with
        {
            OccurredAt = ObservedAt.AddMinutes(1),
            ObservedAt = ObservedAt
        };

        Assert.Throws<ArgumentException>(() => SesEventNormalizer.Normalize(raw));
    }

    [Fact]
    public void AttemptId_Is_Preserved_When_Tag_Present_And_Null_When_Absent()
    {
        DeliveryEvent withAttempt = SesEventNormalizer.Normalize(Raw(tags: Tags(attemptId: "atm_001")))!;
        DeliveryEvent withoutAttempt = SesEventNormalizer.Normalize(Raw())!;

        Assert.Equal("atm_001", withAttempt.AttemptId);
        Assert.Null(withoutAttempt.AttemptId);
    }

    [Fact]
    public void Normalized_RemoteFact_Satisfies_Contract_Invariants()
    {
        DeliveryEvent normalized = SesEventNormalizer.Normalize(Raw("Bounce"))!;

        var exception = Record.Exception(() => DeliveryEventInvariants.Validate(normalized));
        Assert.Null(exception);
    }

    [Fact]
    public void Replay_Dedupes_By_SourceNamespace_And_SourceEventId_In_EventLedger()
    {
        EventLedger ledger = new();
        DeliveryEvent first = SesEventNormalizer.Normalize(Raw())!;

        EventAppendResult appended = ledger.Append(first);
        EventAppendResult replay = ledger.Append(first);

        Assert.Equal(EventAppendStatus.Appended, appended.Status);
        Assert.Equal(EventAppendStatus.Duplicate, replay.Status);
        Assert.Equal(1, ledger.AppliedCount);
        Assert.Single(ledger.Snapshot());
    }

    [Fact]
    public void Quarantined_Event_Is_Retained_AsEvidence_And_Deduped()
    {
        EventLedger ledger = new();
        DeliveryEvent first = SesEventNormalizer.Normalize(Raw("OpenClick", tags: Tags(attemptId: "atm_001")))!;
        DeliveryEvent replay = SesEventNormalizer.Normalize(Raw("OpenClick", tags: Tags(attemptId: "atm_001")))!;

        EventAppendResult appended = ledger.Append(first);
        Assert.True(appended.Status == EventAppendStatus.Appended, appended.Reason ?? "no reason");
        Assert.Equal(EventAppendStatus.Duplicate, ledger.Append(replay).Status);
        Assert.Equal(0, ledger.AppliedCount);
        Assert.Equal(1, ledger.QuarantinedCount);
        Assert.Equal("atm_001", first.AttemptId);
        Assert.Single(ledger.Snapshot());
    }
}