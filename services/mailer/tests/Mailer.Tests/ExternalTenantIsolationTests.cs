using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Api.Endpoints;
using Mailer.Api.Security;
using Mailer.Application.Routing;
using Mailer.Application.Usage;
using Mailer.Domain.Customers;
using Mailer.Domain.Routing;
using Mailer.Domain.Security;
using Mailer.Domain.Suppression;
using Mailer.Domain.Tenancy;
using Mailer.Domain.Usage;
using Mailer.Persistence.PostgreSql;
using Mailer.Ports;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Mailer.Tests;

public sealed class ExternalTenantIsolationTests(IntakeMigrationFixture fixture) : IClassFixture<IntakeMigrationFixture>
{
    private static readonly DateTimeOffset Start = new(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);
    private static readonly Scope InternalScope = BillingScope("acme");
    private static readonly Scope ExternalScope = BillingScope("globex");

    [Fact]
    public async Task InternalAndExternalKeysSeeOnlyTheirOwnUsageAtTheApiAndStore()
    {
        await fixture.ResetAsync();
        await fixture.ExecuteAsync(fixture.ReadMigration("012_usage.sql"));
        UsageFact[] facts =
        [
            NewFact(InternalScope, "event-one"),
            NewFact(ExternalScope, "event-one"),
            NewFact(ExternalScope, "event-two")
        ];

        await using var context = fixture.CreateContext();
        var store = new UsageStore(context);
        foreach (var fact in facts)
            Assert.True((await store.RecordAsync(fact, Start.AddHours(1))).IsRecorded);

        Assert.Equal(1, (await store.GetSummaryAsync(InternalScope)).AcceptedEvents);
        Assert.Equal(2, (await store.GetSummaryAsync(ExternalScope)).AcceptedEvents);

        const string internalKey = "fixture-internal-credential";
        var internalCredential = ApiCredential.Create(Guid.NewGuid(), InternalScope, internalKey);
        var project = ExternalProject();
        var externalKeys = new DeveloperKeyStore(scope => scope == ExternalScope ? project : null);
        var lookup = new CombinedFixtureKeys(internalCredential, externalKeys);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddAuthentication(ApiKeyAuthenticationOptions.DefaultSchemeName)
            .AddScheme<ApiKeyAuthenticationOptions, ApiKeyAuthenticationHandler>(ApiKeyAuthenticationOptions.DefaultSchemeName, _ => { })
            .AddScheme<AuthenticationSchemeOptions, DeveloperFixtureAuth>("DeveloperSession", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton(externalKeys);
        builder.Services.AddSingleton<IApiCredentialLookup>(lookup);
        builder.Services.AddSingleton<IUsageQueryReader>(new FixtureUsageReader(facts));

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapDeveloperKeyEndpoints();
        app.MapUsageEndpoints();
        await app.StartAsync();
        using var manager = app.GetTestClient();
        using var issued = await manager.PostAsync("/v1/developer-keys", null);
        Assert.Equal(HttpStatusCode.Created, issued.StatusCode);
        string externalKey = Assert.IsType<IssuedKey>(await issued.Content.ReadFromJsonAsync<IssuedKey>()).Key;
        Assert.NotEqual(internalKey, externalKey);
        Assert.Equal(ExternalScope, lookup.FindByPresentedKey(externalKey)?.Scope);

        using var internalClient = app.GetTestClient();
        using var externalClient = app.GetTestClient();
        internalClient.DefaultRequestHeaders.Add(ApiKeyAuthenticationOptions.DefaultHeaderName, internalKey);
        externalClient.DefaultRequestHeaders.Add(ApiKeyAuthenticationOptions.DefaultHeaderName, externalKey);

        await AssertUsageAsync(internalClient, InternalScope, 1);
        await AssertUsageAsync(externalClient, ExternalScope, 2);
        using var internalCrossTenant = await internalClient.GetAsync($"/v1/usage?tenantId={ExternalScope.Tenant.Value}");
        using var externalCrossTenant = await externalClient.GetAsync($"/v1/usage?tenantId={InternalScope.Tenant.Value}");
        Assert.Equal(HttpStatusCode.Forbidden, internalCrossTenant.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, externalCrossTenant.StatusCode);
    }

    [Fact]
    public void ExternalActivityPinsOnlyItsApprovedAccountRoute()
    {
        var internalRoute = MakeRoute(InternalScope, "internal", "internal-account");
        var externalRoute = MakeRoute(ExternalScope, "external", "customer-account");
        var policy = new ExternalReputationPolicy(new[] { internalRoute }, new[] { externalRoute });
        var route = externalRoute.Route;
        var capabilities = new TransportCapabilities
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
        };
        var request = new ExternalReputationAttempt(ExternalProject(), ExternalScope, route.Identity, capabilities,
            new RouteHealthService(TimeProvider.System), new RoutePauseService(TimeProvider.System),
            QuotaReservation.Create(Guid.NewGuid(), ExternalScope, "fixture-quota", 1, Start),
            "recipient@example.invalid", Array.Empty<SuppressionRecord>(), PlatformAbuseHold: false);

        Assert.Same(route, policy.Evaluate(request).Route);
        Assert.Null(policy.Evaluate(request with { PriorRoute = internalRoute.Route }).Route);
        Assert.Null(policy.Evaluate(request with
        {
            Capabilities = capabilities with { TransportInstanceId = internalRoute.Route.InstanceId }
        }).Route);
        Assert.Throws<ArgumentException>(() => new ExternalReputationPolicy(new[] { internalRoute },
            new[] { externalRoute with { Account = internalRoute.Account } }));
    }

