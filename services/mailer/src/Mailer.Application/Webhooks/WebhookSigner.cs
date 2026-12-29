using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mailer.Contracts;

namespace Mailer.Application.Webhooks;

/// <summary>
/// Configuration for <see cref="WebhookSigner"/>.
/// </summary>
public sealed record WebhookSigningOptions
{
    public const int RequiredKeySizeBytes = 32;
    public static readonly TimeSpan DefaultMaxReplayAge = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan DefaultMaxClockSkew = TimeSpan.FromSeconds(60);

    public byte[] PrimaryKey { get; }

    public IReadOnlyList<byte[]> PreviousKeys { get; }

    public TimeSpan MaxReplayAge { get; }

    public TimeSpan MaxClockSkew { get; }

    public WebhookSigningOptions(
        byte[] primaryKey,
        IReadOnlyList<byte[]>? previousKeys = null,
        TimeSpan? maxReplayAge = null,
        TimeSpan? maxClockSkew = null)
    {
        if (primaryKey is null || primaryKey.Length != RequiredKeySizeBytes)
        {
            throw new ArgumentException(
                $"Primary key must be exactly {RequiredKeySizeBytes} bytes (256 bits).",
                nameof(primaryKey));
        }

        TimeSpan replayAge = maxReplayAge ?? DefaultMaxReplayAge;
        if (replayAge <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxReplayAge), "Max replay age must be positive.");
        }

        TimeSpan clockSkew = maxClockSkew ?? DefaultMaxClockSkew;
        if (clockSkew < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxClockSkew), "Max clock skew cannot be negative.");
        }

        var validatedPrevious = new List<byte[]>();
        if (previousKeys is not null)
        {
            foreach (byte[] key in previousKeys)
            {
                if (key is null || key.Length != RequiredKeySizeBytes)
                {
                    throw new ArgumentException(
                        $"Each previous key must be exactly {RequiredKeySizeBytes} bytes (256 bits).",
                        nameof(previousKeys));
                }

                validatedPrevious.Add((byte[])key.Clone());
            }
        }

        PrimaryKey = (byte[])primaryKey.Clone();
        PreviousKeys = validatedPrevious.AsReadOnly();
        MaxReplayAge = replayAge;
        MaxClockSkew = clockSkew;
    }
}

/// <summary>
/// Replay guard tracking already-verified webhook event identities within the active replay window.
/// </summary>
public interface IWebhookReplayGuard
{
    bool TryMarkSeen(string eventId, DateTimeOffset expiresAt);
}

