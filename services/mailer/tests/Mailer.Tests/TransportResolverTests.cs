using System;
using Mailer.Application.Routing;
using Mailer.Domain.Routing;
using Mailer.Domain.Tenancy;
using Mailer.Ports;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused tests for MLR-0062 registry lookup and capability validation. Local fixture only: no
/// live transport, SES, SMTP server, database or real recipient is used. Every assertion pins one
/// rule: the registry resolves exactly one immutable version for the requested scope and identity;
/// only an enabled, verified, reference-complete route whose transport instance explicitly supports
/// submission is allowed; and a denied route never falls back to another transport or to a
/// caller-chosen provider.
/// </summary>
public sealed class TransportResolverTests
{
    private const string TenantText = "tenant_local_fixture";
    private const string AppText = "app_local_fixture";
    private const string StreamText = "stream_local_fixture";
    private const string VersionText = "vision-tx-r1";
    private const string OtherVersionText = "vision-tx-r2";
    private const string TransportKey = "ses-v2";
    private const string InstanceId = "ses-account-region-1";
    private const string OtherInstanceId = "ses-account-region-2";
    private const string SecretRef = "vault/vision/ses";
    private const string OptionsRef = "ses/vision";
    private const string VerificationMethod = "dkim-dns";

    private static Scope TenantScope() => Scope.Create(
        TenantId.Create(TenantText),
        AppId.Create(AppText),
        StreamId.Create(StreamText));

    private static SenderIdentity VerifiedIdentity() =>
        SenderIdentity.Create(TenantScope(), SenderVerificationStatus.Verified, VerificationMethod);

    private static SenderIdentity OtherVerifiedIdentity() =>
        SenderIdentity.Create(TenantScope(), SenderVerificationStatus.Verified, "dkim-dns-alt");

    private static RouteVersion Version(
        string id = VersionText,
        string instanceId = InstanceId,
        SenderIdentity? identity = null,
        RouteVerificationState verification = RouteVerificationState.Verified,
        bool isEnabled = true) =>
        RouteVersion.Create(
            RouteVersionId.Create(id),
            TenantScope(),
            identity ?? VerifiedIdentity(),
            TransportKey,
            instanceId,
            SecretRef,
            OptionsRef,
            RouteLimits.Create(50, 1024 * 1024),
            verification,
            isEnabled);

    private static TransportCapabilities Report(
        string instanceId,
        TransportCapabilityState submitState,
        string? submitReason = null) =>
        new()
        {
            TransportInstanceId = instanceId,
            Capabilities =
            [
                new TransportCapability
                {
                    Name = TransportCapabilities.KnownCapabilityNames.Submit,
                    State = submitState,
                    Reason = submitState == TransportCapabilityState.Supported
                        ? null
                        : submitReason ?? "not supported by this fixture"
                },
                new TransportCapability
                {
                    Name = TransportCapabilities.KnownCapabilityNames.BatchSubmit,
                    State = TransportCapabilityState.Unsupported,
                    Reason = "fixture does not batch"
                }
            ]
        };

    [Fact]
    public void Resolve_Allows_Only_The_Pinned_Version_When_It_Explicitly_Supports_Submission()
    {
        var route = Version();

        var decision = TransportResolver.Resolve(
            new[] { route },
            TenantScope(),
            VerifiedIdentity(),
            Report(route.InstanceId, TransportCapabilityState.Supported));

        Assert.True(decision.IsAllowed);
        Assert.Empty(decision.Denials);
        Assert.NotNull(decision.Route);
        Assert.Equal(route, decision.Route);
        Assert.Equal(InstanceId, decision.Route!.InstanceId);
        Assert.Equal(TransportKey, decision.Route.TransportKey);
    }

    [Fact]
    public void Resolve_Refuses_When_No_Route_Matches_The_Scope_Or_Identity()
    {
        var decision = TransportResolver.Resolve(
            new[] { Version() },
            Scope.Create(
                TenantId.Create("tenant_other_fixture"),
                AppId.Create(AppText),
                StreamId.Create(StreamText)),
            VerifiedIdentity(),
            Report(InstanceId, TransportCapabilityState.Supported));

        Assert.False(decision.IsAllowed);
        Assert.Contains(TransportResolutionDenial.NotFound, decision.Denials);
        Assert.Null(decision.Route);
    }

    [Fact]
    public void Resolve_Refuses_Ambiguous_Routes_Instead_Of_Choosing_One()
    {
        var decision = TransportResolver.Resolve(
            new[] { Version(VersionText), Version(OtherVersionText) },
            TenantScope(),
            VerifiedIdentity(),
            Report(InstanceId, TransportCapabilityState.Supported));

        Assert.False(decision.IsAllowed);
        Assert.Contains(TransportResolutionDenial.Ambiguous, decision.Denials);
        Assert.Null(decision.Route);
    }

