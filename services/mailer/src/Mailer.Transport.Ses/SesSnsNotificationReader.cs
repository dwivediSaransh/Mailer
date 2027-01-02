using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using Mailer.Contracts;

namespace Mailer.Transport.Ses;

/// <summary>
/// Safe, bounded rejection categories for SNS/SES feedback notification parsing.
/// Diagnostics never include raw email addresses, credentials or message bodies.
/// </summary>
public enum SesSnsRejectionReason
{
    None = 0,
    Malformed,
    Oversize,
    WrongTopic,
    WrongConfiguration,
    Unsupported,
    Ambiguous,
}

/// <summary>
/// Bounce permanence classification preserved from the SES bounce payload for downstream suppression.
/// </summary>
public enum SesBounceCategory
{
    None = 0,
    Permanent,
    Transient,
    Undetermined,
}

/// <summary>
/// Typed bounce classification extracted from an SES <c>Bounce</c> event.
/// </summary>
/// <param name="Category">Permanent, transient, or undetermined bounce category.</param>
/// <param name="SubType">Optional SES bounce subtype token (e.g. <c>NoEmail</c>, <c>MailboxFull</c>).</param>
public sealed record SesBounceClassification(
    SesBounceCategory Category,
    string? SubType);

/// <summary>
/// Typed complaint classification extracted from an SES <c>Complaint</c> event.
/// </summary>
/// <param name="FeedbackType">Optional SES complaint feedback type token (e.g. <c>abuse</c>).</param>
/// <param name="SubType">Optional SES complaint subtype token (e.g. <c>OnAccountSuppressionList</c>).</param>
public sealed record SesComplaintClassification(
    string? FeedbackType,
    string? SubType);

/// <summary>
/// Configuration binding for <see cref="SesSnsNotificationReader"/>.
/// The parser does not grant trust for an arbitrary input; the production transport must
/// independently bind the configured SQS queue and its exclusive SNS publisher policy.
/// </summary>
public sealed record SesSnsNotificationReaderOptions
{
    /// <summary>Default maximum SNS envelope size in UTF-8 bytes (SQS 256 KiB limit).</summary>
    public const int DefaultMaxEnvelopeBytes = 262_144;

    /// <summary>Default maximum inner SES event JSON size in UTF-8 bytes.</summary>
    public const int DefaultMaxEventBytes = 262_144;

    /// <summary>Default maximum JSON nesting depth.</summary>
    public const int DefaultMaxJsonDepth = 32;

    /// <summary>Upper bound for expected topic ARN length.</summary>
    public const int MaxTopicArnLength = 2048;

    /// <summary>Upper bound for source namespace length.</summary>
    public const int MaxSourceNamespaceLength = 256;

    public SesSnsNotificationReaderOptions(
        string expectedTopicArn,
        string expectedConfigurationSet,
        string sourceNamespace,
        int maxEnvelopeBytes = DefaultMaxEnvelopeBytes,
        int maxEventBytes = DefaultMaxEventBytes,
        int maxJsonDepth = DefaultMaxJsonDepth)
    {
        ExpectedTopicArn = ValidateToken(expectedTopicArn, nameof(expectedTopicArn), MaxTopicArnLength);
        if (!ExpectedTopicArn.StartsWith("arn:aws:sns:", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "ExpectedTopicArn must be an AWS SNS topic ARN.",
                nameof(expectedTopicArn));
        }

        ExpectedConfigurationSet = ValidateConfigurationSet(expectedConfigurationSet);
        SourceNamespace = ValidateToken(sourceNamespace, nameof(sourceNamespace), MaxSourceNamespaceLength);

        if (maxEnvelopeBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEnvelopeBytes), "MaxEnvelopeBytes must be positive.");
        }

        if (maxEventBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEventBytes), "MaxEventBytes must be positive.");
        }

        if (maxJsonDepth <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxJsonDepth), "MaxJsonDepth must be positive.");
        }

        MaxEnvelopeBytes = maxEnvelopeBytes;
        MaxEventBytes = maxEventBytes;
        MaxJsonDepth = maxJsonDepth;
    }

    /// <summary>Exact expected SNS topic ARN.</summary>
    public string ExpectedTopicArn { get; }

    /// <summary>Exact expected unique <c>ses:configuration-set</c> tag value.</summary>
    public string ExpectedConfigurationSet { get; }

    /// <summary>Configured ledger source namespace scoping the SNS MessageId replay identity.</summary>
    public string SourceNamespace { get; }

    /// <summary>Maximum SNS envelope size in UTF-8 bytes.</summary>
    public int MaxEnvelopeBytes { get; }

    /// <summary>Maximum inner SES event JSON size in UTF-8 bytes.</summary>
    public int MaxEventBytes { get; }

    /// <summary>Maximum allowed JSON depth.</summary>
    public int MaxJsonDepth { get; }

    private static string ValidateToken(string? value, string paramName, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"{paramName} is required.", paramName);
        }

        if (value.Length > maxLength)
        {
            throw new ArgumentException($"{paramName} must be at most {maxLength} characters.", paramName);
        }

        if (value.Any(char.IsWhiteSpace) || value.Any(char.IsControl))
        {
            throw new ArgumentException($"{paramName} must not contain whitespace or control characters.", paramName);
        }

        return value;
    }

    private static string ValidateConfigurationSet(string? expectedConfigurationSet)
    {
        string token = ValidateToken(expectedConfigurationSet, nameof(expectedConfigurationSet), SesScopedConfig.MaxConfigurationSetNameLength);
        if (token.Any(c => c is ',' or ';' or '<' or '>' or '"' or '\\'))
        {
            throw new ArgumentException(
                "expectedConfigurationSet must not contain list, display-name or quoting syntax.",
                nameof(expectedConfigurationSet));
        }

        return token;
    }
}

