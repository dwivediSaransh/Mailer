using System;
using Mailer.Application.Webhooks;
using Mailer.Contracts;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for MLR-0163: authenticated outbound webhook payloads with stable event ID,
/// HMAC-SHA256 signature over timestamp, event ID, and body, plus tamper and replay protection.
/// </summary>
public sealed class WebhookSignatureTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    private static byte[] SyntheticKey(byte seed = 0x42)
    {
        var key = new byte[WebhookSigningOptions.RequiredKeySizeBytes];
        for (int i = 0; i < key.Length; i++)
        {
            key[i] = (byte)(seed + i);
        }

        return key;
    }

    private static DeliveryEvent SampleDeliveryEvent(bool quarantined = false) => new()
    {
        EventId = "evt_stable_01",
        TenantId = "ten_alpha",
        MessageId = "msg_001",
        RecipientId = "rcp_001",
        AttemptId = "atm_001",
        RouteVersionId = "rte_v1",
        Type = DeliveryEventType.AcceptedByTransport,
        OccurredAt = FixedNow.AddSeconds(-5),
        ObservedAt = FixedNow,
        ProvenanceClass = DeliveryProvenanceClass.ServerObserved,
        SourceNamespace = "mailer.local.fixture",
        SourceEventId = "src_evt_01",
        Quarantined = quarantined,
        QuarantineReason = quarantined ? DeliveryQuarantineReasons.MalformedEvent : null
    };

    private static WebhookEvent SampleWebhookEvent(string? correlationId = "corr-123") =>
        WebhookEvent.FromDeliveryEvent(SampleDeliveryEvent(), correlationId);

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    [Fact]
    public void Sign_Produces_Stable_EventId_Timestamp_And_Verifiable_Signature()
    {
        var signer = new WebhookSigner(new WebhookSigningOptions(SyntheticKey()));
        WebhookEvent webhookEvent = SampleWebhookEvent();

        SignedWebhookPayload first = signer.Sign(webhookEvent, FixedNow);
        SignedWebhookPayload second = signer.Sign(webhookEvent, FixedNow);

        Assert.Equal("evt_stable_01", first.EventId);
        Assert.Equal(FixedNow.ToUnixTimeSeconds(), first.Timestamp);
        Assert.StartsWith("v1=", first.Signature, StringComparison.Ordinal);
        Assert.Equal(first.EventId, second.EventId);
        Assert.Equal(first.Timestamp, second.Timestamp);
        Assert.Equal(first.Body, second.Body);
        Assert.Equal(first.Signature, second.Signature);

        WebhookVerificationResult verified = signer.Verify(first, FixedNow.AddSeconds(30));
        Assert.True(verified.IsValid);
        Assert.Equal(WebhookVerificationFailure.None, verified.Failure);
        Assert.NotNull(verified.Event);
        Assert.Equal("evt_stable_01", verified.Event!.EventId);
        Assert.Equal("ten_alpha", verified.Event.TenantId);
        Assert.Equal(DeliveryEventType.AcceptedByTransport, verified.Event.Type);
        Assert.Equal("corr-123", verified.Event.CorrelationId);
    }

    [Fact]
    public void FromDeliveryEvent_Rejects_Quarantined_Event()
    {
        DeliveryEvent quarantined = SampleDeliveryEvent(quarantined: true);

        Assert.Throws<ArgumentException>(() => WebhookEvent.FromDeliveryEvent(quarantined));
    }

    [Fact]
    public void Verify_Rejects_Tampered_Body()
    {
        var signer = new WebhookSigner(new WebhookSigningOptions(SyntheticKey()));
        SignedWebhookPayload signed = signer.Sign(SampleWebhookEvent(), FixedNow);

        SignedWebhookPayload tampered = signed with
        {
            Body = signed.Body.Replace("rcp_001", "rcp_999", StringComparison.Ordinal)
        };

        WebhookVerificationResult result = signer.Verify(tampered, FixedNow.AddSeconds(5));

        Assert.False(result.IsValid);
        Assert.Equal(WebhookVerificationFailure.InvalidSignature, result.Failure);
        Assert.Null(result.Event);
    }

    [Fact]
    public void Verify_Rejects_Tampered_Timestamp()
    {
        var signer = new WebhookSigner(new WebhookSigningOptions(SyntheticKey()));
        SignedWebhookPayload signed = signer.Sign(SampleWebhookEvent(), FixedNow);

        SignedWebhookPayload tampered = signed with
        {
            Timestamp = signed.Timestamp + 1
        };

        WebhookVerificationResult result = signer.Verify(tampered, FixedNow.AddSeconds(5));

        Assert.False(result.IsValid);
        Assert.Equal(WebhookVerificationFailure.InvalidSignature, result.Failure);
        Assert.Null(result.Event);
    }

    [Fact]
    public void Verify_Rejects_Tampered_EventId()
    {
        var signer = new WebhookSigner(new WebhookSigningOptions(SyntheticKey()));
        SignedWebhookPayload signed = signer.Sign(SampleWebhookEvent(), FixedNow);

        SignedWebhookPayload tampered = signed with
        {
            EventId = "evt_tampered_99"
        };

        WebhookVerificationResult result = signer.Verify(tampered, FixedNow.AddSeconds(5));

        Assert.False(result.IsValid);
        Assert.Equal(WebhookVerificationFailure.InvalidSignature, result.Failure);
        Assert.Null(result.Event);
    }

    [Fact]
    public void Verify_Rejects_Wrong_Key_And_Accepts_Rotated_PreviousKey()
    {
        byte[] oldKey = SyntheticKey(0x10);
        byte[] newKey = SyntheticKey(0x70);

        var oldSigner = new WebhookSigner(new WebhookSigningOptions(oldKey));
        SignedWebhookPayload signedWithOld = oldSigner.Sign(SampleWebhookEvent(), FixedNow);

        var strictNewSigner = new WebhookSigner(new WebhookSigningOptions(newKey));
        WebhookVerificationResult rejected = strictNewSigner.Verify(signedWithOld, FixedNow.AddSeconds(5));
        Assert.False(rejected.IsValid);
        Assert.Equal(WebhookVerificationFailure.InvalidSignature, rejected.Failure);

        var rotatingSigner = new WebhookSigner(new WebhookSigningOptions(newKey, previousKeys: [oldKey]));
        WebhookVerificationResult accepted = rotatingSigner.Verify(signedWithOld, FixedNow.AddSeconds(5));
        Assert.True(accepted.IsValid);
        Assert.Equal("evt_stable_01", accepted.Event!.EventId);
    }

    [Fact]
    public void Verify_Rejects_Expired_Or_Future_Timestamp()
    {
        var options = new WebhookSigningOptions(
            SyntheticKey(),
            maxReplayAge: TimeSpan.FromMinutes(5),
            maxClockSkew: TimeSpan.FromSeconds(30));
        var signer = new WebhookSigner(options);
        SignedWebhookPayload signed = signer.Sign(SampleWebhookEvent(), FixedNow);

        WebhookVerificationResult expired = signer.Verify(signed, FixedNow.AddMinutes(5).AddSeconds(1));
        Assert.False(expired.IsValid);
        Assert.Equal(WebhookVerificationFailure.ExpiredTimestamp, expired.Failure);

        WebhookVerificationResult future = signer.Verify(signed, FixedNow.AddSeconds(-31));
        Assert.False(future.IsValid);
        Assert.Equal(WebhookVerificationFailure.FutureTimestamp, future.Failure);
    }

    [Fact]
    public void Verify_Rejects_Replayed_Event_And_Failed_Check_Does_Not_Poison_ReplayGuard()
    {
        var timeProvider = new FixedTimeProvider(FixedNow);
        var signer = new WebhookSigner(new WebhookSigningOptions(SyntheticKey()), timeProvider);
        var replayGuard = new InMemoryWebhookReplayGuard(timeProvider);
        SignedWebhookPayload signed = signer.Sign(SampleWebhookEvent(), FixedNow);

        SignedWebhookPayload forged = signed with
        {
            Body = signed.Body.Replace("msg_001", "msg_forged", StringComparison.Ordinal)
        };

        WebhookVerificationResult forgedResult = signer.Verify(forged, FixedNow.AddSeconds(5), replayGuard);
        Assert.False(forgedResult.IsValid);
        Assert.Equal(WebhookVerificationFailure.InvalidSignature, forgedResult.Failure);

        WebhookVerificationResult firstValid = signer.Verify(signed, FixedNow.AddSeconds(10), replayGuard);
        Assert.True(firstValid.IsValid);

        WebhookVerificationResult replay = signer.Verify(signed, FixedNow.AddSeconds(20), replayGuard);
        Assert.False(replay.IsValid);
        Assert.Equal(WebhookVerificationFailure.ReplayedEvent, replay.Failure);
    }
}
