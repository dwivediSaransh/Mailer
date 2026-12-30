using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Api.Endpoints;
using Mailer.Api.Security;
using Mailer.Application.Security;
using Mailer.Application.Suppression;
using Mailer.Domain.Customers;
using Mailer.Domain.Security;
using Mailer.Domain.Suppression;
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
using Npgsql;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for scoped suppression search, recipient masking, safe CSV export escaping,
/// and complaint-override refusal across both <see cref="SuppressionQuery"/> and
/// <see cref="SuppressionEndpoints"/>.
/// </summary>
public sealed class SuppressionQueryTests
{
    private static readonly string PrimaryApiKey = CreateRuntimeTestKey("suppression-primary");
    private static readonly string ForeignApiKey = CreateRuntimeTestKey("suppression-foreign");
    internal static readonly string MarketingApiKey = CreateRuntimeTestKey("suppression-marketing");
    internal static readonly string ReportsApiKey = CreateRuntimeTestKey("suppression-reports");

    internal static string CreateRuntimeTestKey(string label) => $"syn-{label}-{Guid.NewGuid():N}";

    internal static readonly DateTimeOffset BaseTime = new(2026, 12, 27, 9, 0, 0, TimeSpan.Zero);

    internal static readonly TenantId AcmeTenant = TenantId.Create("acme");
    internal static readonly TenantId GlobexTenant = TenantId.Create("globex");
    internal static readonly AppId BillingApp = AppId.Create("billing");
    internal static readonly AppId ReportsApp = AppId.Create("reports");
    internal static readonly StreamId TransactionalStream = StreamId.Create("transactional");
    internal static readonly StreamId MarketingStream = StreamId.Create("marketing");

    internal static readonly Scope AcmeBillingTransactional = Scope.Create(AcmeTenant, BillingApp, TransactionalStream);
    internal static readonly Scope AcmeBillingMarketing = Scope.Create(AcmeTenant, BillingApp, MarketingStream);
    internal static readonly Scope AcmeReportsTransactional = Scope.Create(AcmeTenant, ReportsApp, TransactionalStream);
    internal static readonly Scope GlobexBillingTransactional = Scope.Create(GlobexTenant, BillingApp, TransactionalStream);

    [Fact]
    public void Search_Enforces_Scope_Boundaries_And_Applies_Filters()
    {
        var globalHold = SuppressionRecord.CreateGlobal(
            "global.abuse@example.invalid",
            SuppressionReason.Complaint,
            BaseTime);
        var acmeTenantBounce = SuppressionRecord.CreateTenant(
            AcmeTenant,
            "tenant.bounce@example.invalid",
            SuppressionReason.InvalidRecipient,
            "feedback.local",
            "evt-tenant-1",
            BaseTime.AddMinutes(1));
        var acmeAppComplaint = SuppressionRecord.CreateApp(
            AcmeTenant,
            BillingApp,
            "app.complaint@example.invalid",
            SuppressionReason.Complaint,
            "feedback.local",
            "evt-app-1",
            BaseTime.AddMinutes(2));
        var acmeStreamBounce = SuppressionRecord.Create(
            AcmeBillingTransactional,
            "stream.bounce@example.invalid",
            SuppressionReason.InvalidRecipient,
            "feedback.local",
            "evt-stream-1",
            BaseTime.AddMinutes(3));
        var otherStream = SuppressionRecord.Create(
            AcmeBillingMarketing,
            "other.stream@example.invalid",
            SuppressionReason.InvalidRecipient,
            "feedback.local",
            "evt-other-stream",
            BaseTime.AddMinutes(4));
        var otherApp = SuppressionRecord.Create(
            AcmeReportsTransactional,
            "other.app@example.invalid",
            SuppressionReason.Complaint,
            "feedback.local",
            "evt-other-app",
            BaseTime.AddMinutes(5));
        var otherTenant = SuppressionRecord.Create(
            GlobexBillingTransactional,
            "other.tenant@example.invalid",
            SuppressionReason.Complaint,
            "feedback.local",
            "evt-other-tenant",
            BaseTime.AddMinutes(6));

        var allRecords = new[]
        {
            globalHold,
            acmeTenantBounce,
            acmeAppComplaint,
            acmeStreamBounce,
            otherStream,
            otherApp,
            otherTenant
        };

        var unfiltered = SuppressionQuery.Search(AcmeBillingTransactional, null, allRecords);
        Assert.Equal(4, unfiltered.TotalCount);
        Assert.Equal(
            new[] { globalHold.Id, acmeTenantBounce.Id, acmeAppComplaint.Id, acmeStreamBounce.Id },
            unfiltered.Items.Select(item => item.Id).ToArray());

        var complaintsOnly = SuppressionQuery.Search(
            AcmeBillingTransactional,
            new SuppressionSearchFilter(Reason: SuppressionReason.Complaint, IncludeGlobal: false),
            allRecords);
        Assert.Single(complaintsOnly.Items);
        Assert.Equal(acmeAppComplaint.Id, complaintsOnly.Items[0].Id);
        Assert.False(complaintsOnly.Items[0].CanOverride);

        var streamOnly = SuppressionQuery.Search(
            AcmeBillingTransactional,
            new SuppressionSearchFilter(ScopeKind: SuppressionScopeKind.Stream),
            allRecords);
        Assert.Single(streamOnly.Items);
        Assert.Equal(acmeStreamBounce.Id, streamOnly.Items[0].Id);
        Assert.True(streamOnly.Items[0].CanOverride);

        var timeFiltered = SuppressionQuery.Search(
            AcmeBillingTransactional,
            new SuppressionSearchFilter(
                CreatedAfter: BaseTime.AddMinutes(2),
                CreatedBefore: BaseTime.AddMinutes(3)),
            allRecords);
        Assert.Equal(
            new[] { acmeAppComplaint.Id, acmeStreamBounce.Id },
            timeFiltered.Items.Select(item => item.Id).ToArray());
    }

    [Fact]
    public void MaskRecipient_Hides_Local_Part_PII_Across_Lengths()
    {
        Assert.Equal("*@example.invalid", SuppressionQuery.MaskRecipient("a@example.invalid"));
        Assert.Equal("a*@example.invalid", SuppressionQuery.MaskRecipient("ab@example.invalid"));
        Assert.Equal("a***e@example.invalid", SuppressionQuery.MaskRecipient("alice@example.invalid"));
        Assert.Equal("s*****r@example.invalid", SuppressionQuery.MaskRecipient("secret.buyer@example.invalid"));
    }

