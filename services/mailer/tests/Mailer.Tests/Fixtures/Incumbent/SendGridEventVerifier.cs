using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mailer.Application.Webhooks;

namespace Mailer.Tests.Fixtures.Incumbent;

/// <summary>
/// Configuration for <see cref="SendGridEventVerifier"/> using synthetic or test-only ECDSA P-256 public keys.
/// </summary>
public sealed class SendGridEventVerifierOptions
{
    public static readonly TimeSpan DefaultMaxReplayAge = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan DefaultMaxClockSkew = TimeSpan.FromSeconds(30);

    public SendGridEventVerifierOptions(
        ECDsa primaryPublicKey,
        IReadOnlyList<ECDsa>? previousPublicKeys = null,
        TimeSpan? maxReplayAge = null,
        TimeSpan? maxClockSkew = null)
    {
        PrimaryPublicKey = primaryPublicKey ?? throw new ArgumentNullException(nameof(primaryPublicKey));
        PreviousPublicKeys = previousPublicKeys ?? [];
        MaxReplayAge = maxReplayAge ?? DefaultMaxReplayAge;
        MaxClockSkew = maxClockSkew ?? DefaultMaxClockSkew;

        if (MaxReplayAge <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxReplayAge), "Max replay age must be positive.");
        }

        if (MaxClockSkew < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxClockSkew), "Max clock skew cannot be negative.");
        }
    }

    public ECDsa PrimaryPublicKey { get; }

    public IReadOnlyList<ECDsa> PreviousPublicKeys { get; }

    public TimeSpan MaxReplayAge { get; }

    public TimeSpan MaxClockSkew { get; }

    public static SendGridEventVerifierOptions FromPem(
        string primaryPublicKeyPem,
        IReadOnlyList<string>? previousPublicKeyPems = null,
        TimeSpan? maxReplayAge = null,
        TimeSpan? maxClockSkew = null)
    {
        if (string.IsNullOrWhiteSpace(primaryPublicKeyPem))
        {
            throw new ArgumentException("Primary public key PEM is required.", nameof(primaryPublicKeyPem));
        }

        ECDsa primary = ImportPublicKeyPem(primaryPublicKeyPem);
        var previous = new List<ECDsa>();
        if (previousPublicKeyPems is not null)
        {
            foreach (string pem in previousPublicKeyPems)
            {
                if (!string.IsNullOrWhiteSpace(pem))
                {
                    previous.Add(ImportPublicKeyPem(pem));
                }
            }
        }

        return new SendGridEventVerifierOptions(primary, previous, maxReplayAge, maxClockSkew);
    }

    private static ECDsa ImportPublicKeyPem(string pem)
    {
        var ecdsa = ECDsa.Create();
        ecdsa.ImportFromPem(pem);
        return ecdsa;
    }
}

/// <summary>
/// Parsed SendGrid Event Webhook item extracted from a verified raw payload.
/// </summary>
public sealed record SendGridWebhookEvent(
    string EventId,
    string EventType,
    long Timestamp,
    string? Email,
    string? MessageId);

/// <summary>
/// Outcome of verifying a SendGrid Event Webhook request.
/// </summary>
public sealed record SendGridEventVerificationResult(
    bool IsValid,
    WebhookVerificationFailure Failure,
    IReadOnlyList<SendGridWebhookEvent> Events,
    string? Diagnostic)
{
    public static SendGridEventVerificationResult Success(IReadOnlyList<SendGridWebhookEvent> events) =>
        new(true, WebhookVerificationFailure.None, events, null);

    public static SendGridEventVerificationResult Failed(WebhookVerificationFailure failure, string diagnostic) =>
        new(false, failure, Array.Empty<SendGridWebhookEvent>(), diagnostic);
}

/// <summary>
/// Verifies SendGrid Event Webhook requests using ECDSA P-256 + SHA-256 over the raw timestamp
/// and raw request body bytes, enforcing timestamp freshness and <see cref="IWebhookReplayGuard"/>
/// replay protection. Kept strictly inside the test assembly.
/// </summary>
public sealed class SendGridEventVerifier
{
    public const string SignatureHeaderName = "X-Twilio-Email-Event-Webhook-Signature";
    public const string TimestampHeaderName = "X-Twilio-Email-Event-Webhook-Timestamp";

