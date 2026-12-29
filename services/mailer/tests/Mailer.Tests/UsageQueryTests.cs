using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Api.Endpoints;
using Mailer.Api.Security;
using Mailer.Application.Usage;
using Mailer.Domain.Security;
using Mailer.Domain.Tenancy;
using Mailer.Domain.Usage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused positive and negative coverage for MLR-0160: scoped recipient usage query
/// (<see cref="UsageQuery"/>, <see cref="UsagePageCursor"/>, <see cref="UsagePeriod"/>,
/// <see cref="UsageQueryProjector"/>, and <c>GET /v1/usage</c>).
/// Uses synthetic opaque recipient keys only; no live email, AWS, or provider charges.
/// </summary>
public sealed class UsageQueryTests
{
    private static readonly DateTimeOffset BaseDay = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
    private static readonly Scope AcmeBilling = Scope.Create(
        TenantId.Create("acme"),
        AppId.Create("billing"),
        StreamId.Create("transactional"));
    private static readonly Scope AcmeAlerts = Scope.Create(
        TenantId.Create("acme"),
        AppId.Create("alerts"),
        StreamId.Create("transactional"));
    private static readonly Scope GlobexBilling = Scope.Create(
        TenantId.Create("globex"),
        AppId.Create("billing"),
        StreamId.Create("transactional"));

    [Fact]
    public void Projector_Reconciles_Recipient_Totals_By_Scope_And_Deduplicates_Replays()
    {
        var facts = new[]
        {
            Fact(AcmeBilling, "evt-1", "rcpt_alpha", UsageCategory.Accepted, BaseDay),
            // Exact replay of evt-1 for rcpt_alpha must not double-count.
            Fact(AcmeBilling, "evt-1", "rcpt_alpha", UsageCategory.Accepted, BaseDay.AddMinutes(1)),
            Fact(AcmeBilling, "evt-2", "rcpt_alpha", UsageCategory.Accepted, BaseDay.AddHours(1)),
            Fact(AcmeBilling, "evt-3", "rcpt_alpha", UsageCategory.Rejected, BaseDay.AddHours(2)),
            Fact(AcmeBilling, "evt-4", "rcpt_beta", UsageCategory.Suppressed, BaseDay.AddDays(1)),
            // Foreign app and foreign tenant facts must be excluded.
            Fact(AcmeAlerts, "evt-5", "rcpt_gamma", UsageCategory.Accepted, BaseDay),
            Fact(GlobexBilling, "evt-6", "rcpt_delta", UsageCategory.Rejected, BaseDay)
        };

        var query = UsageQuery.Create(AcmeBilling);
        var result = UsageQueryProjector.Project(facts, query);

        Assert.True(result.TotalsReconcile);
        Assert.Equal(2, result.Totals.AcceptedEvents);
        Assert.Equal(1, result.Totals.RejectedEvents);
        Assert.Equal(1, result.Totals.SuppressedEvents);
        Assert.Equal(4, result.Totals.TotalEvents);
        Assert.Equal(1, result.Totals.DistinctAcceptedRecipients);
        Assert.Equal(1, result.Totals.DistinctRejectedRecipients);
        Assert.Equal(1, result.Totals.DistinctSuppressedRecipients);
        Assert.Equal(2, result.Totals.DistinctRecipients);

        Assert.Equal(2, result.Items.Count);
        Assert.Equal(new DateOnly(2026, 12, 20), result.Items[0].PeriodDate);
        Assert.Equal(new DateOnly(2026, 12, 21), result.Items[1].PeriodDate);
        Assert.Equal(result.Totals.TotalEvents, result.Items.Sum(b => b.Totals.TotalEvents));
    }

    [Fact]
    public void Projector_Enforces_HalfOpen_Period_And_Cursor_Pagination()
    {
        var day1 = new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);
        var day2 = day1.AddDays(1);
        var day3 = day1.AddDays(2);
        var day4 = day1.AddDays(3);

        var facts = new[]
        {
            Fact(AcmeBilling, "evt-before", "rcpt_0", UsageCategory.Accepted, day1.AddSeconds(-1)),
            Fact(AcmeBilling, "evt-d1", "rcpt_1", UsageCategory.Accepted, day1),
            Fact(AcmeBilling, "evt-d2", "rcpt_2", UsageCategory.Rejected, day2.AddHours(3)),
            Fact(AcmeBilling, "evt-d3", "rcpt_3", UsageCategory.Suppressed, day3.AddHours(5)),
            Fact(AcmeBilling, "evt-at-end", "rcpt_4", UsageCategory.Accepted, day4)
        };

        var page1 = UsageQueryProjector.Project(
            facts,
            UsageQuery.Create(AcmeBilling, fromInclusive: day1, toExclusive: day4, limit: 2));

        Assert.True(page1.HasMore);
        Assert.NotNull(page1.NextCursor);
        Assert.Equal(2, page1.Items.Count);
        Assert.Equal(new DateOnly(2026, 12, 20), page1.Items[0].PeriodDate);
        Assert.Equal(new DateOnly(2026, 12, 21), page1.Items[1].PeriodDate);
        Assert.Equal(3, page1.Totals.TotalEvents);