/// <summary>
/// Outcome of reading and normalizing one bounded SNS/SES feedback notification.
/// Never contains raw recipient or sender email addresses.
/// </summary>
public sealed record SesSnsNotificationReadResult
{
    private SesSnsNotificationReadResult()
    {
    }

    public bool IsAccepted { get; init; }

    public SesSnsRejectionReason RejectionReason { get; init; }

    public string? Diagnostic { get; init; }

    public string? SnsMessageId { get; init; }

    public DeliveryEventKey? ReplayIdentity { get; init; }

    public string? ProviderMessageId { get; init; }

    public string? AttemptId { get; init; }

    /// <summary>Validated single destination used only to match trusted recipient evidence. Do not log.</summary>
    public string? DestinationAddress { get; init; }

    public DateTimeOffset? EventTimestamp { get; init; }

    public SesBounceClassification? Bounce { get; init; }

    public SesComplaintClassification? Complaint { get; init; }

    public SesRawFeedbackEvent? RawEvent { get; init; }

    public DeliveryEvent? NormalizedEvent { get; init; }

    internal static SesSnsNotificationReadResult Rejected(
        SesSnsRejectionReason reason,
        string diagnostic,
        string? snsMessageId = null) =>
        new()
        {
            IsAccepted = false,
            RejectionReason = reason,
            Diagnostic = diagnostic,
            SnsMessageId = snsMessageId,
        };

    internal static SesSnsNotificationReadResult Accepted(
        string snsMessageId,
        DeliveryEventKey replayIdentity,
        string providerMessageId,
        string? attemptId,
        string destinationAddress,
        DateTimeOffset eventTimestamp,
        SesBounceClassification? bounce,
        SesComplaintClassification? complaint,
        SesRawFeedbackEvent rawEvent,
        DeliveryEvent? normalizedEvent) =>
        new()
        {
            IsAccepted = true,
            RejectionReason = SesSnsRejectionReason.None,
            Diagnostic = null,
            SnsMessageId = snsMessageId,
            ReplayIdentity = replayIdentity,
            ProviderMessageId = providerMessageId,
            AttemptId = attemptId,
            DestinationAddress = destinationAddress,
            EventTimestamp = eventTimestamp,
            Bounce = bounce,
            Complaint = complaint,
            RawEvent = rawEvent,
            NormalizedEvent = normalizedEvent,
        };
}

/// <summary>
/// Reads bounded AWS SNS Notification envelopes and inner SES event JSON from injected fixtures,
/// validates topic ARN, unique <c>ses:configuration-set</c> tag, timestamps, IDs, single-recipient
/// event shape and correlation tag uniqueness, preserves bounce/complaint classification, and
/// delegates normalization to <see cref="SesEventNormalizer"/>.
///
/// The parser does not grant trust for an arbitrary input; the production transport must
/// independently bind the configured SQS queue and its exclusive SNS publisher policy.
/// </summary>
public sealed class SesSnsNotificationReader
{
    public const string ConfigurationSetTagKey = "ses:configuration-set";
    private const int MaxIdLength = 256;
    private const int MaxTagValueLength = 256;

