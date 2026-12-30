using System;
using Mailer.Application.Routing;
using Mailer.Domain.Customers;
using Mailer.Domain.Routing;
using Mailer.Domain.Suppression;
using Mailer.Domain.Tenancy;
using Mailer.Domain.Usage;
using Mailer.Ports;
using Xunit;

namespace Mailer.Tests;

public sealed class ExternalReputationTests
{
    private static readonly DateTimeOffset CreatedAt = new(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);
    private const string Recipient = "recipient@example.invalid";
    private static readonly Scope InternalScope = NewScope("internal", "invoices");
    private static readonly Scope FirstScope = NewScope("first-customer", "invoices");
    private static readonly Scope SecondScope = NewScope("second-customer", "invoices");

    [Fact]
    public void SeparateExternalTenantsUseTheirOwnRoutesAndScopedReservations()
    {
        var first = NewBinding("first", FirstScope);
        var second = NewBinding("second", SecondScope);
        var policy = NewPolicy(first, second);

        var firstAttempt = NewAttempt(first);
        var secondAttempt = NewAttempt(second);
        Assert.Same(first.Route, policy.Evaluate(firstAttempt).Route);
        Assert.Same(second.Route, policy.Evaluate(secondAttempt).Route);

        AssertDenied(ExternalReputationDenial.QuotaMismatch, policy.Evaluate(firstAttempt with
        {
            Reservation = secondAttempt.Reservation
        }));
        AssertDenied(ExternalReputationDenial.QuotaMismatch, policy.Evaluate(firstAttempt with
        {
            Reservation = QuotaReservation.Create(Guid.NewGuid(), NewScope("first-customer", "invoices", "other"),
                "same-application-reservation", 1, CreatedAt)
        }));
        AssertDenied(ExternalReputationDenial.QuotaMismatch, policy.Evaluate(firstAttempt with { Reservation = null }));
    }

    [Theory]
    [InlineData("account")]
    [InlineData("instance")]
    [InlineData("credential")]
    [InlineData("options")]
    [InlineData("route")]
    [InlineData("tenant")]
    public void SharedInternalConfigurationIsRejected(string collision)
    {
        var internalBinding = NewBinding("internal", InternalScope) with { Account = "internal-account" };
        var external = NewBinding("external", collision == "tenant" ? InternalScope : FirstScope);
        var route = RouteVersion.Create(
            collision == "route" ? internalBinding.Route.Id : external.Route.Id,
            external.Route.Scope,
            external.Route.Identity,
            external.Route.TransportKey,
            collision == "instance" ? internalBinding.Route.InstanceId : external.Route.InstanceId,
            collision == "credential" ? internalBinding.Route.SecretRef : external.Route.SecretRef,
            collision == "options" ? internalBinding.Route.OptionsRef : external.Route.OptionsRef,
            external.Route.Limits,
            RouteVerificationState.Verified,
            isEnabled: true);
        external = external with
        {
            Route = route,
            Account = collision == "account" ? "INTERNAL-account" : external.Account
        };

        Assert.Throws<ArgumentException>(() => new ExternalReputationPolicy(new[] { internalBinding }, new[] { external }));
    }

    [Fact]
    public void ExternalProjectsCannotShareAProviderTenant()
    {
        var first = NewBinding("first", FirstScope);
        var second = NewBinding("second", SecondScope) with { Tenant = first.Tenant };

        Assert.Throws<ArgumentException>(() => NewPolicy(first, second));
        Assert.Throws<ArgumentException>(() => NewPolicy(second with { Tenant = " " }));
    }

    [Fact]
    public void PlatformAbuseAndGlobalComplaintsBlockEveryExternalRoute()
    {
        var first = NewBinding("first", FirstScope);
        var second = NewBinding("second", SecondScope);
        var policy = NewPolicy(first, second);
        var complaint = SuppressionRecord.CreateGlobal(Recipient, SuppressionReason.Complaint, CreatedAt);

        foreach (var attempt in new[] { NewAttempt(first), NewAttempt(second) })
        {
            AssertDenied(ExternalReputationDenial.PlatformAbuseHold, policy.Evaluate(attempt with { PlatformAbuseHold = true }));
            AssertDenied(ExternalReputationDenial.RecipientSuppressed, policy.Evaluate(attempt with { Suppressions = new[] { complaint } }));
        }

        var scoped = SuppressionRecord.CreateTenant(FirstScope.Tenant, Recipient, SuppressionReason.Complaint,
            "test.ses", "complaint-one", CreatedAt);
        AssertDenied(ExternalReputationDenial.RecipientSuppressed, policy.Evaluate(NewAttempt(first) with { Suppressions = new[] { scoped } }));
        Assert.True(policy.Evaluate(NewAttempt(second) with { Suppressions = new[] { scoped } }).IsAllowed);
    }