        var page2 = UsageQueryProjector.Project(
            facts,
            UsageQuery.Create(AcmeBilling, fromInclusive: day1, toExclusive: day4, cursor: page1.NextCursor, limit: 2));

        Assert.False(page2.HasMore);
        Assert.Null(page2.NextCursor);
        var lastBucket = Assert.Single(page2.Items);
        Assert.Equal(new DateOnly(2026, 12, 22), lastBucket.PeriodDate);
        Assert.Equal(page1.Totals, page2.Totals);
        Assert.Equal(
            page1.Totals.TotalEvents,
            page1.Items.Sum(b => b.Totals.TotalEvents) + page2.Items.Sum(b => b.Totals.TotalEvents));
    }

    [Fact]
    public void Query_Validation_Rejects_Invalid_Period_Cursor_Limit_And_Scope()
    {
        Assert.Throws<ArgumentException>(() => UsageQuery.Create(default));
        Assert.Throws<ArgumentException>(() => UsagePeriod.Create(fromInclusive: BaseDay, toExclusive: BaseDay));
        Assert.Throws<ArgumentException>(() => UsagePeriod.Create(fromInclusive: BaseDay.AddDays(1), toExclusive: BaseDay));
        Assert.Throws<ArgumentException>(() => UsagePeriod.Create(fromInclusive: BaseDay, toExclusive: BaseDay.AddDays(UsagePeriod.MaxPeriodDays + 1)));
        Assert.Throws<ArgumentException>(() => UsagePeriod.Create(fromInclusive: default(DateTimeOffset)));
        Assert.Throws<ArgumentException>(() => UsageQuery.Create(AcmeBilling, cursor: "not-a-valid-cursor!"));
        Assert.Throws<ArgumentOutOfRangeException>(() => UsageQuery.Create(AcmeBilling, limit: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => UsageQuery.Create(AcmeBilling, limit: UsagePageCursor.MaxPageSize + 1));

        Assert.False(UsagePageCursor.TryParse(null, out _));
        Assert.False(UsagePageCursor.TryParse("   ", out _));
        Assert.False(UsagePageCursor.TryParse("v2|2026-12-20|transactional", out _));
    }

    [Fact]
    public async Task Endpoint_Enforces_Auth_Scope_Validation_And_Returns_Masked_Reconciled_Usage()
    {
        const string acmeKey = "mailer_test_acme_usage_key_0001";
        var acmeCred = ApiCredential.Create(Guid.NewGuid(), AcmeBilling, acmeKey);

        var facts = new[]
        {
            Fact(AcmeBilling, "evt-a1", "rcpt_opaque_1", UsageCategory.Accepted, BaseDay),
            Fact(AcmeBilling, "evt-a2", "rcpt_opaque_2", UsageCategory.Rejected, BaseDay.AddDays(1)),
            Fact(AcmeBilling, "evt-a3", "rcpt_opaque_3", UsageCategory.Suppressed, BaseDay.AddDays(2)),
            Fact(GlobexBilling, "evt-g1", "rcpt_opaque_9", UsageCategory.Accepted, BaseDay)
        };

        await using var host = await StartApiHostAsync(
            new FixedCredentialLookup(acmeCred),
            new InMemoryUsageQueryReader(facts));

        // 1. Unauthenticated -> 401
        using (var unauth = await host.Client.GetAsync("/v1/usage"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);
        }

        // 2. Cross-scope query filters -> 403
        using (var crossTenant = CreateAuthedGet("/v1/usage?tenantId=globex", acmeKey))
        using (var resp = await host.Client.SendAsync(crossTenant))
        {
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
            var body = await resp.Content.ReadAsStringAsync();
            Assert.Contains(UsageEndpoints.ForbiddenScopeProblemType, body, StringComparison.Ordinal);
        }

        using (var crossStream = CreateAuthedGet("/v1/usage?streamId=marketing", acmeKey))
        using (var resp = await host.Client.SendAsync(crossStream))
        {
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        }

        // 3. Invalid period / cursor / limit -> 400
        foreach (var badUrl in new[]
        {
            "/v1/usage?from=not-a-date",
            "/v1/usage?from=2026-12-22T00:00:00Z&to=2026-12-20T00:00:00Z",
            "/v1/usage?from=2026-01-01T00:00:00Z&to=2027-06-01T00:00:00Z",
            "/v1/usage?limit=0",
            "/v1/usage?limit=201",
            "/v1/usage?cursor=invalid_cursor"
        })
        {
            using var req = CreateAuthedGet(badUrl, acmeKey);
            using var resp = await host.Client.SendAsync(req);
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        }

        // 4. Valid scoped cursor-paginated query -> 200 with reconciled totals and no raw content or charges
        string page1Url = "/v1/usage?from=2026-12-20T00:00:00Z&to=2026-12-25T00:00:00Z&limit=2";
        string? nextCursor;
        using (var req1 = CreateAuthedGet(page1Url, acmeKey))
        using (var resp1 = await host.Client.SendAsync(req1))
        {
            Assert.Equal(HttpStatusCode.OK, resp1.StatusCode);
            string json1 = await resp1.Content.ReadAsStringAsync();

            Assert.DoesNotContain("@", json1, StringComparison.Ordinal);
            Assert.DoesNotContain("charge", json1, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("billed", json1, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("subject", json1, StringComparison.OrdinalIgnoreCase);

            using var doc1 = JsonDocument.Parse(json1);
            var root1 = doc1.RootElement;
            Assert.Equal("acme", root1.GetProperty("tenantId").GetString());
            Assert.Equal("billing", root1.GetProperty("appId").GetString());
            Assert.Equal("transactional", root1.GetProperty("streamId").GetString());
            Assert.True(root1.GetProperty("totalsReconcile").GetBoolean());
            Assert.True(root1.GetProperty("hasMore").GetBoolean());
            Assert.Equal(3, root1.GetProperty("totals").GetProperty("totalEvents").GetInt64());
            Assert.Equal(2, root1.GetProperty("items").GetArrayLength());
            nextCursor = root1.GetProperty("nextCursor").GetString();
            Assert.False(string.IsNullOrWhiteSpace(nextCursor));
        }

        string page2Url = $"/v1/usage?from=2026-12-20T00:00:00Z&to=2026-12-25T00:00:00Z&limit=2&cursor={Uri.EscapeDataString(nextCursor!)}";
        using (var req2 = CreateAuthedGet(page2Url, acmeKey))
        using (var resp2 = await host.Client.SendAsync(req2))
        {
            Assert.Equal(HttpStatusCode.OK, resp2.StatusCode);
            using var doc2 = JsonDocument.Parse(await resp2.Content.ReadAsStringAsync());
            var root2 = doc2.RootElement;
            Assert.False(root2.GetProperty("hasMore").GetBoolean());
            Assert.Equal(JsonValueKind.Null, root2.GetProperty("nextCursor").ValueKind);
            Assert.Equal(1, root2.GetProperty("items").GetArrayLength());
        }
    }

    [Fact]
    public async Task Endpoint_Returns_503_When_UsageQueryReader_Is_Not_Configured()
    {
        const string acmeKey = "mailer_test_acme_usage_key_0002";
        var acmeCred = ApiCredential.Create(Guid.NewGuid(), AcmeBilling, acmeKey);

        await using var host = await StartApiHostAsync(new FixedCredentialLookup(acmeCred), reader: null);
        using var req = CreateAuthedGet("/v1/usage", acmeKey);
        using var resp = await host.Client.SendAsync(req);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
    }

    private static UsageFact Fact(
        Scope scope,
        string sourceEventId,
        string recipientKey,
        UsageCategory category,
        DateTimeOffset occurredAt) =>
        UsageFact.Create(
            Guid.NewGuid(),
            scope,
            "usage.test.v1",
            sourceEventId,
            recipientKey,
            category,
            "sha256:testpayload",
            occurredAt);

    private static HttpRequestMessage CreateAuthedGet(string url, string apiKey)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Add("X-Api-Key", apiKey);
        return req;
    }

    private static async Task<ApiHostFixture> StartApiHostAsync(
        IApiCredentialLookup credentials,
        IUsageQueryReader? reader)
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
        if (reader is not null)
        {
            builder.Services.AddSingleton(reader);
        }

        var app = builder.Build();
        app.MapUsageEndpoints();
        await app.StartAsync();

        var address = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses.Single();

        return new ApiHostFixture(app, new HttpClient { BaseAddress = new Uri(address) });
    }

    private sealed class ApiHostFixture : IAsyncDisposable
    {
        private readonly WebApplication _app;

        public ApiHostFixture(WebApplication app, HttpClient client)
        {
            _app = app;
            Client = client;
        }

        public HttpClient Client { get; }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.DisposeAsync();
        }
    }

    private sealed class FixedCredentialLookup : IApiCredentialLookup
    {
        private readonly Dictionary<string, ApiCredential> _byHash;

        public FixedCredentialLookup(params ApiCredential[] credentials) =>
            _byHash = credentials.ToDictionary(c => c.KeyHash, StringComparer.Ordinal);

        public ApiCredential? FindByPresentedKey(string? presentedKey)
        {
            if (string.IsNullOrEmpty(presentedKey))
            {
                return null;
            }

            return _byHash.TryGetValue(ApiCredential.ComputeKeyHash(presentedKey), out var cred) ? cred : null;
        }
    }

    private sealed class InMemoryUsageQueryReader : IUsageQueryReader
    {
        private readonly IReadOnlyList<UsageFact> _facts;

        public InMemoryUsageQueryReader(IReadOnlyList<UsageFact> facts) => _facts = facts;

        public Task<UsageQueryResult> ReadAsync(UsageQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult(UsageQueryProjector.Project(_facts, query));
    }
}
