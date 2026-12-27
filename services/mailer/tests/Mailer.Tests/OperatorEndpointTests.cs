using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Api.Security;
using Mailer.Api.Endpoints;
using Mailer.Application.Operations;
using Mailer.Domain.Messages;
using Mailer.Domain.Security;
using Mailer.Domain.Tenancy;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused HTTP coverage for the operator pause/replay endpoints: a valid admin credential with a
/// reason gets 202 and a recorded audit line; a viewer, a foreign tenant, a missing reason and an
/// unproven replay are refused with the first failing gate named in the audit record; no live send
/// route exists under the operator surface.
///
/// The host is a real ASP.NET Core request pipeline with the real API key authentication handler
/// and the real <see cref="OperatorCommandPolicy"/>; only the credential lookup, the operator
/// principal provisioning and the replay eligibility are test doubles, because durable tenant and
/// dead-letter storage are composition services this local lane does not supply. No live mail, SES
/// or real recipient is involved, and the endpoints perform no transport call.
/// </summary>
public sealed class OperatorEndpointTests : IAsyncLifetime
{
    private const string AdminKey = "test_key_operator_admin_01J8Z3K4Q5R6S7T8V9W0X1Y2";
    private const string OperatorKey = "test_key_operator_user_01J8Z3K4Q5R6S7T8V9W0X1Y3";
    private const string ViewerKey = "test_key_operator_viewer_01J8Z3K4Q5R6S7T8V9W0X1Y4";
    private const string ForeignAdminKey = "test_key_operator_foreign_01J8Z3K4Q5R6S7T8V9W0X1Y5";

    private static readonly Guid TenantA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid TenantB = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid ReplayableDeadLetter = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid IneligibleDeadLetter = Guid.Parse("44444444-4444-4444-4444-444444444444");

    private readonly Dictionary<string, Guid> _tenantByKey = new(StringComparer.Ordinal)
    {
        ["acme"] = TenantA,
        ["globex"] = TenantB
    };

    private WebApplication? _app;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _app = CreateHost(withEligibility: true);
        await _app.StartAsync();

        string baseUrl = _app.Services
            .GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
            .Features
            .Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!
            .Addresses
            .First();

