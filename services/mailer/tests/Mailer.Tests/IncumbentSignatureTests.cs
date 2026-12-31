using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Mailer.Application.Webhooks;
using Mailer.Tests.Fixtures.Incumbent;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for MLR-0184: SendGrid Event Webhook ECDSA P-256 signature and timestamp
/// verification over raw request bodies using synthetic keys and <see cref="IWebhookReplayGuard"/>.
/// </summary>
public sealed class IncumbentSignatureTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private static ECDsa CreateSyntheticP256Key() =>
        ECDsa.Create(ECCurve.NamedCurves.nistP256);

    private static string SignRawPayload(ECDsa privateKey, string timestampHeader, byte[] rawBody)
    {
        byte[] tsBytes = Encoding.UTF8.GetBytes(timestampHeader);
        byte[] signedBytes = new byte[tsBytes.Length + rawBody.Length];
        tsBytes.CopyTo(signedBytes, 0);
        rawBody.CopyTo(signedBytes, tsBytes.Length);

        byte[] signature = privateKey.SignData(
            signedBytes,
            HashAlgorithmName.SHA256,
            DSASignatureFormat.Rfc3279DerSequence);

        return Convert.ToBase64String(signature);
    }

    private static byte[] SampleBatchRawBody() =>
        Encoding.UTF8.GetBytes(
            """
            [
              {
                "email": "recipient-one@example.invalid",
                "timestamp": 1798718400,
                "event": "delivered",
                "sg_event_id": "sg_evt_synthetic_001",
                "sg_message_id": "sg_msg_synthetic_001.filter-001"
              },
              {
                "email": "recipient-two@example.invalid",
                "timestamp": 1798718401,
                "event": "bounce",
                "sg_event_id": "sg_evt_synthetic_002",
                "sg_message_id": "sg_msg_synthetic_002.filter-001"
              }
            ]
            """);

    [Fact]
    public void Verify_Accepts_Valid_RawBody_Signature_Via_Pem_And_CaseInsensitive_Headers()
    {
        using ECDsa keyPair = CreateSyntheticP256Key();
        string publicKeyPem = keyPair.ExportSubjectPublicKeyInfoPem();

        var verifier = new SendGridEventVerifier(
            SendGridEventVerifierOptions.FromPem(publicKeyPem),
            new FixedTimeProvider(FixedNow));

        string timestampHeader = FixedNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        byte[] rawBody = SampleBatchRawBody();
        string signatureHeader = SignRawPayload(keyPair, timestampHeader, rawBody);

        var headers = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["x-twilio-email-event-webhook-signature"] = signatureHeader,
            ["X-TWILIO-EMAIL-EVENT-WEBHOOK-TIMESTAMP"] = timestampHeader
        };

        SendGridEventVerificationResult result = verifier.Verify(headers, rawBody, FixedNow.AddSeconds(15));

        Assert.True(result.IsValid);
        Assert.Equal(WebhookVerificationFailure.None, result.Failure);
        Assert.Equal(2, result.Events.Count);
        Assert.Equal("sg_evt_synthetic_001", result.Events[0].EventId);
        Assert.Equal("delivered", result.Events[0].EventType);
        Assert.Equal("recipient-one@example.invalid", result.Events[0].Email);
        Assert.Equal("sg_evt_synthetic_002", result.Events[1].EventId);
        Assert.Equal("bounce", result.Events[1].EventType);
    }

    [Fact]
    public void Verify_Rejects_Tampered_RawBody_And_Tampered_Timestamp()
    {
        using ECDsa keyPair = CreateSyntheticP256Key();
        var verifier = new SendGridEventVerifier(
            SendGridEventVerifierOptions.FromPem(keyPair.ExportSubjectPublicKeyInfoPem()));

        string timestampHeader = FixedNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        byte[] rawBody = SampleBatchRawBody();
        string signatureHeader = SignRawPayload(keyPair, timestampHeader, rawBody);

        byte[] tamperedBody = Encoding.UTF8.GetBytes(
            Encoding.UTF8.GetString(rawBody).Replace("delivered", "dropped", StringComparison.Ordinal));

        SendGridEventVerificationResult tamperedBodyResult = verifier.Verify(
            signatureHeader,
            timestampHeader,
            tamperedBody,
            FixedNow.AddSeconds(5));

        Assert.False(tamperedBodyResult.IsValid);
        Assert.Equal(WebhookVerificationFailure.InvalidSignature, tamperedBodyResult.Failure);
        Assert.Empty(tamperedBodyResult.Events);

        string tamperedTimestamp = (FixedNow.ToUnixTimeSeconds() + 1).ToString(CultureInfo.InvariantCulture);
        SendGridEventVerificationResult tamperedTimestampResult = verifier.Verify(
            signatureHeader,
            tamperedTimestamp,
            rawBody,
            FixedNow.AddSeconds(5));

        Assert.False(tamperedTimestampResult.IsValid);
        Assert.Equal(WebhookVerificationFailure.InvalidSignature, tamperedTimestampResult.Failure);
    }

    [Fact]
    public void Verify_Rejects_Wrong_Key_And_Accepts_Rotated_PreviousKey()
    {
        using ECDsa oldKey = CreateSyntheticP256Key();
        using ECDsa newKey = CreateSyntheticP256Key();

        string timestampHeader = FixedNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        byte[] rawBody = SampleBatchRawBody();
        string signedWithOld = SignRawPayload(oldKey, timestampHeader, rawBody);

        var strictVerifier = new SendGridEventVerifier(
            SendGridEventVerifierOptions.FromPem(newKey.ExportSubjectPublicKeyInfoPem()));

        SendGridEventVerificationResult rejected = strictVerifier.Verify(
            signedWithOld,
            timestampHeader,
            rawBody,
            FixedNow.AddSeconds(5));

        Assert.False(rejected.IsValid);
        Assert.Equal(WebhookVerificationFailure.InvalidSignature, rejected.Failure);

        var rotatingVerifier = new SendGridEventVerifier(
            SendGridEventVerifierOptions.FromPem(
                newKey.ExportSubjectPublicKeyInfoPem(),
                previousPublicKeyPems: [oldKey.ExportSubjectPublicKeyInfoPem()]));

        SendGridEventVerificationResult accepted = rotatingVerifier.Verify(
            signedWithOld,
            timestampHeader,
            rawBody,
            FixedNow.AddSeconds(5));

        Assert.True(accepted.IsValid);
        Assert.Equal(2, accepted.Events.Count);
    }

    [Fact]
    public void Verify_Rejects_Stale_And_Future_Timestamps()
    {
        using ECDsa keyPair = CreateSyntheticP256Key();
        var options = SendGridEventVerifierOptions.FromPem(
            keyPair.ExportSubjectPublicKeyInfoPem(),
            maxReplayAge: TimeSpan.FromMinutes(5),
            maxClockSkew: TimeSpan.FromSeconds(30));
        var verifier = new SendGridEventVerifier(options);

        string timestampHeader = FixedNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        byte[] rawBody = SampleBatchRawBody();
        string signatureHeader = SignRawPayload(keyPair, timestampHeader, rawBody);

        SendGridEventVerificationResult stale = verifier.Verify(
            signatureHeader,
            timestampHeader,
            rawBody,
            FixedNow.AddMinutes(5).AddSeconds(1));

        Assert.False(stale.IsValid);
        Assert.Equal(WebhookVerificationFailure.ExpiredTimestamp, stale.Failure);

        SendGridEventVerificationResult future = verifier.Verify(
            signatureHeader,
            timestampHeader,
            rawBody,
            FixedNow.AddSeconds(-31));

        Assert.False(future.IsValid);
        Assert.Equal(WebhookVerificationFailure.FutureTimestamp, future.Failure);
    }

    [Fact]
    public void Verify_Rejects_Malformed_Headers_Signature_And_Payload()
    {
        using ECDsa keyPair = CreateSyntheticP256Key();
        var verifier = new SendGridEventVerifier(
            SendGridEventVerifierOptions.FromPem(keyPair.ExportSubjectPublicKeyInfoPem()));

        string timestampHeader = FixedNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        byte[] rawBody = SampleBatchRawBody();
        string validSignature = SignRawPayload(keyPair, timestampHeader, rawBody);

        Assert.Equal(
            WebhookVerificationFailure.MalformedPayload,
            verifier.Verify(null, timestampHeader, rawBody, FixedNow).Failure);

        Assert.Equal(
            WebhookVerificationFailure.MalformedPayload,
            verifier.Verify(validSignature, "not-a-timestamp", rawBody, FixedNow).Failure);

        Assert.Equal(
            WebhookVerificationFailure.MalformedPayload,
            verifier.Verify(validSignature, timestampHeader, ReadOnlyMemory<byte>.Empty, FixedNow).Failure);

        Assert.Equal(
            WebhookVerificationFailure.InvalidSignature,
            verifier.Verify("%%%not-base64%%%", timestampHeader, rawBody, FixedNow).Failure);

        byte[] emptyArrayBody = Encoding.UTF8.GetBytes("[]");
        string emptyArraySig = SignRawPayload(keyPair, timestampHeader, emptyArrayBody);
        Assert.Equal(
            WebhookVerificationFailure.MalformedPayload,
            verifier.Verify(emptyArraySig, timestampHeader, emptyArrayBody, FixedNow).Failure);

        byte[] missingEventIdBody = Encoding.UTF8.GetBytes("""[{"email":"a@example.invalid","timestamp":1798718400,"event":"delivered"}]""");
        string missingEventIdSig = SignRawPayload(keyPair, timestampHeader, missingEventIdBody);
        Assert.Equal(
            WebhookVerificationFailure.MalformedPayload,
            verifier.Verify(missingEventIdSig, timestampHeader, missingEventIdBody, FixedNow).Failure);
    }

    [Fact]
    public void Verify_Rejects_Replayed_Events_And_Failed_Signature_Does_Not_Poison_ReplayGuard()
    {
        using ECDsa keyPair = CreateSyntheticP256Key();
        var timeProvider = new FixedTimeProvider(FixedNow);
        var verifier = new SendGridEventVerifier(
            SendGridEventVerifierOptions.FromPem(keyPair.ExportSubjectPublicKeyInfoPem()),
            timeProvider);
        var replayGuard = new InMemoryWebhookReplayGuard(timeProvider);

        string timestampHeader = FixedNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        byte[] rawBody = SampleBatchRawBody();
        string validSignature = SignRawPayload(keyPair, timestampHeader, rawBody);

        byte[] forgedBody = Encoding.UTF8.GetBytes(
            Encoding.UTF8.GetString(rawBody).Replace("recipient-one@example.invalid", "forged@example.invalid", StringComparison.Ordinal));

        SendGridEventVerificationResult forgedResult = verifier.Verify(
            validSignature,
            timestampHeader,
            forgedBody,
            FixedNow.AddSeconds(5),
            replayGuard);

        Assert.False(forgedResult.IsValid);
        Assert.Equal(WebhookVerificationFailure.InvalidSignature, forgedResult.Failure);

        SendGridEventVerificationResult firstValid = verifier.Verify(
            validSignature,
            timestampHeader,
            rawBody,
            FixedNow.AddSeconds(10),
            replayGuard);

        Assert.True(firstValid.IsValid);

        SendGridEventVerificationResult replayed = verifier.Verify(
            validSignature,
            timestampHeader,
            rawBody,
            FixedNow.AddSeconds(20),
            replayGuard);

        Assert.False(replayed.IsValid);
        Assert.Equal(WebhookVerificationFailure.ReplayedEvent, replayed.Failure);
    }
}
