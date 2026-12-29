using System;
using System.Collections.Generic;
using System.Text.Json;
using Mailer.Contracts;
using Mailer.Transport.Ses;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused tests for MLR-0266: bounded SNS Notification and SES event JSON reading, topic ARN and
/// configuration-set validation, SNS MessageId replay identity, single-recipient and tag ambiguity
/// checks, bounce/complaint classification preservation, PII-free diagnostics, and reuse of
/// <see cref="SesEventNormalizer"/>. Local fixtures only; no AWS SDK, SQS, SNS or network calls.
/// </summary>
public sealed class SesSnsNotificationReaderTests
{
    private const string ExpectedTopicArn = "arn:aws:sns:ap-south-1:123456789012:visionscan-ses-feedback";
    private const string ExpectedConfigSet = "visionscan-prod";
    private const string SourceNamespace = "provider:ses-sns:visionscan";
    private const string SnsMessageId = "sns-msg-0001";
    private const string ProviderMessageId = "ses-msg-0001";
    private const string SensitiveRecipient = "secret.person@example.test";
    private const string SensitiveSender = "noreply@example.test";

    private static readonly DateTimeOffset MailTimestamp =
        DateTimeOffset.Parse("2026-12-28T10:00:00Z", null, System.Globalization.DateTimeStyles.RoundtripKind);

    private static readonly DateTimeOffset EventTimestamp =
        MailTimestamp.AddSeconds(5);

    private static readonly DateTimeOffset ObservedAt =
        MailTimestamp.AddMinutes(1);

    private static SesSnsNotificationReader CreateReader(
        int maxEnvelopeBytes = SesSnsNotificationReaderOptions.DefaultMaxEnvelopeBytes,
        int maxEventBytes = SesSnsNotificationReaderOptions.DefaultMaxEventBytes) =>
        new(new SesSnsNotificationReaderOptions(
            ExpectedTopicArn,
            ExpectedConfigSet,
            SourceNamespace,
            maxEnvelopeBytes,
            maxEventBytes));

    private static string BuildSnsEnvelope(
        object sesEvent,
        string type = "Notification",
        string topicArn = ExpectedTopicArn,
        string messageId = SnsMessageId,
        string timestamp = "2026-12-28T10:00:06.000Z")
    {
        string innerJson = sesEvent is string s ? s : JsonSerializer.Serialize(sesEvent);
        return JsonSerializer.Serialize(new
        {
            Type = type,
            MessageId = messageId,
            TopicArn = topicArn,
            Timestamp = timestamp,
            Message = innerJson,
        });
    }

    private static Dictionary<string, object> DefaultTags(string? attemptId = "atm_001")
    {
        var tags = new Dictionary<string, object>
        {
            [SesSnsNotificationReader.ConfigurationSetTagKey] = new[] { ExpectedConfigSet },
            [SesEventNormalizer.TenantTagKey] = new[] { "tenant_visionscan" },
            [SesEventNormalizer.MessageTagKey] = new[] { "msg_001" },
            [SesEventNormalizer.RecipientTagKey] = new[] { "rcp_001" },
            [SesEventNormalizer.RouteVersionTagKey] = new[] { "route_v1" },
        };

        if (attemptId is not null)
        {
            tags[SesRequestMapper.AttemptTagKey] = new[] { attemptId };
        }

        return tags;
    }

    private static object DeliverySesEvent(
        Dictionary<string, object>? tags = null,
        string[]? destinations = null,
        string[]? deliveryRecipients = null) =>
        new
        {
            eventType = "Delivery",
            mail = new
            {
                timestamp = "2026-12-28T10:00:00.000Z",
                messageId = ProviderMessageId,
                source = SensitiveSender,
                destination = destinations ?? new[] { SensitiveRecipient },
                tags = tags ?? DefaultTags(),
            },
            delivery = new
            {
                timestamp = "2026-12-28T10:00:05.000Z",
                recipients = deliveryRecipients ?? new[] { SensitiveRecipient },
            },
        };

