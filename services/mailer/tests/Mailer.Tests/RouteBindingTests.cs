using System;
using System.Linq;
using System.Reflection;
using Mailer.Domain.Routing;
using Mailer.Domain.Tenancy;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused tests for immutable route and identity bindings (MLR-0061). Local fixture only: no
/// live transport, SES, SMTP server, database or real recipient is used. Every assertion pins
/// one rule: a binding pins version, tenant/app/stream scope, sender identity and transport
/// instance; only an enabled, verified route with a credential reference (never a secret value)
/// is allowed; a registry resolves exactly one adapter and refuses zero matches, ambiguity and
/// unsafe routes.
/// </summary>
public sealed class RouteBindingTests
{
    private const string TenantText = "tenant_local_fixture";
    private const string AppText = "app_local_fixture";
    private const string StreamText = "stream_local_fixture";
    private const string VersionText = "vision-tx-r1";
    private const string SecondVersionText = "vision-tx-r2";
    private const string TransportKey = "ses-v2";
    private const string InstanceId = "ses-account-region-1";
    private const string SecretRef = "vault/vision/ses";
    private const string OptionsRef = "ses/vision";
    private const string VerificationMethod = "dkim-dns";

    private static Scope TenantScope() => Scope.Create(
        TenantId.Create(TenantText),
        AppId.Create(AppText),
        StreamId.Create(StreamText));

    private static SenderIdentity VerifiedIdentity() =>
        SenderIdentity.Create(
            TenantScope(),
            SenderVerificationStatus.Verified,
            VerificationMethod);

    private static RouteVersion Version(
        string? id = null,
        Scope? scope = null,
        SenderIdentity? identity = null,
        string transportKey = TransportKey,
        string instanceId = InstanceId,
        string secretRef = SecretRef,
        string optionsRef = OptionsRef,
        int maxRecipients = 50,
        int maxPayloadBytes = 1024 * 1024,
        RouteVerificationState verification = RouteVerificationState.Verified,
        bool isEnabled = true) =>
        RouteVersion.Create(
            RouteVersionId.Create(id ?? VersionText),
            scope ?? TenantScope(),
            identity ?? VerifiedIdentity(),
            transportKey,
            instanceId,
            secretRef,
            optionsRef,
            RouteLimits.Create(maxRecipients, maxPayloadBytes),
            verification,
            isEnabled);

    [Fact]
    public void Binding_Pins_Version_Scope_Identity_And_Instance()
    {
        var version = Version();
        var binding = RouteBinding.Create(version);

        Assert.Equal(RouteVersionId.Create(VersionText), binding.RouteVersionId);
        Assert.Equal(TenantScope(), binding.Scope);
        Assert.Equal(VerifiedIdentity(), binding.Identity);
        Assert.Equal(TransportKey, binding.TransportKey);
        Assert.Equal(InstanceId, binding.InstanceId);
        Assert.Equal(SecretRef, binding.SecretRef);
        Assert.Equal(version.Limits, binding.Version.Limits);
    }

    [Fact]
    public void Binding_ToString_Omits_Credential_Reference()
    {
        var text = RouteBinding.Create(Version()).ToString();

        Assert.Contains(VersionText, text);
        Assert.Contains(InstanceId, text);
        Assert.DoesNotContain(SecretRef, text);
        Assert.DoesNotContain("vault/", text);
    }

    [Fact]
    public void RouteVersion_ToString_Omits_Credential_Reference()
    {
        var text = Version().ToString();

        Assert.Contains(VersionText, text);
        Assert.DoesNotContain(SecretRef, text);
    }

    [Fact]
    public void Enabled_Verified_Route_Is_Allowed_With_Its_Single_Adapter()
    {
        var decision = RouteBindingRegistry.Resolve(
            new[] { Version() },
            TenantScope(),
            VerifiedIdentity());

        Assert.True(decision.IsAllowed);
        Assert.Empty(decision.Denials);
        Assert.NotNull(decision.Route);
        Assert.Equal(RouteVersionId.Create(VersionText), decision.Route!.Id);
        Assert.Equal(InstanceId, decision.Route!.InstanceId);
        Assert.Equal(TransportKey, decision.Route!.TransportKey);
    }

    [Fact]
    public void Registry_Selects_The_Single_Matching_Route_Not_Another_Scope()
    {
        var otherScope = Scope.Create(
            TenantId.Create("tenant_other_fixture"),
            AppId.Create(AppText),
            StreamId.Create(StreamText));
        var versions = new[]
        {
            Version(id: "vision-tx-r9", scope: otherScope, instanceId: "other-instance-1"),
            Version()
        };

        var decision = RouteBindingRegistry.Resolve(versions, TenantScope(), VerifiedIdentity());

        Assert.True(decision.IsAllowed);
        Assert.NotNull(decision.Route);
        Assert.Equal(RouteVersionId.Create(VersionText), decision.Route!.Id);
        Assert.Equal(InstanceId, decision.Route!.InstanceId);
        Assert.NotEqual("other-instance-1", decision.Route!.InstanceId);
    }

    [Fact]
    public void Disabled_Route_Is_Denied()
    {
        var decision = RouteBindingRegistry.Resolve(
            new[] { Version(isEnabled: false) },
            TenantScope(),
            VerifiedIdentity());

        Assert.False(decision.IsAllowed);
        Assert.Contains(RouteBindingDenial.Disabled, decision.Denials);
        Assert.Null(decision.Route);
    }

    [Fact]
    public void Unverified_Route_Is_Denied()
    {
        var decision = RouteBindingRegistry.Resolve(
            new[] { Version(verification: RouteVerificationState.Unverified) },
            TenantScope(),
            VerifiedIdentity());

        Assert.False(decision.IsAllowed);
        Assert.Contains(RouteBindingDenial.Unverified, decision.Denials);
    }

