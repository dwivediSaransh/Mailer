using System;
using System.Collections.Generic;
using Mailer.Domain.Tenancy;
using Xunit;

namespace Mailer.Tests;

public sealed class TenantScopeTests
{
    private static void AssertAccepted(string value)
    {
        var tenant = TenantId.Create(value);
        var app = AppId.Create(value);
        var stream = StreamId.Create(value);

        Assert.Equal(value, tenant.Value);
        Assert.Equal(value, app.Value);
        Assert.Equal(value, stream.Value);
        Assert.Equal(value, tenant.ToString());
        Assert.Equal(value, app.ToString());
        Assert.Equal(value, stream.ToString());
        Assert.True(TenantId.TryCreate(value, out var triedTenant));
        Assert.True(AppId.TryCreate(value, out var triedApp));
        Assert.True(StreamId.TryCreate(value, out var triedStream));
        Assert.Equal(value, triedTenant.Value);
        Assert.Equal(value, triedApp.Value);
        Assert.Equal(value, triedStream.Value);
    }

    private static void AssertRejected(string? value)
    {
        Assert.False(TenantId.TryCreate(value, out var tenant));
        Assert.Equal(default, tenant);

        Assert.False(AppId.TryCreate(value, out _));
        Assert.False(StreamId.TryCreate(value, out _));

        Assert.ThrowsAny<ArgumentException>(() => TenantId.Create(value));
        Assert.ThrowsAny<ArgumentException>(() => AppId.Create(value));
        Assert.ThrowsAny<ArgumentException>(() => StreamId.Create(value));
    }

    [Theory]
    [InlineData("acme")]
    [InlineData("tenant_01")]
    [InlineData("a.b-c")]
    [InlineData("A")]
    [InlineData("0")]
    [InlineData("x1234567890")]
    public void Identifiers_AcceptWellFormedValues(string value) => AssertAccepted(value);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t")]
    [InlineData(" acme")]
    [InlineData("acme ")]
    [InlineData("acme\n")]
    [InlineData("acme\t")]
    [InlineData("acme@example.com")]
    [InlineData("acme/x")]
    [InlineData("acme:x")]
    [InlineData("acme\\x")]
    [InlineData("acme\x00")]
    [InlineData("café")]
    [InlineData("-acme")]
    [InlineData("_acme")]
    [InlineData(".acme")]
    public void Identifiers_RejectEmptyWhitespaceOrMalformedValues(string? value) => AssertRejected(value);

    [Fact]
    public void Identifiers_RejectOverLengthValues()
    {
        AssertRejected(new string('x', TenantId.MaxLength + 1));
        AssertRejected(new string('x', 129));
    }

    [Fact]
    public void Identifiers_AcceptMaximumLengthValue()
    {
        var value = new string('x', TenantId.MaxLength);
        AssertAccepted(value);
    }

    [Fact]
    public void Identifiers_Equality_IsByTypeAndValue()
    {
        Assert.Equal(TenantId.Create("acme"), TenantId.Create("acme"));
        Assert.NotEqual(TenantId.Create("acme"), TenantId.Create("ACME"));
    }

    [Fact]
    public void TenantId_Equality_IsScopedToTenantId()
    {
        var tenant = TenantId.Create("acme");
        var app = AppId.Create("acme");
        var stream = StreamId.Create("acme");

        Assert.Equal(tenant, TenantId.Create("acme"));
        Assert.Equal(tenant.GetHashCode(), TenantId.Create("acme").GetHashCode());
        Assert.NotEqual(tenant, TenantId.Create("other"));

        Assert.NotEqual((object)tenant, (object)app);
        Assert.NotEqual((object)tenant, (object)stream);
        Assert.NotEqual((object)app, (object)stream);
        Assert.False(tenant.Equals(app));
        Assert.False(tenant.Equals(stream));
    }

    [Fact]
    public void IdentifierEquality_WorksInSets()
    {
        var tenants = new HashSet<TenantId>
        {
            TenantId.Create("acme"),
            TenantId.Create("acme"),
            TenantId.Create("globex")
        };

        Assert.Equal(2, tenants.Count);
        Assert.Contains(TenantId.Create("acme"), tenants);
    }

    [Fact]
    public void Scope_PreservesItsTriple()
    {
        var scope = Scope.Create(
            TenantId.Create("acme"),
            AppId.Create("billing"),
            StreamId.Create("transactional"));

        Assert.Equal("acme", scope.Tenant.Value);
        Assert.Equal("billing", scope.App.Value);
        Assert.Equal("transactional", scope.Stream.Value);
        Assert.Equal("acme/billing/transactional", scope.ToString());
    }