    [Fact]
    public void Read_Accepts_Valid_Delivery_And_Normalizes_With_Sns_MessageId_Replay_Identity()
    {
        SesSnsNotificationReader reader = CreateReader();
        string payload = BuildSnsEnvelope(DeliverySesEvent());

        SesSnsNotificationReadResult result = reader.Read(payload, ObservedAt);

        Assert.True(result.IsAccepted);
        Assert.Equal(SesSnsRejectionReason.None, result.RejectionReason);
        Assert.Null(result.Diagnostic);
        Assert.Equal(SnsMessageId, result.SnsMessageId);
        Assert.Equal(new DeliveryEventKey(SourceNamespace, SnsMessageId), result.ReplayIdentity);
        Assert.Equal(ProviderMessageId, result.ProviderMessageId);
        Assert.Equal("atm_001", result.AttemptId);
        Assert.Equal(EventTimestamp, result.EventTimestamp);
        Assert.Null(result.Bounce);
        Assert.Null(result.Complaint);

        Assert.NotNull(result.NormalizedEvent);
        Assert.Equal(DeliveryEventType.RemoteAccepted, result.NormalizedEvent!.Type);
        Assert.Equal(SourceNamespace, result.NormalizedEvent.SourceNamespace);
        Assert.Equal(SnsMessageId, result.NormalizedEvent.SourceEventId);
        Assert.Equal("atm_001", result.NormalizedEvent.AttemptId);
        Assert.False(result.NormalizedEvent.Quarantined);
    }

    [Theory]
    [InlineData("Permanent", "NoEmail", SesBounceCategory.Permanent)]
    [InlineData("Transient", "MailboxFull", SesBounceCategory.Transient)]
    [InlineData("Undetermined", "General", SesBounceCategory.Undetermined)]
    public void Read_Preserves_Bounce_Classification_Without_Leaking_Addresses(
        string bounceType,
        string bounceSubType,
        SesBounceCategory expectedCategory)
    {
        SesSnsNotificationReader reader = CreateReader();
        var sesEvent = new
        {
            eventType = "Bounce",
            mail = new
            {
                timestamp = "2026-12-28T10:00:00.000Z",
                messageId = ProviderMessageId,
                source = SensitiveSender,
                destination = new[] { SensitiveRecipient },
                tags = DefaultTags(),
            },
            bounce = new
            {
                timestamp = "2026-12-28T10:00:05.000Z",
                bounceType,
                bounceSubType,
                bouncedRecipients = new[]
                {
                    new { emailAddress = SensitiveRecipient, diagnosticCode = "550 5.1.1 user unknown" },
                },
            },
        };

        SesSnsNotificationReadResult result = reader.Read(BuildSnsEnvelope(sesEvent), ObservedAt);

        Assert.True(result.IsAccepted);
        Assert.NotNull(result.Bounce);
        Assert.Equal(expectedCategory, result.Bounce!.Category);
        Assert.Equal(bounceSubType, result.Bounce.SubType);
        Assert.Equal(DeliveryEventType.Bounce, result.NormalizedEvent!.Type);
    }

    [Fact]
    public void Read_Preserves_Complaint_Classification()
    {
        SesSnsNotificationReader reader = CreateReader();
        var sesEvent = new
        {
            eventType = "Complaint",
            mail = new
            {
                timestamp = "2026-12-28T10:00:00.000Z",
                messageId = ProviderMessageId,
                source = SensitiveSender,
                destination = new[] { SensitiveRecipient },
                tags = DefaultTags(),
            },
            complaint = new
            {
                timestamp = "2026-12-28T10:00:05.000Z",
                complaintFeedbackType = "abuse",
                complaintSubType = "OnAccountSuppressionList",
                complainedRecipients = new[]
                {
                    new { emailAddress = SensitiveRecipient },
                },
            },
        };

        SesSnsNotificationReadResult result = reader.Read(BuildSnsEnvelope(sesEvent), ObservedAt);

        Assert.True(result.IsAccepted);
        Assert.NotNull(result.Complaint);
        Assert.Equal("abuse", result.Complaint!.FeedbackType);
        Assert.Equal("OnAccountSuppressionList", result.Complaint.SubType);
        Assert.Equal(DeliveryEventType.Complaint, result.NormalizedEvent!.Type);
    }

