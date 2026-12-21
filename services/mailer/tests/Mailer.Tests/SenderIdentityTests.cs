using System;
using System.Collections.Generic;
using Mailer.Domain.Tenancy;
using Xunit;

namespace Mailer.Tests;

public sealed class SenderIdentityTests
{
    private static Scope CreateScope() => Scope.Create(
        TenantId.Create("acme"),
        AppId.Create("billing"),
        StreamId.Create("transactional"));

    private static SenderIdentity CreateVerified() => SenderIdentity.Create(
        CreateScope(),
        SenderVerificationStatus.Verified,
        "dns.dkim");

    [Fact]
    public void SenderIdentity_AcceptsExplicitVerifiedIdentity()
    {
        var identity = CreateVerified();

        Assert.Equal("acme", identity.Scope.Tenant.Value);
        Assert.Equal("billing", identity.Scope.App.Value);
        Assert.Equal("transactional", identity.Scope.Stream.Value);
        Assert.Equal("acme/billing/transactional", identity.Scope.ToString());
        Assert.Equal(SenderVerificationStatus.Verified, identity.Verification);
        Assert.Equal("dns.dkim", identity.VerificationMethod);
        Assert.True(identity.IsVerified);
        Assert.Equal("acme/billing/transactional (Verified/dns.dkim)", identity.ToString());
    }

    [Fact]
    public void SenderIdentity_ReportsUnverifiedStateExplicitly()
    {
        var identity = SenderIdentity.Create(
            CreateScope(),
            SenderVerificationStatus.Unverified,
            "manual-review");

        Assert.Equal(SenderVerificationStatus.Unverified, identity.Verification);
        Assert.Equal("manual-review", identity.VerificationMethod);
        Assert.False(identity.IsVerified);
        Assert.Equal("acme/billing/transactional (Unverified/manual-review)", identity.ToString());
    }

    [Fact]
    public void SenderIdentity_DistinguishesEveryScopeComponent()
    {
        var baseIdentity = CreateVerified();
        var tenant = TenantId.Create("acme");
        var app = AppId.Create("billing");
        var stream = StreamId.Create("transactional");

        Assert.NotEqual(
            baseIdentity,
            SenderIdentity.Create(Scope.Create(tenant, app, StreamId.Create("marketing")),
                SenderVerificationStatus.Verified, "dns.dkim"));
        Assert.NotEqual(
            baseIdentity,
            SenderIdentity.Create(Scope.Create(tenant, AppId.Create("support"), stream),
                SenderVerificationStatus.Verified, "dns.dkim"));
        Assert.NotEqual(
            baseIdentity,
            SenderIdentity.Create(Scope.Create(TenantId.Create("globex"), app, stream),
                SenderVerificationStatus.Verified, "dns.dkim"));

        // The same scope text in different components is still a different scope.
        Assert.NotEqual(
            baseIdentity,
            SenderIdentity.Create(Scope.Create(tenant, AppId.Create("transactional"), stream),
                SenderVerificationStatus.Verified, "dns.dkim"));
    }

    [Fact]
    public void SenderIdentity_DistinguishesVerificationAndMethod()
    {
        var scope = CreateScope();

        Assert.NotEqual(
            SenderIdentity.Create(scope, SenderVerificationStatus.Verified, "dns.dkim"),
            SenderIdentity.Create(scope, SenderVerificationStatus.Unverified, "dns.dkim"));
        Assert.NotEqual(
            SenderIdentity.Create(scope, SenderVerificationStatus.Verified, "dns.dkim"),
            SenderIdentity.Create(scope, SenderVerificationStatus.Verified, "spf"));
    }

    [Fact]
    public void SenderIdentity_AcceptsMaximumVerificationMethodLength()
    {
        var method = new string('d', SenderIdentity.MaxVerificationMethodLength);

        var identity = SenderIdentity.Create(CreateScope(), SenderVerificationStatus.Verified, method);

        Assert.Equal(method, identity.VerificationMethod);
        Assert.True(identity.IsVerified);
    }