        _client = new HttpClient { BaseAddress = new Uri(baseUrl) };
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();

        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
    }

    [Fact]
    public async Task Pause_With_Admin_Credential_And_Reason_Returns_202_With_Audit_Record()
    {
        using var request = NewPost("/tenants/" + TenantA + "/pause", "Suspicious volume on this tenant; pausing for review.", AdminKey);

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        string json = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(json);
        string audit = document.RootElement.GetProperty("auditRecord").GetString() ?? string.Empty;

        Assert.Contains("operator_command_authorized", audit, StringComparison.Ordinal);
        Assert.Contains("action=PauseTenant", audit, StringComparison.Ordinal);
        Assert.Contains("tenant=" + TenantA.ToString("D"), audit, StringComparison.Ordinal);
        Assert.Contains("reason=\"Suspicious volume on this tenant; pausing for review.\"", audit, StringComparison.Ordinal);
        Assert.Equal("PauseTenant", document.RootElement.GetProperty("action").GetString());
        Assert.Equal(TenantA, document.RootElement.GetProperty("tenantId").GetGuid());
    }

    [Fact]
    public async Task Replay_With_Admin_Credential_And_Eligible_Dead_Letter_Returns_202_With_Audit_Record()
    {
        using var request = NewPost(
            "/tenants/" + TenantA + "/dead-letters/" + ReplayableDeadLetter + "/replay",
            "Preacceptance transient with an open replay window.",
            AdminKey);

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        string json = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(json);
        string audit = document.RootElement.GetProperty("auditRecord").GetString() ?? string.Empty;

        Assert.Contains("operator_command_authorized", audit, StringComparison.Ordinal);
        Assert.Contains("action=ReplayDeadLetter", audit, StringComparison.Ordinal);
        Assert.Contains("replay_window=true", audit, StringComparison.Ordinal);
        Assert.Contains("dead_letter=" + ReplayableDeadLetter.ToString("D"), audit, StringComparison.Ordinal);
        Assert.Equal("ReplayDeadLetter", document.RootElement.GetProperty("action").GetString());
    }

    [Fact]
    public async Task Pause_Without_Credential_Returns_401()
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            "/v1/operator/tenants/" + TenantA + "/pause");
        request.Content = JsonContent.Create(new { reason = "Pause after review." });

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Viewer_Cannot_Pause_Returns_403_With_InsufficientRole()
    {
        using var request = NewPost("/tenants/" + TenantA + "/pause", "Pause after review.", ViewerKey);

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("InsufficientRole", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Admin_Cross_Tenant_Pause_Returns_403_With_CrossTenantScopeDenied()
    {
        using var request = NewPost("/tenants/" + TenantB + "/pause", "Pause tenant B after review.", AdminKey);

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        string json = await response.Content.ReadAsStringAsync();
        Assert.Contains("CrossTenantScopeDenied", json, StringComparison.Ordinal);
        Assert.Contains("tenant=" + TenantB.ToString("D"), json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pause_Without_Reason_Returns_400_With_MissingAuditReason()
    {
        using var request = NewPost("/tenants/" + TenantA + "/pause", "   ", AdminKey);

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        string json = await response.Content.ReadAsStringAsync();
        Assert.Contains("MissingAuditReason", json, StringComparison.Ordinal);
        Assert.Contains("denial=MissingAuditReason", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Replay_With_Ineligible_Dead_Letter_Returns_400_With_UnsafeReplayRejected()
    {
        using var request = NewPost(
            "/tenants/" + TenantA + "/dead-letters/" + IneligibleDeadLetter + "/replay",
            "Replay after review.",
            AdminKey);

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        string json = await response.Content.ReadAsStringAsync();
        Assert.Contains("UnsafeReplayRejected", json, StringComparison.Ordinal);
        Assert.Contains("replay_window=false", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Replay_Without_Eligibility_Registration_Refuses_As_Unsafe()
    {
        await using var host = CreateHost(withEligibility: false);
        await host.StartAsync();

        using var client = new HttpClient { BaseAddress = new Uri(BaseAddress(host)) };
        using var request = NewPost(
            "/tenants/" + TenantA + "/dead-letters/" + ReplayableDeadLetter + "/replay",
            "Replay after review.",
            AdminKey);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("UnsafeReplayRejected", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Replay_For_Foreign_Tenant_Returns_403_With_CrossTenantScopeDenied()
    {
        using var request = NewPost(
            "/tenants/" + TenantB + "/dead-letters/" + ReplayableDeadLetter + "/replay",
            "Replay tenant B after review.",
            AdminKey);

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("CrossTenantScopeDenied", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public void Operator_Routes_Contain_No_Live_Send_Endpoint()
    {
        Assert.Contains(
            _app!.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>(),
            endpoint => endpoint.RoutePattern.RawText == "/v1/operator/tenants/{tenantId}/pause");

        Assert.Contains(
            _app.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>(),
            endpoint => endpoint.RoutePattern.RawText == "/v1/operator/tenants/{tenantId}/dead-letters/{deadLetterId}/replay");

        Assert.DoesNotContain(
            _app.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>(),
            endpoint =>
                (endpoint.RoutePattern.RawText ?? string.Empty).StartsWith("/v1/operator", StringComparison.Ordinal)
                && (endpoint.RoutePattern.RawText ?? string.Empty).Contains("/send", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Operator_Send_Route_Is_Not_Resolvable()
    {
        using var response = await _client.PostAsync("/v1/operator/send", content: null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private static HttpRequestMessage NewPost(string route, string reason, string apiKey)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/operator" + route);
        request.Headers.Add("X-Api-Key", apiKey);
        request.Content = JsonContent.Create(new { reason });
        return request;
    }

    private static string BaseAddress(WebApplication app) =>
        app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
            .Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!
            .Addresses
            .First();

    private WebApplication CreateHost(bool withEligibility)
    {
        var builder = WebApplication.CreateBuilder();

        builder.Services
            .AddAuthentication(ApiKeyAuthenticationOptions.DefaultSchemeName)
            .AddScheme<ApiKeyAuthenticationOptions, ApiKeyAuthenticationHandler>(
                ApiKeyAuthenticationOptions.DefaultSchemeName,
                _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<IApiCredentialLookup>(new FixedCredentialLookup(
            ApiCredential.Create(Guid.Parse("55555555-5555-5555-5555-555555555555"), ScopeFor("acme", "admin"), AdminKey),
            ApiCredential.Create(Guid.Parse("66666666-6666-6666-6666-666666666666"), ScopeFor("acme", "operator"), OperatorKey),
            ApiCredential.Create(Guid.Parse("77777777-7777-7777-7777-777777777777"), ScopeFor("acme", "viewer"), ViewerKey),
            ApiCredential.Create(Guid.Parse("88888888-8888-8888-8888-888888888888"), ScopeFor("globex", "admin"), ForeignAdminKey)));

        builder.Services.AddSingleton<OperatorEndpoints.IOperatorPrincipalResolver>(new TestOperatorPrincipalResolver(_tenantByKey));

        if (withEligibility)
        {
            builder.Services.AddSingleton<OperatorEndpoints.IOperatorReplayEligibility>(new FakeReplayEligibility(
                ReplayableDeadLetter,
                TenantA));
        }

        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");

        WebApplication app = builder.Build();
        app.MapOperatorEndpoints();
        return app;
    }

    private static Scope ScopeFor(string tenantKey, string app) =>
        Scope.Create(
            TenantId.Create(tenantKey),
            AppId.Create(app),
            StreamId.Create("transactional"));

    private sealed class FixedCredentialLookup : IApiCredentialLookup
    {
        private readonly Dictionary<string, ApiCredential> _credentials;

        public FixedCredentialLookup(params ApiCredential[] credentials) =>
            _credentials = credentials.ToDictionary(credential => credential.KeyHash, StringComparer.Ordinal);

        public ApiCredential? FindByPresentedKey(string? presentedKey)
        {
            if (string.IsNullOrEmpty(presentedKey))
            {
                return null;
            }

            string digest = ApiCredential.ComputeKeyHash(presentedKey);
            return _credentials.TryGetValue(digest, out ApiCredential? credential) ? credential : null;
        }
    }

    /// <summary>
    /// Test double for the composition seam: the app name of the server-issued credential selects
    /// the operator role, the tenant key maps to the tenant Guid. Production composes a resolver
    /// backed by durable operator identity and tenant lookup; this double only wires the seam.
    /// </summary>
    private sealed class TestOperatorPrincipalResolver : OperatorEndpoints.IOperatorPrincipalResolver
    {
        private readonly Dictionary<string, Guid> _tenantByKey;

        public TestOperatorPrincipalResolver(Dictionary<string, Guid> tenantByKey) =>
            _tenantByKey = tenantByKey;

        public OperatorPrincipal? Resolve(ClaimsPrincipal principal)
        {
            string? app = principal.FindFirst(ApiKeyAuthenticationHandler.AppClaimType)?.Value;
            string? tenantKey = principal.FindFirst(ApiKeyAuthenticationHandler.TenantClaimType)?.Value;

            if (app is null || tenantKey is null || !_tenantByKey.TryGetValue(tenantKey, out Guid tenantId))
            {
                return null;
            }

            OperatorRole? role = app switch
            {
                "admin" => OperatorRole.Admin,
                "operator" => OperatorRole.Operator,
                "viewer" => OperatorRole.Viewer,
                _ => null
            };

            return role is null
                ? null
                : new OperatorPrincipal("operator:" + app, role.Value, tenantId);
        }
    }

    private sealed class FakeReplayEligibility : OperatorEndpoints.IOperatorReplayEligibility
    {
        private readonly Guid _deadLetterId;
        private readonly Guid _tenantId;

        public FakeReplayEligibility(Guid deadLetterId, Guid tenantId) =>
            (_deadLetterId, _tenantId) = (deadLetterId, tenantId);

        public Task<bool> IsReplayableAsync(Guid deadLetterId, Guid tenantId, CancellationToken cancellationToken) =>
            Task.FromResult(deadLetterId == _deadLetterId && tenantId == _tenantId);
    }
}