using System;
using System.Collections.Generic;
using Mailer.Application.Intake;
using Mailer.Domain.Tenancy;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for logical sender and Reply-To ownership: a request is authorized only when
/// the sender identity exists, is explicitly verified, and is owned by exactly the request scope;
/// unknown, unverified and foreign identities are denied; From/Reply-To headers carrying CRLF or
/// other control characters are denied before any identity lookup.
/// </summary>
public sealed class SenderAuthorizationTests
{
    private static readonly Scope AcmeBillingTransactional = Scope.Create(
        TenantId.Create("acme"),
        AppId.Create("billing"),
        StreamId.Create("transactional"));

    private static readonly Scope GlobexMarketingTransactional = Scope.Create(
        TenantId.Create("globex"),
        AppId.Create("marketing"),
        StreamId.Create("transactional"));

    private static readonly SenderIdentity VerifiedAcme = SenderIdentity.Create(
        AcmeBillingTransactional,
        SenderVerificationStatus.Verified,
        "dns-dkim");

    private static readonly SenderIdentity UnverifiedAcme = SenderIdentity.Create(
        AcmeBillingTransactional,
        SenderVerificationStatus.Unverified,
        "pending-manual-review");

    private static readonly SenderIdentity VerifiedGlobex = SenderIdentity.Create(
        GlobexMarketingTransactional,
        SenderVerificationStatus.Verified,
        "dns-dkim");

    private sealed class StubLookup : ISenderIdentityLookup
    {
        private readonly Dictionary<string, SenderIdentity> _identities = new(StringComparer.Ordinal);

        public static StubLookup For(params SenderIdentity[] identities)
        {
            StubLookup lookup = new();
            foreach (SenderIdentity identity in identities)
            {
                lookup._identities[IdFor(identity)] = identity;
            }

            return lookup;
        }

        public bool TryGet(string? senderIdentityId, out SenderIdentity identity)
        {
            identity = default;
            if (senderIdentityId is null)
            {
                return false;
            }

            return _identities.TryGetValue(senderIdentityId, out identity);
        }
    }

    private static StubLookup LookupFor(params SenderIdentity[] identities) => StubLookup.For(identities);

    private static string IdFor(SenderIdentity identity) =>
        identity.Scope.ToString() + ":" + identity.VerificationMethod;

    private static SenderAuthorizationResult Authorize(
        string? senderIdentityId,
        Scope scope,
        ISenderIdentityLookup lookup,
        string? from = null,
        string? replyTo = null)
        => SenderAuthorization.Authorize(senderIdentityId, scope, lookup, from, replyTo);

    [Fact]
    public void Authorize_AcceptsVerifiedSenderOwnedByRequestScope()
    {
        SenderAuthorizationResult result = Authorize(
            IdFor(VerifiedAcme),
            AcmeBillingTransactional,
            LookupFor(VerifiedAcme));

        Assert.True(result.IsAuthorized);
        Assert.Equal(SenderAuthorizationStatus.Authorized, result.Status);
        Assert.Equal(VerifiedAcme, result.Sender);
        Assert.Equal(string.Empty, result.Reason);
    }

    [Fact]
    public void Authorize_RejectsUnknownSenderIdentity()
    {
        SenderAuthorizationResult result = Authorize(
            "does-not-exist",
            AcmeBillingTransactional,
            LookupFor(VerifiedAcme));

        Assert.False(result.IsAuthorized);
        Assert.Equal(SenderAuthorizationStatus.UnknownSender, result.Status);
        Assert.Null(result.Sender);
    }

    [Fact]
    public void Authorize_RejectsUnverifiedSenderInOwnScope()
    {
        SenderAuthorizationResult result = Authorize(
            IdFor(UnverifiedAcme),
            AcmeBillingTransactional,
            LookupFor(UnverifiedAcme));

        Assert.False(result.IsAuthorized);
        Assert.Equal(SenderAuthorizationStatus.UnverifiedSender, result.Status);
        Assert.Null(result.Sender);
    }

    [Fact]
    public void Authorize_RejectsVerifiedSenderFromForeignScope()
    {
        SenderAuthorizationResult result = Authorize(
            IdFor(VerifiedGlobex),
            AcmeBillingTransactional,
            LookupFor(VerifiedGlobex));

        Assert.False(result.IsAuthorized);
        Assert.Equal(SenderAuthorizationStatus.ForeignSender, result.Status);
        Assert.Null(result.Sender);
    }

