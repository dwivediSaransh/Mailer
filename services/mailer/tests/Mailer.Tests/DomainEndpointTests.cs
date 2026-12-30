using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Api.Endpoints;
using Mailer.Api.Security;
using Mailer.Application.Domains;
using Mailer.Domain.Security;
using Mailer.Domain.Tenancy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused positive and negative coverage for MLR-0162: scoped domain onboarding API
/// (<c>POST /v1/domains</c>, <c>POST /v1/domains/{id}/verify</c>, <c>GET /v1/domains/{id}</c>),
/// required DNS TXT challenge records, cross-scope and token ownership denial, DNS drift detection,
/// and fail-closed 503 when unconfigured. Uses synthetic .invalid domains and a read-only
/// <see cref="IDnsTxtResolver"/> mock; no DNS writes, no live mail, and no AWS calls.
/// </summary>
public sealed class DomainEndpointTests
{
    private static readonly Scope AcmeTx = Scope.Create(
        TenantId.Create("acme"),
        AppId.Create("billing"),
        StreamId.Create("transactional"));

    private static readonly Scope GlobexTx = Scope.Create(
        TenantId.Create("globex"),
        AppId.Create("billing"),
        StreamId.Create("transactional"));

    [Fact]
    public async Task Post_Domain_Enforces_Auth_Scope_And_Validation()
    {
        const string acmeKey = "mailer_test_acme_domain_key_0001";
        var acmeCred = ApiCredential.Create(Guid.NewGuid(), AcmeTx, acmeKey);
        var store = new InMemoryDomainChallengePort();
        var dns = new ReadOnlyFakeDnsTxtResolver();

        await using var host = await StartApiHostAsync(
            new FixedCredentialLookup(acmeCred),
            store,
            dns);

        // 1. Unauthenticated -> 401
        using (var unauth = new HttpRequestMessage(HttpMethod.Post, "/v1/domains")
        {
            Content = JsonBody(new { domain = "mail.acme.invalid" })
        })
        using (var resp = await host.Client.SendAsync(unauth))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }

        // 2. Cross-scope override attempt -> 403
        using (var crossScope = CreateAuthedPost("/v1/domains", acmeKey, new
        {
            domain = "mail.acme.invalid",
            tenantId = "globex"
        }))
        using (var resp = await host.Client.SendAsync(crossScope))
        {
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
            var body = await resp.Content.ReadAsStringAsync();
            Assert.Contains(DomainEndpoints.ForbiddenScopeProblemType, body, StringComparison.Ordinal);
        }

