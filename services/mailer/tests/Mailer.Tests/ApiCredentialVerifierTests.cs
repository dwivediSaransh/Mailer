using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Mailer.Application.Security;
using Mailer.Domain.Security;
using Mailer.Domain.Tenancy;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for the hashed API credential verifier: constant-time digest matching,
/// expiry and revocation boundaries, and the absence of raw key material in storage/results.
/// </summary>
public sealed class ApiCredentialVerifierTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.FromHours(5));

    private static Scope CreateScope() => Scope.Create(
        TenantId.Create("acme"),
        AppId.Create("billing"),
        StreamId.Create("transactional"));

    private static ApiCredential CreateCredential(
        string rawKey,
        DateTimeOffset? expiresAt = null,
        DateTimeOffset? revokedAt = null)
        => ApiCredential.Create(Guid.NewGuid(), CreateScope(), rawKey, expiresAt, revokedAt);

    private static string ExpectedHash(string rawKey)
    {
        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(rawKey));
        return Convert.ToHexString(digest).ToLowerInvariant();
    }

    [Fact]
    public void Verify_AcceptsMatchingKeyAndReturnsServerDerivedScope()
    {
        const string rawKey = "test-key-0001";
        var credential = CreateCredential(rawKey);

        var result = new ApiCredentialVerifier().Verify(credential, rawKey, Now);

        Assert.Equal(ApiCredentialStatus.Valid, result.Status);
        Assert.True(result.IsValid);
        Assert.Equal(CreateScope(), result.Scope);
    }

    [Fact]
    public void Verify_RejectsDifferentKey()
    {
        var credential = CreateCredential("test-key-0001");

        var result = new ApiCredentialVerifier().Verify(credential, "test-key-0002", Now);

        Assert.Equal(ApiCredentialStatus.Invalid, result.Status);
        Assert.False(result.IsValid);
        Assert.Null(result.Scope);
    }

    [Fact]
    public void Verify_RejectsNullAndEmptyKeys()
    {
        var credential = CreateCredential("test-key-0001");
        var verifier = new ApiCredentialVerifier();

        Assert.Equal(ApiCredentialStatus.Invalid, verifier.Verify(credential, null, Now).Status);
        Assert.Equal(ApiCredentialStatus.Invalid, verifier.Verify(credential, string.Empty, Now).Status);
    }

    [Fact]
    public void Verify_IsCaseSensitive()
    {
        var credential = CreateCredential("test-key-0001");

        var result = new ApiCredentialVerifier().Verify(credential, "TEST-KEY-0001", Now);

        Assert.Equal(ApiCredentialStatus.Invalid, result.Status);
    }

    [Fact]
    public void Verify_ReportsExpiredCredentialOnlyWhenKeyMatches()
    {
        var credential = CreateCredential("test-key-0001", expiresAt: Now.AddSeconds(-1));
        var verifier = new ApiCredentialVerifier();

        Assert.Equal(ApiCredentialStatus.Expired, verifier.Verify(credential, "test-key-0001", Now).Status);
        Assert.Equal(ApiCredentialStatus.Invalid, verifier.Verify(credential, "test-key-0002", Now).Status);
    }

    [Fact]
    public void Verify_ExpiryIsInclusiveAtTheExactTimestamp()
    {
        var credential = CreateCredential("test-key-0001", expiresAt: Now);

        var result = new ApiCredentialVerifier().Verify(credential, "test-key-0001", Now);

        Assert.Equal(ApiCredentialStatus.Expired, result.Status);
    }

    [Fact]
    public void Verify_ReportsRevokedCredentialOnlyWhenKeyMatches()
    {
        var credential = CreateCredential("test-key-0001", revokedAt: Now.AddSeconds(-1));
        var verifier = new ApiCredentialVerifier();

        Assert.Equal(ApiCredentialStatus.Revoked, verifier.Verify(credential, "test-key-0001", Now).Status);
        Assert.Equal(ApiCredentialStatus.Invalid, verifier.Verify(credential, "test-key-0002", Now).Status);
    }

    [Fact]
    public void Verify_ReportsValidBeforeRevocationTimestamp()
    {
        var credential = CreateCredential("test-key-0001", revokedAt: Now.AddSeconds(1));

        var result = new ApiCredentialVerifier().Verify(credential, "test-key-0001", Now);

        Assert.Equal(ApiCredentialStatus.Valid, result.Status);
    }

    [Fact]
    public void Verify_NullCredentialIsInvalid()
    {
        var result = new ApiCredentialVerifier().Verify(null, "test-key-0001", Now);

        Assert.Equal(ApiCredentialStatus.Invalid, result.Status);
        Assert.Null(result.Scope);
    }

    [Fact]
    public void ApiCredential_StoresOnlyTheDigestAndNeverTheRawKey()
    {
        const string rawKey = "test-key-0001";
        var credential = CreateCredential(rawKey);

        Assert.Equal(ExpectedHash(rawKey), credential.KeyHash);
        Assert.Equal(ApiCredential.KeyHashLength, credential.KeyHash.Length);
        Assert.NotEqual(rawKey, credential.KeyHash);
        Assert.True(credential.MatchesKey(rawKey));
        Assert.False(credential.MatchesKey("test-key-0002"));
        Assert.DoesNotContain(rawKey, credential.ToString());
        Assert.DoesNotContain(rawKey, credential.KeyHash);
    }

    [Fact]
    public void ApiCredential_HashIsDeterministicAndKeySpecific()
    {
        var first = CreateCredential("test-key-0001");
        var second = CreateCredential("test-key-0001");

        Assert.Equal(first.KeyHash, second.KeyHash);
        Assert.NotEqual(first.KeyHash, CreateCredential("test-key-0002").KeyHash);
    }

    [Fact]
    public void VerificationResult_DoesNotContainThePresentedKey()
    {
        const string rawKey = "test-key-0001";
        var credential = CreateCredential(rawKey);

        var result = new ApiCredentialVerifier().Verify(credential, rawKey, Now);

        Assert.Equal(ApiCredentialStatus.Valid, result.Status);
        Assert.DoesNotContain(rawKey, result.ToString());
        Assert.DoesNotContain(result.GetType().GetProperties(), property =>
            property.Name.Contains("Key", StringComparison.OrdinalIgnoreCase)
            || property.Name.Contains("Secret", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ApiCredential_RejectsEmptyKeyAndDefaultIdentityOrScope()
    {
        Assert.ThrowsAny<ArgumentException>(() => ApiCredential.Create(Guid.NewGuid(), CreateScope(), string.Empty));
        Assert.ThrowsAny<ArgumentException>(() => ApiCredential.Create(Guid.Empty, CreateScope(), "test-key-0001"));
        Assert.ThrowsAny<ArgumentException>(() => ApiCredential.Create(Guid.NewGuid(), default(Scope), "test-key-0001"));
        Assert.ThrowsAny<ArgumentException>(() => ApiCredential.Create(
            Guid.NewGuid(),
            CreateScope(),
            "test-key-0001",
            revokedAt: default(DateTimeOffset)));
    }

    [Fact]
    public void ApiCredential_RejectsOversizedKey()
    {
        var tooLong = new string('a', ApiCredential.MaxRawKeyLength + 1);

        Assert.ThrowsAny<ArgumentException>(() => CreateCredential(tooLong));
    }

    [Fact]
    public void ApiCredential_HonoursOptionalExpiryAndNoExpiry()
    {
        var noExpiry = CreateCredential("test-key-0001");
        Assert.Null(noExpiry.ExpiresAt);
        Assert.False(noExpiry.IsExpiredAt(Now.AddYears(100)));

        var expiring = CreateCredential("test-key-0001", expiresAt: Now.AddMinutes(-1));
        Assert.True(expiring.IsExpiredAt(Now));
        Assert.False(expiring.IsExpiredAt(Now.AddMinutes(-2)));
    }

    [Fact]
    public void ApiCredential_HonoursRevocationTimestamp()
    {
        var revoked = CreateCredential("test-key-0001", revokedAt: Now.AddMinutes(-1));

        Assert.True(revoked.IsRevokedAt(Now));
        Assert.False(revoked.IsRevokedAt(Now.AddMinutes(-2)));
    }
}