    private static readonly HashSet<string> SupportedEventTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Delivery",
        "DeliveryDelay",
        "Delay",
        "Bounce",
        "Complaint",
        "Reject",
        "Send",
        "Suppressed",
    };

    private static readonly string[] CorrelationTagKeys =
    [
        SesRequestMapper.AttemptTagKey,
        SesEventNormalizer.TenantTagKey,
        SesEventNormalizer.MessageTagKey,
        SesEventNormalizer.RecipientTagKey,
        SesEventNormalizer.AttemptTagKey,
        SesEventNormalizer.RouteVersionTagKey,
    ];

    private readonly SesSnsNotificationReaderOptions _options;
    private readonly JsonDocumentOptions _jsonOptions;

    public SesSnsNotificationReader(SesSnsNotificationReaderOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _jsonOptions = new JsonDocumentOptions
        {
            MaxDepth = _options.MaxJsonDepth,
            AllowTrailingCommas = false,
            CommentHandling = JsonCommentHandling.Disallow,
        };
    }

    /// <summary>
    /// Reads and validates one SNS notification payload and normalizes the inner SES event via
    /// <see cref="SesEventNormalizer.Normalize"/>.
    /// </summary>
    public SesSnsNotificationReadResult Read(
        string? payload,
        DateTimeOffset observedAt,
        Func<string, SesCorrelationContext?>? correlateByProviderMessageId = null)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return SesSnsNotificationReadResult.Rejected(SesSnsRejectionReason.Malformed, "empty_payload");
        }

        if (Encoding.UTF8.GetByteCount(payload) > _options.MaxEnvelopeBytes)
        {
            return SesSnsNotificationReadResult.Rejected(SesSnsRejectionReason.Oversize, "envelope_oversize");
        }

        JsonDocument envelopeDoc;
        try
        {
            envelopeDoc = JsonDocument.Parse(payload, _jsonOptions);
        }
        catch (JsonException)
        {
            return SesSnsNotificationReadResult.Rejected(SesSnsRejectionReason.Malformed, "malformed_envelope_json");
        }

        using (envelopeDoc)
        {
            if (envelopeDoc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return SesSnsNotificationReadResult.Rejected(SesSnsRejectionReason.Malformed, "envelope_not_object");
            }

            JsonElement root = envelopeDoc.RootElement;

            if (!TryGetRequiredString(root, "Type", MaxIdLength, out string? snsType))
            {
                return SesSnsNotificationReadResult.Rejected(SesSnsRejectionReason.Malformed, "missing_sns_type");
            }

            if (!string.Equals(snsType, "Notification", StringComparison.Ordinal))
            {
                return SesSnsNotificationReadResult.Rejected(SesSnsRejectionReason.Unsupported, "unsupported_sns_type");
            }

            if (!TryGetRequiredString(root, "TopicArn", SesSnsNotificationReaderOptions.MaxTopicArnLength, out string? topicArn) ||
                ContainsControlOrWhitespace(topicArn!))
            {
                return SesSnsNotificationReadResult.Rejected(SesSnsRejectionReason.Malformed, "invalid_topic_arn");
            }

            if (!string.Equals(topicArn, _options.ExpectedTopicArn, StringComparison.Ordinal))
            {
                return SesSnsNotificationReadResult.Rejected(SesSnsRejectionReason.WrongTopic, "wrong_topic_arn");
            }

            if (!TryGetRequiredString(root, "MessageId", MaxIdLength, out string? snsMessageId) ||
                ContainsControlOrWhitespace(snsMessageId!))
            {
                return SesSnsNotificationReadResult.Rejected(SesSnsRejectionReason.Malformed, "invalid_sns_message_id");
            }

            if (!TryGetRequiredTimestamp(root, "Timestamp", out _))
            {
                return SesSnsNotificationReadResult.Rejected(
                    SesSnsRejectionReason.Malformed,
                    "invalid_sns_timestamp",
                    snsMessageId);
            }

            if (!TryGetRawString(root, "Message", out string? messageJson) || string.IsNullOrWhiteSpace(messageJson))
            {
                return SesSnsNotificationReadResult.Rejected(
                    SesSnsRejectionReason.Malformed,
                    "missing_sns_message",
                    snsMessageId);
            }

            if (Encoding.UTF8.GetByteCount(messageJson) > _options.MaxEventBytes)
            {
                return SesSnsNotificationReadResult.Rejected(
                    SesSnsRejectionReason.Oversize,
                    "event_oversize",
                    snsMessageId);
            }

            return ReadInnerSesEvent(messageJson, snsMessageId!, observedAt, correlateByProviderMessageId);
        }
    }

    private SesSnsNotificationReadResult ReadInnerSesEvent(
        string messageJson,
        string snsMessageId,
        DateTimeOffset observedAt,
        Func<string, SesCorrelationContext?>? correlateByProviderMessageId)
    {
        JsonDocument eventDoc;
        try
        {
            eventDoc = JsonDocument.Parse(messageJson, _jsonOptions);
        }
        catch (JsonException)
        {
            return SesSnsNotificationReadResult.Rejected(
                SesSnsRejectionReason.Malformed,
                "malformed_event_json",
                snsMessageId);
        }

        using (eventDoc)
        {
            if (eventDoc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return SesSnsNotificationReadResult.Rejected(
                    SesSnsRejectionReason.Malformed,
                    "event_not_object",
                    snsMessageId);
            }

            JsonElement root = eventDoc.RootElement;

            if (!TryResolveEventType(root, snsMessageId, out string? eventType, out SesSnsNotificationReadResult? typeError))
            {
                return typeError!;
            }

            if (!root.TryGetProperty("mail", out JsonElement mailElement) || mailElement.ValueKind != JsonValueKind.Object)
            {
                return SesSnsNotificationReadResult.Rejected(
                    SesSnsRejectionReason.Malformed,
                    "missing_mail_object",
                    snsMessageId);
            }

            if (!TryGetRequiredString(mailElement, "messageId", MaxIdLength, out string? providerMessageId) ||
                ContainsControlOrWhitespace(providerMessageId!))
            {
                return SesSnsNotificationReadResult.Rejected(
                    SesSnsRejectionReason.Malformed,
                    "invalid_provider_message_id",
                    snsMessageId);
            }

            if (!TryGetRequiredTimestamp(mailElement, "timestamp", out DateTimeOffset mailTimestamp))
            {
                return SesSnsNotificationReadResult.Rejected(
                    SesSnsRejectionReason.Malformed,
                    "invalid_mail_timestamp",
                    snsMessageId);
            }

            if (!TryReadSingleDestination(mailElement, snsMessageId, out string? expectedRecipient, out SesSnsNotificationReadResult? destError))
            {
                return destError!;
            }

            if (!TryReadAndValidateTags(
                    mailElement,
                    snsMessageId,
                    out Dictionary<string, string>? correlationTags,
                    out string? attemptId,
                    out SesSnsNotificationReadResult? tagError))
            {
                return tagError!;
            }

            if (!TryValidateEventPayload(
                    root,
                    eventType!,
                    expectedRecipient!,
                    mailTimestamp,
                    snsMessageId,
                    out DateTimeOffset occurredAt,
                    out SesBounceClassification? bounce,
                    out SesComplaintClassification? complaint,
                    out SesSnsNotificationReadResult? payloadError))
            {
                return payloadError!;
            }

            if (observedAt < occurredAt)
            {
                return SesSnsNotificationReadResult.Rejected(
                    SesSnsRejectionReason.Malformed,
                    "event_timestamp_in_future",
                    snsMessageId);
            }

            SesRawFeedbackEvent rawEvent = new(
                eventType!,
                _options.SourceNamespace,
                snsMessageId,
                providerMessageId,
                correlationTags,
                occurredAt,
                observedAt,
                SourceTrusted: true);

            DeliveryEvent? normalized = SesEventNormalizer.Normalize(rawEvent, correlateByProviderMessageId);

            return SesSnsNotificationReadResult.Accepted(
                snsMessageId,
                new DeliveryEventKey(_options.SourceNamespace, snsMessageId),
                providerMessageId!,
                attemptId,
                expectedRecipient!,
                occurredAt,
                bounce,
                complaint,
                rawEvent,
                normalized);
        }
    }

    private static bool TryResolveEventType(
        JsonElement root,
        string snsMessageId,
        out string? eventType,
        out SesSnsNotificationReadResult? error)
    {
        eventType = null;
        error = null;

        bool hasEventType = root.TryGetProperty("eventType", out JsonElement eventTypeEl);
        bool hasNotificationType = root.TryGetProperty("notificationType", out JsonElement notificationTypeEl);

        if (!hasEventType && !hasNotificationType)
        {
            error = SesSnsNotificationReadResult.Rejected(
                SesSnsRejectionReason.Malformed,
                "missing_event_type",
                snsMessageId);
            return false;
        }

        string? primary = null;
        if (hasEventType)
        {
            if (eventTypeEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(eventTypeEl.GetString()))
            {
                error = SesSnsNotificationReadResult.Rejected(
                    SesSnsRejectionReason.Malformed,
                    "invalid_event_type",
                    snsMessageId);
                return false;
            }

            primary = eventTypeEl.GetString()!.Trim();
        }

        if (hasNotificationType)
        {
            if (notificationTypeEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(notificationTypeEl.GetString()))
            {
                error = SesSnsNotificationReadResult.Rejected(
                    SesSnsRejectionReason.Malformed,
                    "invalid_event_type",
                    snsMessageId);
                return false;
            }

            string secondary = notificationTypeEl.GetString()!.Trim();
            if (primary is not null && !string.Equals(primary, secondary, StringComparison.OrdinalIgnoreCase))
            {
                error = SesSnsNotificationReadResult.Rejected(
                    SesSnsRejectionReason.Ambiguous,
                    "ambiguous_event_type",
                    snsMessageId);
                return false;
            }

            primary ??= secondary;
        }

        if (!SupportedEventTypes.Contains(primary!))
        {
            error = SesSnsNotificationReadResult.Rejected(
                SesSnsRejectionReason.Unsupported,
                "unsupported_ses_event_type",
                snsMessageId);
            return false;
        }

        eventType = primary;
        return true;
    }

    private static bool TryReadSingleDestination(
        JsonElement mailElement,
        string snsMessageId,
        out string? recipient,
        out SesSnsNotificationReadResult? error)
    {
        recipient = null;
        error = null;

        if (!mailElement.TryGetProperty("destination", out JsonElement destElement) ||
            destElement.ValueKind != JsonValueKind.Array)
        {
            error = SesSnsNotificationReadResult.Rejected(
                SesSnsRejectionReason.Malformed,
                "missing_destination",
                snsMessageId);
            return false;
        }

        int count = destElement.GetArrayLength();
        if (count == 0)
        {
            error = SesSnsNotificationReadResult.Rejected(
                SesSnsRejectionReason.Malformed,
                "empty_destination",
                snsMessageId);
            return false;
        }

        if (count > 1)
        {
            error = SesSnsNotificationReadResult.Rejected(
                SesSnsRejectionReason.Ambiguous,
                "multiple_destinations",
                snsMessageId);
            return false;
        }

        JsonElement first = destElement[0];
        if (first.ValueKind != JsonValueKind.String)
        {
            error = SesSnsNotificationReadResult.Rejected(
                SesSnsRejectionReason.Malformed,
                "invalid_destination",
                snsMessageId);
            return false;
        }

        string? value = first.GetString();
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxIdLength || ContainsControlOrWhitespace(value))
        {
            error = SesSnsNotificationReadResult.Rejected(
                SesSnsRejectionReason.Malformed,
                "invalid_destination",
                snsMessageId);
            return false;
        }

        recipient = value;
        return true;
    }

    private bool TryReadAndValidateTags(
        JsonElement mailElement,
        string snsMessageId,
        out Dictionary<string, string>? correlationTags,
        out string? attemptId,
        out SesSnsNotificationReadResult? error)
    {
        correlationTags = null;
        attemptId = null;
        error = null;

        if (!mailElement.TryGetProperty("tags", out JsonElement tagsElement) ||
            tagsElement.ValueKind != JsonValueKind.Object)
        {
            error = SesSnsNotificationReadResult.Rejected(
                SesSnsRejectionReason.WrongConfiguration,
                "missing_tags",
                snsMessageId);
            return false;
        }

        if (!tagsElement.TryGetProperty(ConfigurationSetTagKey, out JsonElement configSetEl))
        {
            error = SesSnsNotificationReadResult.Rejected(
                SesSnsRejectionReason.WrongConfiguration,
                "missing_configuration_set",
                snsMessageId);
            return false;
        }

        if (configSetEl.ValueKind != JsonValueKind.Array)
        {
            error = SesSnsNotificationReadResult.Rejected(
                SesSnsRejectionReason.Malformed,
                "invalid_configuration_set_tag",
                snsMessageId);
            return false;
        }

        int configCount = configSetEl.GetArrayLength();
        if (configCount == 0)
        {
            error = SesSnsNotificationReadResult.Rejected(
                SesSnsRejectionReason.WrongConfiguration,
                "missing_configuration_set",
                snsMessageId);
            return false;
        }

        if (configCount > 1)
        {
            error = SesSnsNotificationReadResult.Rejected(
                SesSnsRejectionReason.Ambiguous,
                "ambiguous_configuration_set",
                snsMessageId);
            return false;
        }

        JsonElement configValEl = configSetEl[0];
        if (configValEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(configValEl.GetString()))
        {
            error = SesSnsNotificationReadResult.Rejected(
                SesSnsRejectionReason.Malformed,
                "invalid_configuration_set_tag",
                snsMessageId);
            return false;
        }

        string configSet = configValEl.GetString()!;
        if (!string.Equals(configSet, _options.ExpectedConfigurationSet, StringComparison.Ordinal))
        {
            error = SesSnsNotificationReadResult.Rejected(
                SesSnsRejectionReason.WrongConfiguration,
                "wrong_configuration_set",
                snsMessageId);
            return false;
        }

        var tags = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string key in CorrelationTagKeys)
        {
            if (!tagsElement.TryGetProperty(key, out JsonElement tagEl))
            {
                continue;
            }

            if (tagEl.ValueKind != JsonValueKind.Array)
            {
                error = SesSnsNotificationReadResult.Rejected(
                    SesSnsRejectionReason.Malformed,
                    "malformed_correlation_tag",
                    snsMessageId);
                return false;
            }

            int tagCount = tagEl.GetArrayLength();
            if (tagCount == 0)
            {
                error = SesSnsNotificationReadResult.Rejected(
                    SesSnsRejectionReason.Malformed,
                    "malformed_correlation_tag",
                    snsMessageId);
                return false;
            }

            if (tagCount > 1)
            {
                error = SesSnsNotificationReadResult.Rejected(
                    SesSnsRejectionReason.Ambiguous,
                    "ambiguous_correlation_tag",
                    snsMessageId);
                return false;
            }

            JsonElement valEl = tagEl[0];
            if (valEl.ValueKind != JsonValueKind.String)
            {
                error = SesSnsNotificationReadResult.Rejected(
                    SesSnsRejectionReason.Malformed,
                    "malformed_correlation_tag",
                    snsMessageId);
                return false;
            }

            string? tagValue = valEl.GetString();
            if (string.IsNullOrWhiteSpace(tagValue) ||
                tagValue.Length > MaxTagValueLength ||
                ContainsControlOrWhitespace(tagValue))
            {
                error = SesSnsNotificationReadResult.Rejected(
                    SesSnsRejectionReason.Malformed,
                    "malformed_correlation_tag",
                    snsMessageId);
                return false;
            }

            tags[key] = tagValue;
        }

        bool hasAttemptTag = tags.TryGetValue(SesRequestMapper.AttemptTagKey, out string? requestAttemptId);
        bool hasNormalizerAttemptTag = tags.TryGetValue(SesEventNormalizer.AttemptTagKey, out string? normalizerAttemptId);

        if (hasAttemptTag && hasNormalizerAttemptTag &&
            !string.Equals(requestAttemptId, normalizerAttemptId, StringComparison.Ordinal))
        {
            error = SesSnsNotificationReadResult.Rejected(
                SesSnsRejectionReason.Ambiguous,
                "ambiguous_attempt_tag",
                snsMessageId);
            return false;
        }

        attemptId = normalizerAttemptId ?? requestAttemptId;
        if (attemptId is not null && !hasNormalizerAttemptTag)
        {
            tags[SesEventNormalizer.AttemptTagKey] = attemptId;
        }

        correlationTags = tags;
        return true;
    }

    private static bool TryValidateEventPayload(
        JsonElement root,
        string eventType,
        string expectedRecipient,
        DateTimeOffset mailTimestamp,
        string snsMessageId,
        out DateTimeOffset occurredAt,
        out SesBounceClassification? bounce,
        out SesComplaintClassification? complaint,
        out SesSnsNotificationReadResult? error)
    {
        occurredAt = mailTimestamp;
        bounce = null;
        complaint = null;
        error = null;

        string normalizedType = eventType.ToLowerInvariant();
        switch (normalizedType)
        {
            case "delivery":
                return TryValidateDelivery(root, expectedRecipient, mailTimestamp, snsMessageId, out occurredAt, out error);

            case "bounce":
                return TryValidateBounce(root, expectedRecipient, mailTimestamp, snsMessageId, out occurredAt, out bounce, out error);

            case "complaint":
                return TryValidateComplaint(root, expectedRecipient, mailTimestamp, snsMessageId, out occurredAt, out complaint, out error);

            case "deliverydelay":
            case "delay":
                return TryValidateDelay(root, expectedRecipient, mailTimestamp, snsMessageId, out occurredAt, out error);

            case "send":
            case "suppressed":
            case "reject":
                return true;

            default:
                error = SesSnsNotificationReadResult.Rejected(
                    SesSnsRejectionReason.Unsupported,
                    "unsupported_ses_event_type",
                    snsMessageId);
                return false;
        }
    }

    private static bool TryValidateDelivery(
        JsonElement root,
        string expectedRecipient,
        DateTimeOffset mailTimestamp,
        string snsMessageId,
        out DateTimeOffset occurredAt,
        out SesSnsNotificationReadResult? error)
    {
        occurredAt = mailTimestamp;
        error = null;

        if (!root.TryGetProperty("delivery", out JsonElement deliveryEl) || deliveryEl.ValueKind != JsonValueKind.Object)
        {
            error = SesSnsNotificationReadResult.Rejected(
                SesSnsRejectionReason.Malformed,
                "missing_delivery_object",
                snsMessageId);
            return false;
        }

        if (!TryGetOptionalTimestamp(deliveryEl, "timestamp", mailTimestamp, snsMessageId, out occurredAt, out error))
        {
            return false;
        }

        if (!deliveryEl.TryGetProperty("recipients", out JsonElement recipientsEl) ||
            recipientsEl.ValueKind != JsonValueKind.Array)
        {
            error = SesSnsNotificationReadResult.Rejected(
                SesSnsRejectionReason.Malformed,
                "missing_delivery_recipients",
                snsMessageId);
            return false;
        }

        return TryValidateSingleRecipientArray(
            recipientsEl,
            expectedRecipient,
            snsMessageId,
            static el => el.ValueKind == JsonValueKind.String ? el.GetString() : null,
            out error);
    }

    private static bool TryValidateBounce(
        JsonElement root,
        string expectedRecipient,
        DateTimeOffset mailTimestamp,
        string snsMessageId,
        out DateTimeOffset occurredAt,
        out SesBounceClassification? bounce,
        out SesSnsNotificationReadResult? error)
    {
        occurredAt = mailTimestamp;
        bounce = null;
        error = null;

        if (!root.TryGetProperty("bounce", out JsonElement bounceEl) || bounceEl.ValueKind != JsonValueKind.Object)
        {
            error = SesSnsNotificationReadResult.Rejected(
                SesSnsRejectionReason.Malformed,
                "missing_bounce_object",
                snsMessageId);
            return false;
        }

        if (!TryGetOptionalTimestamp(bounceEl, "timestamp", mailTimestamp, snsMessageId, out occurredAt, out error))
        {
            return false;
        }

        if (!TryGetRequiredString(bounceEl, "bounceType", MaxIdLength, out string? bounceType))
        {
            error = SesSnsNotificationReadResult.Rejected(
                SesSnsRejectionReason.Malformed,
                "missing_bounce_type",
                snsMessageId);
            return false;
        }

        SesBounceCategory category = bounceType!.Trim().ToLowerInvariant() switch
        {
            "permanent" => SesBounceCategory.Permanent,
            "transient" => SesBounceCategory.Transient,
            "undetermined" => SesBounceCategory.Undetermined,
            _ => SesBounceCategory.None,
        };

        if (category == SesBounceCategory.None)
        {
            error = SesSnsNotificationReadResult.Rejected(
                SesSnsRejectionReason.Unsupported,
                "unsupported_bounce_type",
                snsMessageId);
            return false;
        }

        if (!TryGetOptionalToken(bounceEl, "bounceSubType", snsMessageId, out string? subType, out error))
        {
            return false;
        }

        if (!bounceEl.TryGetProperty("bouncedRecipients", out JsonElement recipientsEl) ||
            recipientsEl.ValueKind != JsonValueKind.Array)
        {
            error = SesSnsNotificationReadResult.Rejected(
                SesSnsRejectionReason.Malformed,
                "missing_bounced_recipients",
                snsMessageId);
            return false;
        }

        if (!TryValidateSingleRecipientArray(
                recipientsEl,
                expectedRecipient,
                snsMessageId,
                ExtractEmailAddressFromObject,
                out error))
        {
            return false;
        }

        bounce = new SesBounceClassification(category, subType);
        return true;
    }

    private static bool TryValidateComplaint(
        JsonElement root,
        string expectedRecipient,
        DateTimeOffset mailTimestamp,
        string snsMessageId,
        out DateTimeOffset occurredAt,
        out SesComplaintClassification? complaint,
        out SesSnsNotificationReadResult? error)
    {
        occurredAt = mailTimestamp;
        complaint = null;
        error = null;

        if (!root.TryGetProperty("complaint", out JsonElement complaintEl) || complaintEl.ValueKind != JsonValueKind.Object)
        {
            error = SesSnsNotificationReadResult.Rejected(
                SesSnsRejectionReason.Malformed,
                "missing_complaint_object",
                snsMessageId);
            return false;
        }

        if (!TryGetOptionalTimestamp(complaintEl, "timestamp", mailTimestamp, snsMessageId, out occurredAt, out error))
        {
            return false;
        }

        if (!TryGetOptionalToken(complaintEl, "complaintFeedbackType", snsMessageId, out string? feedbackType, out error) ||
            !TryGetOptionalToken(complaintEl, "complaintSubType", snsMessageId, out string? subType, out error))
        {
            return false;
        }

        if (!complaintEl.TryGetProperty("complainedRecipients", out JsonElement recipientsEl) ||
            recipientsEl.ValueKind != JsonValueKind.Array)
        {
            error = SesSnsNotificationReadResult.Rejected(
                SesSnsRejectionReason.Malformed,
                "missing_complained_recipients",
                snsMessageId);
            return false;
        }

        if (!TryValidateSingleRecipientArray(
                recipientsEl,
                expectedRecipient,
                snsMessageId,
                ExtractEmailAddressFromObject,
                out error))
        {
            return false;
        }

        complaint = new SesComplaintClassification(feedbackType, subType);
        return true;
    }

    private static bool TryValidateDelay(
        JsonElement root,
        string expectedRecipient,
        DateTimeOffset mailTimestamp,
        string snsMessageId,
        out DateTimeOffset occurredAt,
        out SesSnsNotificationReadResult? error)
    {
        occurredAt = mailTimestamp;
        error = null;

        if (!root.TryGetProperty("deliveryDelay", out JsonElement delayEl) || delayEl.ValueKind != JsonValueKind.Object)
        {
            error = SesSnsNotificationReadResult.Rejected(
                SesSnsRejectionReason.Malformed,
                "missing_delay_object",
                snsMessageId);
            return false;
        }

        if (!TryGetOptionalTimestamp(delayEl, "timestamp", mailTimestamp, snsMessageId, out occurredAt, out error))
        {
            return false;
        }

        if (!delayEl.TryGetProperty("delayedRecipients", out JsonElement recipientsEl) ||
            recipientsEl.ValueKind != JsonValueKind.Array)
        {
            error = SesSnsNotificationReadResult.Rejected(
                SesSnsRejectionReason.Malformed,
                "missing_delayed_recipients",
                snsMessageId);
            return false;
        }

        return TryValidateSingleRecipientArray(
            recipientsEl,
            expectedRecipient,
            snsMessageId,
            ExtractEmailAddressFromObject,
            out error);
    }

    private static bool TryValidateSingleRecipientArray(
        JsonElement recipientsEl,
        string expectedRecipient,
        string snsMessageId,
        Func<JsonElement, string?> extractAddress,
        out SesSnsNotificationReadResult? error)
    {
        error = null;

        int count = recipientsEl.GetArrayLength();
        if (count == 0)
        {
            error = SesSnsNotificationReadResult.Rejected(
                SesSnsRejectionReason.Malformed,
                "empty_event_recipients",
                snsMessageId);
            return false;
        }

        if (count > 1)
        {
            error = SesSnsNotificationReadResult.Rejected(
                SesSnsRejectionReason.Ambiguous,
                "ambiguous_recipient",
                snsMessageId);
            return false;
        }

        string? actual = extractAddress(recipientsEl[0]);
        if (string.IsNullOrWhiteSpace(actual) || actual.Length > MaxIdLength || ContainsControlOrWhitespace(actual))
        {
            error = SesSnsNotificationReadResult.Rejected(
                SesSnsRejectionReason.Malformed,
                "invalid_event_recipient",
                snsMessageId);
            return false;
        }

        if (!string.Equals(actual, expectedRecipient, StringComparison.OrdinalIgnoreCase))
        {
            error = SesSnsNotificationReadResult.Rejected(
                SesSnsRejectionReason.Ambiguous,
                "recipient_mismatch",
                snsMessageId);
            return false;
        }

        return true;
    }

    private static string? ExtractEmailAddressFromObject(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty("emailAddress", out JsonElement emailEl) ||
            emailEl.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return emailEl.GetString();
    }

    private static bool TryGetOptionalTimestamp(
        JsonElement obj,
        string propertyName,
        DateTimeOffset fallback,
        string snsMessageId,
        out DateTimeOffset timestamp,
        out SesSnsNotificationReadResult? error)
    {
        timestamp = fallback;
        error = null;

        if (!obj.TryGetProperty(propertyName, out JsonElement el))
        {
            return true;
        }

        if (el.ValueKind != JsonValueKind.String ||
            !TryParseIsoTimestamp(el.GetString(), out timestamp))
        {
            error = SesSnsNotificationReadResult.Rejected(
                SesSnsRejectionReason.Malformed,
                "invalid_event_timestamp",
                snsMessageId);
            return false;
        }

        return true;
    }

    private static bool TryGetOptionalToken(
        JsonElement obj,
        string propertyName,
        string snsMessageId,
        out string? token,
        out SesSnsNotificationReadResult? error)
    {
        token = null;
        error = null;

        if (!obj.TryGetProperty(propertyName, out JsonElement el))
        {
            return true;
        }

        if (el.ValueKind != JsonValueKind.String)
        {
            error = SesSnsNotificationReadResult.Rejected(
                SesSnsRejectionReason.Malformed,
                "invalid_event_token",
                snsMessageId);
            return false;
        }

        string? value = el.GetString();
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxIdLength || ContainsControlOrWhitespace(value))
        {
            error = SesSnsNotificationReadResult.Rejected(
                SesSnsRejectionReason.Malformed,
                "invalid_event_token",
                snsMessageId);
            return false;
        }

        token = value;
        return true;
    }

    private static bool TryGetRequiredString(
        JsonElement obj,
        string propertyName,
        int maxLength,
        out string? value)
    {
        value = null;
        if (!TryGetRawString(obj, propertyName, out string? raw) ||
            string.IsNullOrWhiteSpace(raw) ||
            raw.Length > maxLength)
        {
            return false;
        }

        value = raw;
        return true;
    }

    private static bool TryGetRawString(JsonElement obj, string propertyName, out string? value)
    {
        value = null;
        if (!obj.TryGetProperty(propertyName, out JsonElement el) || el.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = el.GetString();
        return true;
    }

    private static bool TryGetRequiredTimestamp(
        JsonElement obj,
        string propertyName,
        out DateTimeOffset timestamp)
    {
        timestamp = default;
        if (!TryGetRawString(obj, propertyName, out string? raw))
        {
            return false;
        }

        return TryParseIsoTimestamp(raw, out timestamp);
    }

    private static bool TryParseIsoTimestamp(string? raw, out DateTimeOffset timestamp)
    {
        timestamp = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        return DateTimeOffset.TryParse(
            raw,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out timestamp);
    }

    private static bool ContainsControlOrWhitespace(string value) =>
        value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c));
}