    [Theory]
    [InlineData(RouteVerificationState.Suspended, true, TransportResolutionDenial.Suspended)]
    [InlineData(RouteVerificationState.Unverified, true, TransportResolutionDenial.Unverified)]
    [InlineData(RouteVerificationState.Verified, false, TransportResolutionDenial.Disabled)]
    public void Resolve_Refuses_Paused_Suspended_Or_Unverified_Routes(
        RouteVerificationState verification,
        bool isEnabled,
        TransportResolutionDenial expected)
    {
        var route = Version(verification: verification, isEnabled: isEnabled);

        var decision = TransportResolver.Resolve(
            new[] { route },
            TenantScope(),
            VerifiedIdentity(),
            Report(route.InstanceId, TransportCapabilityState.Supported));

        Assert.False(decision.IsAllowed);
        Assert.Contains(expected, decision.Denials);
        Assert.Null(decision.Route);
    }

    [Fact]
    public void Resolve_Refuses_A_Capability_Report_For_A_Different_Transport_Instance()
    {
        var route = Version();

        var decision = TransportResolver.Resolve(
            new[] { route },
            TenantScope(),
            VerifiedIdentity(),
            Report(OtherInstanceId, TransportCapabilityState.Supported));

        Assert.False(decision.IsAllowed);
        Assert.Contains(TransportResolutionDenial.CapabilityInstanceMismatch, decision.Denials);
        Assert.Null(decision.Route);
    }

    [Fact]
    public void Resolve_Refuses_Unsupported_Submit()
    {
        var route = Version();

        var decision = TransportResolver.Resolve(
            new[] { route },
            TenantScope(),
            VerifiedIdentity(),
            Report(route.InstanceId, TransportCapabilityState.Unsupported, "no submit endpoint configured"));

        Assert.False(decision.IsAllowed);
        Assert.Contains(TransportResolutionDenial.CapabilityUnsupported, decision.Denials);
        Assert.Null(decision.Route);
    }

    [Fact]
    public void Resolve_Refuses_Unknown_Submit()
    {
        var route = Version();

        var decision = TransportResolver.Resolve(
            new[] { route },
            TenantScope(),
            VerifiedIdentity(),
            Report(route.InstanceId, TransportCapabilityState.Unknown, "capability probe unavailable"));

        Assert.False(decision.IsAllowed);
        Assert.Contains(TransportResolutionDenial.CapabilityUnknown, decision.Denials);
        Assert.Null(decision.Route);
    }

    [Fact]
    public void Resolve_Refuses_An_Undeclared_Submit_Capability()
    {
        var route = Version();
        var report = new TransportCapabilities
        {
            TransportInstanceId = route.InstanceId,
            Capabilities =
            [
                new TransportCapability
                {
                    Name = TransportCapabilities.KnownCapabilityNames.BatchSubmit,
                    State = TransportCapabilityState.Supported
                }
            ]
        };

        var decision = TransportResolver.Resolve(
            new[] { route },
            TenantScope(),
            VerifiedIdentity(),
            report);

        Assert.False(decision.IsAllowed);
        Assert.Contains(TransportResolutionDenial.CapabilityUndeclared, decision.Denials);
        Assert.Null(decision.Route);
    }

    [Fact]
    public void Resolve_Throws_For_A_Malformed_Capability_Report_Instead_Of_Guessing()
    {
        var route = Version();
        var malformed = new TransportCapabilities
        {
            TransportInstanceId = route.InstanceId,
            Capabilities =
            [
                new TransportCapability
                {
                    Name = TransportCapabilities.KnownCapabilityNames.Submit,
                    State = TransportCapabilityState.Supported,
                    Reason = "silently supported"
                }
            ]
        };

        Assert.Throws<ArgumentException>(() => TransportResolver.Resolve(
            new[] { route },
            TenantScope(),
            VerifiedIdentity(),
            malformed));
    }

    [Fact]
    public void Resolve_Never_Falls_Back_To_Another_Sender_Identity_When_The_Pinned_Route_Is_Not_Usable()
    {
        var pinned = Version(VersionText, InstanceId, verification: RouteVerificationState.Unverified);
        var alternative = Version(OtherVersionText, OtherInstanceId, identity: OtherVerifiedIdentity());

        var decision = TransportResolver.Resolve(
            new[] { pinned, alternative },
            TenantScope(),
            VerifiedIdentity(),
            Report(InstanceId, TransportCapabilityState.Supported));

        Assert.False(decision.IsAllowed);
        Assert.Contains(TransportResolutionDenial.Unverified, decision.Denials);
        Assert.Null(decision.Route);
    }
}