    [Fact]
    public void SenderIdentity_RejectsDefaultScope()
    {
        Assert.ThrowsAny<ArgumentException>(() => SenderIdentity.Create(
            default(Scope),
            SenderVerificationStatus.Verified,
            "dns.dkim"));
        Assert.False(SenderIdentity.TryCreate(
            default(Scope),
            SenderVerificationStatus.Verified,
            "dns.dkim",
            out _));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t")]
    [InlineData("dkim\n")]
    [InlineData("dkim\r\n")]
    [InlineData("dkim\x00")]
    [InlineData("dkim avec accent")]
    [InlineData("dkim@acme")]
    public void SenderIdentity_RejectsMalformedVerificationMethod(string method)
    {
        Assert.False(SenderIdentity.TryCreate(CreateScope(), SenderVerificationStatus.Verified, method, out _));
        Assert.ThrowsAny<ArgumentException>(() => SenderIdentity.Create(
            CreateScope(),
            SenderVerificationStatus.Verified,
            method));
    }

    [Fact]
    public void SenderIdentity_RejectsNullVerificationMethod()
    {
        Assert.ThrowsAny<ArgumentException>(() => SenderIdentity.Create(
            CreateScope(),
            SenderVerificationStatus.Verified,
            null));
        Assert.False(SenderIdentity.TryCreate(
            CreateScope(),
            SenderVerificationStatus.Verified,
            null,
            out _));
    }

    [Fact]
    public void SenderIdentity_RejectsOverLongVerificationMethod()
    {
        var tooLong = new string('d', SenderIdentity.MaxVerificationMethodLength + 1);

        Assert.False(SenderIdentity.TryCreate(CreateScope(), SenderVerificationStatus.Verified, tooLong, out _));
        Assert.ThrowsAny<ArgumentException>(() => SenderIdentity.Create(
            CreateScope(),
            SenderVerificationStatus.Verified,
            tooLong));
    }

    [Fact]
    public void SenderIdentity_RejectsUnknownVerificationStatus()
    {
        var unknown = (SenderVerificationStatus)99;

        Assert.False(SenderIdentity.TryCreate(CreateScope(), unknown, "dns.dkim", out _));
        Assert.ThrowsAny<ArgumentException>(() => SenderIdentity.Create(
            CreateScope(),
            unknown,
            "dns.dkim"));
    }

    [Fact]
    public void SenderIdentity_Equality_IsStructural()
    {
        var first = CreateVerified();
        var second = SenderIdentity.Create(CreateScope(), SenderVerificationStatus.Verified, "dns.dkim");

        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
    }

    [Fact]
    public void SenderIdentity_WorksInSets()
    {
        var identities = new HashSet<SenderIdentity>
        {
            CreateVerified(),
            SenderIdentity.Create(CreateScope(), SenderVerificationStatus.Verified, "dns.dkim"),
            SenderIdentity.Create(CreateScope(), SenderVerificationStatus.Unverified, "dns.dkim")
        };

        Assert.Equal(2, identities.Count);
        Assert.Contains(CreateVerified(), identities);
        Assert.DoesNotContain(
            SenderIdentity.Create(CreateScope(), SenderVerificationStatus.Verified, "spf"),
            identities);
    }

    [Fact]
    public void SenderIdentity_DefaultValueIsNotAValidIdentity()
    {
        var defaultValue = default(SenderIdentity);

        Assert.Null(defaultValue.VerificationMethod);
        Assert.Equal(default(Scope), defaultValue.Scope);
        Assert.Equal(SenderVerificationStatus.Unverified, defaultValue.Verification);
        Assert.False(defaultValue.IsVerified);
    }

    [Fact]
    public void DomainIdentity_StoresExplicitIdentityAndTimestamp()
    {
        var id = Guid.NewGuid();
        var createdAt = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(5));
        var identity = CreateVerified();

        var record = DomainIdentity.Create(id, identity, createdAt);

        Assert.Equal(id, record.Id);
        Assert.Equal(identity, record.Identity);
        Assert.Equal(createdAt, record.CreatedAt);
        Assert.Equal($"{id}: {identity}", record.ToString());
    }

    [Fact]
    public void DomainIdentity_RejectsDefaultIdentifierIdentityOrTimestamp()
    {
        var identity = CreateVerified();
        var createdAt = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(5));

        Assert.ThrowsAny<ArgumentException>(() => DomainIdentity.Create(Guid.Empty, identity, createdAt));
        Assert.ThrowsAny<ArgumentException>(() => DomainIdentity.Create(Guid.NewGuid(), default(SenderIdentity), createdAt));
        Assert.ThrowsAny<ArgumentException>(() => DomainIdentity.Create(Guid.NewGuid(), identity, default));

        // A fully explicit record is still accepted and preserves every part.
        var valid = DomainIdentity.Create(Guid.NewGuid(), identity, createdAt);
        Assert.NotEqual(Guid.Empty, valid.Id);
        Assert.Equal(identity, valid.Identity);
        Assert.Equal(createdAt, valid.CreatedAt);
    }
}