    [Fact]
    public void Read_Suppresses_Send_Event_Via_SesEventNormalizer()
    {
        SesSnsNotificationReader reader = CreateReader();
        var sesEvent = new
        {
            eventType = "Send",
            mail = new
            {
                timestamp = "2026-12-28T10:00:00.000Z",
                messageId = ProviderMessageId,
                source = SensitiveSender,
                destination = new[] { SensitiveRecipient },
                tags = DefaultTags(),
            },
        };

        SesSnsNotificationReadResult result = reader.Read(BuildSnsEnvelope(sesEvent), ObservedAt);

        Assert.True(result.IsAccepted);
        Assert.NotNull(result.RawEvent);
        Assert.Null(result.NormalizedEvent);
        Assert.Equal(new DeliveryEventKey(SourceNamespace, SnsMessageId), result.ReplayIdentity);
    }

    [Fact]
    public void Read_Uses_SesEventNormalizer_Fallback_Correlator_When_Tags_Only_Have_AttemptId()
    {
        SesSnsNotificationReader reader = CreateReader();
        var tags = new Dictionary<string, object>
        {
            [SesSnsNotificationReader.ConfigurationSetTagKey] = new[] { ExpectedConfigSet },
            [SesRequestMapper.AttemptTagKey] = new[] { "atm_001" },
        };

        SesCorrelationContext fallback = new("tenant_visionscan", "msg_001", "rcp_001", "atm_001", "route_v1");

        SesSnsNotificationReadResult result = reader.Read(
            BuildSnsEnvelope(DeliverySesEvent(tags: tags)),
            ObservedAt,
            providerId => providerId == ProviderMessageId ? fallback : null);

        Assert.True(result.IsAccepted);
        Assert.NotNull(result.NormalizedEvent);
        Assert.False(result.NormalizedEvent!.Quarantined);
        Assert.Equal("tenant_visionscan", result.NormalizedEvent.TenantId);
        Assert.Equal("atm_001", result.NormalizedEvent.AttemptId);
    }

    [Fact]
    public void Read_Rejects_Wrong_Topic_Arn()
    {
        SesSnsNotificationReader reader = CreateReader();
        string payload = BuildSnsEnvelope(
            DeliverySesEvent(),
            topicArn: "arn:aws:sns:ap-south-1:123456789012:other-topic");

        SesSnsNotificationReadResult result = reader.Read(payload, ObservedAt);

        Assert.False(result.IsAccepted);
        Assert.Equal(SesSnsRejectionReason.WrongTopic, result.RejectionReason);
        Assert.Equal("wrong_topic_arn", result.Diagnostic);
        Assert.Null(result.NormalizedEvent);
    }