    [Fact]
    public void ExportCsv_Masks_Recipients_And_Escapes_RFC4180_And_Formula_Payloads()
    {
        var formulaRecord = SuppressionRecord.Create(
            AcmeBillingTransactional,
            "alice@example.invalid",
            SuppressionReason.InvalidRecipient,
            "=CMD|'/C calc'!A0",
            "evt,with\"quotes\nand-newline",
            BaseTime);

        var plusFormula = SuppressionRecord.Create(
            AcmeBillingTransactional,
            "bob@example.invalid",
            SuppressionReason.Complaint,
            "+1+1",
            "@SUM(1,1)",
            BaseTime.AddMinutes(1));

        var csv = SuppressionQuery.ExportCsv(
            AcmeBillingTransactional,
            null,
            new[] { formulaRecord, plusFormula });

        Assert.DoesNotContain("alice@example.invalid", csv, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("bob@example.invalid", csv, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("a***e@example.invalid", csv, StringComparison.Ordinal);
        Assert.Contains("b*b@example.invalid", csv, StringComparison.Ordinal);

        Assert.Contains("\"'=CMD|'/C calc'!A0/evt,with\"\"quotes\nand-newline\"", csv, StringComparison.Ordinal);
        Assert.Contains("'+1+1/@SUM(1,1)", csv, StringComparison.Ordinal);

        Assert.Equal("'=1+1", SuppressionQuery.EscapeCsvField("=1+1"));
        Assert.Equal("'+2+2", SuppressionQuery.EscapeCsvField("+2+2"));
        Assert.Equal("'-3-3", SuppressionQuery.EscapeCsvField("-3-3"));
        Assert.Equal("'@cmd", SuppressionQuery.EscapeCsvField("@cmd"));
        Assert.Equal("'\t=1", SuppressionQuery.EscapeCsvField("\t=1"));
        Assert.Equal("\"a,b\"", SuppressionQuery.EscapeCsvField("a,b"));
        Assert.Equal("\"a\"\"b\"", SuppressionQuery.EscapeCsvField("a\"b"));
    }

    [Fact]
    public void EvaluateOverride_Refuses_Complaints_Global_Holds_And_Foreign_Scope()
    {
        var complaint = SuppressionRecord.Create(
            AcmeBillingTransactional,
            "complainer@example.invalid",
            SuppressionReason.Complaint,
            "feedback.local",
            "cmp-1",
            BaseTime);

        var bounce = SuppressionRecord.Create(
            AcmeBillingTransactional,
            "bounced@example.invalid",
            SuppressionReason.InvalidRecipient,
            "feedback.local",
            "bnc-1",
            BaseTime);

        var globalBounce = SuppressionRecord.CreateGlobal(
            "global@example.invalid",
            SuppressionReason.InvalidRecipient,
            BaseTime);

        var foreignBounce = SuppressionRecord.Create(
            GlobexBillingTransactional,
            "foreign@example.invalid",
            SuppressionReason.InvalidRecipient,
            "feedback.local",
            "bnc-foreign",
            BaseTime);

        var complaintDecision = SuppressionQuery.EvaluateOverride(AcmeBillingTransactional, complaint);
        Assert.False(complaintDecision.Allowed);
        Assert.Equal(SuppressionQuery.ComplaintOverrideForbiddenCode, complaintDecision.Code);

        var globalDecision = SuppressionQuery.EvaluateOverride(AcmeBillingTransactional, globalBounce);
        Assert.False(globalDecision.Allowed);
        Assert.Equal(SuppressionQuery.GlobalOverrideForbiddenCode, globalDecision.Code);

        var foreignDecision = SuppressionQuery.EvaluateOverride(AcmeBillingTransactional, foreignBounce);
        Assert.False(foreignDecision.Allowed);
        Assert.Equal(SuppressionQuery.OutOfScopeCode, foreignDecision.Code);

        var bounceDecision = SuppressionQuery.EvaluateOverride(AcmeBillingTransactional, bounce);
        Assert.True(bounceDecision.Allowed);
        Assert.Equal(SuppressionQuery.OverrideAllowedCode, bounceDecision.Code);
    }

    [Fact]
    public async Task Endpoints_Enforce_Auth_Scope_Masking_CsvEscaping_And_NoComplaintOverride()
    {
        var acmeComplaint = SuppressionRecord.Create(
            AcmeBillingTransactional,
            "secret.complainer@example.invalid",
            SuppressionReason.Complaint,
            "=HYPERLINK(\"http://bad.invalid\")",
            "cmp-http-1",
            BaseTime);
        var acmeBounce = SuppressionRecord.Create(
            AcmeBillingTransactional,
            "secret.bounce@example.invalid",
            SuppressionReason.InvalidRecipient,
            "feedback.local",
            "bnc-http-1",
            BaseTime.AddMinutes(1));
        var foreignBounce = SuppressionRecord.Create(
            GlobexBillingTransactional,
            "globex.user@example.invalid",
            SuppressionReason.InvalidRecipient,
            "feedback.local",
            "bnc-foreign-1",
            BaseTime.AddMinutes(2));

        var reader = new InMemorySuppressionReader(acmeComplaint, acmeBounce, foreignBounce);

        await using var host = await TestHost.StartAsync(reader);
        using var client = host.CreateClient();

        // 1. Unauthenticated requests fail with 401.
        var unauthResponse = await client.GetAsync("/v1/suppressions");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthResponse.StatusCode);

        // 2. Scoped search returns only caller's records with masked recipients and never raw PII.
        using var searchReq = new HttpRequestMessage(HttpMethod.Get, "/v1/suppressions");
        searchReq.Headers.Add(ApiKeyAuthenticationOptions.DefaultHeaderName, PrimaryApiKey);
        var searchResp = await client.SendAsync(searchReq);
        Assert.Equal(HttpStatusCode.OK, searchResp.StatusCode);

        var searchBody = await searchResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("secret.complainer@example.invalid", searchBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret.bounce@example.invalid", searchBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("globex.user@example.invalid", searchBody, StringComparison.OrdinalIgnoreCase);

        using var searchJson = JsonDocument.Parse(searchBody);
        Assert.Equal(2, searchJson.RootElement.GetProperty("totalCount").GetInt32());

        // 3. Attempting to widen scope via query parameters fails with 403.
        using var widenReq = new HttpRequestMessage(HttpMethod.Get, "/v1/suppressions?tenantId=globex");
        widenReq.Headers.Add(ApiKeyAuthenticationOptions.DefaultHeaderName, PrimaryApiKey);
        var widenResp = await client.SendAsync(widenReq);
        Assert.Equal(HttpStatusCode.Forbidden, widenResp.StatusCode);

        // 4. Invalid reason filter fails with 400.
        using var badFilterReq = new HttpRequestMessage(HttpMethod.Get, "/v1/suppressions?reason=transient");
        badFilterReq.Headers.Add(ApiKeyAuthenticationOptions.DefaultHeaderName, PrimaryApiKey);
        var badFilterResp = await client.SendAsync(badFilterReq);
        Assert.Equal(HttpStatusCode.BadRequest, badFilterResp.StatusCode);

        // 5. CSV export returns text/csv with masked recipients and neutralized formula cell.
        using var exportReq = new HttpRequestMessage(HttpMethod.Get, "/v1/suppressions/export");
        exportReq.Headers.Add(ApiKeyAuthenticationOptions.DefaultHeaderName, PrimaryApiKey);
        var exportResp = await client.SendAsync(exportReq);
        Assert.Equal(HttpStatusCode.OK, exportResp.StatusCode);
        Assert.Equal("text/csv", exportResp.Content.Headers.ContentType?.MediaType);

        var csv = await exportResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("secret.complainer@example.invalid", csv, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("globex.user@example.invalid", csv, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("'=HYPERLINK(\"\"http://bad.invalid\"\")/cmp-http-1", csv, StringComparison.Ordinal);

        // 6. Complaint override is refused with 403 and typed problem.
        using var complaintOverrideReq = new HttpRequestMessage(
            HttpMethod.Post,
            $"/v1/suppressions/{acmeComplaint.Id:D}/override");
        complaintOverrideReq.Headers.Add(ApiKeyAuthenticationOptions.DefaultHeaderName, PrimaryApiKey);
        var complaintOverrideResp = await client.SendAsync(complaintOverrideReq);
        Assert.Equal(HttpStatusCode.Forbidden, complaintOverrideResp.StatusCode);
        var complaintOverrideBody = await complaintOverrideResp.Content.ReadAsStringAsync();
        Assert.Contains(SuppressionEndpoints.ComplaintOverrideForbiddenProblemType, complaintOverrideBody, StringComparison.Ordinal);

        // 7. Foreign record override returns 404 (indistinguishable from missing).
        using var foreignOverrideReq = new HttpRequestMessage(
            HttpMethod.Post,
            $"/v1/suppressions/{foreignBounce.Id:D}/override");
        foreignOverrideReq.Headers.Add(ApiKeyAuthenticationOptions.DefaultHeaderName, PrimaryApiKey);
        var foreignOverrideResp = await client.SendAsync(foreignOverrideReq);
        Assert.Equal(HttpStatusCode.NotFound, foreignOverrideResp.StatusCode);

        // 8. In-scope non-complaint (invalid_recipient) override is eligible.
        using var bounceOverrideReq = new HttpRequestMessage(
            HttpMethod.Post,
            $"/v1/suppressions/{acmeBounce.Id:D}/override");
        bounceOverrideReq.Headers.Add(ApiKeyAuthenticationOptions.DefaultHeaderName, PrimaryApiKey);
        var bounceOverrideResp = await client.SendAsync(bounceOverrideReq);
        Assert.Equal(HttpStatusCode.OK, bounceOverrideResp.StatusCode);
    }

    [Fact]
    public async Task Endpoints_Fail_Closed_With_503_When_Reader_Is_Unconfigured()
    {
        await using var host = await TestHost.StartAsync(reader: null);
        using var client = host.CreateClient();

        using var req = new HttpRequestMessage(HttpMethod.Get, "/v1/suppressions");
        req.Headers.Add(ApiKeyAuthenticationOptions.DefaultHeaderName, PrimaryApiKey);
        var resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
    }

    private sealed class InMemorySuppressionReader : ISuppressionQueryReader
    {
        private readonly IReadOnlyList<SuppressionRecord> _records;

        public InMemorySuppressionReader(params SuppressionRecord[] records) => _records = records;

        public Task<IReadOnlyList<SuppressionRecord>> ListAsync(
            Scope scope,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SuppressionRecord>>(
                _records.Where(r => r.AppliesTo(scope)).ToList());

        public Task<SuppressionRecord?> FindByIdAsync(
            Guid id,
            Scope scope,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_records.FirstOrDefault(r => r.Id == id && r.AppliesTo(scope)));
    }

    internal sealed class FixedCredentialLookup : IApiCredentialLookup
    {
        private readonly Dictionary<string, ApiCredential> _credentials;

        public FixedCredentialLookup(params ApiCredential[] credentials) =>
            _credentials = credentials.ToDictionary(c => c.KeyHash, StringComparer.Ordinal);

        public ApiCredential? FindByPresentedKey(string? presentedKey)
        {
            if (string.IsNullOrEmpty(presentedKey))
            {
                return null;
            }

            var digest = ApiCredential.ComputeKeyHash(presentedKey);
            return _credentials.TryGetValue(digest, out var credential) ? credential : null;
        }
    }

    private sealed class TestHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly string _baseUrl;

        private TestHost(WebApplication app, string baseUrl)
        {
            _app = app;
            _baseUrl = baseUrl;
        }

        public static async Task<TestHost> StartAsync(ISuppressionQueryReader? reader)
        {
            var builder = WebApplication.CreateBuilder();
            builder.Services
                .AddAuthentication(ApiKeyAuthenticationOptions.DefaultSchemeName)
                .AddScheme<ApiKeyAuthenticationOptions, ApiKeyAuthenticationHandler>(
                    ApiKeyAuthenticationOptions.DefaultSchemeName,
                    _ => { });
            builder.Services.AddAuthorization();
            builder.Services.AddSingleton<IApiCredentialLookup>(new FixedCredentialLookup(
                ApiCredential.Create(Guid.Parse("11111111-1111-1111-1111-111111111111"), AcmeBillingTransactional, PrimaryApiKey),
                ApiCredential.Create(Guid.Parse("22222222-2222-2222-2222-222222222222"), GlobexBillingTransactional, ForeignApiKey)));

            if (reader is not null)
            {
                builder.Services.AddSingleton(reader);
            }

            builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");

            var app = builder.Build();
            app.MapSuppressionEndpoints();
            await app.StartAsync();

            var baseUrl = app.Services
                .GetRequiredService<IServer>()
                .Features
                .Get<IServerAddressesFeature>()!
                .Addresses
                .First();

            return new TestHost(app, baseUrl);
        }

        public HttpClient CreateClient() => new() { BaseAddress = new Uri(_baseUrl) };

        public async ValueTask DisposeAsync() => await _app.DisposeAsync();
    }
}

/// <summary>
/// PostgreSQL-backed integration tests for <see cref="SuppressionStore"/> bounded reads and
/// opt-in <see cref="Program"/> hosting of <see cref="SuppressionEndpoints"/> with a
/// host-composed <see cref="ISuppressionQueryReader"/> adapter.
/// </summary>
public sealed class PostgresSuppressionQueryTests : IClassFixture<IntakeMigrationFixture>, IAsyncLifetime
{
    private static readonly string PrimaryApiKey = SuppressionQueryTests.CreateRuntimeTestKey("pg-suppression-primary");
    private static readonly string MarketingApiKey = SuppressionQueryTests.MarketingApiKey;
    private static readonly string ReportsApiKey = SuppressionQueryTests.ReportsApiKey;
    private static readonly string ForeignApiKey = SuppressionQueryTests.CreateRuntimeTestKey("pg-suppression-foreign");

    private readonly IntakeMigrationFixture _fixture;

    public PostgresSuppressionQueryTests(IntakeMigrationFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await _fixture.ResetAsync();
        if (!await TableExistsAsync("mailer_suppressions"))
        {
            await _fixture.ExecuteAsync(_fixture.ReadMigration("008_suppression.sql"));
        }

        await _fixture.ExecuteAsync(
            """
            INSERT INTO mailer_applications (tenant_id, app_id, created_at)
            VALUES ('acme', 'reports', now())
            ON CONFLICT DO NOTHING;

            INSERT INTO mailer_streams (tenant_id, app_id, stream_id, created_at) VALUES
                ('acme', 'billing', 'marketing', now()),
                ('acme', 'reports', 'transactional', now())
            ON CONFLICT DO NOTHING;
            """);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task SuppressionStore_ListAsync_And_FindByIdAsync_Enforce_Scope_And_Bounds()
    {
        var globalHold = SuppressionRecord.CreateGlobal(
            "global.abuse@example.invalid",
            SuppressionReason.Complaint,
            SuppressionQueryTests.BaseTime);
        var acmeTenantBounce = SuppressionRecord.CreateTenant(
            SuppressionQueryTests.AcmeTenant,
            "tenant.bounce@example.invalid",
            SuppressionReason.InvalidRecipient,
            "feedback.local",
            "pg-evt-tenant-1",
            SuppressionQueryTests.BaseTime.AddMinutes(1));
        var acmeAppComplaint = SuppressionRecord.CreateApp(
            SuppressionQueryTests.AcmeTenant,
            SuppressionQueryTests.BillingApp,
            "app.complaint@example.invalid",
            SuppressionReason.Complaint,
            "feedback.local",
            "pg-evt-app-1",
            SuppressionQueryTests.BaseTime.AddMinutes(2));
        var acmeStreamBounce = SuppressionRecord.Create(
            SuppressionQueryTests.AcmeBillingTransactional,
            "stream.bounce@example.invalid",
            SuppressionReason.InvalidRecipient,
            "feedback.local",
            "pg-evt-stream-1",
            SuppressionQueryTests.BaseTime.AddMinutes(3));
        var otherStream = SuppressionRecord.Create(
            SuppressionQueryTests.AcmeBillingMarketing,
            "other.stream@example.invalid",
            SuppressionReason.InvalidRecipient,
            "feedback.local",
            "pg-evt-other-stream",
            SuppressionQueryTests.BaseTime.AddMinutes(4));
        var otherApp = SuppressionRecord.Create(
            SuppressionQueryTests.AcmeReportsTransactional,
            "other.app@example.invalid",
            SuppressionReason.Complaint,
            "feedback.local",
            "pg-evt-other-app",
            SuppressionQueryTests.BaseTime.AddMinutes(5));
        var otherTenant = SuppressionRecord.Create(
            SuppressionQueryTests.GlobexBillingTransactional,
            "other.tenant@example.invalid",
            SuppressionReason.Complaint,
            "feedback.local",
            "pg-evt-other-tenant",
            SuppressionQueryTests.BaseTime.AddMinutes(6));

        await using var context = _fixture.CreateContext();
        var store = new SuppressionStore(context);
        foreach (var record in new[]
        {
            globalHold,
            acmeTenantBounce,
            acmeAppComplaint,
            acmeStreamBounce,
            otherStream,
            otherApp,
            otherTenant
        })
        {
            var write = await store.RecordAsync(record);
            Assert.Equal(SuppressionWriteStatus.Recorded, write.Status);
        }

        var visible = await store.ListAsync(SuppressionQueryTests.AcmeBillingTransactional);
        Assert.Equal(
            new[] { acmeTenantBounce.Id, acmeAppComplaint.Id, acmeStreamBounce.Id },
            visible.Select(r => r.Id).ToArray());

        var bounded = await store.ListAsync(SuppressionQueryTests.AcmeBillingTransactional, limit: 2);
        Assert.Equal(
            new[] { acmeTenantBounce.Id, acmeAppComplaint.Id },
            bounded.Select(r => r.Id).ToArray());

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => store.ListAsync(SuppressionQueryTests.AcmeBillingTransactional, limit: 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => store.ListAsync(SuppressionQueryTests.AcmeBillingTransactional, limit: SuppressionStore.MaxQueryLimit + 1));

        // Global inventory is hidden from tenant/app/stream lookup while global enforcement remains active.
        Assert.Null(await store.FindByIdAsync(globalHold.Id, SuppressionQueryTests.AcmeBillingTransactional));
        Assert.NotNull(await store.FindByIdAsync(acmeStreamBounce.Id, SuppressionQueryTests.AcmeBillingTransactional));
        Assert.Null(await store.FindByIdAsync(otherStream.Id, SuppressionQueryTests.AcmeBillingTransactional));
        Assert.Null(await store.FindByIdAsync(otherApp.Id, SuppressionQueryTests.AcmeBillingTransactional));
        Assert.Null(await store.FindByIdAsync(otherTenant.Id, SuppressionQueryTests.AcmeBillingTransactional));
        Assert.Null(await store.FindByIdAsync(Guid.Empty, SuppressionQueryTests.AcmeBillingTransactional));

        var acmeEnforcement = await store.IsSuppressedAsync(
            SuppressionQueryTests.AcmeBillingTransactional,
            globalHold.Recipient);
        Assert.True(acmeEnforcement.IsSuppressed);
        Assert.Contains(acmeEnforcement.Matches, m => m.Id == globalHold.Id && m.ScopeKind == SuppressionScopeKind.Global);

        var globexEnforcement = await store.IsSuppressedAsync(
            SuppressionQueryTests.GlobexBillingTransactional,
            globalHold.Recipient);
        Assert.True(globexEnforcement.IsSuppressed);
        Assert.Contains(globexEnforcement.Matches, m => m.Id == globalHold.Id && m.ScopeKind == SuppressionScopeKind.Global);
    }

    [Fact]
    public async Task OptInLocalApiHost_BackedByPostgres_Enforces_Auth_Isolation_Masking_CsvExport_And_Guards()
    {
        var globalHold = SuppressionRecord.CreateGlobal(
            "global.hold@example.invalid",
            SuppressionReason.InvalidRecipient,
            SuppressionQueryTests.BaseTime);
        var acmeTenantBounce = SuppressionRecord.CreateTenant(
            SuppressionQueryTests.AcmeTenant,
            "tenant.user@example.invalid",
            SuppressionReason.InvalidRecipient,
            "feedback.local",
            "pg-http-tenant-1",
            SuppressionQueryTests.BaseTime.AddMinutes(1));
        var acmeAppComplaint = SuppressionRecord.CreateApp(
            SuppressionQueryTests.AcmeTenant,
            SuppressionQueryTests.BillingApp,
            "secret.complainer@example.invalid",
            SuppressionReason.Complaint,
            "=HYPERLINK(\"http://bad.invalid\")",
            "pg-http-app-1",
            SuppressionQueryTests.BaseTime.AddMinutes(2));
        var acmeStreamBounce = SuppressionRecord.Create(
            SuppressionQueryTests.AcmeBillingTransactional,
            "secret.bounce@example.invalid",
            SuppressionReason.InvalidRecipient,
            "feedback.local",
            "pg-http-stream-1",
            SuppressionQueryTests.BaseTime.AddMinutes(3));
        var marketingStreamBounce = SuppressionRecord.Create(
            SuppressionQueryTests.AcmeBillingMarketing,
            "marketing.user@example.invalid",
            SuppressionReason.InvalidRecipient,
            "feedback.local",
            "pg-http-marketing-1",
            SuppressionQueryTests.BaseTime.AddMinutes(4));
        var reportsAppComplaint = SuppressionRecord.Create(
            SuppressionQueryTests.AcmeReportsTransactional,
            "reports.user@example.invalid",
            SuppressionReason.Complaint,
            "feedback.local",
            "pg-http-reports-1",
            SuppressionQueryTests.BaseTime.AddMinutes(5));
        var globexTenantBounce = SuppressionRecord.Create(
            SuppressionQueryTests.GlobexBillingTransactional,
            "globex.user@example.invalid",
            SuppressionReason.InvalidRecipient,
            "feedback.local",
            "pg-http-globex-1",
            SuppressionQueryTests.BaseTime.AddMinutes(6));

        await using (var seedContext = _fixture.CreateContext())
        {
            var seedStore = new SuppressionStore(seedContext);
            foreach (var record in new[]
            {
                globalHold,
                acmeTenantBounce,
                acmeAppComplaint,
                acmeStreamBounce,
                marketingStreamBounce,
                reportsAppComplaint,
                globexTenantBounce
            })
            {
                var write = await seedStore.RecordAsync(record);
                Assert.Equal(SuppressionWriteStatus.Recorded, write.Status);
            }
        }

        // A configured connection alone leaves the routes and reader disabled.
        using (var defaultFactory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
                   builder.UseSetting("ConnectionStrings:MailerSuppressionRead", _fixture.ConnectionString)))
        using (var defaultClient = defaultFactory.CreateClient())
        {
            var defaultResp = await defaultClient.GetAsync("/v1/suppressions");
            Assert.Equal(HttpStatusCode.NotFound, defaultResp.StatusCode);
            await using var scope = defaultFactory.Services.CreateAsyncScope();
            Assert.Null(scope.ServiceProvider.GetService<ISuppressionQueryReader>());
        }

        // Opt-in host without ISuppressionQueryReader fails closed with 503.
        using (var unconfiguredFactory = CreateOptInHostFactory(withReader: false))
        using (var unconfiguredClient = unconfiguredFactory.CreateClient())
        {
            using var unconfiguredReq = new HttpRequestMessage(HttpMethod.Get, "/v1/suppressions");
            unconfiguredReq.Headers.Add(ApiKeyAuthenticationOptions.DefaultHeaderName, PrimaryApiKey);
            var unconfiguredResp = await unconfiguredClient.SendAsync(unconfiguredReq);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, unconfiguredResp.StatusCode);
        }

        // Opt-in host with its PostgreSQL read connection configured.
        using var factory = CreateOptInHostFactory(withReader: true);
        using var client = factory.CreateClient();

        // 1. Unauthenticated request fails with 401.
        var unauthResp = await client.GetAsync("/v1/suppressions");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);

        // 2. Primary caller sees only its 3 scoped records (tenant, app, stream), masked; global inventory is excluded.
        using var primarySearchReq = new HttpRequestMessage(HttpMethod.Get, "/v1/suppressions");
        primarySearchReq.Headers.Add(ApiKeyAuthenticationOptions.DefaultHeaderName, PrimaryApiKey);
        var primarySearchResp = await client.SendAsync(primarySearchReq);
        Assert.Equal(HttpStatusCode.OK, primarySearchResp.StatusCode);

        var primaryBody = await primarySearchResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain(globalHold.Id.ToString("D"), primaryBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("global.hold@example.invalid", primaryBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(SuppressionQuery.MaskRecipient(globalHold.Recipient), primaryBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret.complainer@example.invalid", primaryBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("marketing.user@example.invalid", primaryBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("reports.user@example.invalid", primaryBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("globex.user@example.invalid", primaryBody, StringComparison.OrdinalIgnoreCase);

        using var primaryJson = JsonDocument.Parse(primaryBody);
        Assert.Equal(3, primaryJson.RootElement.GetProperty("totalCount").GetInt32());

        // includeGlobal=true and scopeKind=global are filters, not elevated grants; they cannot reveal globals.
        using var includeGlobalReq = new HttpRequestMessage(HttpMethod.Get, "/v1/suppressions?includeGlobal=true");
        includeGlobalReq.Headers.Add(ApiKeyAuthenticationOptions.DefaultHeaderName, PrimaryApiKey);
        var includeGlobalResp = await client.SendAsync(includeGlobalReq);
        Assert.Equal(HttpStatusCode.OK, includeGlobalResp.StatusCode);
        var includeGlobalBody = await includeGlobalResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain(globalHold.Id.ToString("D"), includeGlobalBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(SuppressionQuery.MaskRecipient(globalHold.Recipient), includeGlobalBody, StringComparison.OrdinalIgnoreCase);
        using var includeGlobalJson = JsonDocument.Parse(includeGlobalBody);
        Assert.Equal(3, includeGlobalJson.RootElement.GetProperty("totalCount").GetInt32());

        using var scopeGlobalReq = new HttpRequestMessage(HttpMethod.Get, "/v1/suppressions?scopeKind=global");
        scopeGlobalReq.Headers.Add(ApiKeyAuthenticationOptions.DefaultHeaderName, PrimaryApiKey);
        var scopeGlobalResp = await client.SendAsync(scopeGlobalReq);
        Assert.Equal(HttpStatusCode.OK, scopeGlobalResp.StatusCode);
        using var scopeGlobalJson = JsonDocument.Parse(await scopeGlobalResp.Content.ReadAsStringAsync());
        Assert.Equal(0, scopeGlobalJson.RootElement.GetProperty("totalCount").GetInt32());
        Assert.Empty(scopeGlobalJson.RootElement.GetProperty("items").EnumerateArray());

        // 3. Stream isolation: marketing stream key sees marketing stream row, not transactional stream row.
        using var marketingSearchReq = new HttpRequestMessage(HttpMethod.Get, "/v1/suppressions?scopeKind=stream");
        marketingSearchReq.Headers.Add(ApiKeyAuthenticationOptions.DefaultHeaderName, MarketingApiKey);
        var marketingSearchResp = await client.SendAsync(marketingSearchReq);
        Assert.Equal(HttpStatusCode.OK, marketingSearchResp.StatusCode);
        using var marketingJson = JsonDocument.Parse(await marketingSearchResp.Content.ReadAsStringAsync());
        Assert.Equal(1, marketingJson.RootElement.GetProperty("totalCount").GetInt32());
        Assert.Equal(
            marketingStreamBounce.Id,
            marketingJson.RootElement.GetProperty("items")[0].GetProperty("id").GetGuid());

        // 4. App isolation: reports app key sees reports app row, not billing app rows.
        using var reportsSearchReq = new HttpRequestMessage(HttpMethod.Get, "/v1/suppressions?includeGlobal=false");
        reportsSearchReq.Headers.Add(ApiKeyAuthenticationOptions.DefaultHeaderName, ReportsApiKey);
        var reportsSearchResp = await client.SendAsync(reportsSearchReq);
        Assert.Equal(HttpStatusCode.OK, reportsSearchResp.StatusCode);
        var reportsBody = await reportsSearchResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain(acmeAppComplaint.Id.ToString("D"), reportsBody, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(reportsAppComplaint.Id.ToString("D"), reportsBody, StringComparison.OrdinalIgnoreCase);

        // 5. Cross-app or cross-stream query parameters fail with 403.
        using var crossAppReq = new HttpRequestMessage(HttpMethod.Get, "/v1/suppressions?appId=reports");
        crossAppReq.Headers.Add(ApiKeyAuthenticationOptions.DefaultHeaderName, PrimaryApiKey);
        var crossAppResp = await client.SendAsync(crossAppReq);
        Assert.Equal(HttpStatusCode.Forbidden, crossAppResp.StatusCode);

        using var crossStreamReq = new HttpRequestMessage(HttpMethod.Get, "/v1/suppressions?streamId=marketing");
        crossStreamReq.Headers.Add(ApiKeyAuthenticationOptions.DefaultHeaderName, PrimaryApiKey);
        var crossStreamResp = await client.SendAsync(crossStreamReq);
        Assert.Equal(HttpStatusCode.Forbidden, crossStreamResp.StatusCode);

        // 6. Masked CSV export with formula neutralization and no global or foreign rows.
        using var exportReq = new HttpRequestMessage(HttpMethod.Get, "/v1/suppressions/export?includeGlobal=true");
        exportReq.Headers.Add(ApiKeyAuthenticationOptions.DefaultHeaderName, PrimaryApiKey);
        var exportResp = await client.SendAsync(exportReq);
        Assert.Equal(HttpStatusCode.OK, exportResp.StatusCode);
        Assert.Equal("text/csv", exportResp.Content.Headers.ContentType?.MediaType);

        var csv = await exportResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain(globalHold.Id.ToString("D"), csv, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("global.hold@example.invalid", csv, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(SuppressionQuery.MaskRecipient(globalHold.Recipient), csv, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(",global,", csv, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret.complainer@example.invalid", csv, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("marketing.user@example.invalid", csv, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("reports.user@example.invalid", csv, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("globex.user@example.invalid", csv, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("'=HYPERLINK(\"\"http://bad.invalid\"\")/pg-http-app-1", csv, StringComparison.Ordinal);

        // 7. Complaint guard refuses override with 403; global and foreign rows return 404 (privacy non-disclosure); in-scope bounce is 200.
        using var complaintReq = new HttpRequestMessage(
            HttpMethod.Post,
            $"/v1/suppressions/{acmeAppComplaint.Id:D}/override");
        complaintReq.Headers.Add(ApiKeyAuthenticationOptions.DefaultHeaderName, PrimaryApiKey);
        var complaintResp = await client.SendAsync(complaintReq);
        Assert.Equal(HttpStatusCode.Forbidden, complaintResp.StatusCode);
        Assert.Contains(
            SuppressionEndpoints.ComplaintOverrideForbiddenProblemType,
            await complaintResp.Content.ReadAsStringAsync(),
            StringComparison.Ordinal);

        using var globalReq = new HttpRequestMessage(
            HttpMethod.Post,
            $"/v1/suppressions/{globalHold.Id:D}/override");
        globalReq.Headers.Add(ApiKeyAuthenticationOptions.DefaultHeaderName, PrimaryApiKey);
        var globalResp = await client.SendAsync(globalReq);
        Assert.Equal(HttpStatusCode.NotFound, globalResp.StatusCode);

        using var foreignStreamReq = new HttpRequestMessage(
            HttpMethod.Post,
            $"/v1/suppressions/{marketingStreamBounce.Id:D}/override");
        foreignStreamReq.Headers.Add(ApiKeyAuthenticationOptions.DefaultHeaderName, PrimaryApiKey);
        var foreignStreamResp = await client.SendAsync(foreignStreamReq);
        Assert.Equal(HttpStatusCode.NotFound, foreignStreamResp.StatusCode);

        using var bounceReq = new HttpRequestMessage(
            HttpMethod.Post,
            $"/v1/suppressions/{acmeStreamBounce.Id:D}/override");
        bounceReq.Headers.Add(ApiKeyAuthenticationOptions.DefaultHeaderName, PrimaryApiKey);
        var bounceResp = await client.SendAsync(bounceReq);
        Assert.Equal(HttpStatusCode.OK, bounceResp.StatusCode);
    }

    [Fact]
    public async Task OptInLocalApiHost_And_ListAsync_Exclude_Global_Prefix_Beyond_DefaultCap_Without_Starving_Scoped_Inventory()
    {
        var globalCount = SuppressionStore.DefaultQueryLimit + 5;
        var globalRecords = Enumerable.Range(0, globalCount)
            .Select(i => SuppressionRecord.CreateGlobal(
                $"global.prefix.{i:D4}@example.invalid",
                SuppressionReason.Complaint,
                SuppressionQueryTests.BaseTime.AddSeconds(i)))
            .ToArray();

        var inScopeTenant = SuppressionRecord.CreateTenant(
            SuppressionQueryTests.AcmeTenant,
            "scoped.tenant@example.invalid",
            SuppressionReason.InvalidRecipient,
            "feedback.local",
            "pg-prefix-tenant-1",
            SuppressionQueryTests.BaseTime.AddHours(1));
        var inScopeStream = SuppressionRecord.Create(
            SuppressionQueryTests.AcmeBillingTransactional,
            "scoped.stream@example.invalid",
            SuppressionReason.InvalidRecipient,
            "feedback.local",
            "pg-prefix-stream-1",
            SuppressionQueryTests.BaseTime.AddHours(1).AddMinutes(1));
        var wrongApp = SuppressionRecord.Create(
            SuppressionQueryTests.AcmeReportsTransactional,
            "wrong.app@example.invalid",
            SuppressionReason.InvalidRecipient,
            "feedback.local",
            "pg-prefix-wrong-app",
            SuppressionQueryTests.BaseTime.AddHours(1).AddMinutes(2));
        var wrongTenant = SuppressionRecord.Create(
            SuppressionQueryTests.GlobexBillingTransactional,
            "wrong.tenant@example.invalid",
            SuppressionReason.InvalidRecipient,
            "feedback.local",
            "pg-prefix-wrong-tenant",
            SuppressionQueryTests.BaseTime.AddHours(1).AddMinutes(3));

        await using (var seedContext = _fixture.CreateContext())
        {
            var seedStore = new SuppressionStore(seedContext);
            foreach (var record in globalRecords.Concat(new[] { inScopeTenant, inScopeStream, wrongApp, wrongTenant }))
            {
                var write = await seedStore.RecordAsync(record);
                Assert.Equal(SuppressionWriteStatus.Recorded, write.Status);
            }

            // Direct store check: small limit returns only authorized rows, never starved by older global prefix.
            var bounded = await seedStore.ListAsync(SuppressionQueryTests.AcmeBillingTransactional, limit: 2);
            Assert.Equal(
                new[] { inScopeTenant.Id, inScopeStream.Id },
                bounded.Select(r => r.Id).ToArray());

            // Global enforcement remains active across tenants/apps/streams.
            var enforcedAcme = await seedStore.IsSuppressedAsync(
                SuppressionQueryTests.AcmeBillingTransactional,
                globalRecords[0].Recipient);
            Assert.True(enforcedAcme.IsSuppressed);

            var enforcedGlobex = await seedStore.IsSuppressedAsync(
                SuppressionQueryTests.GlobexBillingTransactional,
                globalRecords[0].Recipient);
            Assert.True(enforcedGlobex.IsSuppressed);
        }

        using var factory = CreateOptInHostFactory(withReader: true);
        using var client = factory.CreateClient();

        // JSON search with includeGlobal=true still returns only the 2 in-scope rows.
        using var searchReq = new HttpRequestMessage(HttpMethod.Get, "/v1/suppressions?includeGlobal=true");
        searchReq.Headers.Add(ApiKeyAuthenticationOptions.DefaultHeaderName, PrimaryApiKey);
        var searchResp = await client.SendAsync(searchReq);
        Assert.Equal(HttpStatusCode.OK, searchResp.StatusCode);

        var searchBody = await searchResp.Content.ReadAsStringAsync();
        Assert.Contains(inScopeTenant.Id.ToString("D"), searchBody, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(inScopeStream.Id.ToString("D"), searchBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(globalRecords[0].Id.ToString("D"), searchBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(wrongApp.Id.ToString("D"), searchBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(wrongTenant.Id.ToString("D"), searchBody, StringComparison.OrdinalIgnoreCase);
        using var searchJson = JsonDocument.Parse(searchBody);
        Assert.Equal(2, searchJson.RootElement.GetProperty("totalCount").GetInt32());

        // scopeKind=global returns 0 rows.
        using var scopeGlobalReq = new HttpRequestMessage(HttpMethod.Get, "/v1/suppressions?scopeKind=global");
        scopeGlobalReq.Headers.Add(ApiKeyAuthenticationOptions.DefaultHeaderName, PrimaryApiKey);
        var scopeGlobalResp = await client.SendAsync(scopeGlobalReq);
        Assert.Equal(HttpStatusCode.OK, scopeGlobalResp.StatusCode);
        using var scopeGlobalJson = JsonDocument.Parse(await scopeGlobalResp.Content.ReadAsStringAsync());
        Assert.Equal(0, scopeGlobalJson.RootElement.GetProperty("totalCount").GetInt32());

        // CSV export with includeGlobal=true contains only the 2 masked in-scope rows and no globals.
        using var csvReq = new HttpRequestMessage(HttpMethod.Get, "/v1/suppressions/export?includeGlobal=true");
        csvReq.Headers.Add(ApiKeyAuthenticationOptions.DefaultHeaderName, PrimaryApiKey);
        var csvResp = await client.SendAsync(csvReq);
        Assert.Equal(HttpStatusCode.OK, csvResp.StatusCode);
        var csv = await csvResp.Content.ReadAsStringAsync();
        Assert.Contains(SuppressionQuery.MaskRecipient(inScopeTenant.Recipient), csv, StringComparison.Ordinal);
        Assert.Contains(SuppressionQuery.MaskRecipient(inScopeStream.Recipient), csv, StringComparison.Ordinal);
        Assert.DoesNotContain(",global,", csv, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(globalRecords[0].Id.ToString("D"), csv, StringComparison.OrdinalIgnoreCase);

        // Global ID override returns 404 (privacy non-disclosure).
        using var globalOverrideReq = new HttpRequestMessage(
            HttpMethod.Post,
            $"/v1/suppressions/{globalRecords[0].Id:D}/override");
        globalOverrideReq.Headers.Add(ApiKeyAuthenticationOptions.DefaultHeaderName, PrimaryApiKey);
        var globalOverrideResp = await client.SendAsync(globalOverrideReq);
        Assert.Equal(HttpStatusCode.NotFound, globalOverrideResp.StatusCode);
    }

    [Fact]
    public async Task PortalMemberSearchUsesBoundedMaskedPagesFromPostgres()
    {
        const string route = PortalEndpoints.BasePath + "/suppressions";
        const string appRecipient = "app.complaint@example.invalid";
        const string streamRecipient = "stream.complaint@example.invalid";
        var scope = SuppressionQueryTests.AcmeBillingTransactional;
        var timestamp = SuppressionQueryTests.BaseTime;
        var app = SuppressionRecord.CreateApp(scope.Tenant, scope.App, appRecipient, SuppressionReason.Complaint,
            "fixture-feedback", "private-app-event", timestamp);
        var stream = SuppressionRecord.Create(scope, streamRecipient, SuppressionReason.Complaint,
            "fixture-feedback", "private-stream-event", timestamp);
        var nonMatching = SuppressionRecord.CreateTenant(scope.Tenant, "invalid@example.invalid",
            SuppressionReason.InvalidRecipient, "fixture-feedback", "private-invalid-event", timestamp.AddMinutes(-1));
        var invisible = new[]
        {
            SuppressionRecord.CreateGlobal("global@example.invalid", SuppressionReason.Complaint, timestamp.AddMinutes(-2)),
            SuppressionRecord.Create(SuppressionQueryTests.AcmeBillingMarketing, "other-stream@example.invalid",
                SuppressionReason.Complaint, "fixture-feedback", "private-other-stream", timestamp.AddMinutes(-2)),
            SuppressionRecord.Create(SuppressionQueryTests.AcmeReportsTransactional, "other-app@example.invalid",
                SuppressionReason.Complaint, "fixture-feedback", "private-other-app", timestamp.AddMinutes(-2)),
            SuppressionRecord.Create(SuppressionQueryTests.GlobexBillingTransactional, "other-tenant@example.invalid",
                SuppressionReason.Complaint, "fixture-feedback", "private-other-tenant", timestamp.AddMinutes(-2)),
        };
        await using (var db = _fixture.CreateContext())
        {
            var store = new SuppressionStore(db);
            foreach (var record in invisible.Concat(new[] { nonMatching, app, stream }))
                Assert.Equal(SuppressionWriteStatus.Recorded, (await store.RecordAsync(record)).Status);
        }

        var expected = new[] { app, stream }.OrderBy(record => record.Id.ToString("D"), StringComparer.Ordinal).ToArray();
        var member = new PortalEndpoints.PortalGrant(scope, "fixture-member", CustomerProjectRole.Viewer);
        var signIn = new PortalEndpointTests.Fixture { Authenticated = false, Grant = member };
        using var host = PortalEndpointTests.Host(signIn, CreateReadConnection());
        using var client = host.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(route)).StatusCode);
        signIn.Authenticated = true;
        signIn.Grant = new(scope, "fixture-operator", IsSupportOperator: true);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(route)).StatusCode);
        signIn.Grant = member;

        using var first = await client.GetAsync(route + "?reason=complaint&limit=1");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.True(first.Headers.CacheControl?.NoStore);
        var body = await first.Content.ReadAsStringAsync();
        Assert.DoesNotContain(appRecipient, body);
        Assert.DoesNotContain(streamRecipient, body);
        Assert.DoesNotContain("private-", body);
        Assert.DoesNotContain("canOverride", body);
        using var firstPage = JsonDocument.Parse(body);
        var firstItem = Assert.Single(firstPage.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal(expected[0].Id, firstItem.GetProperty("id").GetGuid());
        Assert.Equal(SuppressionQuery.MaskRecipient(expected[0].Recipient), firstItem.GetProperty("maskedRecipient").GetString());
        Assert.True(firstPage.RootElement.GetProperty("hasMore").GetBoolean());
        var cursor = firstPage.RootElement.GetProperty("nextCursor").GetString();
        Assert.False(string.IsNullOrWhiteSpace(cursor));

        using var next = await client.GetAsync(route + $"?reason=complaint&limit=1&cursor={cursor}");
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
        var lastPage = await next.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(expected[1].Id, Assert.Single(lastPage.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        Assert.False(lastPage.GetProperty("hasMore").GetBoolean());
        Assert.Equal(JsonValueKind.Null, lastPage.GetProperty("nextCursor").ValueKind);

        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(route + $"?reason=invalid_recipient&cursor={cursor}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(route + $"?reason=complaint&cursor={cursor}x")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(route + "?limit=101")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(route + "?streamId=marketing")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(route + "?recipient=example.invalid")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(route + $"/{stream.Id:D}")).StatusCode);

        signIn.Grant = member with { Scope = SuppressionQueryTests.AcmeBillingMarketing };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(route + $"?reason=complaint&cursor={cursor}")).StatusCode);
        // The tenant-level invalid recipient is shared. A different tenant has no invalid recipients.
        var sharedPage = await client.GetFromJsonAsync<JsonElement>(route + "?reason=invalid_recipient&limit=1");
        Assert.Equal(nonMatching.Id, Assert.Single(sharedPage.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        signIn.Grant = member with { Scope = SuppressionQueryTests.GlobexBillingTransactional };
        var emptyPage = await client.GetFromJsonAsync<JsonElement>(route + "?reason=invalid_recipient&limit=1");
        Assert.Empty(emptyPage.GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(route + $"/{stream.Id:D}")).StatusCode);
    }

    private string CreateReadConnection() => new NpgsqlConnectionStringBuilder(_fixture.ConnectionString)
    {
        Options = "-c default_transaction_read_only=on",
    }.ConnectionString;

    private WebApplicationFactory<Program> CreateOptInHostFactory(bool withReader) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Mailer:Endpoints:SuppressionsEnabled", "true");
            builder.UseSetting("ConnectionStrings:MailerSuppressionRead", withReader ? CreateReadConnection() : string.Empty);
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IApiCredentialLookup>();
                services.AddSingleton<IApiCredentialLookup>(new SuppressionQueryTests.FixedCredentialLookup(
                    ApiCredential.Create(
                        Guid.Parse("11111111-1111-1111-1111-111111111111"),
                        SuppressionQueryTests.AcmeBillingTransactional,
                        PrimaryApiKey),
                    ApiCredential.Create(
                        Guid.Parse("22222222-2222-2222-2222-222222222222"),
                        SuppressionQueryTests.AcmeBillingMarketing,
                        MarketingApiKey),
                    ApiCredential.Create(
                        Guid.Parse("33333333-3333-3333-3333-333333333333"),
                        SuppressionQueryTests.AcmeReportsTransactional,
                        ReportsApiKey),
                    ApiCredential.Create(
                        Guid.Parse("44444444-4444-4444-4444-444444444444"),
                        SuppressionQueryTests.GlobexBillingTransactional,
                        ForeignApiKey)));
            });
        });

    private async Task<bool> TableExistsAsync(string table)
    {
        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT to_regclass(@name) IS NOT NULL", connection);
        command.Parameters.AddWithValue("name", table);
        return (bool)(await command.ExecuteScalarAsync())!;
    }
}