/// <summary>
/// Thread-safe in-memory <see cref="IWebhookReplayGuard"/> for local verification and tests.
/// </summary>
public sealed class InMemoryWebhookReplayGuard : IWebhookReplayGuard
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _seen = new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider;

    public InMemoryWebhookReplayGuard(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public bool TryMarkSeen(string eventId, DateTimeOffset expiresAt)
    {
        if (string.IsNullOrWhiteSpace(eventId))
        {
            throw new ArgumentException("Event ID is required.", nameof(eventId));
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        foreach (KeyValuePair<string, DateTimeOffset> entry in _seen)
        {
            if (entry.Value <= now)
            {
                _seen.TryRemove(entry.Key, out _);
            }
        }

        while (true)
        {
            if (_seen.TryGetValue(eventId, out DateTimeOffset existingExpiry))
            {
                if (existingExpiry > now)
                {
                    return false;
                }

                if (_seen.TryUpdate(eventId, expiresAt, existingExpiry))
                {
                    return true;
                }

                continue;
            }

            if (_seen.TryAdd(eventId, expiresAt))
            {
                return true;
            }
        }
    }
}

/// <summary>
/// Reason a signed webhook payload failed verification.
/// </summary>
public enum WebhookVerificationFailure
{
    None = 0,
    MalformedPayload,
    ExpiredTimestamp,
    FutureTimestamp,
    InvalidSignature,
    EventIdMismatch,
    ReplayedEvent
}

/// <summary>
/// Outcome of verifying a <see cref="SignedWebhookPayload"/>.
/// </summary>
public sealed record WebhookVerificationResult(
    bool IsValid,
    WebhookVerificationFailure Failure,
    WebhookEvent? Event,
    string? Diagnostic)
{
    public static WebhookVerificationResult Success(WebhookEvent webhookEvent) =>
        new(true, WebhookVerificationFailure.None, webhookEvent, null);

    public static WebhookVerificationResult Failed(WebhookVerificationFailure failure, string diagnostic) =>
        new(false, failure, null, diagnostic);
}

/// <summary>
/// Signs and verifies outbound <see cref="WebhookEvent"/> payloads using HMAC-SHA256 over the
/// Unix timestamp, stable event identity, and canonical JSON body.
/// </summary>
public sealed class WebhookSigner
{
    public const string SignatureVersionPrefix = "v1=";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private readonly WebhookSigningOptions _options;
    private readonly TimeProvider _timeProvider;

    public WebhookSigner(WebhookSigningOptions options, TimeProvider? timeProvider = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public SignedWebhookPayload Sign(WebhookEvent webhookEvent, DateTimeOffset? timestamp = null)
    {
        WebhookEventInvariants.Validate(webhookEvent);

        long unixSeconds = (timestamp ?? _timeProvider.GetUtcNow()).ToUnixTimeSeconds();
        if (unixSeconds <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(timestamp), "Timestamp must be after the Unix epoch.");
        }

        string body = JsonSerializer.Serialize(webhookEvent, SerializerOptions);
        byte[] mac = ComputeHmac(_options.PrimaryKey, unixSeconds, webhookEvent.EventId, body);
        string signature = SignatureVersionPrefix + Convert.ToHexStringLower(mac);

        return new SignedWebhookPayload
        {
            EventId = webhookEvent.EventId,
            Timestamp = unixSeconds,
            Body = body,
            Signature = signature
        };
    }

    public WebhookVerificationResult Verify(
        SignedWebhookPayload payload,
        DateTimeOffset? now = null,
        IWebhookReplayGuard? replayGuard = null)
    {
        ArgumentNullException.ThrowIfNull(payload);

        if (string.IsNullOrWhiteSpace(payload.EventId)
            || string.IsNullOrWhiteSpace(payload.Body)
            || string.IsNullOrWhiteSpace(payload.Signature)
            || payload.Timestamp <= 0)
        {
            return WebhookVerificationResult.Failed(
                WebhookVerificationFailure.MalformedPayload,
                "Webhook payload is missing required authentication fields.");
        }

        if (!TryDecodeSignature(payload.Signature, out byte[] providedMac))
        {
            return WebhookVerificationResult.Failed(
                WebhookVerificationFailure.InvalidSignature,
                "Webhook signature format is invalid.");
        }

        DateTimeOffset currentTime = now ?? _timeProvider.GetUtcNow();
        DateTimeOffset signedAt = DateTimeOffset.FromUnixTimeSeconds(payload.Timestamp);
        TimeSpan age = currentTime - signedAt;

        if (age > _options.MaxReplayAge)
        {
            return WebhookVerificationResult.Failed(
                WebhookVerificationFailure.ExpiredTimestamp,
                "Webhook timestamp is outside the allowed replay window.");
        }

        if (age < -_options.MaxClockSkew)
        {
            return WebhookVerificationResult.Failed(
                WebhookVerificationFailure.FutureTimestamp,
                "Webhook timestamp is too far in the future.");
        }

        if (!MatchesAnyConfiguredKey(payload.Timestamp, payload.EventId, payload.Body, providedMac))
        {
            return WebhookVerificationResult.Failed(
                WebhookVerificationFailure.InvalidSignature,
                "Webhook HMAC signature verification failed.");
        }

        WebhookEvent? deserialized;
        try
        {
            deserialized = JsonSerializer.Deserialize<WebhookEvent>(payload.Body, SerializerOptions);
            if (deserialized is null)
            {
                return WebhookVerificationResult.Failed(
                    WebhookVerificationFailure.MalformedPayload,
                    "Webhook body deserialized to null.");
            }

            WebhookEventInvariants.Validate(deserialized);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return WebhookVerificationResult.Failed(
                WebhookVerificationFailure.MalformedPayload,
                "Webhook body failed contract validation.");
        }

        if (!string.Equals(deserialized.EventId, payload.EventId, StringComparison.Ordinal))
        {
            return WebhookVerificationResult.Failed(
                WebhookVerificationFailure.EventIdMismatch,
                "Webhook header event ID does not match payload event ID.");
        }

        if (replayGuard is not null)
        {
            DateTimeOffset replayExpiry = signedAt + _options.MaxReplayAge + _options.MaxClockSkew;
            if (!replayGuard.TryMarkSeen(payload.EventId, replayExpiry))
            {
                return WebhookVerificationResult.Failed(
                    WebhookVerificationFailure.ReplayedEvent,
                    "Webhook event ID has already been processed within the replay window.");
            }
        }

        return WebhookVerificationResult.Success(deserialized);
    }

    private bool MatchesAnyConfiguredKey(long timestamp, string eventId, string body, ReadOnlySpan<byte> providedMac)
    {
        byte[] primaryExpected = ComputeHmac(_options.PrimaryKey, timestamp, eventId, body);
        bool matched = CryptographicOperations.FixedTimeEquals(primaryExpected, providedMac);

        foreach (byte[] previousKey in _options.PreviousKeys)
        {
            byte[] previousExpected = ComputeHmac(previousKey, timestamp, eventId, body);
            matched |= CryptographicOperations.FixedTimeEquals(previousExpected, providedMac);
        }

        return matched;
    }

    private static byte[] ComputeHmac(byte[] key, long timestamp, string eventId, string body)
    {
        string signingInput = $"{timestamp}.{eventId}.{body}";
        byte[] inputBytes = Encoding.UTF8.GetBytes(signingInput);
        return HMACSHA256.HashData(key, inputBytes);
    }

    private static bool TryDecodeSignature(string signature, out byte[] macBytes)
    {
        macBytes = Array.Empty<byte>();
        if (!signature.StartsWith(SignatureVersionPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        string hex = signature[SignatureVersionPrefix.Length..];
        if (hex.Length != 64)
        {
            return false;
        }

        try
        {
            macBytes = Convert.FromHexString(hex);
            return macBytes.Length == 32;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