    [Fact]
    public void Read_Rejects_Wrong_Or_Missing_Configuration_Set()
    {
        SesSnsNotificationReader reader = CreateReader();

        Dictionary<string, object> wrongConfigTags = DefaultTags();
        wrongConfigTags[SesSnsNotificationReader.ConfigurationSetTagKey] = new[] { "other-config" };
        SesSnsNotificationReadResult wrongResult = reader.Read(
            BuildSnsEnvelope(DeliverySesEvent(tags: wrongConfigTags)),
            ObservedAt);

        Assert.False(wrongResult.IsAccepted);
        Assert.Equal(SesSnsRejectionReason.WrongConfiguration, wrongResult.RejectionReason);
        Assert.Equal("wrong_configuration_set", wrongResult.Diagnostic);

        Dictionary<string, object> missingConfigTags = DefaultTags();
        missingConfigTags.Remove(SesSnsNotificationReader.ConfigurationSetTagKey);
        SesSnsNotificationReadResult missingResult = reader.Read(
            BuildSnsEnvelope(DeliverySesEvent(tags: missingConfigTags)),
            ObservedAt);

        Assert.False(missingResult.IsAccepted);
        Assert.Equal(SesSnsRejectionReason.WrongConfiguration, missingResult.RejectionReason);
        Assert.Equal("missing_configuration_set", missingResult.Diagnostic);
    }

    [Fact]
    public void Read_Rejects_Ambiguous_Configuration_Set_Tag()
    {
        SesSnsNotificationReader reader = CreateReader();
        Dictionary<string, object> tags = DefaultTags();
        tags[SesSnsNotificationReader.ConfigurationSetTagKey] = new[] { ExpectedConfigSet, "second-config" };

        SesSnsNotificationReadResult result = reader.Read(
            BuildSnsEnvelope(DeliverySesEvent(tags: tags)),
            ObservedAt);

        Assert.False(result.IsAccepted);
        Assert.Equal(SesSnsRejectionReason.Ambiguous, result.RejectionReason);
        Assert.Equal("ambiguous_configuration_set", result.Diagnostic);
    }

    [Fact]
    public void Read_Rejects_Ambiguous_Correlation_Tags_And_Conflicting_Attempt_Tags()
    {
        SesSnsNotificationReader reader = CreateReader();

        Dictionary<string, object> multiTenantTags = DefaultTags();
        multiTenantTags[SesEventNormalizer.TenantTagKey] = new[] { "tenant_a", "tenant_b" };
        SesSnsNotificationReadResult multiResult = reader.Read(
            BuildSnsEnvelope(DeliverySesEvent(tags: multiTenantTags)),
            ObservedAt);

        Assert.False(multiResult.IsAccepted);
        Assert.Equal(SesSnsRejectionReason.Ambiguous, multiResult.RejectionReason);
        Assert.Equal("ambiguous_correlation_tag", multiResult.Diagnostic);

        Dictionary<string, object> conflictingAttemptTags = DefaultTags(attemptId: "atm_001");
        conflictingAttemptTags[SesEventNormalizer.AttemptTagKey] = new[] { "atm_002" };
        SesSnsNotificationReadResult conflictResult = reader.Read(
            BuildSnsEnvelope(DeliverySesEvent(tags: conflictingAttemptTags)),
            ObservedAt);

        Assert.False(conflictResult.IsAccepted);
        Assert.Equal(SesSnsRejectionReason.Ambiguous, conflictResult.RejectionReason);
        Assert.Equal("ambiguous_attempt_tag", conflictResult.Diagnostic);
    }

