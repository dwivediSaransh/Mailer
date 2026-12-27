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
using Mailer.Application.Security;
using Mailer.Application.Suppression;
using Mailer.Domain.Security;
using Mailer.Domain.Suppression;
using Mailer.Domain.Tenancy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for scoped suppression search, recipient masking, safe CSV export escaping,
/// and complaint-override refusal across both <see cref="SuppressionQuery"/> and
/// <see cref="SuppressionEndpoints"/>.
/// </summary>
public sealed class SuppressionQueryTests
{
    private const string PrimaryApiKey = "test_key_suppression_primary_01J8Z3K4Q5R6S7T8";
    private const string ForeignApiKey = "test_key_suppression_foreign_01J8Z3K4Q5R6S7T9";

    private static readonly DateTimeOffset BaseTime = new(2026, 12, 27, 9, 0, 0, TimeSpan.Zero);

    private static readonly TenantId AcmeTenant = TenantId.Create("acme");
    private static readonly TenantId GlobexTenant = TenantId.Create("globex");
    private static readonly AppId BillingApp = AppId.Create("billing");
    private static readonly AppId ReportsApp = AppId.Create("reports");
    private static readonly StreamId TransactionalStream = StreamId.Create("transactional");
    private static readonly StreamId MarketingStream = StreamId.Create("marketing");

    private static readonly Scope AcmeBillingTransactional = Scope.Create(AcmeTenant, BillingApp, TransactionalStream);
    private static readonly Scope AcmeBillingMarketing = Scope.Create(AcmeTenant, BillingApp, MarketingStream);
    private static readonly Scope AcmeReportsTransactional = Scope.Create(AcmeTenant, ReportsApp, TransactionalStream);
    private static readonly Scope GlobexBillingTransactional = Scope.Create(GlobexTenant, BillingApp, TransactionalStream);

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

    private sealed class FixedCredentialLookup : IApiCredentialLookup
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