    [Fact]
    public void Authorize_RejectsVerifiedSenderFromForeignStream()
    {
        Scope foreignStream = Scope.Create(
            TenantId.Create("acme"),
            AppId.Create("billing"),
            StreamId.Create("marketing"));

        SenderIdentity sender = SenderIdentity.Create(
            foreignStream,
            SenderVerificationStatus.Verified,
            "dns-dkim");

        SenderAuthorizationResult result = Authorize(
            IdFor(sender),
            AcmeBillingTransactional,
            LookupFor(sender));

        Assert.False(result.IsAuthorized);
        Assert.Equal(SenderAuthorizationStatus.ForeignSender, result.Status);
    }

    [Theory]
    [InlineData("From")]
    [InlineData("Reply-To")]
    public void Authorize_RejectsHeaderContainingCrlf(string header)
    {
        string injected = "a@acme.test\r\nBcc: attacker@evil.test";
        string? headerValue = header == "From" ? injected : null;
        string? replyTo = header == "Reply-To" ? injected : null;

        SenderAuthorizationResult result = Authorize(
            IdFor(VerifiedAcme),
            AcmeBillingTransactional,
            LookupFor(VerifiedAcme),
            from: headerValue,
            replyTo: replyTo);

        Assert.False(result.IsAuthorized);
        Assert.Equal(SenderAuthorizationStatus.InvalidHeader, result.Status);
        Assert.Null(result.Sender);
    }

    [Theory]
    [InlineData("\r\n")]
    [InlineData("\n")]
    [InlineData("\r")]
    public void Authorize_RejectsHeaderContainingCrOrLfAlone(string crlf)
    {
        string value = "a@acme.test" + crlf + "Bcc: attacker@evil.test";

        SenderAuthorizationResult result = Authorize(
            IdFor(VerifiedAcme),
            AcmeBillingTransactional,
            LookupFor(VerifiedAcme),
            from: value);

        Assert.False(result.IsAuthorized);
        Assert.Equal(SenderAuthorizationStatus.InvalidHeader, result.Status);
    }

    [Fact]
    public void Authorize_RejectsHeaderContainingControlCharacter()
    {
        SenderAuthorizationResult result = Authorize(
            IdFor(VerifiedAcme),
            AcmeBillingTransactional,
            LookupFor(VerifiedAcme),
            replyTo: "a@acme.test\u0000Bcc: attacker@evil.test");

        Assert.False(result.IsAuthorized);
        Assert.Equal(SenderAuthorizationStatus.InvalidHeader, result.Status);
    }

    [Fact]
    public void Authorize_RejectsBlankOrMissingSenderIdentityId()
    {
        Assert.Equal(
            SenderAuthorizationStatus.InvalidHeader,
            Authorize(null, AcmeBillingTransactional, LookupFor(VerifiedAcme)).Status);

        Assert.Equal(
            SenderAuthorizationStatus.InvalidHeader,
            Authorize("   ", AcmeBillingTransactional, LookupFor(VerifiedAcme)).Status);
    }

    [Fact]
    public void Authorize_RejectsHeaderOverBound()
    {
        string tooLong = new string('a', SenderAuthorization.MaxHeaderValueLength + 1) + "@acme.test";

        SenderAuthorizationResult result = Authorize(
            IdFor(VerifiedAcme),
            AcmeBillingTransactional,
            LookupFor(VerifiedAcme),
            from: tooLong);

        Assert.False(result.IsAuthorized);
        Assert.Equal(SenderAuthorizationStatus.InvalidHeader, result.Status);
    }

    [Fact]
    public void Authorize_AllowsHeaderAtBoundWithoutControlCharacters()
    {
        string atBound = new string('a', SenderAuthorization.MaxHeaderValueLength - "@acme.test".Length)
            + "@acme.test";

        Assert.Equal(SenderAuthorization.MaxHeaderValueLength, atBound.Length);

        SenderAuthorizationResult result = Authorize(
            IdFor(VerifiedAcme),
            AcmeBillingTransactional,
            LookupFor(VerifiedAcme),
            from: atBound);

        Assert.True(result.IsAuthorized);
    }

    [Fact]
    public void Authorize_DoesNotTrustSenderIdentifiersOutsideLookup()
    {
        // A second scope's verified sender must not be authorized by scope equality alone, and the
        // lookup must be the only source of identity facts.
        StubLookup lookup = LookupFor(VerifiedAcme);

        SenderAuthorizationResult result = Authorize(
            IdFor(VerifiedGlobex),
            AcmeBillingTransactional,
            lookup);

        Assert.Equal(SenderAuthorizationStatus.UnknownSender, result.Status);
        Assert.Null(result.Sender);
    }

    [Fact]
    public void Authorize_TrimsSurroundingWhitespaceAroundIdentityId()
    {
        SenderAuthorizationResult result = Authorize(
            "  " + IdFor(VerifiedAcme) + "  ",
            AcmeBillingTransactional,
            LookupFor(VerifiedAcme));

        Assert.True(result.IsAuthorized);
    }
}