    [Fact]
    public void Scope_Equality_RequiresAllThreeComponents()
    {
        var tenant = TenantId.Create("acme");
        var app = AppId.Create("billing");
        var stream = StreamId.Create("transactional");
        var same = Scope.Create(tenant, app, stream);

        Assert.Equal(same, Scope.Create(tenant, app, stream));
        Assert.Equal(same.GetHashCode(), Scope.Create(tenant, app, stream).GetHashCode());

        Assert.NotEqual(same, Scope.Create(tenant, app, StreamId.Create("marketing")));
        Assert.NotEqual(same, Scope.Create(tenant, AppId.Create("support"), stream));
        Assert.NotEqual(same, Scope.Create(TenantId.Create("globex"), app, stream));
        Assert.NotEqual(same, Scope.Create(tenant, app, StreamId.Create("transactional-other")));
    }

    [Fact]
    public void Scope_Equality_IsNotAffectedByEquivalentTextInAnotherComponent()
    {
        // Same text in every component but different types still yields different scopes:
        // the components are typed, so "acme" as tenant vs app cannot be substituted.
        var scope = Scope.Create(TenantId.Create("acme"), AppId.Create("billing"), StreamId.Create("acme"));

        Assert.NotEqual(scope, Scope.Create(TenantId.Create("billing"), AppId.Create("acme"), StreamId.Create("billing")));
    }

    [Fact]
    public void Scope_StreamAndApp_AreNotCallerOverridable()
    {
        var tenant = TenantId.Create("acme");
        var app = AppId.Create("billing");
        var stream = StreamId.Create("transactional");

        var scope = Scope.Create(tenant, app, stream);

        // Rebuilding with a different app or stream for the same tenant produces a different scope
        // that carries that other component; there is no operation that re-points an existing scope.
        Assert.NotEqual(scope, Scope.Create(tenant, AppId.Create("support"), stream));
        Assert.NotEqual(scope, Scope.Create(tenant, app, StreamId.Create("marketing")));

        var otherApp = Scope.Create(tenant, AppId.Create("support"), stream);
        Assert.Equal(AppId.Create("support"), otherApp.App);
        Assert.Equal(stream, otherApp.Stream);
        Assert.Equal(tenant, otherApp.Tenant);

        Assert.NotEqual(otherApp, Scope.Create(tenant, app, stream));
        Assert.NotEqual(scope, otherApp);
    }

    [Fact]
    public void Scope_Equality_WorksInSets()
    {
        var scopes = new HashSet<Scope>
        {
            Scope.Create(TenantId.Create("acme"), AppId.Create("billing"), StreamId.Create("transactional")),
            Scope.Create(TenantId.Create("acme"), AppId.Create("billing"), StreamId.Create("transactional")),
            Scope.Create(TenantId.Create("acme"), AppId.Create("billing"), StreamId.Create("marketing"))
        };

        Assert.Equal(2, scopes.Count);
        Assert.Contains(Scope.Create(TenantId.Create("acme"), AppId.Create("billing"), StreamId.Create("transactional")), scopes);
    }

    [Fact]
    public void Scope_Equality_WithForeignValues_IsFalse()
    {
        var scope = Scope.Create(TenantId.Create("acme"), AppId.Create("billing"), StreamId.Create("transactional"));

        Assert.False(scope.Equals((object?)null));
        Assert.False(scope.Equals((object?)TenantId.Create("acme")));
        Assert.False(scope.Equals((object?)AppId.Create("billing")));
        Assert.False(scope.Equals((object?)StreamId.Create("transactional")));
        Assert.NotEqual(scope, (object?)"acme/billing/transactional");
    }

    [Fact]
    public void Scope_RejectsInvalidComponentsAtCreation()
    {
        var tenant = TenantId.Create("acme");
        var app = AppId.Create("billing");
        var stream = StreamId.Create("transactional");

        // Default value structs carry a null component text; Scope.Create must reject each
        // one before it constructs a scope with an empty component.
        Assert.ThrowsAny<ArgumentException>(() => Scope.Create(default, app, stream));
        Assert.ThrowsAny<ArgumentException>(() => Scope.Create(tenant, default, stream));
        Assert.ThrowsAny<ArgumentException>(() => Scope.Create(tenant, app, default));

        // A fully valid triple is still accepted and preserves every component.
        var valid = Scope.Create(tenant, app, stream);
        Assert.Equal("acme", valid.Tenant.Value);
        Assert.Equal("billing", valid.App.Value);
        Assert.Equal("transactional", valid.Stream.Value);
        Assert.Equal("acme/billing/transactional", valid.ToString());
    }
}