using System;
using System.Buffers.Text;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Consent;
using Mailer.Domain.Tenancy;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused unit tests for MLR-0150: signed, bounded, opaque unsubscribe tokens with
/// replay idempotency, zero PII exposure, and no authentication requirement.
/// </summary>
public sealed class UnsubscribeTokenTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 27, 9, 30, 0, TimeSpan.Zero);
    private const string Recipient = "Subscriber.Name@Example.Invalid";
    private const string NormalizedRecipient = "subscriber.name@example.invalid";
    private const string Purpose = "marketing-newsletter";

    [Fact]
    public void Issue_And_Verify_RoundTrips_Opaque_Token_Without_Exposing_Pii_Or_Requiring_Auth()
    {
        var clock = new MutableTimeProvider(BaseTime);
        var service = new UnsubscribeTokenService(CreateOptions(), clock);
        var scope = CreateScope("acme-tenant", "portal-app", "marketing");

        var issued = service.Issue(new UnsubscribeTokenRequest(
            scope,
            Recipient,
            Purpose,
            UnsubscribeTokenAction.OneClickUnsubscribe));

        Assert.False(string.IsNullOrWhiteSpace(issued.Token));
        Assert.InRange(issued.Token.Length, 1, UnsubscribeTokenOptions.DefaultMaxTokenLength);
        Assert.NotEqual(Guid.Empty, issued.TokenId);
        Assert.Equal(BaseTime, issued.IssuedAt);
        Assert.Equal(BaseTime.Add(UnsubscribeTokenOptions.DefaultTokenLifetime), issued.ExpiresAt);

        // Opaque check: neither the token string nor its decoded raw bytes may contain PII or scope names.
        Assert.DoesNotContain("subscriber", issued.Token, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("example.invalid", issued.Token, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("acme-tenant", issued.Token, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("marketing", issued.Token, StringComparison.OrdinalIgnoreCase);

        var decodedBytes = Base64Url.DecodeFromChars(issued.Token.AsSpan());
        var decodedLatin1 = Encoding.Latin1.GetString(decodedBytes);
        Assert.DoesNotContain("subscriber", decodedLatin1, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("example.invalid", decodedLatin1, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("acme-tenant", decodedLatin1, StringComparison.OrdinalIgnoreCase);

        // Verification requires no authentication context or principal.
        var verification = service.Verify(issued.Token);
        Assert.True(verification.IsValid);
        Assert.Equal(UnsubscribeTokenVerificationStatus.Valid, verification.Status);
        Assert.NotNull(verification.Payload);
        Assert.Equal(issued.TokenId, verification.Payload!.TokenId);
        Assert.Equal(scope, verification.Payload.Scope);
        Assert.Equal(NormalizedRecipient, verification.Payload.Recipient);
        Assert.Equal(Purpose, verification.Payload.Purpose);
        Assert.Equal(UnsubscribeTokenAction.OneClickUnsubscribe, verification.Payload.Action);
        Assert.Equal(issued.IssuedAt, verification.Payload.IssuedAt);
        Assert.Equal(issued.ExpiresAt, verification.Payload.ExpiresAt);
    }

    [Fact]
    public async Task RedeemAsync_Is_Replay_Idempotent_And_Invokes_Handler_Once()
    {
        var clock = new MutableTimeProvider(BaseTime);
        var service = new UnsubscribeTokenService(CreateOptions(), clock);
        var scope = CreateScope("acme", "web", "marketing");

        var issued = service.Issue(new UnsubscribeTokenRequest(
            scope,
            Recipient,
            Purpose,
            UnsubscribeTokenAction.PreferenceCenter));

        var invocations = 0;
        ValueTask Handler(UnsubscribeTokenPayload payload, CancellationToken ct)
        {
            invocations++;
            Assert.Equal(NormalizedRecipient, payload.Recipient);
            Assert.Equal(UnsubscribeTokenAction.PreferenceCenter, payload.Action);
            return ValueTask.CompletedTask;
        }

        var first = await service.RedeemAsync(issued.Token, Handler);
        Assert.True(first.IsSuccess);
        Assert.False(first.IsIdempotentReplay);
        Assert.Equal(UnsubscribeRedemptionStatus.Redeemed, first.Status);
        Assert.Equal(1, invocations);

        var second = await service.RedeemAsync(issued.Token, Handler);
        Assert.True(second.IsSuccess);
        Assert.True(second.IsIdempotentReplay);
        Assert.Equal(UnsubscribeRedemptionStatus.AlreadyRedeemed, second.Status);
        Assert.Equal(first.Payload, second.Payload);
        Assert.Equal(1, invocations);
    }

    [Fact]
    public async Task Verify_And_RedeemAsync_Reject_Tampered_Or_WrongKey_Tokens()
    {
        var clock = new MutableTimeProvider(BaseTime);
        var service = new UnsubscribeTokenService(CreateOptions(seed: 1), clock);
        var otherKeyService = new UnsubscribeTokenService(CreateOptions(seed: 2), clock);
        var scope = CreateScope("acme", "web", "marketing");

        var issued = service.Issue(new UnsubscribeTokenRequest(scope, Recipient, Purpose));

        // Flip a character near the end (inside ciphertext/tag)
        var chars = issued.Token.ToCharArray();
        chars[^2] = chars[^2] == 'A' ? 'B' : 'A';
        var tampered = new string(chars);

        var tamperedVerify = service.Verify(tampered);
        Assert.False(tamperedVerify.IsValid);
        Assert.Equal(UnsubscribeTokenVerificationStatus.Tampered, tamperedVerify.Status);
        Assert.Null(tamperedVerify.Payload);

        var tamperedRedeem = await service.RedeemAsync(tampered);
        Assert.False(tamperedRedeem.IsSuccess);
        Assert.Equal(UnsubscribeRedemptionStatus.Invalid, tamperedRedeem.Status);
        Assert.Null(tamperedRedeem.Payload);

        var wrongKeyVerify = otherKeyService.Verify(issued.Token);
        Assert.False(wrongKeyVerify.IsValid);
        Assert.Equal(UnsubscribeTokenVerificationStatus.Tampered, wrongKeyVerify.Status);
        Assert.Null(wrongKeyVerify.Payload);
    }

    [Fact]
    public async Task Verify_And_RedeemAsync_Reject_Expired_Malformed_And_Oversized_Tokens()
    {
        var clock = new MutableTimeProvider(BaseTime);
        var options = CreateOptions(maxTokenLength: 256);
        var service = new UnsubscribeTokenService(options, clock);
        var scope = CreateScope("acme", "web", "marketing");

        var issued = service.Issue(new UnsubscribeTokenRequest(
            scope,
            Recipient,
            Purpose,
            Lifetime: TimeSpan.FromMinutes(15)));

        clock.Advance(TimeSpan.FromMinutes(15));

        var expiredVerify = service.Verify(issued.Token);
        Assert.False(expiredVerify.IsValid);
        Assert.Equal(UnsubscribeTokenVerificationStatus.Expired, expiredVerify.Status);
        Assert.Null(expiredVerify.Payload);

        var expiredRedeem = await service.RedeemAsync(issued.Token);
        Assert.False(expiredRedeem.IsSuccess);
        Assert.Equal(UnsubscribeRedemptionStatus.Expired, expiredRedeem.Status);
        Assert.Null(expiredRedeem.Payload);

        var tooLong = new string('a', options.MaxTokenLength + 1);
        var tooLongVerify = service.Verify(tooLong);
        Assert.False(tooLongVerify.IsValid);
        Assert.Equal(UnsubscribeTokenVerificationStatus.TooLong, tooLongVerify.Status);

        var emptyVerify = service.Verify("   ");
        Assert.False(emptyVerify.IsValid);
        Assert.Equal(UnsubscribeTokenVerificationStatus.Malformed, emptyVerify.Status);

        var notBase64Verify = service.Verify("not!valid!base64");
        Assert.False(notBase64Verify.IsValid);
        Assert.Equal(UnsubscribeTokenVerificationStatus.Malformed, notBase64Verify.Status);
    }

    [Fact]
    public void Verify_Supports_Key_Rotation_Via_PreviousKeys()
    {
        var clock = new MutableTimeProvider(BaseTime);
        var oldKey = CreateKey(10);
        var newKey = CreateKey(20);
        var scope = CreateScope("acme", "web", "marketing");

        var oldService = new UnsubscribeTokenService(new UnsubscribeTokenOptions(oldKey), clock);
        var issuedWithOldKey = oldService.Issue(new UnsubscribeTokenRequest(scope, Recipient, Purpose));

        var rotatedService = new UnsubscribeTokenService(
            new UnsubscribeTokenOptions(newKey, previousKeys: [oldKey]),
            clock);

        var verified = rotatedService.Verify(issuedWithOldKey.Token);
        Assert.True(verified.IsValid);
        Assert.Equal(issuedWithOldKey.TokenId, verified.Payload!.TokenId);
    }

    [Fact]
    public void Issue_Rejects_Invalid_Scope_Recipient_Purpose_Or_Unbounded_Lifetime()
    {
        var clock = new MutableTimeProvider(BaseTime);
        var service = new UnsubscribeTokenService(CreateOptions(), clock);
        var scope = CreateScope("acme", "web", "marketing");

        Assert.Throws<ArgumentException>(() =>
            service.Issue(new UnsubscribeTokenRequest(default, Recipient, Purpose)));

        Assert.Throws<ArgumentException>(() =>
            service.Issue(new UnsubscribeTokenRequest(scope, "invalid-email", Purpose)));

        Assert.Throws<ArgumentException>(() =>
            service.Issue(new UnsubscribeTokenRequest(scope, Recipient, "   ")));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            service.Issue(new UnsubscribeTokenRequest(scope, Recipient, Purpose, Lifetime: TimeSpan.Zero)));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            service.Issue(new UnsubscribeTokenRequest(
                scope,
                Recipient,
                Purpose,
                Lifetime: UnsubscribeTokenOptions.DefaultMaxTokenLifetime.Add(TimeSpan.FromSeconds(1)))));
    }

    private static UnsubscribeTokenOptions CreateOptions(byte seed = 42, int maxTokenLength = UnsubscribeTokenOptions.DefaultMaxTokenLength) =>
        new(CreateKey(seed), maxTokenLength: maxTokenLength);

    private static byte[] CreateKey(byte seed)
    {
        var key = new byte[UnsubscribeTokenOptions.RequiredKeySizeBytes];
        for (var i = 0; i < key.Length; i++)
        {
            key[i] = unchecked((byte)(seed + i * 7));
        }

        return key;
    }

    private static Scope CreateScope(string tenant, string app, string stream) =>
        Scope.Create(TenantId.Create(tenant), AppId.Create(app), StreamId.Create(stream));

    private sealed class MutableTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;

        public MutableTimeProvider(DateTimeOffset initialUtcNow) => _utcNow = initialUtcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }
}