    [Fact]
    public void Suspended_Route_Is_Denied()
    {
        var decision = RouteBindingRegistry.Resolve(
            new[] { Version(verification: RouteVerificationState.Suspended) },
            TenantScope(),
            VerifiedIdentity());

        Assert.False(decision.IsAllowed);
        Assert.Contains(RouteBindingDenial.Suspended, decision.Denials);
    }

    [Fact]
    public void Registry_Denies_When_No_Route_Matches_The_Scope()
    {
        var otherApp = AppId.Create("app_other_fixture");
        var decision = RouteBindingRegistry.Resolve(
            new[] { Version() },
            Scope.Create(TenantId.Create(TenantText), otherApp, StreamId.Create(StreamText)),
            VerifiedIdentity());

        Assert.False(decision.IsAllowed);
        Assert.Contains(RouteBindingDenial.NotFound, decision.Denials);
        Assert.Null(decision.Route);
    }

    [Fact]
    public void Registry_Denies_When_No_Route_Matches_The_Identity()
    {
        var unverifiedIdentity = SenderIdentity.Create(
            TenantScope(),
            SenderVerificationStatus.Unverified,
            VerificationMethod);

        var decision = RouteBindingRegistry.Resolve(
            new[] { Version(identity: VerifiedIdentity()) },
            TenantScope(),
            unverifiedIdentity);

        Assert.False(decision.IsAllowed);
        Assert.Contains(RouteBindingDenial.NotFound, decision.Denials);
    }

    [Fact]
    public void Registry_Denies_Ambiguous_Matches_Instead_Of_Choosing_One()
    {
        var versions = new[]
        {
            Version(id: VersionText, instanceId: InstanceId),
            Version(id: SecondVersionText, instanceId: "second-instance-2")
        };

        var decision = RouteBindingRegistry.Resolve(versions, TenantScope(), VerifiedIdentity());

        Assert.False(decision.IsAllowed);
        Assert.Contains(RouteBindingDenial.Ambiguous, decision.Denials);
        Assert.Null(decision.Route);
    }

    [Fact]
    public void Registry_Denies_Default_Scope_And_Default_Identity()
    {
        Assert.Contains(
            RouteBindingDenial.ScopeNotPinned,
            RouteBindingRegistry.Resolve(new[] { Version() }, default(Scope), VerifiedIdentity()).Denials);

        Assert.Contains(
            RouteBindingDenial.IdentityNotPinned,
            RouteBindingRegistry.Resolve(new[] { Version() }, TenantScope(), default(SenderIdentity)).Denials);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("vision tx r1")]
    [InlineData("vision.tx-r1.")]
    public void RouteVersion_Rejects_Malformed_Ids(string? id)
    {
        Assert.False(RouteVersionId.TryCreate(id, out var created));
        Assert.Equal(default(RouteVersionId), created);
    }

    [Fact]
    public void RouteVersion_Rejects_Default_Scope_Identity_And_Id()
    {
        Assert.Throws<ArgumentException>(() =>
            RouteVersion.Create(
                default(RouteVersionId),
                TenantScope(),
                VerifiedIdentity(),
                TransportKey,
                InstanceId,
                SecretRef,
                OptionsRef,
                RouteLimits.Create(1, 1),
                RouteVerificationState.Verified,
                true));

        Assert.Throws<ArgumentException>(() =>
            RouteVersion.Create(
                RouteVersionId.Create(VersionText),
                default(Scope),
                VerifiedIdentity(),
                TransportKey,
                InstanceId,
                SecretRef,
                OptionsRef,
                RouteLimits.Create(1, 1),
                RouteVerificationState.Verified,
                true));

        Assert.Throws<ArgumentException>(() =>
            RouteVersion.Create(
                RouteVersionId.Create(VersionText),
                TenantScope(),
                default(SenderIdentity),
                TransportKey,
                InstanceId,
                SecretRef,
                OptionsRef,
                RouteLimits.Create(1, 1),
                RouteVerificationState.Verified,
                true));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("vault / vision")]
    [InlineData("vault/vision ses")]
    [InlineData("ses/vision\x00")]
    public void RouteVersion_Rejects_Malformed_Credential_And_Options_References(string badReference)
    {
        Assert.Throws<ArgumentException>(() => Version(secretRef: badReference));

        Assert.Throws<ArgumentException>(() => Version(optionsRef: badReference));
    }

    [Fact]
    public void RouteVersion_Rejects_Options_Ref_Used_As_Credential_Reference()
    {
        Assert.Throws<ArgumentException>(() =>
            Version(secretRef: OptionsRef, optionsRef: OptionsRef));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void RouteLimits_Rejects_Non_Positive_Bounds(int bound)
    {
        Assert.Throws<ArgumentException>(() => RouteLimits.Create(bound, 1024));
        Assert.Throws<ArgumentException>(() => RouteLimits.Create(50, bound));
    }

    [Fact]
    public void Bindings_And_Versions_Are_Immutable()
    {
        var writable = typeof(RouteVersion)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanWrite)
            .Concat(
                typeof(RouteBinding)
                    .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                    .Where(p => p.CanWrite))
            .ToArray();

        Assert.Empty(writable);

        var id = typeof(RouteVersionId)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Single(p => p.Name == "Value");
        Assert.False(id.CanWrite);
    }

    [Fact]
    public void Equal_Versions_Are_Value_Equal_And_Different_Versions_Are_Not()
    {
        Assert.Equal(Version(), Version());
        Assert.NotEqual(Version(id: VersionText), Version(id: SecondVersionText));
        Assert.Equal(Version().GetHashCode(), Version().GetHashCode());
    }
}