    private static async Task AssertUsageAsync(HttpClient client, Scope expected, long accepted)
    {
        using var response = await client.GetAsync("/v1/usage");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var usage = Assert.IsType<UsageEndpoints.UsageQueryResponse>(
            await response.Content.ReadFromJsonAsync<UsageEndpoints.UsageQueryResponse>());
        Assert.Equal(expected.Tenant.Value, usage.TenantId);
        Assert.Equal(expected.App.Value, usage.AppId);
        Assert.Equal(expected.Stream.Value, usage.StreamId);
        Assert.Equal(accepted, usage.Totals.AcceptedEvents);
    }

    private static Scope BillingScope(string tenant) =>
        Scope.Create(TenantId.Create(tenant), AppId.Create("billing"), StreamId.Create("transactional"));

    private static UsageFact NewFact(Scope scope, string eventId) => UsageFact.Create(
        Guid.NewGuid(), scope, "fixture-transport", eventId, "opaque-recipient", UsageCategory.Accepted, "fixture-digest", Start);

    private static CustomerProject ExternalProject()
    {
        var owner = Guid.NewGuid();
        return CustomerProject.CreateInviteOnly(Guid.NewGuid(), ExternalScope.Tenant, ExternalScope.App, "External fixture", "ops", Start)
            .InviteRole(owner, "fixture-owner", CustomerProjectRole.Owner, "ops", Start)
            .AcceptRole(owner, Start.AddMinutes(1))
            .Activate("ops", Start.AddMinutes(2))
            .EnableExternalActivation("fixture-approval", "ops", Start.AddMinutes(3));
    }

    private static ReputationRoute MakeRoute(Scope scope, string name, string account) => new(
        RouteVersion.Create(RouteVersionId.Create($"{name}-fixture"), scope,
            SenderIdentity.Create(scope, SenderVerificationStatus.Verified, "dkim"), "ses-v2", $"{name}-instance",
            $"fixture/{name}/credentials", $"fixture/{name}/options", RouteLimits.Create(1, 1024), RouteVerificationState.Verified, true),
        account, $"{name}-reputation-tenant");

    private sealed record IssuedKey(string Key);

    private sealed class CombinedFixtureKeys(ApiCredential internalKey, DeveloperKeyStore externalKeys) : IApiCredentialLookup
    {
        public ApiCredential? FindByPresentedKey(string? presentedKey) =>
            internalKey.MatchesKey(presentedKey) ? internalKey : externalKeys.FindByPresentedKey(presentedKey);
    }

    private sealed class FixtureUsageReader(UsageFact[] facts) : IUsageQueryReader
    {
        public Task<UsageQueryResult> ReadAsync(UsageQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult(UsageQueryProjector.Project(facts, query));
    }

    private sealed class DeveloperFixtureAuth(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, "fixture-owner"),
                new Claim(ApiKeyAuthenticationHandler.TenantClaimType, ExternalScope.Tenant.Value),
                new Claim(ApiKeyAuthenticationHandler.AppClaimType, ExternalScope.App.Value),
                new Claim(ApiKeyAuthenticationHandler.StreamClaimType, ExternalScope.Stream.Value)
            }, Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}
