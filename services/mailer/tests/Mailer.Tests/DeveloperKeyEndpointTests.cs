using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;
using Mailer.Api.Endpoints;
using Mailer.Api.Security;
using Mailer.Domain.Customers;
using Mailer.Domain.Security;
using Mailer.Domain.Tenancy;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Mailer.Tests;

public sealed class DeveloperKeyEndpointTests
{
    private const string Path = "/v1/developer-keys";
    private static readonly Scope Grant = Scope.Create(
        TenantId.Create("tenant-a"), AppId.Create("project-a"), StreamId.Create("alerts"));
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch.AddDays(1);
    private CustomerProject _project = Project();

    [Fact]
    public async Task IssueRotateAndRevokeUseTheServerGrantAndOnlyRevealTheKeyOnce()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var lookup = app.Services.GetRequiredService<IApiCredentialLookup>();
        var first = await ReadKey(await client.PostAsync(Path + "?tenant=other&stream=other", null));
        var stored = Assert.IsType<ApiCredential>(lookup.FindByPresentedKey(first.Key));
        Assert.Equal(first.Id, stored.Id);
        Assert.Equal(Grant, stored.Scope);
        Assert.Equal(ApiCredential.ComputeKeyHash(first.Key), stored.KeyHash);
        Assert.DoesNotContain(first.Key, JsonSerializer.Serialize(stored));

