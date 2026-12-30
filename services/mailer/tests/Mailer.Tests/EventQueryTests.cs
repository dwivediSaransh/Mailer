using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Api.Endpoints;
using Mailer.Api.Security;
using Mailer.Application.Security;
using Mailer.Application.Status;
using Mailer.Contracts;
using Mailer.Domain.Security;
using Mailer.Domain.Tenancy;
using Mailer.Persistence.PostgreSql;
using Mailer.Tests.Fixtures;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for MLR-0273: local PostgreSQL tenant/app-scoped delivery event reader.
/// Exercises bound parameters, stable (occurred_at, event_id) ordering across tied timestamps,
/// bounded keyset pagination across page boundaries, tenant/app isolation for foreign IDs,
/// exclusion of quarantined evidence, and masking of sensitive/provider metadata.
/// Runs on the pre-provisioned shared PostgreSQL test container; no live mail or SES.
/// </summary>
public sealed class EventQueryTests : IAsyncLifetime
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

    private static readonly TenantId Acme = TenantId.Create("acme");
    private static readonly TenantId Globex = TenantId.Create("globex");
    private static readonly AppId Billing = AppId.Create("billing");
    private static readonly AppId Alerts = AppId.Create("alerts");

    private readonly EventQueryFixture _fixture = new();

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [Fact]
    public async Task PortalReadsProjectEventsThroughItsOwnReadOnlyPostgresReader()
    {
        const string endpoint = "/v1/portal/events";
        const string rawEventId = "portal-private-event-01";
        var message = Guid.NewGuid();
        var recipient = Guid.NewGuid();
        var otherAppMessage = Guid.NewGuid();
        var otherAppRecipient = Guid.NewGuid();
        var otherTenantMessage = Guid.NewGuid();
        var otherTenantRecipient = Guid.NewGuid();
        var project = Scope.Create(Acme, Billing, StreamId.Create("transactional"));
        await _fixture.SeedScopeAsync("acme", "billing", "transactional", message, recipient, "private@invalid.test");
        await _fixture.SeedScopeAsync("acme", "alerts", "transactional", otherAppMessage, otherAppRecipient, "app@invalid.test");
        await _fixture.SeedScopeAsync("globex", "billing", "transactional", otherTenantMessage, otherTenantRecipient, "tenant@invalid.test");
        await _fixture.InsertEventAsync(rawEventId, "acme", message, recipient, BaseTime, DeliveryEventType.Queued);
        await _fixture.InsertEventAsync("portal-private-event-02", "acme", message, recipient, BaseTime, DeliveryEventType.Leased);
        await _fixture.InsertEventAsync("other-app", "acme", otherAppMessage, otherAppRecipient, BaseTime, DeliveryEventType.Queued);
        await _fixture.InsertEventAsync("other-tenant", "globex", otherTenantMessage, otherTenantRecipient, BaseTime, DeliveryEventType.Queued);

        var auth = new PortalEndpointTests.Fixture
        {
            Grant = new PortalEndpoints.PortalGrant(project, "fixture-project-member",
                Mailer.Domain.Customers.CustomerProjectRole.Viewer),
        };
        using var host = PortalEndpointTests.Host(auth, eventReadConnection: _fixture.ReadConnectionString);
        using var http = host.CreateClient();
        using var denied = await http.GetAsync(endpoint);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        auth.Grant = auth.Grant with { CanReadProjectLog = true };

        var filtered = $"{endpoint}?messageId={message:D}";
        var firstText = await http.GetStringAsync(filtered + "&limit=1");
        Assert.DoesNotContain(rawEventId, firstText, StringComparison.Ordinal);
        Assert.DoesNotContain(recipient.ToString("D"), firstText, StringComparison.Ordinal);
        Assert.DoesNotContain("private@invalid.test", firstText, StringComparison.Ordinal);
        using var firstPage = JsonDocument.Parse(firstText);
        var queued = Assert.Single(firstPage.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal(message, queued.GetProperty("messageId").GetGuid());
        Assert.Equal("queued", queued.GetProperty("type").GetString());
        Assert.True(firstPage.RootElement.GetProperty("hasMore").GetBoolean());
        var cursor = Assert.IsType<string>(firstPage.RootElement.GetProperty("nextCursor").GetString());
        Assert.False(EventPageCursor.TryParse(cursor, out _));

        using var secondPage = JsonDocument.Parse(await http.GetStringAsync(
            filtered + "&limit=1&cursor=" + Uri.EscapeDataString(cursor)));
        var leased = Assert.Single(secondPage.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal("leased", leased.GetProperty("type").GetString());
        Assert.NotEqual(queued.GetProperty("eventId").GetString(), leased.GetProperty("eventId").GetString());
        Assert.False(secondPage.RootElement.GetProperty("hasMore").GetBoolean());
        using var otherFilter = await http.GetAsync(endpoint + "?cursor=" + Uri.EscapeDataString(cursor));
        Assert.Equal(HttpStatusCode.BadRequest, otherFilter.StatusCode);

        using var projectPage = JsonDocument.Parse(await http.GetStringAsync(endpoint));
        var items = projectPage.RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(2, items.Length);
        Assert.All(items, item => Assert.Equal(message, item.GetProperty("messageId").GetGuid()));
        foreach (var foreign in new[] { otherAppMessage, otherTenantMessage })
        {
            using var foreignPage = JsonDocument.Parse(await http.GetStringAsync($"{endpoint}?messageId={foreign:D}"));
            Assert.Empty(foreignPage.RootElement.GetProperty("items").EnumerateArray());
        }

        await using var scope = host.Services.CreateAsyncScope();
        var core = scope.ServiceProvider.GetRequiredService<EventQueryEndpoints.IEventQueryReader>();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            core.ReadAsync(new EventQueryEndpoints.EventQueryRequest(Acme, Billing, null, null, null, 1)));

        using var unconfigured = PortalEndpointTests.Host(
            auth, eventReadConnection: string.Empty, enableCoreEventFixture: true);
        using var unconfiguredHttp = unconfigured.CreateClient();
        using var unavailable = await unconfiguredHttp.GetAsync(endpoint);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
        Assert.Null(auth.LastEventQuery);
    }

    [Fact]
    public async Task PortalSummarizesOnlyAppliedRemoteFeedbackObservedInTheSelectedStream()
    {
        const string endpoint = "/v1/portal/feedback-health";
        const string connectionKey = "ConnectionStrings:MailerPortalFeedbackHealthRead";
        var start = BaseTime.AddHours(-24);
        var selected = Scope.Create(Acme, Billing, StreamId.Create("transactional"));
        var noObservations = Scope.Create(Acme, Billing, StreamId.Create("other"));
        var message = Guid.NewGuid();
        var recipient = Guid.NewGuid();
        await _fixture.SeedScopeAsync("acme", "billing", "transactional", message, recipient, "private@invalid.test");
        await _fixture.SeedScopeAsync("acme", "billing", "other", Guid.NewGuid(), Guid.NewGuid(), "empty@invalid.test");
        foreach (var (tenant, app, stream) in new[]
        {
            ("acme", "billing", "reports"), ("acme", "alerts", "transactional"), ("globex", "billing", "transactional"),
        })
        {
            var foreignMessage = Guid.NewGuid();
            var foreignRecipient = Guid.NewGuid();
            await _fixture.SeedScopeAsync(tenant, app, stream, foreignMessage, foreignRecipient, "foreign@invalid.test");
            await _fixture.InsertEventAsync($"{tenant}-{app}-{stream}", tenant, foreignMessage, foreignRecipient,
                BaseTime.AddMinutes(-10), DeliveryEventType.Bounce, DeliveryProvenanceClass.TransportRemote);
        }

        await _fixture.InsertEventAsync("accepted-late", "acme", message, recipient,
            start.AddHours(-2), DeliveryEventType.RemoteAccepted, DeliveryProvenanceClass.TransportRemote, observedAt: start);
        await _fixture.InsertEventAsync("delay", "acme", message, recipient,
            start, DeliveryEventType.Delay, DeliveryProvenanceClass.TransportRemote);
        await _fixture.InsertEventAsync("bounce", "acme", message, recipient,
            BaseTime.AddHours(-3), DeliveryEventType.Bounce, DeliveryProvenanceClass.TransportRemote);
        var latest = BaseTime.AddMinutes(-7);
        await _fixture.InsertEventAsync("complaint", "acme", message, recipient,
            latest.AddMinutes(-1), DeliveryEventType.Complaint, DeliveryProvenanceClass.TransportRemote);
        await _fixture.InsertEventAsync("expired", "acme", message, recipient,
            start.AddMinutes(-2), DeliveryEventType.Bounce, DeliveryProvenanceClass.TransportRemote);
        await _fixture.InsertEventAsync("end-exclusive", "acme", message, recipient,
            BaseTime.AddMinutes(-1), DeliveryEventType.Bounce, DeliveryProvenanceClass.TransportRemote);
        await _fixture.InsertEventAsync("quarantined", "acme", message, recipient,
            BaseTime.AddMinutes(-3), DeliveryEventType.Bounce, DeliveryProvenanceClass.TransportRemote,
            quarantined: true, quarantineReason: DeliveryQuarantineReasons.UnmatchedCorrelation);
        await _fixture.InsertEventAsync("local", "acme", message, recipient,
            BaseTime.AddMinutes(-2), DeliveryEventType.Queued);

        var member = new PortalEndpoints.PortalGrant(selected, "fixture-member",
            Mailer.Domain.Customers.CustomerProjectRole.Viewer);
        var auth = new PortalEndpointTests.Fixture { Grant = member, Authenticated = false };
        using var portal = PortalEndpointTests.Host(auth);
        using var configured = portal.WithWebHostBuilder(builder =>
        {
            builder.UseSetting(connectionKey, _fixture.ReadConnectionString);
            builder.ConfigureServices(services => services.AddSingleton<TimeProvider>(new FeedbackClock(BaseTime)));
        });
        using var http = configured.CreateClient();

        using var unauthenticated = await http.GetAsync(endpoint);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        auth.Authenticated = true;
        auth.Grant = new PortalEndpoints.PortalGrant(selected, "fixture-operator", IsSupportOperator: true);
        using var support = await http.GetAsync(endpoint);
        Assert.Equal(HttpStatusCode.Forbidden, support.StatusCode);
        auth.Grant = member;
        using var bogusScope = await http.GetAsync(endpoint + "?streamId=reports");
        Assert.Equal(HttpStatusCode.BadRequest, bogusScope.StatusCode);
        using var bogusStart = await http.GetAsync(endpoint + "?from=2026-12-28");
        Assert.Equal(HttpStatusCode.BadRequest, bogusStart.StatusCode);

        using var unconfigured = portal.WithWebHostBuilder(builder => builder.UseSetting(connectionKey, ""));
        using var unconfiguredHttp = unconfigured.CreateClient();
        using var unavailable = await unconfiguredHttp.GetAsync(endpoint);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
        using var disabled = configured.WithWebHostBuilder(builder => builder.UseSetting("Mailer:Endpoints:PortalEnabled", "false"));
        using var disabledHttp = disabled.CreateClient();
        using var disabledResponse = await disabledHttp.GetAsync(endpoint);
        Assert.Equal(HttpStatusCode.NotFound, disabledResponse.StatusCode);

        using var response = await http.GetAsync(endpoint);
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var populated = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var summary = populated.RootElement;
        Assert.Equal(start, summary.GetProperty("fromInclusive").GetDateTimeOffset());
        Assert.Equal(BaseTime, summary.GetProperty("toExclusive").GetDateTimeOffset());
        Assert.Equal(latest, summary.GetProperty("latestObservedAt").GetDateTimeOffset());
        Assert.Equal(7, summary.EnumerateObject().Count());
        var countFields = new[] { "remoteAccepted", "delays", "bounces", "complaints" };
        Assert.All(countFields, field => Assert.Equal(1, summary.GetProperty(field).GetInt64()));

        auth.Grant = member with { Scope = noObservations };
        using var empty = JsonDocument.Parse(await http.GetStringAsync(endpoint));
        Assert.Equal(JsonValueKind.Null, empty.RootElement.GetProperty("latestObservedAt").ValueKind);
        Assert.All(countFields, field => Assert.Equal(0, empty.RootElement.GetProperty(field).GetInt64()));
    }

    private sealed class FeedbackClock(DateTimeOffset utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utc;
    }

    [Fact]
    public async Task ReadAsync_Enforces_Tenant_And_App_Isolation_And_Returns_Empty_For_Foreign_Ids()
    {
        var acmeBillingMsg = Guid.NewGuid();
        var acmeBillingRcpt = Guid.NewGuid();
        var acmeAlertsMsg = Guid.NewGuid();
        var acmeAlertsRcpt = Guid.NewGuid();
        var globexBillingMsg = Guid.NewGuid();
        var globexBillingRcpt = Guid.NewGuid();

        await _fixture.SeedScopeAsync("acme", "billing", "transactional", acmeBillingMsg, acmeBillingRcpt, "alice@invalid.test");
        await _fixture.SeedScopeAsync("acme", "alerts", "transactional", acmeAlertsMsg, acmeAlertsRcpt, "bob@invalid.test");
        await _fixture.SeedScopeAsync("globex", "billing", "transactional", globexBillingMsg, globexBillingRcpt, "carol@invalid.test");

        await _fixture.InsertEventAsync("evt_acme_billing", "acme", acmeBillingMsg, acmeBillingRcpt, BaseTime, DeliveryEventType.Queued);
        await _fixture.InsertEventAsync("evt_acme_alerts", "acme", acmeAlertsMsg, acmeAlertsRcpt, BaseTime.AddSeconds(1), DeliveryEventType.Queued);
        await _fixture.InsertEventAsync("evt_globex_billing", "globex", globexBillingMsg, globexBillingRcpt, BaseTime.AddSeconds(2), DeliveryEventType.Queued);

        await using var context = _fixture.CreateContext();
        var reader = new EventQueryReader(context);

        var acmeBillingPage = await reader.ReadAsync(EventQuery.Create(Acme, Billing));
        var onlyItem = Assert.Single(acmeBillingPage.Items);
        Assert.Equal("evt_acme_billing", onlyItem.EventId);
        Assert.Equal(acmeBillingMsg, onlyItem.MessageId);
        Assert.Equal(acmeBillingRcpt, onlyItem.RecipientId);
        Assert.False(acmeBillingPage.HasMore);
        Assert.Null(acmeBillingPage.NextCursor);

        // Foreign tenant message ID, foreign app message ID, foreign recipient ID, and missing ID all return empty.
        var foreignTenantMsgPage = await reader.ReadAsync(EventQuery.Create(Acme, Billing, messageId: globexBillingMsg));
        Assert.Empty(foreignTenantMsgPage.Items);
        Assert.False(foreignTenantMsgPage.HasMore);
        Assert.Null(foreignTenantMsgPage.NextCursor);

        var foreignAppMsgPage = await reader.ReadAsync(EventQuery.Create(Acme, Billing, messageId: acmeAlertsMsg));
        Assert.Empty(foreignAppMsgPage.Items);

        var foreignRecipientPage = await reader.ReadAsync(EventQuery.Create(Acme, Billing, recipientId: globexBillingRcpt));
        Assert.Empty(foreignRecipientPage.Items);

        var missingMsgPage = await reader.ReadAsync(EventQuery.Create(Acme, Billing, messageId: Guid.NewGuid()));
        Assert.Empty(missingMsgPage.Items);
    }

    [Fact]
    public async Task ReadAsync_Orders_Tied_Timestamps_Deterministically_And_Paginates_Page_Boundaries()
    {
        var msgId = Guid.NewGuid();
        var rcptId = Guid.NewGuid();
        await _fixture.SeedScopeAsync("acme", "billing", "transactional", msgId, rcptId, "alice@invalid.test");

        var tiedPlusTwo = BaseTime.ToOffset(TimeSpan.FromHours(2));
        var tiedMinusFour = BaseTime.ToOffset(TimeSpan.FromHours(-4));

        // Insert out of order, with 5 tied timestamps (across different UTC offsets) + earlier + later.
        await _fixture.InsertEventAsync("evt_05", "acme", msgId, rcptId, tiedPlusTwo, DeliveryEventType.Queued);
        await _fixture.InsertEventAsync("evt_02", "acme", msgId, rcptId, BaseTime, DeliveryEventType.Leased);
        await _fixture.InsertEventAsync("evt_07_later", "acme", msgId, rcptId, BaseTime.AddSeconds(10), DeliveryEventType.RemoteAccepted, DeliveryProvenanceClass.TransportRemote);
        await _fixture.InsertEventAsync("evt_04", "acme", msgId, rcptId, tiedMinusFour, DeliveryEventType.AcceptedByTransport, attemptId: Guid.NewGuid());
        await _fixture.InsertEventAsync("evt_00_early", "acme", msgId, rcptId, BaseTime.AddSeconds(-10), DeliveryEventType.Queued);
        await _fixture.InsertEventAsync("evt_01", "acme", msgId, rcptId, tiedPlusTwo, DeliveryEventType.Queued);
        await _fixture.InsertEventAsync("evt_03", "acme", msgId, rcptId, BaseTime, DeliveryEventType.Leased);

        await using var context = _fixture.CreateContext();
        var reader = new EventQueryReader(context);

        var collected = new List<DeliveryEventQueryRow>();
        string? cursor = null;
        int pageCount = 0;

        do
        {
            var page = await reader.ReadAsync(EventQuery.Create(Acme, Billing, messageId: msgId, cursorToken: cursor, limit: 2));
            pageCount++;
            Assert.Equal(2, page.Limit);
            Assert.True(page.Items.Count <= 2);
            collected.AddRange(page.Items);
            cursor = page.NextCursor;

            if (page.HasMore)
            {
                Assert.NotNull(cursor);
            }
            else
            {
                Assert.Null(cursor);
            }
        }
        while (cursor is not null);

        Assert.Equal(4, pageCount);
        Assert.Equal(
            new[] { "evt_00_early", "evt_01", "evt_02", "evt_03", "evt_04", "evt_05", "evt_07_later" },
            collected.Select(row => row.EventId).ToArray());

        // Advancing past the last item returns an empty terminal page.
        var lastCursor = EventQueryCursor.Create(collected[^1].OccurredAt, collected[^1].EventId).Encode();
        var pastEnd = await reader.ReadAsync(EventQuery.Create(Acme, Billing, messageId: msgId, cursorToken: lastCursor, limit: 2));
        Assert.Empty(pastEnd.Items);
        Assert.False(pastEnd.HasMore);
        Assert.Null(pastEnd.NextCursor);
    }

    [Fact]
    public async Task ReadAsync_Excludes_Quarantined_Events_And_Masks_Sensitive_Metadata()
    {
        var msgId = Guid.NewGuid();
        var rcptId = Guid.NewGuid();
        await _fixture.SeedScopeAsync("acme", "billing", "transactional", msgId, rcptId, "secret-recipient@invalid.test");

        await _fixture.InsertEventAsync(
            "evt_applied",
            "acme",
            msgId,
            rcptId,
            BaseTime,
            DeliveryEventType.Bounce,
            DeliveryProvenanceClass.TransportRemote,
            sourceNamespace: "ses-prod-secret-ns",
            sourceEventId: "ses-msg-secret-id-999",
            routeVersionId: "route-secret-v42",
            rawEventRef: "s3://internal-bucket/raw/secret.json");

        await _fixture.InsertEventAsync(
            "evt_quarantined",
            "acme",
            msgId,
            rcptId,
            BaseTime.AddSeconds(1),
            DeliveryEventType.Complaint,
            DeliveryProvenanceClass.TransportRemote,
            quarantined: true,
            quarantineReason: DeliveryQuarantineReasons.UnmatchedCorrelation,
            sourceNamespace: "untrusted-ns",
            sourceEventId: "forged-evt-1");

        await using var context = _fixture.CreateContext();
        var reader = new EventQueryReader(context);

        var page = await reader.ReadAsync(EventQuery.Create(Acme, Billing, messageId: msgId));
        var item = Assert.Single(page.Items);
        Assert.Equal("evt_applied", item.EventId);
        Assert.Equal("transactional", item.StreamId);
        Assert.Equal(DeliveryEventType.Bounce, item.Type);
        Assert.Equal(DeliveryProvenanceClass.TransportRemote, item.ProvenanceClass);

        var json = JsonSerializer.Serialize(page);
        Assert.DoesNotContain("secret-recipient@invalid.test", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ses-prod-secret-ns", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ses-msg-secret-id-999", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("route-secret-v42", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("s3://internal-bucket", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("unmatched_correlation", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadAsync_Filters_By_Recipient_And_Safely_Binds_Special_Characters()
    {
        var msgId = Guid.NewGuid();
        var rcpt1 = Guid.NewGuid();
        var rcpt2 = Guid.NewGuid();
        await _fixture.SeedScopeAsync("acme", "billing", "transactional", msgId, rcpt1, "alice@invalid.test", sequence: 0);
        await _fixture.SeedRecipientAsync(msgId, rcpt2, "bob@invalid.test", sequence: 1);

        const string specialEventId = "evt'--;\"\\";
        await _fixture.InsertEventAsync(specialEventId, "acme", msgId, rcpt1, BaseTime, DeliveryEventType.Queued);
        await _fixture.InsertEventAsync("evt_rcpt2", "acme", msgId, rcpt2, BaseTime, DeliveryEventType.Queued);

        await using var context = _fixture.CreateContext();
        var reader = new EventQueryReader(context);

        var rcpt1Page = await reader.ReadAsync(EventQuery.Create(Acme, Billing, recipientId: rcpt1, limit: 1));
        var item = Assert.Single(rcpt1Page.Items);
        Assert.Equal(specialEventId, item.EventId);
        Assert.False(rcpt1Page.HasMore);

        // Cursor containing special characters in eventId round-trips safely via bound parameters.
        var cursorToken = EventQueryCursor.Create(BaseTime.AddSeconds(-1), specialEventId).Encode();
        var afterCursorPage = await reader.ReadAsync(EventQuery.Create(Acme, Billing, messageId: msgId, cursorToken: cursorToken));
        Assert.Equal(2, afterCursorPage.Items.Count);
    }

    [Fact]
    public void EventQuery_Create_Validates_Bounds_And_Malformed_Cursors()
    {
        Assert.Throws<ArgumentException>(() => EventQuery.Create(default, Billing));
        Assert.Throws<ArgumentException>(() => EventQuery.Create(Acme, default));
        Assert.Throws<ArgumentException>(() => EventQuery.Create(Acme, Billing, messageId: Guid.Empty));
        Assert.Throws<ArgumentException>(() => EventQuery.Create(Acme, Billing, recipientId: Guid.Empty));
        Assert.Throws<ArgumentOutOfRangeException>(() => EventQuery.Create(Acme, Billing, limit: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => EventQuery.Create(Acme, Billing, limit: EventQueryReader.MaxPageSize + 1));
        Assert.Throws<ArgumentException>(() => EventQuery.Create(Acme, Billing, cursorToken: string.Empty));
        Assert.Throws<ArgumentException>(() => EventQuery.Create(Acme, Billing, cursorToken: "not-a-valid-cursor!"));

        var defaulted = EventQuery.Create(Acme, Billing);
        Assert.Equal(EventQueryReader.DefaultPageSize, defaulted.Limit);
    }

    [Fact]
    public async Task Endpoint_Rejects_Unauthenticated_And_Cross_Scope_Filters()
    {
        await using var host = await StartApiHostAsync();

        // Missing key -> 401
        using var unauthResponse = await host.Client.GetAsync("/v1/events");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthResponse.StatusCode);

        // Malformed key -> 401
        using var badKeyRequest = new HttpRequestMessage(HttpMethod.Get, "/v1/events");
        badKeyRequest.Headers.Add("X-Api-Key", "not-a-valid-key");
        using var badKeyResponse = await host.Client.SendAsync(badKeyRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, badKeyResponse.StatusCode);

        // Foreign tenantId filter -> 403
        using var foreignTenantReq = new HttpRequestMessage(HttpMethod.Get, "/v1/events?tenantId=globex");
        foreignTenantReq.Headers.Add("X-Api-Key", ApiHostFixture.AcmeBillingKey);
        using var foreignTenantResp = await host.Client.SendAsync(foreignTenantReq);
        Assert.Equal(HttpStatusCode.Forbidden, foreignTenantResp.StatusCode);

        // Foreign appId filter -> 403
        using var foreignAppReq = new HttpRequestMessage(HttpMethod.Get, "/v1/events?appId=alerts");
        foreignAppReq.Headers.Add("X-Api-Key", ApiHostFixture.AcmeBillingKey);
        using var foreignAppResp = await host.Client.SendAsync(foreignAppReq);
        Assert.Equal(HttpStatusCode.Forbidden, foreignAppResp.StatusCode);
    }

    [Fact]
    public async Task Endpoint_Rejects_Invalid_Query_Parameters_And_Fails_Closed_When_Unconfigured()
    {
        await using var host = await StartApiHostAsync(configureReader: true);

        foreach (string badPath in new[]
        {
            "/v1/events?cursor=not-a-valid-cursor!",
            "/v1/events?cursor=",
            "/v1/events?limit=0",
            "/v1/events?limit=201",
            "/v1/events?limit=abc",
            "/v1/events?messageId=not-a-guid",
            "/v1/events?recipientId=00000000-0000-0000-0000-000000000000"
        })
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, badPath);
            req.Headers.Add("X-Api-Key", ApiHostFixture.AcmeBillingKey);
            using var resp = await host.Client.SendAsync(req);
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        }

        await using var unconfiguredHost = await StartApiHostAsync(configureReader: false);
        using var unconfiguredReq = new HttpRequestMessage(HttpMethod.Get, "/v1/events");
        unconfiguredReq.Headers.Add("X-Api-Key", ApiHostFixture.AcmeBillingKey);
        using var unconfiguredResp = await unconfiguredHost.Client.SendAsync(unconfiguredReq);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unconfiguredResp.StatusCode);
    }

    [Fact]
    public async Task Endpoint_Paginates_Stable_Cursor_Masks_Metadata_And_Hides_Foreign_Ids()
    {
        var acmeBillingMsg = Guid.NewGuid();
        var acmeBillingRcpt = Guid.NewGuid();
        var acmeAlertsMsg = Guid.NewGuid();
        var acmeAlertsRcpt = Guid.NewGuid();
        var globexBillingMsg = Guid.NewGuid();
        var globexBillingRcpt = Guid.NewGuid();

        await _fixture.SeedScopeAsync("acme", "billing", "transactional", acmeBillingMsg, acmeBillingRcpt, "alice-secret@invalid.test");
        await _fixture.SeedScopeAsync("acme", "alerts", "transactional", acmeAlertsMsg, acmeAlertsRcpt, "bob-secret@invalid.test");
        await _fixture.SeedScopeAsync("globex", "billing", "transactional", globexBillingMsg, globexBillingRcpt, "carol-secret@invalid.test");

        // Three applied events with tied timestamp (out-of-order insert) + one quarantined event + foreign events.
        await _fixture.InsertEventAsync(
            "evt_http_03",
            "acme",
            acmeBillingMsg,
            acmeBillingRcpt,
            BaseTime.AddMinutes(5),
            DeliveryEventType.AcceptedByTransport,
            DeliveryProvenanceClass.ServerObserved,
            attemptId: Guid.NewGuid(),
            sourceNamespace: "ses-secret-ns",
            sourceEventId: "ses-secret-id-3",
            routeVersionId: "route-secret-v9",
            rawEventRef: "s3://internal/raw-3.json");
        await _fixture.InsertEventAsync("evt_http_02", "acme", acmeBillingMsg, acmeBillingRcpt, BaseTime, DeliveryEventType.Leased);
        await _fixture.InsertEventAsync("evt_http_01", "acme", acmeBillingMsg, acmeBillingRcpt, BaseTime, DeliveryEventType.Queued);
        await _fixture.InsertEventAsync(
            "evt_http_quarantined",
            "acme",
            acmeBillingMsg,
            acmeBillingRcpt,
            BaseTime.AddMinutes(1),
            DeliveryEventType.Complaint,
            DeliveryProvenanceClass.TransportRemote,
            quarantined: true,
            quarantineReason: DeliveryQuarantineReasons.UnmatchedCorrelation);

        await _fixture.InsertEventAsync("evt_foreign_app", "acme", acmeAlertsMsg, acmeAlertsRcpt, BaseTime, DeliveryEventType.Queued);
        await _fixture.InsertEventAsync("evt_foreign_tenant", "globex", globexBillingMsg, globexBillingRcpt, BaseTime, DeliveryEventType.Queued);

        await using var host = await StartApiHostAsync();

        // Page 1 (limit=2) with explicit matching tenantId/appId filters
        var collectedIds = new List<string>();
        string? cursor = null;
        do
        {
            string url = cursor is null
                ? $"/v1/events?tenantId=acme&appId=billing&messageId={acmeBillingMsg:D}&limit=2"
                : $"/v1/events?tenantId=acme&appId=billing&messageId={acmeBillingMsg:D}&limit=2&cursor={Uri.EscapeDataString(cursor)}";

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Add("X-Api-Key", ApiHostFixture.AcmeBillingKey);
            using var resp = await host.Client.SendAsync(req);

            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            string json = await resp.Content.ReadAsStringAsync();
            Assert.DoesNotContain("alice-secret@invalid.test", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ses-secret-ns", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ses-secret-id-3", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("route-secret-v9", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("s3://internal", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("unmatched_correlation", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("evt_http_quarantined", json, StringComparison.OrdinalIgnoreCase);

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            foreach (var item in root.GetProperty("items").EnumerateArray())
            {
                collectedIds.Add(item.GetProperty("eventId").GetString()!);
            }

            bool hasMore = root.GetProperty("hasMore").GetBoolean();
            cursor = root.TryGetProperty("nextCursor", out var nextProp) && nextProp.ValueKind == JsonValueKind.String
                ? nextProp.GetString()
                : null;
            Assert.Equal(hasMore, cursor is not null);
        }
        while (cursor is not null);

        Assert.Equal(new[] { "evt_http_01", "evt_http_02", "evt_http_03" }, collectedIds);

        // Foreign messageId (different tenant or different app) returns empty page, never leaking foreign events.
        foreach (Guid foreignId in new[] { globexBillingMsg, acmeAlertsMsg })
        {
            using var foreignReq = new HttpRequestMessage(HttpMethod.Get, $"/v1/events?messageId={foreignId:D}");
            foreignReq.Headers.Add("X-Api-Key", ApiHostFixture.AcmeBillingKey);
            using var foreignResp = await host.Client.SendAsync(foreignReq);
            Assert.Equal(HttpStatusCode.OK, foreignResp.StatusCode);
            using var doc = JsonDocument.Parse(await foreignResp.Content.ReadAsStringAsync());
            Assert.Equal(0, doc.RootElement.GetProperty("items").GetArrayLength());
            Assert.False(doc.RootElement.GetProperty("hasMore").GetBoolean());
        }
    }

    private async Task<ApiHostFixture> StartApiHostAsync(bool configureReader = true)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services
            .AddAuthentication(ApiKeyAuthenticationOptions.DefaultSchemeName)
            .AddScheme<ApiKeyAuthenticationOptions, ApiKeyAuthenticationHandler>(
                ApiKeyAuthenticationOptions.DefaultSchemeName,
                _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<IApiCredentialLookup>(new FixedEventCredentialLookup(
            ApiCredential.Create(
                Guid.Parse("44444444-4444-4444-4444-444444444444"),
                Scope.Create(Acme, Billing, StreamId.Create("transactional")),
                ApiHostFixture.AcmeBillingKey)));

        if (configureReader)
        {
            builder.Services.AddScoped(_ => _fixture.CreateContext());
            builder.Services.AddScoped<EventQueryEndpoints.IEventQueryReader>(sp =>
                new EventQueryReaderAdapter(new EventQueryReader(sp.GetRequiredService<MailerDbContext>())));
        }

        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");

        var app = builder.Build();
        app.MapEventQueryEndpoints();
        await app.StartAsync();

        string baseUrl = app.Services
            .GetRequiredService<IServer>()
            .Features
            .Get<IServerAddressesFeature>()!
            .Addresses
            .First();

        return new ApiHostFixture(app, new HttpClient { BaseAddress = new Uri(baseUrl) });
    }

    private sealed class ApiHostFixture : IAsyncDisposable
    {
        public const string AcmeBillingKey = "test_key_events_01J8Z3K4Q5R6S7T8V9W0X1Y2";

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

    private sealed class FixedEventCredentialLookup : IApiCredentialLookup
    {
        private readonly Dictionary<string, ApiCredential> _byHash;

        public FixedEventCredentialLookup(params ApiCredential[] credentials) =>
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

    private sealed class EventQueryReaderAdapter : EventQueryEndpoints.IEventQueryReader
    {
        private readonly EventQueryReader _inner;

        public EventQueryReaderAdapter(EventQueryReader inner) => _inner = inner;

        public async Task<EventQueryEndpoints.EventQueryResponse> ReadAsync(
            EventQueryEndpoints.EventQueryRequest query,
            CancellationToken cancellationToken = default)
        {
            var page = await _inner.ReadAsync(
                EventQuery.Create(query.Tenant, query.App, query.MessageId, query.RecipientId, query.Cursor, query.Limit),
                cancellationToken).ConfigureAwait(false);

            var items = page.Items.Select(row => new EventQueryEndpoints.EventQueryItemDto(
                row.EventId,
                row.MessageId,
                row.RecipientId,
                row.AttemptId,
                JsonNamingPolicy.SnakeCaseLower.ConvertName(row.Type.ToString()),
                row.OccurredAt,
                row.ObservedAt,
                JsonNamingPolicy.SnakeCaseLower.ConvertName(row.ProvenanceClass.ToString()),
                row.StreamId)).ToList();

            return new EventQueryEndpoints.EventQueryResponse(items, page.NextCursor, page.HasMore, page.Limit);
        }
    }

    private sealed class EventQueryFixture : IAsyncLifetime
    {
        private PostgresFixture _pg = null!;
        private string _connectionString = string.Empty;
        private readonly HashSet<string> _seededTenants = new(StringComparer.Ordinal);
        private readonly HashSet<(string, string)> _seededApps = new();
        private readonly HashSet<(string, string, string)> _seededStreams = new();

        public async Task InitializeAsync()
        {
            _pg = await PostgresFixture.StartAsync();
            var database = $"mailer_event_query_{Guid.NewGuid():N}";
            _connectionString = new NpgsqlConnectionStringBuilder(_pg.ConnectionString)
            {
                Database = database
            }.ConnectionString;

            await ExecuteAdminAsync($"CREATE DATABASE \"{database}\";");
            await ExecuteAsync(ReadMigration("001_tenancy.sql"));
            await ExecuteAsync(ReadMigration("002_credentials.sql"));
            await ExecuteAsync(ReadMigration("003_intake.sql"));
            await ExecuteAsync(ReadMigration("004_quota.sql"));
            await ExecuteAsync(ReadMigration("005_attempt_lease.sql"));
            await ExecuteAsync(ReadMigration("006_templates.sql"));
            await ExecuteAsync(ReadMigration("007_outbox_claim_fence.sql"));
            await ExecuteAsync(ReadMigration("007_events.sql"));
        }

        public async Task DisposeAsync()
        {
            try
            {
                var dbName = new NpgsqlConnectionStringBuilder(_connectionString).Database;
                if (!string.IsNullOrWhiteSpace(dbName))
                {
                    await ExecuteAdminAsync($"DROP DATABASE IF EXISTS \"{dbName}\" WITH (FORCE)");
                }
            }
            catch (PostgresException)
            {
            }

            await _pg.DisposeAsync();
        }

        public MailerDbContext CreateContext() =>
            new(new DbContextOptionsBuilder<MailerDbContext>().UseNpgsql(_connectionString).Options);

        public string ReadConnectionString => new NpgsqlConnectionStringBuilder(_connectionString)
        {
            Options = "-c default_transaction_read_only=on"
        }.ConnectionString;

        public async Task SeedScopeAsync(
            string tenantId,
            string appId,
            string streamId,
            Guid messageId,
            Guid recipientId,
            string address,
            int sequence = 0)
        {
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync();

            if (_seededTenants.Add(tenantId))
            {
                await using var cmd = new NpgsqlCommand(
                    "INSERT INTO mailer_tenants (tenant_id, created_at) VALUES (@t, now())", conn);
                cmd.Parameters.AddWithValue("t", tenantId);
                await cmd.ExecuteNonQueryAsync();
            }

            if (_seededApps.Add((tenantId, appId)))
            {
                await using var cmd = new NpgsqlCommand(
                    "INSERT INTO mailer_applications (tenant_id, app_id, created_at) VALUES (@t, @a, now())", conn);
                cmd.Parameters.AddWithValue("t", tenantId);
                cmd.Parameters.AddWithValue("a", appId);
                await cmd.ExecuteNonQueryAsync();
            }

            if (_seededStreams.Add((tenantId, appId, streamId)))
            {
                await using var cmd = new NpgsqlCommand(
                    "INSERT INTO mailer_streams (tenant_id, app_id, stream_id, created_at) VALUES (@t, @a, @s, now())", conn);
                cmd.Parameters.AddWithValue("t", tenantId);
                cmd.Parameters.AddWithValue("a", appId);
                cmd.Parameters.AddWithValue("s", streamId);
                await cmd.ExecuteNonQueryAsync();
            }

            await using (var msgCmd = new NpgsqlCommand("""
                INSERT INTO mailer_messages
                    (id, tenant_id, app_id, stream_id, template_id, template_version, content_hash, variables, expires_at, created_at)
                VALUES (@id, @t, @a, @s, 'welcome', 1, repeat('a', 64), '{}', now() + interval '1 day', now())
                """, conn))
            {
                msgCmd.Parameters.AddWithValue("id", messageId);
                msgCmd.Parameters.AddWithValue("t", tenantId);
                msgCmd.Parameters.AddWithValue("a", appId);
                msgCmd.Parameters.AddWithValue("s", streamId);
                await msgCmd.ExecuteNonQueryAsync();
            }

            await SeedRecipientAsync(messageId, recipientId, address, sequence);
        }

        public async Task SeedRecipientAsync(Guid messageId, Guid recipientId, string address, int sequence)
        {
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("""
                INSERT INTO mailer_recipients (id, message_id, sequence, address, created_at)
                VALUES (@id, @msgId, @seq, @addr, now())
                """, conn);
            cmd.Parameters.AddWithValue("id", recipientId);
            cmd.Parameters.AddWithValue("msgId", messageId);
            cmd.Parameters.AddWithValue("seq", sequence);
            cmd.Parameters.AddWithValue("addr", address);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task InsertEventAsync(
            string eventId,
            string tenantId,
            Guid messageId,
            Guid recipientId,
            DateTimeOffset occurredAt,
            DeliveryEventType type,
            DeliveryProvenanceClass provenance = DeliveryProvenanceClass.ServerObserved,
            Guid? attemptId = null,
            bool quarantined = false,
            string? quarantineReason = null,
            string sourceNamespace = "test-source",
            string? sourceEventId = null,
            string routeVersionId = "route-1",
            string? rawEventRef = null,
            DateTimeOffset? observedAt = null)
        {
            var deliveryEvent = new DeliveryEvent
            {
                EventId = eventId,
                SchemaVersion = DeliveryEventSchemaVersion.Value,
                TenantId = tenantId,
                MessageId = messageId.ToString(),
                RecipientId = recipientId.ToString(),
                AttemptId = quarantined ? null : attemptId?.ToString(),
                RouteVersionId = routeVersionId,
                Type = type,
                OccurredAt = occurredAt,
                ObservedAt = observedAt ?? occurredAt.AddMinutes(1),
                ProvenanceClass = provenance,
                SourceNamespace = sourceNamespace,
                SourceEventId = sourceEventId ?? $"src-{Guid.NewGuid():N}",
                Quarantined = quarantined,
                QuarantineReason = quarantined ? quarantineReason : null,
                RawEventRef = rawEventRef
            };

            var row = DeliveryEventRow.CreateRow(deliveryEvent, deliveryEvent.ObservedAt);
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("""
                INSERT INTO mailer_delivery_events
                    (id, event_id, schema_version, tenant_id, message_id, recipient_id, attempt_id,
                     route_version_id, event_type, occurred_at, observed_at, provenance_class,
                     source_namespace, source_event_id, quarantined, quarantine_reason, raw_event_ref, created_at)
                VALUES
                    (@id, @eventId, @schemaVersion, @tenantId, @messageId, @recipientId, @attemptId,
                     @routeVersionId, @eventType, @occurredAt, @observedAt, @provenanceClass,
                     @sourceNamespace, @sourceEventId, @quarantined, @quarantineReason, @rawEventRef, @createdAt)
                """, conn);
            cmd.Parameters.AddWithValue("id", row.Id);
            cmd.Parameters.AddWithValue("eventId", row.EventId);
            cmd.Parameters.AddWithValue("schemaVersion", row.SchemaVersion);
            cmd.Parameters.AddWithValue("tenantId", row.TenantId);
            cmd.Parameters.AddWithValue("messageId", row.MessageId);
            cmd.Parameters.AddWithValue("recipientId", row.RecipientId);
            cmd.Parameters.AddWithValue("attemptId", (object?)row.AttemptId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("routeVersionId", row.RouteVersionId);
            cmd.Parameters.AddWithValue("eventType", (int)row.Type);
            cmd.Parameters.AddWithValue("occurredAt", row.OccurredAt.ToUniversalTime());
            cmd.Parameters.AddWithValue("observedAt", row.ObservedAt.ToUniversalTime());
            cmd.Parameters.AddWithValue("provenanceClass", (int)row.ProvenanceClass);
            cmd.Parameters.AddWithValue("sourceNamespace", row.SourceNamespace);
            cmd.Parameters.AddWithValue("sourceEventId", row.SourceEventId);
            cmd.Parameters.AddWithValue("quarantined", row.Quarantined);
            cmd.Parameters.AddWithValue("quarantineReason", (object?)row.QuarantineReason ?? DBNull.Value);
            cmd.Parameters.AddWithValue("rawEventRef", (object?)row.RawEventRef ?? DBNull.Value);
            cmd.Parameters.AddWithValue("createdAt", row.CreatedAt.ToUniversalTime());
            await cmd.ExecuteNonQueryAsync();
        }

        private async Task ExecuteAsync(string sql)
        {
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(sql, conn);
            await cmd.ExecuteNonQueryAsync();
        }

        private async Task ExecuteAdminAsync(string sql)
        {
            await using var conn = new NpgsqlConnection(
                new NpgsqlConnectionStringBuilder(_connectionString) { Database = "postgres" }.ConnectionString);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(sql, conn);
            await cmd.ExecuteNonQueryAsync();
        }

        private static string ReadMigration(string fileName)
        {
            for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            {
                var candidate = Path.Combine(directory.FullName, "services/mailer/src/Mailer.Persistence.PostgreSql/Migrations", fileName);
                if (File.Exists(candidate))
                {
                    return File.ReadAllText(candidate);
                }
            }

            throw new InvalidOperationException($"Could not locate {fileName} above the test output.");
        }
    }
}
