using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Mailer.Api.Endpoints;
using Mailer.Api.Security;
using Mailer.Application.Status;
using Mailer.Application.Suppression;
using Mailer.Application.Usage;
using Mailer.Domain.Customers;
using Mailer.Domain.Security;
using Mailer.Domain.Suppression;
using Mailer.Domain.Tenancy;
using Mailer.Domain.Usage;
using Mailer.Persistence.PostgreSql;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

using static Mailer.Api.Endpoints.PortalEndpoints;

namespace Mailer.Tests;

public sealed class PortalEndpointTests
{
    private static readonly Scope Project = Scope.Create(
        TenantId.Create("fixture-tenant"), AppId.Create("fixture-project"), StreamId.Create("transactional"));
    private static readonly Scope OtherProject = Scope.Create(
        TenantId.Create("fixture-other"), AppId.Create("other-project"), StreamId.Create("transactional"));
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 0, 0, 0, TimeSpan.Zero);
    private const string DomainToken = "fixture-private-domain-token";
    private const string Recipient = "fixture-person@example.invalid";
    private const string SendKey = "mailer-fixture-" + "portal-send-key-only";
    private const string SourceEventId = "fixture-ses:provider-reference-fixture";

    [Fact]
    public async Task RealHostKeepsThePortalOffByDefault()
    {
        using var factory = new WebApplicationFactory<Program>();
        using var http = factory.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(BasePath + "/usage")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(BasePath + "/suppressions")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(BasePath + $"/support/cases/{Guid.NewGuid():D}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/health")).StatusCode);
    }

    [Fact]
    public async Task MissingPortalCompositionAndSendKeyAloneCannotRead()
    {
        using var unconfigured = Host(null);
        using var unconfiguredHttp = unconfigured.CreateClient();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await unconfiguredHttp.GetAsync(BasePath + "/usage")).StatusCode);

        var fixture = new Fixture { Authenticated = false };
        using var factory = Host(fixture);
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add(ApiKeyAuthenticationOptions.DefaultHeaderName, SendKey);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync(BasePath + "/usage")).StatusCode);
        Assert.Null(fixture.LastUsageQuery);

        fixture.Authenticated = true;
        fixture.Grant = null;
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync(BasePath + "/usage")).StatusCode);
        Assert.Null(fixture.LastUsageQuery);
    }

    [Fact]
    public async Task DomainAndSuppressionUseOnlyTheServerScopeAndMaskPrivateFields()
    {
        var fixture = new Fixture
        {
            Domain = DomainChallenge.CreatePending(Guid.NewGuid(), Project, "fixture.example.invalid", DomainToken, Now),
            Suppression = SuppressionRecord.Create(Project, Recipient, SuppressionReason.Complaint,
                "fixture-namespace", "provider-event-fixture", Now),
        };
        using var factory = Host(fixture);
        using var http = factory.CreateClient();

        using var domain = await http.GetAsync(BasePath + $"/domains/{fixture.Domain.Id}");
        Assert.Equal(HttpStatusCode.OK, domain.StatusCode);
        Assert.True(domain.Headers.CacheControl?.NoStore);
        Assert.False(domain.Headers.Contains("WWW-Authenticate"));
        Assert.Equal(Project, fixture.DomainScope);
        var body = await domain.Content.ReadAsStringAsync();
        Assert.Contains("fixture.example.invalid", body);
        Assert.DoesNotContain(DomainToken, body);
        Assert.DoesNotContain("requiredRecords", body);

        using var suppressed = await http.GetAsync(BasePath + $"/suppressions/{fixture.Suppression.Id}");
        Assert.Equal(HttpStatusCode.OK, suppressed.StatusCode);
        Assert.Equal(Project, fixture.SuppressionScope);
        body = await suppressed.Content.ReadAsStringAsync();
        Assert.Contains(SuppressionQuery.MaskRecipient(Recipient), body);
        Assert.DoesNotContain(Recipient, body);
        Assert.DoesNotContain("provider-event-fixture", body);
        Assert.DoesNotContain("canOverride", body);

        fixture.Domain = DomainChallenge.CreatePending(Guid.NewGuid(), OtherProject, "foreign.example.invalid", DomainToken, Now);
        using var foreign = await http.GetAsync(BasePath + $"/domains/{fixture.Domain.Id}");
        fixture.Domain = null;
        using var absent = await http.GetAsync(BasePath + $"/domains/{Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal(absent.StatusCode, foreign.StatusCode);
        Assert.DoesNotContain("foreign.example.invalid", await foreign.Content.ReadAsStringAsync());

        fixture.Suppression = SuppressionRecord.CreateGlobal(Recipient, SuppressionReason.Complaint, Now);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(BasePath + $"/suppressions/{fixture.Suppression.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await http.PostAsync(BasePath + $"/suppressions/{fixture.Suppression.Id}", null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync(BasePath + $"/suppressions/{fixture.Suppression.Id}?tenantId=another")).StatusCode);
    }

    [Fact]
    public async Task ProjectLogRequiresASeparateProjectGrantAndReducesTheResult()
    {
        var fixture = new Fixture();
        using var factory = Host(fixture);
        using var http = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync(BasePath + "/events")).StatusCode);
        Assert.Null(fixture.LastEventQuery);

        fixture.Grant = fixture.Grant! with { CanReadProjectLog = true };
        var messageId = Guid.NewGuid();
        using var page = await http.GetAsync(BasePath + $"/events?messageId={messageId}&limit=3");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal(new EventQueryEndpoints.EventQueryRequest(Project.Tenant, Project.App, messageId, null, null, 3),
            fixture.LastEventQuery);
        var body = await page.Content.ReadAsStringAsync();
        Assert.DoesNotContain("provider-reference-fixture", body);
        Assert.DoesNotContain("attemptId", body);
        Assert.DoesNotContain("recipientId", body);
        Assert.DoesNotContain("streamId", body);
        Assert.DoesNotContain("private-diagnostic", body);

        var coreCursor = EventPageCursor.Create(Now, SourceEventId).Encode();
        using var json = JsonDocument.Parse(body);
        var eventId = json.RootElement.GetProperty("items")[0].GetProperty("eventId").GetString();
        var cursor = json.RootElement.GetProperty("nextCursor").GetString();
        Assert.False(string.IsNullOrWhiteSpace(eventId));
        Assert.False(string.IsNullOrWhiteSpace(cursor));
        Assert.NotEqual(SourceEventId, eventId);
        Assert.NotEqual(coreCursor, cursor);
        Assert.False(EventPageCursor.TryParse(cursor, out _));

        using var next = await http.GetAsync(BasePath + $"/events?messageId={messageId}&limit=3&cursor={cursor}");
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
        Assert.Equal(coreCursor, fixture.LastEventQuery!.Cursor);

        fixture.LastEventQuery = null;
        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync(BasePath + "/events?cursor=malformed!")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await http.GetAsync(BasePath + $"/events?messageId={messageId}&cursor={coreCursor}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await http.GetAsync(BasePath + $"/events?messageId={messageId}&cursor={eventId}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await http.GetAsync(BasePath + $"/events?messageId={Guid.NewGuid()}&cursor={cursor}")).StatusCode);
        Assert.Null(fixture.LastEventQuery);

        fixture.Grant = new PortalGrant(OtherProject, "fixture-project-member", CustomerProjectRole.Viewer);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await http.GetAsync(BasePath + $"/events?messageId={messageId}&cursor={cursor}")).StatusCode);
        fixture.Grant = fixture.Grant with { CanReadProjectLog = true };
        Assert.Equal(HttpStatusCode.BadRequest,
            (await http.GetAsync(BasePath + $"/events?messageId={messageId}&cursor={cursor}")).StatusCode);
        Assert.Null(fixture.LastEventQuery);
    }

    [Fact]
    public async Task UsageReturnsAnAuthorizedEmptyWindowAndRejectsInvalidOrForeignInput()
    {
        var fixture = new Fixture();
        using var factory = Host(fixture);
        using var http = factory.CreateClient();
        using var page = await http.GetAsync(BasePath + "/usage?from=2026-12-01T00:00:00Z&to=2026-12-08T00:00:00Z&limit=4");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal(Project, fixture.LastUsageQuery!.Scope);
        Assert.Equal(4, fixture.LastUsageQuery.Limit);
        var result = await page.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Empty(result.GetProperty("items").EnumerateArray());
        Assert.True(result.GetProperty("totalsReconcile").GetBoolean());

        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync(BasePath + "/usage?limit=0")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync(BasePath + "/usage?limit=4&limit=5")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync(BasePath + "/usage?from=2026-12-10&to=2026-12-08")).StatusCode);
        var cursor = UsagePageCursor.Create(new DateOnly(2026, 12, 3), "other-stream").Encode();
        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync(BasePath + $"/usage?cursor={cursor}")).StatusCode);
        fixture.LastUsageQuery = null;
        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync(BasePath + "/usage?appId=other-project")).StatusCode);
        Assert.Null(fixture.LastUsageQuery);
        fixture.UsageResponseScope = OtherProject;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await http.GetAsync(BasePath + "/usage")).StatusCode);
    }

    [Fact]
    public async Task SupportIsCaseScopedAndReturnsNothingWhenAuditIsUnavailable()
    {
        var fixture = new Fixture { Grant = new PortalGrant(Project, "fixture-project-admin", CustomerProjectRole.Admin) };
        using var factory = Host(fixture);
        using var http = factory.CreateClient();
        string path = BasePath + $"/support/cases/{fixture.CaseId}";
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync(path)).StatusCode);
        Assert.Empty(fixture.SupportAudits);

        fixture.Grant = new PortalGrant(Project, "fixture-operator", IsSupportOperator: true);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync(BasePath + "/usage")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(BasePath + $"/support/cases/{Guid.NewGuid()}")).StatusCode);
        fixture.Grant = new PortalGrant(OtherProject, "fixture-operator", IsSupportOperator: true);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(path)).StatusCode);
        Assert.Empty(fixture.SupportAudits);

        fixture.Grant = new PortalGrant(Project, "fixture-operator", IsSupportOperator: true);
        fixture.CanAudit = false;
        using var unavailable = await http.GetAsync(path);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
        Assert.DoesNotContain("private-audit-diagnostic", await unavailable.Content.ReadAsStringAsync());
        Assert.Empty(fixture.SupportAudits);

        fixture.CanAudit = true;
        using var accepted = await http.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal((fixture.CaseId, "fixture-operator", Project.Tenant, Project.App), Assert.Single(fixture.SupportAudits));
        var result = await accepted.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("DeliveryPending", result.GetProperty("diagnosis").GetString());
        Assert.Equal(3, result.EnumerateObject().Count());
    }

    internal static WebApplicationFactory<Program> Host(
        Fixture? fixture, string? suppressionReadConnection = null, string? eventReadConnection = null,
        bool enableCoreEventFixture = false, string? domainReadConnection = null,
        string? usageReadConnection = null, string? supportConnection = null, string? authorizationReadConnection = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Mailer:Endpoints:PortalEnabled", "true");
            if (suppressionReadConnection is not null)
                builder.UseSetting("ConnectionStrings:MailerSuppressionRead", suppressionReadConnection);
            if (eventReadConnection is not null)
                builder.UseSetting("ConnectionStrings:MailerPortalEventRead", eventReadConnection);
            if (domainReadConnection is not null)
                builder.UseSetting("ConnectionStrings:MailerPortalDomainRead", domainReadConnection);
            if (usageReadConnection is not null)
                builder.UseSetting("ConnectionStrings:MailerPortalUsageRead", usageReadConnection);
            if (supportConnection is not null)
                builder.UseSetting("ConnectionStrings:MailerPortalSupport", supportConnection);
            if (authorizationReadConnection is not null)
                builder.UseSetting("ConnectionStrings:MailerPortalAuthorizationRead", authorizationReadConnection);
            if (fixture is null)
                return;

            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton(fixture);
                services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, FixtureSession>(SessionScheme, _ => { });
                services.AddSingleton<IApiCredentialLookup>(fixture);
                if (authorizationReadConnection is null)
                    services.AddSingleton<IPortalGrantResolver>(fixture);
                if (supportConnection is null)
                    services.AddSingleton<IPortalSupportReader>(fixture);
                services.AddSingleton<DomainEndpoints.IDomainChallengePort>(fixture);
                if (domainReadConnection is null)
                    services.AddSingleton<IPortalDomainStatusReader>(fixture);
                if (eventReadConnection is null)
                    services.AddKeyedSingleton<EventQueryEndpoints.IEventQueryReader>(typeof(PortalEndpoints), fixture);
                if (enableCoreEventFixture)
                    services.AddSingleton<EventQueryEndpoints.IEventQueryReader>(fixture);
                services.AddSingleton<IUsageQueryReader>(fixture);
                if (usageReadConnection is null)
                    services.AddKeyedSingleton<IUsageQueryReader>(typeof(PortalEndpoints), fixture);
                if (suppressionReadConnection is null)
                    services.AddSingleton<ISuppressionQueryReader>(fixture);
            });
        });

    private sealed class FixtureSession(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder,
        Fixture fixture) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(fixture.Authenticated
            ? AuthenticateResult.Success(new AuthenticationTicket(
                fixture.Principal ?? new ClaimsPrincipal(
                    new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "fixture-session")], Scheme.Name)),
                Scheme.Name))
            : AuthenticateResult.NoResult());
    }

    internal sealed class Fixture : IPortalGrantResolver, IPortalSupportReader, IApiCredentialLookup,
        DomainEndpoints.IDomainChallengePort, IPortalDomainStatusReader, EventQueryEndpoints.IEventQueryReader,
        IUsageQueryReader, ISuppressionQueryReader
    {
        public bool Authenticated { get; set; } = true;
        public ClaimsPrincipal? Principal { get; set; }
        public PortalGrant? Grant { get; set; } = new(Project, "fixture-project-member", CustomerProjectRole.Viewer);
        public DomainChallenge? Domain { get; set; }
        public SuppressionRecord? Suppression { get; set; }
        public Scope? DomainScope { get; private set; }
        public Scope? SuppressionScope { get; private set; }
        public EventQueryEndpoints.EventQueryRequest? LastEventQuery { get; set; }
        public UsageQuery? LastUsageQuery { get; set; }
        public Scope UsageResponseScope { get; set; } = Project;
        public Guid CaseId { get; } = Guid.NewGuid();
        public bool CanAudit { get; set; } = true;
        public List<(Guid Case, string Actor, TenantId Tenant, AppId App)> SupportAudits { get; } = [];

        public Task<PortalGrant?> ResolveAsync(ClaimsPrincipal session, CancellationToken cancellationToken)
        {
            Assert.Equal("fixture-session", session.FindFirstValue(ClaimTypes.NameIdentifier));
            return Task.FromResult(Grant);
        }

        public ApiCredential? FindByPresentedKey(string? presentedKey) => presentedKey == SendKey
            ? ApiCredential.Create(Guid.NewGuid(), Project, SendKey)
            : null;

        public Task<DomainChallenge?> GetChallengeAsync(Scope scope, Guid id, CancellationToken cancellationToken)
        {
            DomainScope = scope;
            return Task.FromResult(Domain);
        }

        public async Task<DomainStatusRead?> ReadAsync(Scope scope, Guid id, CancellationToken cancellationToken)
        {
            var domain = await GetChallengeAsync(scope, id, cancellationToken);
            return domain is null
                ? null
                : new DomainStatusRead(domain.Id, domain.Scope, domain.Domain, domain.Status, domain.LastCheckedAt,
                    domain.VerifiedAt);
        }

        public Task<DomainChallenge> CreateChallengeAsync(DomainChallenge challenge, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<DomainChallenge?> FindByTokenAsync(string verificationToken, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<DomainChallenge> SaveVerificationAsync(DomainChallenge challenge, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<SuppressionRecord?> FindByIdAsync(Guid id, Scope scope, CancellationToken cancellationToken)
        {
            SuppressionScope = scope;
            return Task.FromResult(Suppression);
        }

        public Task<IReadOnlyList<SuppressionRecord>> ListAsync(Scope scope, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<EventQueryEndpoints.EventQueryResponse> ReadAsync(
            EventQueryEndpoints.EventQueryRequest query, CancellationToken cancellationToken)
        {
            LastEventQuery = query;
            return Task.FromResult(new EventQueryEndpoints.EventQueryResponse(
                [new(SourceEventId, query.MessageId ?? Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
                    "remote_accepted", Now, Now, "private-diagnostic", Project.Stream.Value)],
                EventPageCursor.Create(Now, SourceEventId).Encode(), true, query.Limit));
        }

        public Task<UsageQueryResult> ReadAsync(UsageQuery query, CancellationToken cancellationToken)
        {
            LastUsageQuery = query;
            return Task.FromResult(new UsageQueryResult(UsageResponseScope, query.Period.FromInclusive,
                query.Period.ToExclusive, UsageTotals.Empty, [], null, false, query.Limit));
        }

        public Task<SupportCaseRead?> ReadAndAuditAsync(
            Guid caseId, string actorId, TenantId tenant, AppId app, CancellationToken cancellationToken)
        {
            if (caseId != CaseId || actorId != "fixture-operator" || tenant != Project.Tenant || app != Project.App)
                return Task.FromResult<SupportCaseRead?>(null);
            if (!CanAudit)
                throw new InvalidOperationException("private-audit-diagnostic");

            SupportAudits.Add((caseId, actorId, tenant, app));
            return Task.FromResult<SupportCaseRead?>(new(caseId, tenant, app, SupportCaseState.Open, SupportDiagnosis.DeliveryPending));
        }
    }
}

public sealed class PostgresPortalEndpointTests(IntakeMigrationFixture database) : IClassFixture<IntakeMigrationFixture>
{
    [Fact]
    public async Task AuthenticationUsesCurrentServerSelectionMembershipAndExplicitCapabilities()
    {
        await database.ResetAsync();
        if (!await database.ScalarAsync<bool>("SELECT to_regclass('mailer_domain_challenges') IS NOT NULL;"))
            await database.ExecuteAsync(database.ReadMigration("013_domain_challenge.sql"));
        await database.ExecuteAsync(database.ReadMigration("015_customers.sql"));
        await database.ExecuteAsync(database.ReadMigration("020_portal_session_selections.sql"));
        await database.ExecuteAsync("""
            INSERT INTO mailer_customer_projects
                (id, tenant_id, project_id, display_name, onboarding_mode, project_state, external_activation_enabled,
                 external_activation_approval_ref, external_activated_by, external_activated_at, created_by, created_at)
            VALUES ('35000000-0000-4000-8000-000000000001', 'acme', 'billing', 'Fixture customer', 'InviteOnly',
                    'Active', true, 'fixture-approval', 'fixture-owner', now(), 'fixture-owner', now());
            INSERT INTO mailer_customer_roles
                (id, customer_project_id, tenant_id, project_id, member_id, role, status, invited_by, invited_at, accepted_at)
            VALUES ('35000000-0000-4000-8000-000000000002', '35000000-0000-4000-8000-000000000001', 'acme',
                    'billing', 'fixture-member', 'Viewer', 'Active', 'fixture-owner', now(), now());
            INSERT INTO mailer_portal_session_selections
                (id, identity_issuer, identity_subject, actor_id, tenant_id, app_id, stream_id, is_support_operator,
                 can_read_project_log, valid_from, expires_at)
            VALUES
                ('35000000-0000-4000-8000-000000000003', 'https://identity.example.invalid', 'member-a',
                 'fixture-member', 'acme', 'billing', 'transactional', false, false, now() - interval '5 minutes',
                 now() + interval '1 hour'),
                ('35000000-0000-4000-8000-000000000004', 'https://identity.example.invalid', 'operator-b',
                 'fixture-operator', 'acme', 'billing', 'transactional', true, false, now() - interval '5 minutes',
                 now() + interval '1 hour');
            """);

        var selected = Scope.Create(TenantId.Create("acme"), AppId.Create("billing"), StreamId.Create("transactional"));
        const string issuer = "https://identity.example.invalid";
        const string memberHandle = "35000000-0000-4000-8000-000000000003";
        const string operatorHandle = "35000000-0000-4000-8000-000000000004";
        static ClaimsPrincipal Session(string sessionIssuer, string subject, string handle) => new(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, subject, ClaimValueTypes.String, sessionIssuer),
            new Claim(SessionSelectionClaimType, handle, ClaimValueTypes.String, sessionIssuer),
        ], SessionScheme));

        var auth = new PortalEndpointTests.Fixture { Authenticated = false, UsageResponseScope = selected };
        var readConnection = new NpgsqlConnectionStringBuilder(database.ConnectionString)
        {
            Options = "-c default_transaction_read_only=on",
        }.ConnectionString;
        using var host = PortalEndpointTests.Host(auth, authorizationReadConnection: readConnection);
        using var http = host.CreateClient();
        const string usage = BasePath + "/usage";
        const string events = BasePath + "/events";
        string support = BasePath + $"/support/cases/{auth.CaseId:D}";
        async Task Expect(HttpStatusCode status, string path)
        {
            using var response = await http.GetAsync(path);
            Assert.Equal(status, response.StatusCode);
        }

        await Expect(HttpStatusCode.Unauthorized, usage);
        auth.Authenticated = true;
        auth.Principal = Session(issuer, "member-a", memberHandle);
        await Expect(HttpStatusCode.OK, usage);
        Assert.Equal(selected, auth.LastUsageQuery?.Scope);
        await Expect(HttpStatusCode.Forbidden, events);
        await Expect(HttpStatusCode.Forbidden, support);
        auth.Principal = Session("https://wrong-issuer.example.invalid", "member-a", memberHandle);
        await Expect(HttpStatusCode.Forbidden, usage);
        auth.Principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "member-a", ClaimValueTypes.String, issuer),
            new Claim(SessionSelectionClaimType, memberHandle, ClaimValueTypes.String, "https://wrong-issuer.example.invalid"),
        ], SessionScheme));
        await Expect(HttpStatusCode.Forbidden, usage);
        auth.Principal = Session(issuer, "member-a", operatorHandle);
        await Expect(HttpStatusCode.Forbidden, usage);

        var duplicate = Session(issuer, "member-a", memberHandle);
        ((ClaimsIdentity)duplicate.Identity!).AddClaim(new Claim(
            SessionSelectionClaimType, operatorHandle, ClaimValueTypes.String, issuer));
        auth.Principal = duplicate;
        await Expect(HttpStatusCode.Forbidden, usage);
        var multipleIdentities = Session(issuer, "member-a", memberHandle);
        multipleIdentities.AddIdentities(Session(issuer, "operator-b", operatorHandle).Identities);
        auth.Principal = multipleIdentities;
        await Expect(HttpStatusCode.Forbidden, usage);

        auth.Principal = Session(issuer, "operator-b", operatorHandle);
        await Expect(HttpStatusCode.Forbidden, usage);
        await Expect(HttpStatusCode.Forbidden, events);
        await Expect(HttpStatusCode.NotFound, support);

        auth.Principal = Session(issuer, "member-a", memberHandle);
        await database.ExecuteAsync("""
            UPDATE mailer_portal_session_selections SET can_read_project_log = true
            WHERE id = '35000000-0000-4000-8000-000000000003';
            """);
        await Expect(HttpStatusCode.OK, events);
        await database.ExecuteAsync("""
            UPDATE mailer_customer_projects SET external_activation_enabled = false,
                external_activation_approval_ref = NULL, external_activated_by = NULL, external_activated_at = NULL
            WHERE id = '35000000-0000-4000-8000-000000000001';
            """);
        await Expect(HttpStatusCode.Forbidden, usage);
        await database.ExecuteAsync("""
            UPDATE mailer_customer_projects SET external_activation_enabled = true,
                external_activation_approval_ref = 'fixture-approval', external_activated_by = 'fixture-owner',
                external_activated_at = now()
            WHERE id = '35000000-0000-4000-8000-000000000001';
            UPDATE mailer_customer_roles SET status = 'Revoked', revoked_by = 'fixture-owner', revoked_at = now()
            WHERE member_id = 'fixture-member';
            """);
        await Expect(HttpStatusCode.Forbidden, usage);

        await database.ExecuteAsync("""
            UPDATE mailer_portal_session_selections SET revoked_at = now()
            WHERE id = '35000000-0000-4000-8000-000000000004';
            """);
        auth.Principal = Session(issuer, "operator-b", operatorHandle);
        await Expect(HttpStatusCode.Forbidden, support);

        using var unconfigured = PortalEndpointTests.Host(auth, authorizationReadConnection: string.Empty);
        using var unconfiguredHttp = unconfigured.CreateClient();
        using var unavailable = await unconfiguredHttp.GetAsync(usage);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
        using var withoutScheme = PortalEndpointTests.Host(null, authorizationReadConnection: readConnection);
        using var withoutSchemeHttp = withoutScheme.CreateClient();
        using var noScheme = await withoutSchemeHttp.GetAsync(usage);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, noScheme.StatusCode);
    }

    [Fact]
    public async Task SupportRouteReturnsOnlyTheAssignedCaseWithACommittedAudit()
    {
        await database.ResetAsync();
        await database.ExecuteAsync(database.ReadMigration("019_portal_support_cases.sql"));
        await database.ExecuteAsync("""
            INSERT INTO mailer_portal_support_cases (id, tenant_id, app_id, assigned_actor_id, state, diagnosis)
            VALUES ('32000000-0000-4000-8000-000000000001', 'acme', 'billing', 'fixture-operator', 2, 3);
            """);

        static Scope Project(string tenant) =>
            Scope.Create(TenantId.Create(tenant), AppId.Create("billing"), StreamId.Create("transactional"));
        var grant = new PortalGrant(Project("acme"), "fixture-operator", IsSupportOperator: true);
        var auth = new PortalEndpointTests.Fixture { Authenticated = false, Grant = grant };
        using var host = PortalEndpointTests.Host(auth, supportConnection: database.ConnectionString);
        using var http = host.CreateClient();
        const string endpoint = BasePath + "/support/cases/32000000-0000-4000-8000-000000000001";
        using var anonymous = await http.GetAsync(endpoint);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        auth.Authenticated = true;
        auth.Grant = new PortalGrant(grant.Scope, grant.ActorId, CustomerProjectRole.Viewer);
        using var member = await http.GetAsync(endpoint);
        Assert.Equal(HttpStatusCode.Forbidden, member.StatusCode);
        Assert.Equal(0, await database.ScalarAsync<long>("SELECT COUNT(*) FROM mailer_portal_support_access;"));

        auth.Grant = grant;
        using var available = await http.GetAsync(endpoint);
        Assert.Equal(HttpStatusCode.OK, available.StatusCode);
        using var projection = JsonDocument.Parse(await available.Content.ReadAsStringAsync());
        Assert.Equal("32000000-0000-4000-8000-000000000001", projection.RootElement.GetProperty("id").GetString());
        Assert.Equal(nameof(SupportCaseState.Investigating), projection.RootElement.GetProperty("state").GetString());
        Assert.Equal(nameof(SupportDiagnosis.ConsentOrSuppression), projection.RootElement.GetProperty("diagnosis").GetString());
        Assert.Equal(3, projection.RootElement.EnumerateObject().Count());
        Assert.Equal(1, await database.ScalarAsync<long>("""
            SELECT COUNT(*) FROM mailer_portal_support_access
            WHERE tenant_id = 'acme' AND app_id = 'billing' AND actor_id = 'fixture-operator';
            """));

        auth.Grant = grant with { Scope = Project("globex") };
        using var foreign = await http.GetAsync(endpoint);
        auth.Grant = grant with { ActorId = "another-operator" };
        using var unassigned = await http.GetAsync(endpoint);
        auth.Grant = grant;
        using var absent = await http.GetAsync(BasePath + $"/support/cases/{Guid.NewGuid():D}");
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal(absent.StatusCode, unassigned.StatusCode);
        Assert.Equal(absent.StatusCode, foreign.StatusCode);
        Assert.Equal(1, await database.ScalarAsync<long>("SELECT COUNT(*) FROM mailer_portal_support_access;"));

        await database.ExecuteAsync("""
            ALTER TABLE mailer_portal_support_access
            ADD CONSTRAINT ck_fixture_reject_support_access CHECK (false) NOT VALID;
            """);
        try
        {
            using var auditFailure = await http.GetAsync(endpoint);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, auditFailure.StatusCode);
            Assert.DoesNotContain("ck_fixture_reject_support_access", await auditFailure.Content.ReadAsStringAsync());
            Assert.Equal(1, await database.ScalarAsync<long>("SELECT COUNT(*) FROM mailer_portal_support_access;"));
        }
        finally
        {
            await database.ExecuteAsync("""
                ALTER TABLE mailer_portal_support_access DROP CONSTRAINT ck_fixture_reject_support_access;
                """);
        }

        using var unconfigured = PortalEndpointTests.Host(auth, supportConnection: string.Empty);
        using var unconfiguredHttp = unconfigured.CreateClient();
        using var unavailable = await unconfiguredHttp.GetAsync(endpoint);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
        Assert.Empty(auth.SupportAudits);
    }

    [Fact]
    public async Task DomainStatusUsesItsOwnReadOnlyPostgresReader()
    {
        await database.ResetAsync();
        if (!await database.ScalarAsync<bool>("SELECT to_regclass('mailer_domain_challenges') IS NOT NULL;"))
            await database.ExecuteAsync(database.ReadMigration("013_domain_challenge.sql"));
        var tenant = TenantId.Create("acme");
        var app = AppId.Create("billing");
        var stream = StreamId.Create("transactional");
        var project = Scope.Create(tenant, app, stream);
        var now = new DateTimeOffset(2026, 12, 30, 0, 0, 0, TimeSpan.Zero);
        const string verificationToken = "domain-portal-fixture-value";
        var id = Guid.NewGuid();
        var challenge = DomainChallenge.CreatePending(id, project, "portal.example.invalid", verificationToken, now)
            .MarkVerified(now.AddMinutes(1));
        await using (var db = database.CreateContext())
            await new DomainChallengeStore(db).CreateAsync(challenge);

        var readConnection = new NpgsqlConnectionStringBuilder(database.ConnectionString)
        {
            Options = "-c default_transaction_read_only=on"
        }.ConnectionString;
        var member = new PortalGrant(project, "portal-fixture-member", CustomerProjectRole.Viewer);
        var auth = new PortalEndpointTests.Fixture
        {
            Grant = null,
            Domain = DomainChallenge.CreatePending(id, project, "core.example.invalid", verificationToken, now),
        };
        using var host = PortalEndpointTests.Host(auth, domainReadConnection: readConnection);
        using var http = host.CreateClient();
        var endpoint = BasePath + $"/domains/{id:D}";
        using var denied = await http.GetAsync(endpoint);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        auth.Grant = member;
        var body = await http.GetStringAsync(endpoint);
        using var page = JsonDocument.Parse(body);
        var item = page.RootElement;
        Assert.Equal(id, item.GetProperty("id").GetGuid());
        Assert.Equal(challenge.Domain, item.GetProperty("domain").GetString());
        Assert.Equal("verified", item.GetProperty("status").GetString());
        Assert.Equal(challenge.VerifiedAt, item.GetProperty("verifiedAt").GetDateTimeOffset());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("driftDetected").ValueKind);
        Assert.Equal(JsonValueKind.Null, item.GetProperty("routeDisabled").ValueKind);
        Assert.DoesNotContain(verificationToken, body, StringComparison.Ordinal);
        Assert.DoesNotContain("requiredRecords", body, StringComparison.Ordinal);
        Assert.DoesNotContain("failureReason", body, StringComparison.Ordinal);
        Assert.Null(auth.DomainScope);

        foreach (var other in new[]
        {
            Scope.Create(TenantId.Create("globex"), app, stream),
            Scope.Create(tenant, AppId.Create("alerts"), stream),
            Scope.Create(tenant, app, StreamId.Create("reports")),
        })
        {
            auth.Grant = member with { Scope = other };
            using var foreign = await http.GetAsync(endpoint);
            Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        }

        auth.Grant = member;
        using var unconfigured = PortalEndpointTests.Host(auth, domainReadConnection: string.Empty);
        using var unconfiguredHttp = unconfigured.CreateClient();
        using var unavailable = await unconfiguredHttp.GetAsync(endpoint);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
        Assert.Null(auth.DomainScope);

        await using var request = host.Services.CreateAsyncScope();
        var core = request.ServiceProvider.GetRequiredService<DomainEndpoints.IDomainChallengePort>();
        Assert.Same(auth.Domain, await core.GetChallengeAsync(project, id));
    }

    [Fact]
    public async Task UsageReadsBoundedUtcBucketsAndWholeWindowCounts()
    {
        await database.ResetAsync();
        await database.ExecuteAsync(database.ReadMigration("012_usage.sql"));
        await database.ExecuteAsync("""
            INSERT INTO mailer_applications (tenant_id, app_id, created_at) VALUES ('acme', 'alerts', now());
            INSERT INTO mailer_streams (tenant_id, app_id, stream_id, created_at) VALUES
              ('acme', 'alerts', 'transactional', now()), ('acme', 'billing', 'reports', now());
            """);

        var tenant = TenantId.Create("acme");
        var app = AppId.Create("billing");
        var stream = StreamId.Create("transactional");
        var project = Scope.Create(tenant, app, stream);
        var start = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var stop = start.AddDays(2);
        const string repeatedRecipient = "opaque-portal-recipient-a";
        await using (var db = database.CreateContext())
        {
            var store = new UsageStore(db);
            async Task Record(Scope scope, string eventId, string recipient, UsageCategory category, DateTimeOffset occurredAt)
            {
                var fact = UsageFact.Create(Guid.NewGuid(), scope, "portal-usage-fixture", eventId,
                    recipient, category, "fixture-event-digest", occurredAt);
                Assert.True((await store.RecordAsync(fact, stop.AddDays(1))).IsRecorded);
            }

            await Record(project, "start", repeatedRecipient, UsageCategory.Accepted, start);
            await Record(project, "second-day", repeatedRecipient, UsageCategory.Rejected, start.AddDays(1));
            await Record(project, "second-day-other", "opaque-recipient-b", UsageCategory.Suppressed, stop.AddTicks(-10));
            await Record(project, "before-start", "opaque-earlier", UsageCategory.Accepted, start.AddTicks(-10));
            await Record(project, "at-stop", "opaque-later", UsageCategory.Accepted, stop);
            await Record(Scope.Create(TenantId.Create("globex"), app, stream), "foreign-tenant", "opaque-foreign",
                UsageCategory.Accepted, start);
            await Record(Scope.Create(tenant, AppId.Create("alerts"), stream), "foreign-app", "opaque-foreign",
                UsageCategory.Accepted, start);
            await Record(Scope.Create(tenant, app, StreamId.Create("reports")), "foreign-stream", "opaque-foreign",
                UsageCategory.Accepted, start);
        }

        var readConnection = new NpgsqlConnectionStringBuilder(database.ConnectionString)
        {
            Options = "-c default_transaction_read_only=on -c timezone=Pacific/Honolulu"
        }.ConnectionString;
        var auth = new PortalEndpointTests.Fixture
        {
            Grant = new PortalGrant(project, "portal-fixture-member", CustomerProjectRole.Viewer),
            UsageResponseScope = project,
        };
        using var host = PortalEndpointTests.Host(auth, usageReadConnection: readConnection);
        using var http = host.CreateClient();
        const string window = BasePath + "/usage?from=2026-12-01T00:00:00Z&to=2026-12-03T00:00:00Z&limit=1";
        var firstBody = await http.GetStringAsync(window);
        Assert.DoesNotContain(repeatedRecipient, firstBody, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-event-digest", firstBody, StringComparison.Ordinal);
        using var firstPage = JsonDocument.Parse(firstBody);
        var first = firstPage.RootElement;
        var totals = first.GetProperty("totals");
        Assert.Equal(3, totals.GetProperty("totalEvents").GetInt64());
        Assert.Equal(2, totals.GetProperty("distinctRecipients").GetInt64());
        Assert.Equal(1, totals.GetProperty("acceptedEvents").GetInt64());
        Assert.Equal(1, totals.GetProperty("rejectedEvents").GetInt64());
        Assert.Equal(1, totals.GetProperty("suppressedEvents").GetInt64());
        Assert.True(first.GetProperty("totalsReconcile").GetBoolean());
        Assert.True(first.GetProperty("hasMore").GetBoolean());
        var firstDay = Assert.Single(first.GetProperty("items").EnumerateArray());
        Assert.Equal("2026-12-01", firstDay.GetProperty("periodDate").GetString());
        Assert.Equal(1, firstDay.GetProperty("totals").GetProperty("distinctRecipients").GetInt64());

        var cursor = Assert.IsType<string>(first.GetProperty("nextCursor").GetString());
        using var secondPage = JsonDocument.Parse(await http.GetStringAsync(window + "&cursor=" + Uri.EscapeDataString(cursor)));
        var second = secondPage.RootElement;
        Assert.Equal(totals.GetRawText(), second.GetProperty("totals").GetRawText());
        var secondDay = Assert.Single(second.GetProperty("items").EnumerateArray());
        Assert.Equal("2026-12-02", secondDay.GetProperty("periodDate").GetString());
        Assert.Equal(2, secondDay.GetProperty("totals").GetProperty("distinctRecipients").GetInt64());
        Assert.False(second.GetProperty("hasMore").GetBoolean());
        Assert.Equal(JsonValueKind.Null, second.GetProperty("nextCursor").ValueKind);

        var exhaustedCursor = UsagePageCursor.Create(new DateOnly(2026, 12, 2), stream.Value).Encode();
        using var exhaustedPage = JsonDocument.Parse(await http.GetStringAsync(
            window + "&cursor=" + Uri.EscapeDataString(exhaustedCursor)));
        Assert.Empty(exhaustedPage.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal(totals.GetRawText(), exhaustedPage.RootElement.GetProperty("totals").GetRawText());
        using var emptyPage = JsonDocument.Parse(await http.GetStringAsync(
            BasePath + "/usage?from=2026-12-08T00:00:00Z&to=2026-12-09T00:00:00Z"));
        Assert.Empty(emptyPage.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal(0, emptyPage.RootElement.GetProperty("totals").GetProperty("totalEvents").GetInt64());

        using var unconfigured = PortalEndpointTests.Host(auth, usageReadConnection: string.Empty);
        using var unconfiguredHttp = unconfigured.CreateClient();
        using var unavailable = await unconfiguredHttp.GetAsync(window);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
        Assert.Null(auth.LastUsageQuery);
    }
}
