using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Api.Endpoints;
using Mailer.Application.Consent;
using Mailer.Domain.Consent;
using Mailer.Domain.Tenancy;
using Mailer.Persistence.PostgreSql;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused integration tests for MLR-0151: <c>POST /v1/unsubscribe</c> and
/// <c>GET /v1/unsubscribe</c> backed by <see cref="UnsubscribeTokenService"/> and
/// <see cref="ConsentStore"/> on the isolated PostgreSQL test fixture.
/// </summary>
public sealed class UnsubscribeEndpointTests : IClassFixture<IntakeMigrationFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 27, 10, 0, 0, TimeSpan.Zero);
    private const string Recipient = "subscriber@example.invalid";
    private const string Purpose = "marketing-newsletter";

    private readonly IntakeMigrationFixture _fixture;

    public UnsubscribeEndpointTests(IntakeMigrationFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await _fixture.ResetAsync();
        if (!await TableExistsAsync("mailer_consents"))
        {
            await _fixture.ExecuteAsync(_fixture.ReadMigration("011_consent.sql"));
        }

        await _fixture.ExecuteAsync("TRUNCATE TABLE mailer_preference_versions, mailer_consents;");
    }

    private async Task<bool> TableExistsAsync(string table)
    {
        await using var connection = new Npgsql.NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand("SELECT to_regclass(@name) IS NOT NULL", connection);
        command.Parameters.AddWithValue("name", table);
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Get_Confirms_Without_Mutating_And_Post_Updates_Consent_Idempotently()
    {
        var scope = CreateScope("acme", "billing", "transactional");
        await SeedGrantedConsentAsync(scope, Recipient, Purpose);

        var clock = new MutableTimeProvider(BaseTime);
        var tokenService = new UnsubscribeTokenService(CreateTokenOptions(), clock);
        var issued = tokenService.Issue(new UnsubscribeTokenRequest(
            scope,
            Recipient,
            Purpose,
            UnsubscribeTokenAction.OneClickUnsubscribe));

        await using var app = CreateHost(tokenService, clock, withConsentWriter: true);
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(BaseAddress(app)) };

        // 1. GET confirmation must succeed without authentication and must NOT mutate consent.
        var getBefore = await client.GetAsync($"/v1/unsubscribe?token={Uri.EscapeDataString(issued.Token)}");
        Assert.Equal(HttpStatusCode.OK, getBefore.StatusCode);

        var getBeforeBody = await getBefore.Content.ReadFromJsonAsync<UnsubscribeEndpoints.UnsubscribeConfirmationResponse>();
        Assert.NotNull(getBeforeBody);
        Assert.Equal("valid", getBeforeBody!.Status);
        Assert.Equal(Purpose, getBeforeBody.Purpose);
        Assert.False(getBeforeBody.AlreadyUnsubscribed);

        var getRawBefore = await getBefore.Content.ReadAsStringAsync();
        Assert.DoesNotContain(Recipient, getRawBefore, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("acme", getRawBefore, StringComparison.OrdinalIgnoreCase);

        // Consent is still granted after GET.
        var policyAfterGet = await EvaluateConsentAsync(scope, Recipient, Purpose);
        Assert.True(policyAfterGet.IsAllowed);

        // 2. First POST (RFC 8058 one-click form) withdraws consent.
        clock.Advance(TimeSpan.FromMinutes(5));
        using var postForm = new HttpRequestMessage(HttpMethod.Post, $"/v1/unsubscribe?token={Uri.EscapeDataString(issued.Token)}")
        {
            Content = new StringContent("List-Unsubscribe=One-Click", Encoding.UTF8, "application/x-www-form-urlencoded")
        };
        var firstPost = await client.SendAsync(postForm);
        Assert.Equal(HttpStatusCode.OK, firstPost.StatusCode);

        var firstPostBody = await firstPost.Content.ReadFromJsonAsync<UnsubscribeEndpoints.UnsubscribeActionResponse>();
        Assert.NotNull(firstPostBody);
        Assert.Equal("unsubscribed", firstPostBody!.Status);
        Assert.False(firstPostBody.IdempotentReplay);

        var policyAfterFirstPost = await EvaluateConsentAsync(scope, Recipient, Purpose);
        Assert.True(policyAfterFirstPost.IsBlocked);
        Assert.StartsWith(ConsentPolicy.AuditConsentWithdrawn, policyAfterFirstPost.AuditReason, StringComparison.Ordinal);

        // 3. Repeated POST with the same token is idempotent and does not add duplicate rows.
        clock.Advance(TimeSpan.FromMinutes(1));
        using var replayPost = new HttpRequestMessage(HttpMethod.Post, "/v1/unsubscribe")
        {
            Content = JsonContent.Create(new { token = issued.Token, reason = "Duplicate click" })
        };
        var secondPost = await client.SendAsync(replayPost);
        Assert.Equal(HttpStatusCode.OK, secondPost.StatusCode);

        var secondPostBody = await secondPost.Content.ReadFromJsonAsync<UnsubscribeEndpoints.UnsubscribeActionResponse>();
        Assert.NotNull(secondPostBody);
        Assert.Equal("unsubscribed", secondPostBody!.Status);
        Assert.True(secondPostBody.IdempotentReplay);

        await using var verifyCtx = _fixture.CreateContext();
        var store = new ConsentStore(verifyCtx);
        var history = await store.GetConsentHistoryAsync(scope, Recipient, Purpose);
        Assert.Equal(2, history.Count);
        Assert.Equal(ConsentStatus.Granted, history[0].Status);
        Assert.Equal(ConsentStatus.Withdrawn, history[1].Status);

        // 4. Subsequent GET now reports alreadyUnsubscribed = true without mutating.
        var getAfter = await client.GetAsync($"/v1/unsubscribe?token={Uri.EscapeDataString(issued.Token)}");
        Assert.Equal(HttpStatusCode.OK, getAfter.StatusCode);
        var getAfterBody = await getAfter.Content.ReadFromJsonAsync<UnsubscribeEndpoints.UnsubscribeConfirmationResponse>();
        Assert.NotNull(getAfterBody);
        Assert.Equal("unsubscribed", getAfterBody!.Status);
        Assert.True(getAfterBody.AlreadyUnsubscribed);
    }

    [Fact]
    public async Task Tampered_Malformed_And_Expired_Tokens_Are_Rejected_Without_Mutating_Consent()
    {
        var scope = CreateScope("acme", "billing", "transactional");
        await SeedGrantedConsentAsync(scope, Recipient, Purpose);

        var clock = new MutableTimeProvider(BaseTime);
        var tokenService = new UnsubscribeTokenService(CreateTokenOptions(), clock);
        var validIssued = tokenService.Issue(new UnsubscribeTokenRequest(
            scope,
            Recipient,
            Purpose,
            UnsubscribeTokenAction.OneClickUnsubscribe,
            TimeSpan.FromMinutes(10)));

        // Tamper the last character of the valid token.
        var chars = validIssued.Token.ToCharArray();
        chars[^1] = chars[^1] == 'A' ? 'B' : 'A';
        var tamperedToken = new string(chars);

        await using var app = CreateHost(tokenService, clock, withConsentWriter: true);
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(BaseAddress(app)) };

        // Tampered GET and POST -> 400 Bad Request
        var tamperedGet = await client.GetAsync($"/v1/unsubscribe?token={Uri.EscapeDataString(tamperedToken)}");
        Assert.Equal(HttpStatusCode.BadRequest, tamperedGet.StatusCode);

        var tamperedPost = await client.PostAsJsonAsync("/v1/unsubscribe", new { token = tamperedToken });
        Assert.Equal(HttpStatusCode.BadRequest, tamperedPost.StatusCode);

        // Missing/malformed token -> 400 Bad Request
        var missingGet = await client.GetAsync("/v1/unsubscribe");
        Assert.Equal(HttpStatusCode.BadRequest, missingGet.StatusCode);

        var malformedPost = await client.PostAsJsonAsync("/v1/unsubscribe", new { token = "not-a-valid-token" });
        Assert.Equal(HttpStatusCode.BadRequest, malformedPost.StatusCode);

        // Expired token -> 410 Gone
        clock.Advance(TimeSpan.FromMinutes(15));
        var expiredGet = await client.GetAsync($"/v1/unsubscribe?token={Uri.EscapeDataString(validIssued.Token)}");
        Assert.Equal(HttpStatusCode.Gone, expiredGet.StatusCode);

        var expiredPost = await client.PostAsJsonAsync("/v1/unsubscribe", new { token = validIssued.Token });
        Assert.Equal(HttpStatusCode.Gone, expiredPost.StatusCode);

        // Consent remains intact (Allowed) because none of the rejected requests mutated state.
        var policy = await EvaluateConsentAsync(scope, Recipient, Purpose);
        Assert.True(policy.IsAllowed);
    }

    [Fact]
    public async Task Missing_Consent_Writer_Fails_Closed_With_503()
    {
        var scope = CreateScope("acme", "billing", "transactional");
        var clock = new MutableTimeProvider(BaseTime);
        var tokenService = new UnsubscribeTokenService(CreateTokenOptions(), clock);
        var issued = tokenService.Issue(new UnsubscribeTokenRequest(
            scope,
            Recipient,
            Purpose,
            UnsubscribeTokenAction.PreferenceCenter));

        await using var app = CreateHost(tokenService, clock, withConsentWriter: false);
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(BaseAddress(app)) };

        var postResponse = await client.PostAsJsonAsync("/v1/unsubscribe", new { token = issued.Token });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, postResponse.StatusCode);
    }

    [Fact]
    public async Task Real_Local_Api_Host_Leaves_Unsubscribe_Disabled_By_Default()
    {
        using var factory = new WebApplicationFactory<Program>();
        using var client = factory.CreateClient();

        var getResponse = await client.GetAsync("/v1/unsubscribe?token=anything");
        Assert.Equal(HttpStatusCode.NotFound, getResponse.StatusCode);

        var postResponse = await client.PostAsJsonAsync("/v1/unsubscribe", new { token = "anything" });
        Assert.Equal(HttpStatusCode.NotFound, postResponse.StatusCode);
    }

    [Fact]
    public async Task Real_Local_Api_Host_OptIn_Get_Intact_Post_Idempotent_And_Denies_Marketing_In_ConsentPolicy()
    {
        var scope = CreateScope("acme", "billing", "transactional");
        await SeedGrantedConsentAsync(scope, Recipient, Purpose);

        var clock = new MutableTimeProvider(BaseTime);
        var tokenService = new UnsubscribeTokenService(CreateTokenOptions(), clock);
        var issued = tokenService.Issue(new UnsubscribeTokenRequest(
            scope,
            Recipient,
            Purpose,
            UnsubscribeTokenAction.OneClickUnsubscribe));

        using var factory = CreateRealApiHostFactory(tokenService, clock, withConsentWriter: true);
        using var client = factory.CreateClient();

        // 1. GET leaves stored consent intact.
        var getBefore = await client.GetAsync($"/v1/unsubscribe?token={Uri.EscapeDataString(issued.Token)}");
        Assert.Equal(HttpStatusCode.OK, getBefore.StatusCode);

        var getBeforeBody = await getBefore.Content.ReadFromJsonAsync<UnsubscribeEndpoints.UnsubscribeConfirmationResponse>();
        Assert.NotNull(getBeforeBody);
        Assert.Equal("valid", getBeforeBody!.Status);
        Assert.Equal(Purpose, getBeforeBody.Purpose);
        Assert.False(getBeforeBody.AlreadyUnsubscribed);

        var policyAfterGet = await EvaluateConsentAsync(scope, Recipient, Purpose);
        Assert.True(policyAfterGet.IsAllowed);

        // 2. First POST withdraws consent.
        clock.Advance(TimeSpan.FromMinutes(5));
        using var postForm = new HttpRequestMessage(HttpMethod.Post, $"/v1/unsubscribe?token={Uri.EscapeDataString(issued.Token)}")
        {
            Content = new StringContent("List-Unsubscribe=One-Click", Encoding.UTF8, "application/x-www-form-urlencoded")
        };
        var firstPost = await client.SendAsync(postForm);
        Assert.Equal(HttpStatusCode.OK, firstPost.StatusCode);

        var firstPostBody = await firstPost.Content.ReadFromJsonAsync<UnsubscribeEndpoints.UnsubscribeActionResponse>();
        Assert.NotNull(firstPostBody);
        Assert.Equal("unsubscribed", firstPostBody!.Status);
        Assert.False(firstPostBody.IdempotentReplay);

        // 3. Retry POST with same token is idempotent and withdraws only once.
        clock.Advance(TimeSpan.FromMinutes(1));
        var retryPost = await client.PostAsJsonAsync("/v1/unsubscribe", new { token = issued.Token, reason = "Retry" });
        Assert.Equal(HttpStatusCode.OK, retryPost.StatusCode);

        var retryPostBody = await retryPost.Content.ReadFromJsonAsync<UnsubscribeEndpoints.UnsubscribeActionResponse>();
        Assert.NotNull(retryPostBody);
        Assert.Equal("unsubscribed", retryPostBody!.Status);
        Assert.True(retryPostBody.IdempotentReplay);

        await using var verifyCtx = _fixture.CreateContext();
        var store = new ConsentStore(verifyCtx);
        var history = await store.GetConsentHistoryAsync(scope, Recipient, Purpose);
        Assert.Equal(2, history.Count);
        Assert.Equal(ConsentStatus.Granted, history[0].Status);
        Assert.Equal(ConsentStatus.Withdrawn, history[1].Status);

        // 4. Persisted withdrawal denies marketing in ConsentPolicy.
        var policyAfterPost = await EvaluateConsentAsync(scope, Recipient, Purpose);
        Assert.True(policyAfterPost.IsBlocked);
        Assert.StartsWith(ConsentPolicy.AuditConsentWithdrawn, policyAfterPost.AuditReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Real_Local_Api_Host_OptIn_Fails_Closed_With_503_When_Writer_Missing()
    {
        var scope = CreateScope("acme", "billing", "transactional");
        await SeedGrantedConsentAsync(scope, Recipient, Purpose);

        var clock = new MutableTimeProvider(BaseTime);
        var tokenService = new UnsubscribeTokenService(CreateTokenOptions(), clock);
        var issued = tokenService.Issue(new UnsubscribeTokenRequest(
            scope,
            Recipient,
            Purpose,
            UnsubscribeTokenAction.PreferenceCenter));

        using var factory = CreateRealApiHostFactory(tokenService, clock, withConsentWriter: false);
        using var client = factory.CreateClient();

        var postResponse = await client.PostAsJsonAsync("/v1/unsubscribe", new { token = issued.Token });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, postResponse.StatusCode);
        Assert.Equal("application/problem+json", postResponse.Content.Headers.ContentType?.MediaType);

        var policy = await EvaluateConsentAsync(scope, Recipient, Purpose);
        Assert.True(policy.IsAllowed);
    }

    private WebApplicationFactory<Program> CreateRealApiHostFactory(
        UnsubscribeTokenService tokenService,
        TimeProvider clock,
        bool withConsentWriter) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Mailer:Endpoints:UnsubscribeEnabled", "true");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<UnsubscribeTokenService>();
                services.RemoveAll<UnsubscribeEndpoints.IUnsubscribeConsentWriter>();
                services.AddSingleton(tokenService);
                if (withConsentWriter)
                {
                    services.AddSingleton<UnsubscribeEndpoints.IUnsubscribeConsentWriter>(
                        new PostgresUnsubscribeConsentWriter(_fixture, clock));
                }
            });
        });

    private async Task SeedGrantedConsentAsync(Scope scope, string recipient, string purpose)
    {
        await using var context = _fixture.CreateContext();
        var store = new ConsentStore(context);
        var grant = ConsentRecord.Grant(
            scope,
            recipient,
            purpose,
            version: 1,
            ConsentSourceKind.DoubleOptIn,
            "signup-form-v1",
            BaseTime.AddDays(-1));
        var result = await store.RecordConsentAsync(grant);
        Assert.Equal(ConsentWriteStatus.Recorded, result.Status);
    }

    private async Task<ConsentPolicyDecision> EvaluateConsentAsync(Scope scope, string recipient, string purpose)
    {
        await using var context = _fixture.CreateContext();
        var store = new ConsentStore(context);
        var history = (await store.GetConsentHistoryAsync(scope, recipient, purpose))
            .Select(row => row.ToDomainRecord())
            .ToList();
        return ConsentPolicy.Evaluate(scope, recipient, purpose, history);
    }

    private WebApplication CreateHost(
        UnsubscribeTokenService tokenService,
        TimeProvider clock,
        bool withConsentWriter)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton(tokenService);
        if (withConsentWriter)
        {
            builder.Services.AddSingleton<UnsubscribeEndpoints.IUnsubscribeConsentWriter>(
                new PostgresUnsubscribeConsentWriter(_fixture, clock));
        }

        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");

        var app = builder.Build();
        app.MapUnsubscribeEndpoints();
        return app;
    }

    private static string BaseAddress(WebApplication app) =>
        app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses
            .First();

    private static Scope CreateScope(string tenant, string app, string stream) =>
        Scope.Create(TenantId.Create(tenant), AppId.Create(app), StreamId.Create(stream));

    private static UnsubscribeTokenOptions CreateTokenOptions()
    {
        var key = new byte[UnsubscribeTokenOptions.RequiredKeySizeBytes];
        for (var i = 0; i < key.Length; i++)
        {
            key[i] = (byte)(i + 1);
        }

        return new UnsubscribeTokenOptions(key);
    }

    private sealed class PostgresUnsubscribeConsentWriter : UnsubscribeEndpoints.IUnsubscribeConsentWriter
    {
        private readonly IntakeMigrationFixture _fixture;
        private readonly TimeProvider _clock;

        public PostgresUnsubscribeConsentWriter(IntakeMigrationFixture fixture, TimeProvider clock)
        {
            _fixture = fixture;
            _clock = clock;
        }

        public async Task<bool> IsWithdrawnAsync(
            UnsubscribeTokenPayload payload,
            CancellationToken cancellationToken = default)
        {
            await using var context = _fixture.CreateContext();
            var store = new ConsentStore(context);
            var history = await store.GetConsentHistoryAsync(
                payload.Scope,
                payload.Recipient,
                payload.Purpose,
                cancellationToken);
            if (history.Count == 0)
            {
                return false;
            }

            var latest = history[^1];
            return latest.Status == ConsentStatus.Withdrawn || latest.WithdrawnAt is not null;
        }

        public async Task<UnsubscribeEndpoints.ConsentWithdrawalOutcome> WithdrawIdempotentAsync(
            UnsubscribeTokenPayload payload,
            string withdrawalSource,
            string? withdrawalReason,
            CancellationToken cancellationToken = default)
        {
            var now = _clock.GetUtcNow();
            await using var context = _fixture.CreateContext();
            var store = new ConsentStore(context);
            var write = await store.WithdrawConsentIdempotentAsync(
                payload.Scope,
                payload.Recipient,
                payload.Purpose,
                withdrawalSource,
                withdrawalReason,
                now,
                cancellationToken);

            return write.Status switch
            {
                ConsentWriteStatus.Recorded => new UnsubscribeEndpoints.ConsentWithdrawalOutcome(true, false, now),
                ConsentWriteStatus.Idempotent => new UnsubscribeEndpoints.ConsentWithdrawalOutcome(true, true, now),
                _ => new UnsubscribeEndpoints.ConsentWithdrawalOutcome(false, false, now, write.Reason)
            };
        }
    }

    private sealed class MutableTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;

        public MutableTimeProvider(DateTimeOffset initialUtcNow) => _utcNow = initialUtcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }
}