    [Fact]
    public void Read_Rejects_Multiple_Or_Mismatched_Recipients_Without_Exposing_Addresses()
    {
        SesSnsNotificationReader reader = CreateReader();

        SesSnsNotificationReadResult multiDest = reader.Read(
            BuildSnsEnvelope(DeliverySesEvent(destinations: new[] { SensitiveRecipient, "other@example.test" })),
            ObservedAt);

        Assert.False(multiDest.IsAccepted);
        Assert.Equal(SesSnsRejectionReason.Ambiguous, multiDest.RejectionReason);
        Assert.DoesNotContain(SensitiveRecipient, multiDest.Diagnostic ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("other@example.test", multiDest.Diagnostic ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        SesSnsNotificationReadResult mismatch = reader.Read(
            BuildSnsEnvelope(DeliverySesEvent(deliveryRecipients: new[] { "other@example.test" })),
            ObservedAt);

        Assert.False(mismatch.IsAccepted);
        Assert.Equal(SesSnsRejectionReason.Ambiguous, mismatch.RejectionReason);
        Assert.Equal("recipient_mismatch", mismatch.Diagnostic);
        Assert.DoesNotContain(SensitiveRecipient, mismatch.Diagnostic ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("other@example.test", mismatch.Diagnostic ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Read_Rejects_Oversize_Envelope_And_Oversize_Event()
    {
        SesSnsNotificationReader smallEnvelopeReader = CreateReader(maxEnvelopeBytes: 64, maxEventBytes: 1024);
        SesSnsNotificationReadResult envOversize = smallEnvelopeReader.Read(
            BuildSnsEnvelope(DeliverySesEvent()),
            ObservedAt);

        Assert.False(envOversize.IsAccepted);
        Assert.Equal(SesSnsRejectionReason.Oversize, envOversize.RejectionReason);
        Assert.Equal("envelope_oversize", envOversize.Diagnostic);

        SesSnsNotificationReader smallEventReader = CreateReader(maxEnvelopeBytes: 65536, maxEventBytes: 64);
        SesSnsNotificationReadResult evtOversize = smallEventReader.Read(
            BuildSnsEnvelope(DeliverySesEvent()),
            ObservedAt);

        Assert.False(evtOversize.IsAccepted);
        Assert.Equal(SesSnsRejectionReason.Oversize, evtOversize.RejectionReason);
        Assert.Equal("event_oversize", evtOversize.Diagnostic);
    }

    [Theory]
    [InlineData("SubscriptionConfirmation", "unsupported_sns_type")]
    [InlineData("UnsubscribeConfirmation", "unsupported_sns_type")]
    public void Read_Rejects_Unsupported_Sns_Type(string snsType, string expectedDiagnostic)
    {
        SesSnsNotificationReader reader = CreateReader();
        string payload = BuildSnsEnvelope(DeliverySesEvent(), type: snsType);

        SesSnsNotificationReadResult result = reader.Read(payload, ObservedAt);

        Assert.False(result.IsAccepted);
        Assert.Equal(SesSnsRejectionReason.Unsupported, result.RejectionReason);
        Assert.Equal(expectedDiagnostic, result.Diagnostic);
    }

    [Fact]
    public void Read_Rejects_Unsupported_Ses_Event_Type()
    {
        SesSnsNotificationReader reader = CreateReader();
        var openEvent = new
        {
            eventType = "Open",
            mail = new
            {
                timestamp = "2026-12-28T10:00:00.000Z",
                messageId = ProviderMessageId,
                destination = new[] { SensitiveRecipient },
                tags = DefaultTags(),
            },
        };

        SesSnsNotificationReadResult result = reader.Read(BuildSnsEnvelope(openEvent), ObservedAt);

        Assert.False(result.IsAccepted);
        Assert.Equal(SesSnsRejectionReason.Unsupported, result.RejectionReason);
        Assert.Equal("unsupported_ses_event_type", result.Diagnostic);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{not-json")]
    public void Read_Rejects_Malformed_Payloads(string? payload)
    {
        SesSnsNotificationReader reader = CreateReader();

        SesSnsNotificationReadResult result = reader.Read(payload, ObservedAt);

        Assert.False(result.IsAccepted);
        Assert.Equal(SesSnsRejectionReason.Malformed, result.RejectionReason);
    }

    [Fact]
    public void Read_Rejects_Future_Event_Timestamp_Relative_To_ObservedAt()
    {
        SesSnsNotificationReader reader = CreateReader();
        SesSnsNotificationReadResult result = reader.Read(
            BuildSnsEnvelope(DeliverySesEvent()),
            MailTimestamp.AddSeconds(-1));

        Assert.False(result.IsAccepted);
        Assert.Equal(SesSnsRejectionReason.Malformed, result.RejectionReason);
        Assert.Equal("event_timestamp_in_future", result.Diagnostic);
    }
}