    private readonly SendGridEventVerifierOptions _options;
    private readonly TimeProvider _timeProvider;

    public SendGridEventVerifier(SendGridEventVerifierOptions options, TimeProvider? timeProvider = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public SendGridEventVerificationResult Verify(
        IReadOnlyDictionary<string, string> headers,
        ReadOnlyMemory<byte> rawBody,
        DateTimeOffset? now = null,
        IWebhookReplayGuard? replayGuard = null)
    {
        ArgumentNullException.ThrowIfNull(headers);

        string? signatureHeader = FindHeader(headers, SignatureHeaderName);
        string? timestampHeader = FindHeader(headers, TimestampHeaderName);

        return Verify(signatureHeader, timestampHeader, rawBody, now, replayGuard);
    }

    public SendGridEventVerificationResult Verify(
        string? signatureHeader,
        string? timestampHeader,
        ReadOnlyMemory<byte> rawBody,
        DateTimeOffset? now = null,
        IWebhookReplayGuard? replayGuard = null)
    {
        if (string.IsNullOrWhiteSpace(signatureHeader)
            || string.IsNullOrWhiteSpace(timestampHeader)
            || rawBody.IsEmpty)
        {
            return SendGridEventVerificationResult.Failed(
                WebhookVerificationFailure.MalformedPayload,
                "SendGrid webhook request is missing required signature, timestamp, or body.");
        }

        if (!long.TryParse(timestampHeader, NumberStyles.None, CultureInfo.InvariantCulture, out long unixSeconds)
            || unixSeconds <= 0)
        {
            return SendGridEventVerificationResult.Failed(
                WebhookVerificationFailure.MalformedPayload,
                "SendGrid webhook timestamp header is not a valid positive Unix timestamp.");
        }

        DateTimeOffset signedAt;
        try
        {
            signedAt = DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            return SendGridEventVerificationResult.Failed(
                WebhookVerificationFailure.MalformedPayload,
                "SendGrid webhook timestamp is out of range.");
        }

        if (!TryDecodeBase64Signature(signatureHeader, out byte[] signatureBytes))
        {
            return SendGridEventVerificationResult.Failed(
                WebhookVerificationFailure.InvalidSignature,
                "SendGrid webhook signature header is not valid Base64.");
        }

        DateTimeOffset currentTime = now ?? _timeProvider.GetUtcNow();
        TimeSpan age = currentTime - signedAt;

        if (age > _options.MaxReplayAge)
        {
            return SendGridEventVerificationResult.Failed(
                WebhookVerificationFailure.ExpiredTimestamp,
                "SendGrid webhook timestamp is outside the allowed replay window.");
        }

        if (age < -_options.MaxClockSkew)
        {
            return SendGridEventVerificationResult.Failed(
                WebhookVerificationFailure.FutureTimestamp,
                "SendGrid webhook timestamp is further in the future than allowed clock skew.");
        }

        if (!VerifySignatureAnyKey(timestampHeader, rawBody.Span, signatureBytes))
        {
            return SendGridEventVerificationResult.Failed(
                WebhookVerificationFailure.InvalidSignature,
                "SendGrid webhook ECDSA signature verification failed.");
        }

        if (!TryParseEvents(rawBody, out List<SendGridWebhookEvent>? events, out string? parseError))
        {
            return SendGridEventVerificationResult.Failed(
                WebhookVerificationFailure.MalformedPayload,
                parseError!);
        }

        if (replayGuard is not null)
        {
            DateTimeOffset replayExpiresAt = signedAt + _options.MaxReplayAge;
            foreach (SendGridWebhookEvent webhookEvent in events!)
            {
                if (!replayGuard.TryMarkSeen($"sendgrid:{webhookEvent.EventId}", replayExpiresAt))
                {
                    return SendGridEventVerificationResult.Failed(
                        WebhookVerificationFailure.ReplayedEvent,
                        $"SendGrid webhook event '{webhookEvent.EventId}' has already been processed.");
                }
            }
        }

        return SendGridEventVerificationResult.Success(events!);
    }

    private bool VerifySignatureAnyKey(string timestampHeader, ReadOnlySpan<byte> rawBody, byte[] signatureBytes)
    {
        int timestampByteCount = Encoding.UTF8.GetByteCount(timestampHeader);
        byte[] signedPayload = new byte[timestampByteCount + rawBody.Length];
        Encoding.UTF8.GetBytes(timestampHeader, signedPayload.AsSpan(0, timestampByteCount));
        rawBody.CopyTo(signedPayload.AsSpan(timestampByteCount));

        if (VerifyWithKey(_options.PrimaryPublicKey, signedPayload, signatureBytes))
        {
            return true;
        }

        foreach (ECDsa previousKey in _options.PreviousPublicKeys)
        {
            if (VerifyWithKey(previousKey, signedPayload, signatureBytes))
            {
                return true;
            }
        }

        return false;
    }

    private static bool VerifyWithKey(ECDsa key, byte[] signedPayload, byte[] signatureBytes)
    {
        try
        {
            return key.VerifyData(
                signedPayload,
                signatureBytes,
                HashAlgorithmName.SHA256,
                DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static bool TryDecodeBase64Signature(string signatureHeader, out byte[] signatureBytes)
    {
        try
        {
            signatureBytes = Convert.FromBase64String(signatureHeader.Trim());
            return signatureBytes.Length > 0;
        }
        catch (FormatException)
        {
            signatureBytes = [];
            return false;
        }
    }

    private static bool TryParseEvents(
        ReadOnlyMemory<byte> rawBody,
        out List<SendGridWebhookEvent>? events,
        out string? error)
    {
        events = null;
        error = null;

        try
        {
            using JsonDocument document = JsonDocument.Parse(rawBody);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                error = "SendGrid webhook payload must be a JSON array.";
                return false;
            }

            int count = document.RootElement.GetArrayLength();
            if (count == 0)
            {
                error = "SendGrid webhook payload array must contain at least one event.";
                return false;
            }

            var parsed = new List<SendGridWebhookEvent>(count);
            foreach (JsonElement item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    error = "Each SendGrid webhook event entry must be a JSON object.";
                    return false;
                }

                if (!TryGetRequiredString(item, "sg_event_id", out string? eventId)
                    || !TryGetRequiredString(item, "event", out string? eventType)
                    || !item.TryGetProperty("timestamp", out JsonElement tsElement)
                    || !tsElement.TryGetInt64(out long eventTimestamp)
                    || eventTimestamp <= 0)
                {
                    error = "SendGrid webhook event entry is missing required sg_event_id, event, or timestamp.";
                    return false;
                }

                string? email = item.TryGetProperty("email", out JsonElement emailElement)
                    && emailElement.ValueKind == JsonValueKind.String
                        ? emailElement.GetString()
                        : null;

                string? messageId = item.TryGetProperty("sg_message_id", out JsonElement msgElement)
                    && msgElement.ValueKind == JsonValueKind.String
                        ? msgElement.GetString()
                        : null;

                parsed.Add(new SendGridWebhookEvent(eventId!, eventType!, eventTimestamp, email, messageId));
            }

            events = parsed;
            return true;
        }
        catch (JsonException)
        {
            error = "SendGrid webhook payload is not valid JSON.";
            return false;
        }
    }

    private static bool TryGetRequiredString(JsonElement obj, string propertyName, out string? value)
    {
        if (obj.TryGetProperty(propertyName, out JsonElement prop)
            && prop.ValueKind == JsonValueKind.String)
        {
            value = prop.GetString();
            return !string.IsNullOrWhiteSpace(value);
        }

        value = null;
        return false;
    }

    private static string? FindHeader(IReadOnlyDictionary<string, string> headers, string targetName)
    {
        if (headers.TryGetValue(targetName, out string? exact))
        {
            return exact;
        }

        foreach (KeyValuePair<string, string> pair in headers)
        {
            if (string.Equals(pair.Key, targetName, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value;
            }
        }

        return null;
    }
}