        // 3. Invalid domain -> 400
        using (var badDomain = CreateAuthedPost("/v1/domains", acmeKey, new
        {
            domain = "singlelabel"
        }))
        using (var resp = await host.Client.SendAsync(badDomain))
        {
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
            var body = await resp.Content.ReadAsStringAsync();
            Assert.Contains(ApiProblem.InvalidRequest, body, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Post_And_Verify_Domain_Returns_Required_Records_And_Transitions_Pending_Verified_Failed()
    {
        const string acmeKey = "mailer_test_acme_domain_key_0002";
        var acmeCred = ApiCredential.Create(Guid.NewGuid(), AcmeTx, acmeKey);
        var store = new InMemoryDomainChallengePort();
        var dns = new ReadOnlyFakeDnsTxtResolver();

        await using var host = await StartApiHostAsync(
            new FixedCredentialLookup(acmeCred),
            store,
            dns);

        // 1. Issue pending domain challenge
        Guid challengeId;
        string recordName;
        string token;
        using (var createReq = CreateAuthedPost("/v1/domains", acmeKey, new
        {
            domain = " Mail.Acme.INVALID. ",
            verificationToken = "mailer-verify-acme-domain-0001"
        }))
        using (var createResp = await host.Client.SendAsync(createReq))
        {
            Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
            using var doc = JsonDocument.Parse(await createResp.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            challengeId = root.GetProperty("id").GetGuid();
            Assert.Equal("acme", root.GetProperty("tenantId").GetString());
            Assert.Equal("billing", root.GetProperty("appId").GetString());
            Assert.Equal("transactional", root.GetProperty("streamId").GetString());
            Assert.Equal("mail.acme.invalid", root.GetProperty("domain").GetString());
            Assert.Equal("pending", root.GetProperty("status").GetString());

            var records = root.GetProperty("requiredRecords");
            Assert.Equal(1, records.GetArrayLength());
            var rec = records[0];
            Assert.Equal("TXT", rec.GetProperty("type").GetString());
            recordName = rec.GetProperty("name").GetString()!;
            token = rec.GetProperty("value").GetString()!;
            Assert.Equal("_mailer-challenge.mail.acme.invalid", recordName);
            Assert.Equal("mailer-verify-acme-domain-0001", token);
        }

        // Verify no DNS write was performed during POST /v1/domains
        Assert.Equal(0, dns.ResolveCallCount);

        // 2. Verify with matching TXT record -> verified
        dns.SetTxtRecords(recordName, token);
        using (var verifyReq = CreateAuthedPost($"/v1/domains/{challengeId}/verify", acmeKey, null))
        using (var verifyResp = await host.Client.SendAsync(verifyReq))
        {
            Assert.Equal(HttpStatusCode.OK, verifyResp.StatusCode);
            using var doc = JsonDocument.Parse(await verifyResp.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            Assert.Equal("verified", root.GetProperty("status").GetString());
            Assert.False(root.GetProperty("driftDetected").GetBoolean());
            Assert.NotEqual(JsonValueKind.Null, root.GetProperty("verifiedAt").ValueKind);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("failureReason").ValueKind);
        }

        Assert.Equal(1, dns.ResolveCallCount);

        // 3. Simulate DNS drift (TXT record removed) -> failed with driftDetected=true
        dns.ClearTxtRecords(recordName);
        using (var driftReq = CreateAuthedPost($"/v1/domains/{challengeId}/verify", acmeKey, null))
        using (var driftResp = await host.Client.SendAsync(driftReq))
        {
            Assert.Equal(HttpStatusCode.OK, driftResp.StatusCode);
            using var doc = JsonDocument.Parse(await driftResp.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            Assert.Equal("failed", root.GetProperty("status").GetString());
            Assert.True(root.GetProperty("driftDetected").GetBoolean());
            Assert.Equal("dns_drift_txt_record_missing", root.GetProperty("failureReason").GetString());
        }
    }

    [Fact]
    public async Task Ownership_Denial_Blocks_Foreign_Token_Claim_And_Hides_Foreign_Challenge()
    {
        const string acmeKey = "mailer_test_acme_domain_key_0003";
        const string globexKey = "mailer_test_globex_domain_key_0003";
        var acmeCred = ApiCredential.Create(Guid.NewGuid(), AcmeTx, acmeKey);
        var globexCred = ApiCredential.Create(Guid.NewGuid(), GlobexTx, globexKey);
        var store = new InMemoryDomainChallengePort();
        var dns = new ReadOnlyFakeDnsTxtResolver();

        await using var host = await StartApiHostAsync(
            new FixedCredentialLookup(acmeCred, globexCred),
            store,
            dns);

        const string sharedToken = "mailer-verify-owned-token-0001";
        Guid acmeChallengeId;

        using (var acmeCreate = CreateAuthedPost("/v1/domains", acmeKey, new
        {
            domain = "mail.acme.invalid",
            verificationToken = sharedToken
        }))
        using (var resp = await host.Client.SendAsync(acmeCreate))
        {
            Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            acmeChallengeId = doc.RootElement.GetProperty("id").GetGuid();
        }

        // Foreign tenant attempting to claim the same token -> 403 ownership denial
        using (var globexSteal = CreateAuthedPost("/v1/domains", globexKey, new
        {
            domain = "mail.globex.invalid",
            verificationToken = sharedToken
        }))
        using (var resp = await host.Client.SendAsync(globexSteal))
        {
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
            var body = await resp.Content.ReadAsStringAsync();
            Assert.Contains(DomainEndpoints.OwnershipConflictProblemType, body, StringComparison.Ordinal);
        }

        // Foreign tenant attempting to verify or read Acme's challenge -> 404 (no existence leak)
        using (var globexVerify = CreateAuthedPost($"/v1/domains/{acmeChallengeId}/verify", globexKey, null))
        using (var resp = await host.Client.SendAsync(globexVerify))
        {
            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        }

        using var globexGet = new HttpRequestMessage(HttpMethod.Get, $"/v1/domains/{acmeChallengeId}");
        globexGet.Headers.Add("X-Api-Key", globexKey);
        using (var resp = await host.Client.SendAsync(globexGet))
        {
            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        }
    }

    [Fact]
    public async Task Endpoints_Return_503_When_Store_Or_Dns_Resolver_Is_Not_Configured()
    {
        const string acmeKey = "mailer_test_acme_domain_key_0004";
        var acmeCred = ApiCredential.Create(Guid.NewGuid(), AcmeTx, acmeKey);

        await using var host = await StartApiHostAsync(
            new FixedCredentialLookup(acmeCred),
            port: null,
            dnsResolver: null);

        using (var createReq = CreateAuthedPost("/v1/domains", acmeKey, new { domain = "mail.acme.invalid" }))
        using (var resp = await host.Client.SendAsync(createReq))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
        }

        using (var verifyReq = CreateAuthedPost($"/v1/domains/{Guid.NewGuid()}/verify", acmeKey, null))
        using (var resp = await host.Client.SendAsync(verifyReq))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
        }
    }

    private static HttpRequestMessage CreateAuthedPost(string url, string apiKey, object? payload)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.Add("X-Api-Key", apiKey);
        if (payload is not null)
        {
            req.Content = JsonBody(payload);
        }

        return req;
    }

    private static StringContent JsonBody(object payload) =>
        new(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

    private static async Task<ApiHostFixture> StartApiHostAsync(
        IApiCredentialLookup credentials,
        DomainEndpoints.IDomainChallengePort? port,
        IDnsTxtResolver? dnsResolver)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services
            .AddAuthentication(ApiKeyAuthenticationOptions.DefaultSchemeName)
            .AddScheme<ApiKeyAuthenticationOptions, ApiKeyAuthenticationHandler>(
                ApiKeyAuthenticationOptions.DefaultSchemeName,
                _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton(credentials);
        builder.Services.AddSingleton(TimeProvider.System);

        if (port is not null)
        {
            builder.Services.AddSingleton(port);
        }

        if (dnsResolver is not null)
        {
            builder.Services.AddSingleton(dnsResolver);
        }

        var app = builder.Build();
        app.MapDomainEndpoints();
        await app.StartAsync();

        var address = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses
            .First();

        var client = new HttpClient { BaseAddress = new Uri(address) };
        return new ApiHostFixture(app, client);
    }

    private sealed class ApiHostFixture : IAsyncDisposable
    {
        private readonly WebApplication _app;
        public HttpClient Client { get; }

        public ApiHostFixture(WebApplication app, HttpClient client)
        {
            _app = app;
            Client = client;
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.DisposeAsync();
        }
    }

    private sealed class FixedCredentialLookup : IApiCredentialLookup
    {
        private readonly Dictionary<string, ApiCredential> _byHash;

        public FixedCredentialLookup(params ApiCredential[] credentials)
        {
            _byHash = new Dictionary<string, ApiCredential>(StringComparer.Ordinal);
            foreach (var credential in credentials)
            {
                _byHash[credential.KeyHash] = credential;
            }
        }

        public ApiCredential? FindByPresentedKey(string? presentedKey)
        {
            if (string.IsNullOrEmpty(presentedKey))
            {
                return null;
            }

            return _byHash.TryGetValue(ApiCredential.ComputeKeyHash(presentedKey), out var cred) ? cred : null;
        }
    }

    private sealed class InMemoryDomainChallengePort : DomainEndpoints.IDomainChallengePort
    {
        private readonly Dictionary<Guid, DomainChallenge> _byId = new();
        private readonly Dictionary<string, DomainChallenge> _byToken = new(StringComparer.Ordinal);

        public Task<DomainChallenge> CreateChallengeAsync(
            DomainChallenge challenge,
            CancellationToken cancellationToken = default)
        {
            if (_byId.ContainsKey(challenge.Id) || _byToken.ContainsKey(challenge.VerificationToken))
            {
                throw new InvalidOperationException("Verification token or challenge identifier is already owned.");
            }

            _byId[challenge.Id] = challenge;
            _byToken[challenge.VerificationToken] = challenge;
            return Task.FromResult(challenge);
        }

        public Task<DomainChallenge?> GetChallengeAsync(
            Scope scope,
            Guid challengeId,
            CancellationToken cancellationToken = default)
        {
            if (_byId.TryGetValue(challengeId, out var challenge) && challenge.Scope == scope)
            {
                return Task.FromResult<DomainChallenge?>(challenge);
            }

            return Task.FromResult<DomainChallenge?>(null);
        }

        public Task<DomainChallenge?> FindByTokenAsync(
            string verificationToken,
            CancellationToken cancellationToken = default)
        {
            _byToken.TryGetValue(verificationToken, out var challenge);
            return Task.FromResult(challenge);
        }

        public Task<DomainChallenge> SaveVerificationAsync(
            DomainChallenge challenge,
            CancellationToken cancellationToken = default)
        {
            _byId[challenge.Id] = challenge;
            _byToken[challenge.VerificationToken] = challenge;
            return Task.FromResult(challenge);
        }
    }

    private sealed class ReadOnlyFakeDnsTxtResolver : IDnsTxtResolver
    {
        private readonly Dictionary<string, IReadOnlyList<string>> _records = new(StringComparer.OrdinalIgnoreCase);

        public int ResolveCallCount { get; private set; }

        public void SetTxtRecords(string recordName, params string[] values) =>
            _records[recordName] = values;

        public void ClearTxtRecords(string recordName) =>
            _records.Remove(recordName);

        public Task<IReadOnlyList<string>> ResolveTxtRecordsAsync(
            string recordName,
            CancellationToken cancellationToken = default)
        {
            ResolveCallCount++;
            if (_records.TryGetValue(recordName, out var values))
            {
                return Task.FromResult(values);
            }

            return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        }
    }
}