        var next = await ReadKey(await client.PostAsync($"{Path}/{first.Id}/rotate", null));
        Assert.NotEqual(first.Id, next.Id);
        Assert.NotEqual(first.Key, next.Key);
        Assert.Null(lookup.FindByPresentedKey(first.Key));
        Assert.Equal(Grant, lookup.FindByPresentedKey(next.Key)!.Scope);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync($"{Path}/{first.Id}/rotate", null)).StatusCode);
        var revoked = await client.DeleteAsync($"{Path}/{next.Id}");
        Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);
        Assert.Empty(await revoked.Content.ReadAsByteArrayAsync());
        Assert.Null(lookup.FindByPresentedKey(next.Key));
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync($"{Path}/{next.Id}/rotate", null)).StatusCode);
    }

    [Theory]
    [InlineData("anonymous", HttpStatusCode.Unauthorized)]
    [InlineData("viewer", HttpStatusCode.Forbidden)]
    [InlineData("ambiguous", HttpStatusCode.Forbidden)]
    [InlineData("foreign", HttpStatusCode.Forbidden)]
    [InlineData("other-app", HttpStatusCode.Forbidden)]
    public async Task RejectsMissingOrForeignMembership(string identity, HttpStatusCode expected)
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("Fixture-Identity", identity);
        Assert.Equal(expected, (await client.PostAsync(Path, null)).StatusCode);
    }

    [Fact]
    public async Task SdkCredentialAuthenticatesOnlyForDataAccessAndStopsWorkingAfterRotationOrRevocation()
    {
        await using var app = await StartAsync();
        using var manager = app.GetTestClient();
        using var sdk = app.GetTestClient();
        sdk.DefaultRequestHeaders.Add("Fixture-Identity", "anonymous");
        var issued = await ReadKey(await manager.PostAsync(Path, null));
        sdk.DefaultRequestHeaders.Add(ApiKeyAuthenticationOptions.DefaultHeaderName, issued.Key);
        Assert.Equal(HttpStatusCode.OK, (await sdk.GetAsync("/probe")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await sdk.PostAsync(Path, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await sdk.DeleteAsync($"{Path}/{issued.Id}")).StatusCode);

        var rotated = await ReadKey(await manager.PostAsync($"{Path}/{issued.Id}/rotate", null));
        Assert.Equal(HttpStatusCode.Unauthorized, (await sdk.GetAsync("/probe")).StatusCode);
        sdk.DefaultRequestHeaders.Remove(ApiKeyAuthenticationOptions.DefaultHeaderName);
        sdk.DefaultRequestHeaders.Add(ApiKeyAuthenticationOptions.DefaultHeaderName, rotated.Key);
        Assert.Equal(HttpStatusCode.OK, (await sdk.GetAsync("/probe")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await manager.DeleteAsync($"{Path}/{rotated.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await sdk.GetAsync("/probe")).StatusCode);
    }

    [Fact]
    public async Task AnotherStreamCannotRotateOrRevokeAnExistingKey()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var issued = await ReadKey(await client.PostAsync(Path, null));
        client.DefaultRequestHeaders.Add("Fixture-Identity", "other-stream");
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync($"{Path}/{issued.Id}/rotate", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"{Path}/{issued.Id}")).StatusCode);
        Assert.NotNull(app.Services.GetRequiredService<IApiCredentialLookup>().FindByPresentedKey(issued.Key));
    }

    [Fact]
    public async Task ExternalApprovalIsRequiredAtIssueRotationAndAuthenticationButRevocationRemainsAvailable()
    {
        _project = Project(false);
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync(Path, null)).StatusCode);
        _project = Project();
        var issued = await ReadKey(await client.PostAsync(Path, null));
        _project = _project.DisableExternalActivation("ops", Start.AddMinutes(10));
        Assert.Null(app.Services.GetRequiredService<IApiCredentialLookup>().FindByPresentedKey(issued.Key));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync($"{Path}/{issued.Id}/rotate", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{Path}/{issued.Id}")).StatusCode);
    }

    [Fact]
    public async Task RecreatedProjectCannotInheritOldKeys()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var issued = await ReadKey(await client.PostAsync(Path, null));
        _project = Project();
        Assert.Null(app.Services.GetRequiredService<IApiCredentialLookup>().FindByPresentedKey(issued.Key));
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync($"{Path}/{issued.Id}/rotate", null)).StatusCode);
    }

    [Fact]
    public async Task ConcurrentRotationProducesOnlyOneReplacement()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var old = await ReadKey(await client.PostAsync(Path, null));
        var replies = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => client.PostAsync($"{Path}/{old.Id}/rotate", null)));
        var next = await ReadKey(Assert.Single(replies, x => x.IsSuccessStatusCode));
        Assert.Equal(7, replies.Count(x => x.StatusCode == HttpStatusCode.NotFound));
        var lookup = app.Services.GetRequiredService<IApiCredentialLookup>();
        Assert.Null(lookup.FindByPresentedKey(old.Key));
        Assert.NotNull(lookup.FindByPresentedKey(next.Key));
    }

    private static async Task<(Guid Id, string Key)> ReadKey(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var json = doc.RootElement;
        Assert.Equal(2, json.EnumerateObject().Count());
        return (json.GetProperty("id").GetGuid(), json.GetProperty("key").GetString()!);
    }

    private static CustomerProject Project(bool enabled = true)
    {
        var owner = Guid.NewGuid();
        var developer = Guid.NewGuid();
        var viewer = Guid.NewGuid();
        var project = CustomerProject.CreateInviteOnly(Guid.NewGuid(), Grant.Tenant, Grant.App, "Test", "ops", Start)
            .InviteRole(owner, "owner", CustomerProjectRole.Owner, "ops", Start)
            .InviteRole(developer, "developer", CustomerProjectRole.Developer, "ops", Start)
            .InviteRole(viewer, "viewer", CustomerProjectRole.Viewer, "ops", Start)
            .AcceptRole(owner, Start.AddMinutes(1))
            .AcceptRole(developer, Start.AddMinutes(1))
            .AcceptRole(viewer, Start.AddMinutes(1))
            .Activate("ops", Start.AddMinutes(2));
        return enabled ? project.EnableExternalActivation("fixture-only", "ops", Start.AddMinutes(3)) : project;
    }

    private async Task<WebApplication> StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddAuthentication()
            .AddScheme<ApiKeyAuthenticationOptions, ApiKeyAuthenticationHandler>(
                ApiKeyAuthenticationOptions.DefaultSchemeName, _ => { })
            .AddScheme<AuthenticationSchemeOptions, FixtureAuth>("DeveloperSession", _ => { });
        builder.Services.AddAuthorization();
        var keys = new DeveloperKeyStore(_ => _project);
        builder.Services.AddSingleton(keys);
        builder.Services.AddSingleton<IApiCredentialLookup>(keys);
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapDeveloperKeyEndpoints();
        app.MapGet("/probe", () => "ok").RequireAuthorization(policy =>
            policy.AddAuthenticationSchemes(ApiKeyAuthenticationOptions.DefaultSchemeName).RequireAuthenticatedUser());
        await app.StartAsync();
        return app;
    }

    private sealed class FixtureAuth(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var mode = Request.Headers["Fixture-Identity"].ToString();
            if (mode == "anonymous")
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }
            var claims = new List<Claim>
            {
                new(ClaimTypes.NameIdentifier, mode == "viewer" ? "viewer" : "developer"),
                new(ApiKeyAuthenticationHandler.TenantClaimType, mode == "foreign" ? "tenant-b" : Grant.Tenant.Value),
                new(ApiKeyAuthenticationHandler.AppClaimType, mode == "other-app" ? "project-b" : Grant.App.Value),
                new(ApiKeyAuthenticationHandler.StreamClaimType, mode == "other-stream" ? "other" : Grant.Stream.Value)
            };
            if (mode == "ambiguous")
            {
                claims.Add(new Claim(ApiKeyAuthenticationHandler.StreamClaimType, "other"));
            }
            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
        }
    }
}