    [Fact]
    public void ExternalActivationAndVerifiedSameScopeSenderAreRequired()
    {
        var route = NewBinding("first", FirstScope);
        var policy = NewPolicy(route);
        var attempt = NewAttempt(route);

        AssertDenied(ExternalReputationDenial.ProjectDisabled, policy.Evaluate(attempt with { Project = NewProject(FirstScope, false) }));
        AssertDenied(ExternalReputationDenial.ScopeMismatch, policy.Evaluate(attempt with { Project = NewProject(SecondScope, true) }));
        AssertDenied(ExternalReputationDenial.ScopeMismatch, policy.Evaluate(attempt with
        {
            Sender = SenderIdentity.Create(SecondScope, SenderVerificationStatus.Verified, "dkim")
        }));
        AssertDenied(ExternalReputationDenial.SenderUnverified, policy.Evaluate(attempt with
        {
            Sender = SenderIdentity.Create(FirstScope, SenderVerificationStatus.Unverified, "dkim")
        }));
    }

    [Fact]
    public void UnsupportedAdapterAndMissingCapabilitiesDoNotFallBack()
    {
        var unsupported = NewBinding("unsupported", FirstScope, "postal");
        AssertDenied(ExternalReputationDenial.UnsupportedTransport, NewPolicy(unsupported).Evaluate(NewAttempt(unsupported)));

        var first = NewBinding("first", FirstScope);
        var second = NewBinding("second", SecondScope);
        var policy = NewPolicy(first, second);
        var attempt = NewAttempt(first);
        AssertDenied(ExternalReputationDenial.RouteUnavailable, policy.Evaluate(attempt with
        {
            Capabilities = attempt.Capabilities with { Capabilities = Array.Empty<TransportCapability>() }
        }));
        AssertDenied(ExternalReputationDenial.RouteUnavailable, policy.Evaluate(attempt with { PriorRoute = second.Route }));
        AssertDenied(ExternalReputationDenial.RouteUnavailable, NewPolicy(second).Evaluate(attempt));

        attempt.Pauses.PauseRoute(first.Route, "fixture-operator", "Pause one customer route");
        AssertDenied(ExternalReputationDenial.RouteUnavailable, policy.Evaluate(attempt));
        Assert.True(policy.Evaluate(NewAttempt(second)).IsAllowed);
    }

    private static void AssertDenied(ExternalReputationDenial expected, ExternalReputationDecision actual)
    {
        Assert.Equal(expected, actual.Denial);
        Assert.False(actual.IsAllowed);
        Assert.Null(actual.Route);
    }

    private static ExternalReputationPolicy NewPolicy(params ReputationRoute[] routes) =>
        new(new[] { NewBinding("internal", InternalScope) with { Account = "internal-account" } }, routes);

    private static Scope NewScope(string tenant, string project, string stream = "transactional") =>
        Scope.Create(TenantId.Create(tenant), AppId.Create(project), StreamId.Create(stream));

    private static ReputationRoute NewBinding(string name, Scope scope, string transport = "ses-v2") => new(
        RouteVersion.Create(RouteVersionId.Create($"{name}-route"), scope,
            SenderIdentity.Create(scope, SenderVerificationStatus.Verified, "dkim"), transport,
            $"{name}-instance", $"refs/{name}/credential", $"refs/{name}/options", RouteLimits.Create(1, 1024),
            RouteVerificationState.Verified, isEnabled: true),
        "external-account", $"{name}-reputation");

    private static CustomerProject NewProject(Scope scope, bool approved)
    {
        var owner = Guid.NewGuid();
        var active = CustomerProject.CreateInviteOnly(Guid.NewGuid(), scope.Tenant, scope.App, "Fixture project", "ops", CreatedAt)
            .InviteRole(owner, "fixture-owner", CustomerProjectRole.Owner, "ops", CreatedAt)
            .AcceptRole(owner, CreatedAt.AddMinutes(1))
            .Activate("ops", CreatedAt.AddMinutes(2));
        return approved ? active.EnableExternalActivation("fixture-authorization", "ops", CreatedAt.AddMinutes(3)) : active;
    }

    private static ExternalReputationAttempt NewAttempt(ReputationRoute binding)
    {
        var route = binding.Route;
        return new ExternalReputationAttempt(
            NewProject(route.Scope, true), route.Scope, route.Identity,
            new TransportCapabilities
            {
                TransportInstanceId = route.InstanceId,
                Capabilities = new[]
                {
                    new TransportCapability
                    {
                        Name = TransportCapabilities.KnownCapabilityNames.Submit,
                        State = TransportCapabilityState.Supported
                    }
                }
            },
            new RouteHealthService(TimeProvider.System), new RoutePauseService(TimeProvider.System),
            QuotaReservation.Create(Guid.NewGuid(), route.Scope, "external-reservation", 1, CreatedAt),
            Recipient, Array.Empty<SuppressionRecord>(), PlatformAbuseHold: false);
    }
}
