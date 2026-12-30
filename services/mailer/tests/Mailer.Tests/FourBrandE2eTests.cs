using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Api.Endpoints;
using Mailer.Api.Security;
using Mailer.Application.Consent;
using Mailer.Application.Feedback;
using Mailer.Application.Intake;
using Mailer.Application.Security;
using Mailer.Application.Status;
using Mailer.Application.Templates;
using Mailer.Clients.DotNet;
using Mailer.Contracts;
using Mailer.Domain.Consent;
using Mailer.Domain.Messages;
using Mailer.Domain.Security;
using Mailer.Domain.Templates;
using Mailer.Domain.Tenancy;
using Mailer.Domain.Usage;
using Mailer.Infrastructure;
using Mailer.Persistence.PostgreSql;
using Mailer.Ports;
using Mailer.Transport.Fake;
using Mailer.Transport.Ses;
using Mailer.Worker;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MimeKit;
using Npgsql;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Four-brand synthetic end-to-end fixtures for MLR-0169.
/// Exercises tenant isolation, mail/feedback parity, safe masked event queries, and
/// marketing-only consent/unsubscribe controls across four synthetic brands using
/// the isolated PostgreSQL fixture, real API host, and fake/mocked delivery.
/// </summary>
[Collection("IntakeMigration")]
public sealed class FourBrandE2eTests : IAsyncLifetime
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
    private const string MarketingPurpose = "marketing-newsletter";
    private const string RouteVersionId = "route-four-brand-v1";
    private const string LeaseOwner = "worker-four-brand-fake";
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(2);

    private static readonly BrandFixture[] Brands =
    [
        new(
            "brand-alpha",
            "core",
            "transactional",
            "10000000-0000-0000-0000-000000000001",
            Guid.Parse("10000000-0000-0000-0000-000000000101"),
            "test_key_alpha_01J8Z3K4Q5R6S7T8V9W0X1A1",
            "alpha-welcome",
            "ada@brand-alpha.invalid",
            "noreply@brand-alpha.invalid",
            IsMarketingFixture: false),
        new(
            "brand-beta",
            "core",
            "transactional",
            "20000000-0000-0000-0000-000000000002",
            Guid.Parse("20000000-0000-0000-0000-000000000202"),
            "test_key_beta_01J8Z3K4Q5R6S7T8V9W0X1B2",
            "beta-welcome",
            "bob@brand-beta.invalid",
            "noreply@brand-beta.invalid",
            IsMarketingFixture: false),
        new(
            "brand-gamma",
            "core",
            "transactional",
            "30000000-0000-0000-0000-000000000003",
            Guid.Parse("30000000-0000-0000-0000-000000000303"),
            "test_key_gamma_01J8Z3K4Q5R6S7T8V9W0X1C3",
            "gamma-welcome",
            "carol@brand-gamma.invalid",
            "noreply@brand-gamma.invalid",
            IsMarketingFixture: false),
        new(
            "brand-delta",
            "core",
            "transactional",
            "40000000-0000-0000-0000-000000000004",
            Guid.Parse("40000000-0000-0000-0000-000000000404"),
            "test_key_delta_01J8Z3K4Q5R6S7T8V9W0X1D4",
            "delta-campaign",
            "dan@brand-delta.invalid",
            "newsletter@brand-delta.invalid",
            IsMarketingFixture: true)
    ];

    private readonly IntakeMigrationFixture _fixture;
    private readonly UnsubscribeTokenService _tokenService = new(CreateTokenOptions());
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _http = null!;

    public FourBrandE2eTests(IntakeMigrationFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await EnsureMigrationAsync("mailer_quota_reservations", "004_quota.sql");
        await EnsureMigrationAsync("mailer_attempt_leases", "005_attempt_lease.sql");
        await _fixture.ExecuteAsync(_fixture.ReadMigration("007_outbox_claim_fence.sql"));
        await EnsureMigrationAsync("mailer_delivery_events", "007_events.sql");
        await EnsureMigrationAsync("mailer_consents", "011_consent.sql");

        await _fixture.ExecuteAsync(
            "TRUNCATE mailer_delivery_events, mailer_preference_versions, mailer_consents, " +
            "mailer_attempt_leases, mailer_quota_reservations, mailer_quota_counters;");
        await _fixture.ResetAsync();
        await SeedFourBrandsAsync();

        _factory = CreateFactory();
        _http = _factory.CreateClient();
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task Four_Brands_Enforce_Tenant_Isolation_And_Mail_Feedback_Parity_With_Safe_Events()
    {
        await using var context = _fixture.CreateContext(_fixture.ConnectionString);
        var outbox = new OutboxStore(context);
        var leases = new AttemptLeaseStore(context);
        var outcomes = new AttemptOutcomeStore(context);
        var queue = new LocalDispatchQueue();
        var now = DateTimeOffset.UtcNow;

        var submitted = new Dictionary<string, (BrandFixture Brand, Guid MessageId, Guid RecipientId, Guid DispatchId)>(StringComparer.Ordinal);

        // 1. Submit and process one synthetic message per brand.
        foreach (var brand in Brands)
        {
            using var client = CreateSdkClient(brand.ApiKey);
            MessageAcceptedDto accepted = await client.SubmitAsync(
                new MessageIntakeDto
                {
                    SenderIdentityId = brand.SenderIdentityId,
                    Recipients = [new MessageRecipientDto { Address = brand.RecipientAddress }],
                    TemplateId = brand.TemplateId,
                    TemplateVersion = 1,
                    Variables = new Dictionary<string, string>(StringComparer.Ordinal) { ["name"] = brand.TenantId }
                },
                $"e2e-{brand.TenantId}-1");

            Assert.Equal("queued", accepted.Status);
            Guid messageId = Guid.Parse(accepted.MessageId);
            Guid recipientId = Guid.Parse(Assert.Single(accepted.RecipientIds));

            var relay = new OutboxRelay(
                new RelayOutboxStore(outbox),
                queue,
                brand.TenantId,
                LeaseOwner,
                LeaseDuration,
                RouteVersionId);

            var claimNow = DateTimeOffset.UtcNow.AddSeconds(1);
            Mailer.Persistence.PostgreSql.OutboxClaimResult claim = await outbox.ClaimAsync(
                brand.TenantId, LeaseOwner, LeaseDuration, claimNow);
            Assert.True(claim.IsClaimed, $"Expected outbox claim for {brand.TenantId}, got {claim.Status}: {claim.Reason}");
            Mailer.Persistence.PostgreSql.OutboxClaim claimed = claim.Claim!;

            var workerDispatch = new OutboxDispatch(
                claimed.DispatchId, claimed.MessageId, claimed.RecipientId, claimed.Sequence, claimed.LeaseExpiresAt);
            var workerClaim = new Mailer.Worker.OutboxClaim(
                workerDispatch, LeaseOwner, claimed.LeaseId, claimed.LeaseExpiresAt);

            DispatchEnqueueResult published = await relay.PublishAsync(workerClaim);
            Assert.True(published.Status is DispatchEnqueueStatus.Enqueued or DispatchEnqueueStatus.AlreadyEnqueued);

            var mockSes = new MockSesSubmitClient();
            SesSubmitReceipt receipt = await mockSes.SubmitAsync(
                new TransportSubmission
                {
                    TenantId = brand.TenantId,
                    MessageId = messageId.ToString("D"),
                    AttemptId = claimed.DispatchId.ToString("D"),
                    RouteVersionId = RouteVersionId,
                    SenderIdentityId = brand.SenderIdentityId,
                    Recipient = new TransportRecipient
                    {
                        RecipientId = recipientId.ToString("D"),
                        Address = brand.RecipientAddress
                    },
                    ContentRef = $"content-{brand.TenantId}-{claimed.DispatchId:N}",
                    ContentHash = "hash-four-brand-e2e",
                    RenderedMime = Encoding.UTF8.GetBytes($"Subject: {brand.TemplateId}\r\n\r\nSynthetic fixture"),
                    ExpiresAt = now.AddHours(1),
                    Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        [TransportSubmission.TransportMetadataKeys.CorrelationId] = $"corr-{claimed.DispatchId:N}"
                    }
                },
                CancellationToken.None);
            Assert.Equal(1, mockSes.CaptureCount);

            Mailer.Persistence.PostgreSql.OutboxCompletionResult completed = await outbox.CompleteAsync(
                new OutboxCompletionRequest
                {
                    DispatchId = claimed.DispatchId,
                    LeaseId = claimed.LeaseId,
                    Outcome = OutboxOutcome.Sent
                },
                now);
            Assert.Equal(Mailer.Persistence.PostgreSql.OutboxCompletionStatus.Recorded, completed.Status);

            AttemptLeaseResult lease = await leases.ClaimAsync(claimed.DispatchId, LeaseOwner, LeaseDuration, now);
            Assert.Equal(AttemptLeaseStatus.Claimed, lease.Status);

            var submissionResult = new SubmissionResult
            {
                Outcome = SubmissionOutcome.AcceptedByTransport,
                TransportInstanceId = mockSes.TransportInstanceId,
                TransportReceiptId = receipt.ReceiptId
            };
            var outcomeWrite = await outcomes.RecordOutcomeAsync(
                new AttemptOutcomeWriteRequest(
                    claimed.DispatchId,
                    lease.Lease!.Fence,
                    LeaseOwner,
                    now,
                    PersistedAttemptOutcome.AcceptedByTransport,
                    submissionResult));
            Assert.Equal(AttemptOutcomeWriteStatus.Recorded, outcomeWrite.Status);

            // Persist feedback parity events (server accepted + remote accepted) to the ledger and DB.
            var ledger = new EventLedger();
            var acceptedEvent = new DeliveryEvent
            {
                EventId = $"evt-{brand.TenantId}-accepted",
                TenantId = brand.TenantId,
                MessageId = messageId.ToString("D"),
                RecipientId = recipientId.ToString("D"),
                AttemptId = claimed.DispatchId.ToString("D"),
                RouteVersionId = RouteVersionId,
                Type = DeliveryEventType.AcceptedByTransport,
                OccurredAt = now,
                ObservedAt = now,
                ProvenanceClass = DeliveryProvenanceClass.ServerObserved,
                SourceNamespace = "mailer.worker",
                SourceEventId = $"src-{brand.TenantId}-accepted",
                Quarantined = false
            };
            var remoteEvent = new DeliveryEvent
            {
                EventId = $"evt-{brand.TenantId}-remote",
                TenantId = brand.TenantId,
                MessageId = messageId.ToString("D"),
                RecipientId = recipientId.ToString("D"),
                AttemptId = claimed.DispatchId.ToString("D"),
                RouteVersionId = RouteVersionId,
                Type = DeliveryEventType.RemoteAccepted,
                OccurredAt = now.AddSeconds(1),
                ObservedAt = now.AddSeconds(1),
                ProvenanceClass = DeliveryProvenanceClass.TransportRemote,
                SourceNamespace = "ses.feedback",
                SourceEventId = $"src-{brand.TenantId}-remote",
                Quarantined = false,
                RawEventRef = $"s3://internal-provider-bucket/{brand.TenantId}/raw.json"
            };
            ledger.Append(acceptedEvent);
            ledger.Append(remoteEvent);

            await InsertDeliveryEventAsync(acceptedEvent);
            await InsertDeliveryEventAsync(remoteEvent);

            MessageProjection projection = StatusProjector.Project(ledger);
            Assert.Equal(2, projection.EventCount);
            Assert.Equal(0, projection.QuarantinedCount);
            Assert.Equal(SendAttemptStatus.AcceptedByTransport, Assert.Single(projection.Recipients).Status);

            submitted[brand.TenantId] = (brand, messageId, recipientId, claimed.DispatchId);
        }

        // Insert a quarantined event for brand-alpha to prove safe event filtering excludes it.
        var alpha = submitted["brand-alpha"];
        await InsertDeliveryEventAsync(new DeliveryEvent
        {
            EventId = "evt-alpha-quarantined",
            TenantId = "brand-alpha",
            MessageId = alpha.MessageId.ToString("D"),
            RecipientId = alpha.RecipientId.ToString("D"),
            AttemptId = null,
            RouteVersionId = "secret-route-internal",
            Type = DeliveryEventType.Complaint,
            OccurredAt = now.AddSeconds(5),
            ObservedAt = now.AddSeconds(5),
            ProvenanceClass = DeliveryProvenanceClass.TransportRemote,
            SourceNamespace = "untrusted.webhook",
            SourceEventId = "src-quarantined-1",
            Quarantined = true,
            QuarantineReason = DeliveryQuarantineReasons.UnmatchedCorrelation,
            RawEventRef = "s3://internal-secret-bucket/quarantined.json"
        });

        // 2. Verify mail/feedback parity and safe events for all four brands.
        foreach (var brand in Brands)
        {
            var entry = submitted[brand.TenantId];
            using var client = CreateSdkClient(brand.ApiKey);

            MessageStatusResponse status = await client.GetStatusAsync(entry.MessageId);
            Assert.Equal(entry.MessageId.ToString("D"), status.MessageId);
            var rcptStatus = Assert.Single(status.Recipients);
            Assert.Equal(entry.RecipientId.ToString("D"), rcptStatus.RecipientId);
            Assert.Equal("accepted_by_transport", rcptStatus.Status);

            using var eventsReq = new HttpRequestMessage(HttpMethod.Get, $"/v1/events?messageId={entry.MessageId:D}");
            eventsReq.Headers.Add("X-Api-Key", brand.ApiKey);
            using var eventsResp = await _http.SendAsync(eventsReq);
            Assert.Equal(HttpStatusCode.OK, eventsResp.StatusCode);

            string eventsJson = await eventsResp.Content.ReadAsStringAsync();
            Assert.DoesNotContain(brand.RecipientAddress, eventsJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("s3://internal", eventsJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("quarantined", eventsJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("unmatched_correlation", eventsJson, StringComparison.OrdinalIgnoreCase);

            using var doc = JsonDocument.Parse(eventsJson);
            var items = doc.RootElement.GetProperty("items").EnumerateArray().ToList();
            Assert.Equal(2, items.Count);
            Assert.Equal($"evt-{brand.TenantId}-accepted", items[0].GetProperty("eventId").GetString());
            Assert.Equal($"evt-{brand.TenantId}-remote", items[1].GetProperty("eventId").GetString());
        }

        // 3. Negative tenant isolation assertions across brands.
        var beta = submitted["brand-beta"];
        using (var alphaClient = CreateSdkClient(alpha.Brand.ApiKey))
        {
            var notFoundEx = await Assert.ThrowsAsync<MailerClientException>(() => alphaClient.GetStatusAsync(beta.MessageId));
            Assert.Equal(HttpStatusCode.NotFound, notFoundEx.StatusCode);
            Assert.DoesNotContain(beta.Brand.RecipientAddress, notFoundEx.Message, StringComparison.OrdinalIgnoreCase);

            // Cross-brand sender identity must be rejected.
            var forbiddenEx = await Assert.ThrowsAsync<MailerClientException>(() => alphaClient.SubmitAsync(
                new MessageIntakeDto
                {
                    SenderIdentityId = beta.Brand.SenderIdentityId,
                    Recipients = [new MessageRecipientDto { Address = "cross@brand-alpha.invalid" }],
                    TemplateId = alpha.Brand.TemplateId,
                    TemplateVersion = 1,
                    Variables = new Dictionary<string, string>(StringComparer.Ordinal) { ["name"] = "Cross" }
                },
                "e2e-cross-sender-1"));
            Assert.Equal(HttpStatusCode.Forbidden, forbiddenEx.StatusCode);
        }

        // Cross-brand event query by foreign messageId returns empty; explicit foreign tenantId returns 403.
        using (var foreignMsgReq = new HttpRequestMessage(HttpMethod.Get, $"/v1/events?messageId={beta.MessageId:D}"))
        {
            foreignMsgReq.Headers.Add("X-Api-Key", alpha.Brand.ApiKey);
            using var foreignMsgResp = await _http.SendAsync(foreignMsgReq);
            Assert.Equal(HttpStatusCode.OK, foreignMsgResp.StatusCode);
            using var doc = JsonDocument.Parse(await foreignMsgResp.Content.ReadAsStringAsync());
            Assert.Equal(0, doc.RootElement.GetProperty("items").GetArrayLength());
        }

        using (var foreignTenantReq = new HttpRequestMessage(HttpMethod.Get, "/v1/events?tenantId=brand-beta"))
        {
            foreignTenantReq.Headers.Add("X-Api-Key", alpha.Brand.ApiKey);
            using var foreignTenantResp = await _http.SendAsync(foreignTenantReq);
            Assert.Equal(HttpStatusCode.Forbidden, foreignTenantResp.StatusCode);
        }
    }

    [Fact]
    public async Task Marketing_Fixture_Only_Enforces_Consent_And_OneClick_Unsubscribe_Controls()
    {
        var marketingBrand = Brands.Single(b => b.IsMarketingFixture);
        var transactionalBrand = Brands.First(b => !b.IsMarketingFixture);
        var marketingScope = marketingBrand.Scope;
        const string recipient = "subscriber@brand-delta.invalid";

        var transport = new FakeEmailTransport();
        var composer = new MimeComposer();

        // 1. Negative: Marketing fixture without consent blocks delivery with zero handoffs.
        var missingConsent = await TryDeliverMarketingAsync(
            marketingScope,
            marketingBrand.SenderIdentityId,
            marketingBrand.FromAddress,
            recipient,
            "msg-delta-no-consent",
            "attempt-delta-no-consent",
            composer,
            transport);

        Assert.True(missingConsent.Decision.IsBlocked);
        Assert.StartsWith(ConsentPolicy.AuditNoConsentRecord, missingConsent.Decision.AuditReason, StringComparison.Ordinal);
        Assert.Null(missingConsent.SubmissionResult);
        Assert.Empty(transport.ReceivedRequests);

        // 2. Positive: Grant consent -> marketing fixture composes RFC 8058 headers and hands off once.
        await using (var seedCtx = _fixture.CreateContext(_fixture.ConnectionString))
        {
            var store = new ConsentStore(seedCtx);
            var write = await store.RecordConsentAsync(ConsentRecord.Grant(
                marketingScope,
                recipient,
                MarketingPurpose,
                version: 1,
                ConsentSourceKind.DoubleOptIn,
                "delta-signup-form",
                BaseTime));
            Assert.Equal(ConsentWriteStatus.Recorded, write.Status);
        }

        var allowed = await TryDeliverMarketingAsync(
            marketingScope,
            marketingBrand.SenderIdentityId,
            marketingBrand.FromAddress,
            recipient,
            "msg-delta-allowed",
            "attempt-delta-allowed",
            composer,
            transport);

        Assert.True(allowed.Decision.IsAllowed);
        Assert.NotNull(allowed.SubmissionResult);
        Assert.Equal(SubmissionOutcome.AcceptedByTransport, allowed.SubmissionResult!.Outcome);
        Assert.Single(transport.ReceivedRequests);

        string? signedToken;
        using (var mimeStream = new MemoryStream(transport.ReceivedRequests[0].RenderedMime))
        {
            var parsed = MimeMessage.Load(mimeStream);
            Assert.True(parsed.Headers.Contains(HeaderId.ListUnsubscribe));
            Assert.Equal("List-Unsubscribe=One-Click", parsed.Headers[HeaderId.ListUnsubscribePost]);
            string? listUnsubscribe = parsed.Headers[HeaderId.ListUnsubscribe];
            Assert.NotNull(listUnsubscribe);
            int tokenIdx = listUnsubscribe.IndexOf("token=", StringComparison.Ordinal);
            Assert.True(tokenIdx >= 0);
            int endIdx = listUnsubscribe.IndexOf('>', tokenIdx);
            signedToken = Uri.UnescapeDataString(listUnsubscribe.Substring(tokenIdx + 6, endIdx - (tokenIdx + 6)));
        }

        // 3. One-click unsubscribe via real API host withdraws consent idempotently without leaking PII.
        var getConfirm = await _http.GetAsync($"/v1/unsubscribe?token={Uri.EscapeDataString(signedToken)}");
        Assert.Equal(HttpStatusCode.OK, getConfirm.StatusCode);
        string getBody = await getConfirm.Content.ReadAsStringAsync();
        Assert.DoesNotContain(recipient, getBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(marketingBrand.TenantId, getBody, StringComparison.OrdinalIgnoreCase);

        using var postForm = new HttpRequestMessage(HttpMethod.Post, $"/v1/unsubscribe?token={Uri.EscapeDataString(signedToken)}")
        {
            Content = new StringContent("List-Unsubscribe=One-Click", Encoding.UTF8, "application/x-www-form-urlencoded")
        };
        var firstUnsub = await _http.SendAsync(postForm);
        Assert.Equal(HttpStatusCode.OK, firstUnsub.StatusCode);
        var firstBody = await firstUnsub.Content.ReadFromJsonAsync<UnsubscribeEndpoints.UnsubscribeActionResponse>();
        Assert.NotNull(firstBody);
        Assert.Equal("unsubscribed", firstBody!.Status);
        Assert.False(firstBody.IdempotentReplay);

        using var replayPost = new HttpRequestMessage(HttpMethod.Post, "/v1/unsubscribe")
        {
            Content = JsonContent.Create(new { token = signedToken, reason = "Replay" })
        };
        var secondUnsub = await _http.SendAsync(replayPost);
        Assert.Equal(HttpStatusCode.OK, secondUnsub.StatusCode);
        var secondBody = await secondUnsub.Content.ReadFromJsonAsync<UnsubscribeEndpoints.UnsubscribeActionResponse>();
        Assert.NotNull(secondBody);
        Assert.True(secondBody!.IdempotentReplay);

        // 4. Negative: Subsequent marketing delivery is blocked with zero additional handoffs.
        var blockedAfterUnsub = await TryDeliverMarketingAsync(
            marketingScope,
            marketingBrand.SenderIdentityId,
            marketingBrand.FromAddress,
            recipient,
            "msg-delta-after-unsub",
            "attempt-delta-after-unsub",
            composer,
            transport);

        Assert.True(blockedAfterUnsub.Decision.IsBlocked);
        Assert.StartsWith(ConsentPolicy.AuditConsentWithdrawn, blockedAfterUnsub.Decision.AuditReason, StringComparison.Ordinal);
        Assert.Null(blockedAfterUnsub.SubmissionResult);
        Assert.Single(transport.ReceivedRequests);

        // 5. Transactional fixture control: delivers to the same recipient without marketing consent or unsubscribe headers.
        var txComposed = composer.Compose(new MimeComposerRequest
        {
            From = transactionalBrand.FromAddress,
            EnvelopeFrom = $"bounce@{transactionalBrand.TenantId}.invalid",
            To = recipient,
            Subject = "Security notice",
            PlainText = "Transactional control message.",
            HtmlText = "<p>Transactional control message.</p>",
            Date = BaseTime.AddMinutes(10),
            MessageId = "tx-alpha-control@brand-alpha.invalid",
            Unsubscribe = new UnsubscribeHeaderRequest
            {
                MailClass = UnsubscribeMailClass.Transactional,
                EndpointUri = new Uri("https://api.mailer.invalid/v1/unsubscribe"),
                SignedToken = "unused"
            }
        });

        var txResult = await transport.SubmitAsync(
            new TransportSubmission
            {
                TenantId = transactionalBrand.TenantId,
                MessageId = "msg-tx-alpha-control",
                AttemptId = "attempt-tx-alpha-control",
                RouteVersionId = RouteVersionId,
                SenderIdentityId = transactionalBrand.SenderIdentityId,
                Recipient = new TransportRecipient { RecipientId = "rcpt-tx-1", Address = recipient },
                ContentRef = "content-tx-alpha",
                ContentHash = txComposed.ContentHash,
                RenderedMime = txComposed.Bytes,
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
                Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [TransportSubmission.TransportMetadataKeys.CorrelationId] = "corr-tx-alpha"
                }
            },
            CancellationToken.None);

        Assert.Equal(SubmissionOutcome.AcceptedByTransport, txResult.Outcome);
        Assert.Equal(2, transport.ReceivedRequests.Count);

        using var txStream = new MemoryStream(transport.ReceivedRequests[1].RenderedMime);
        var txParsed = MimeMessage.Load(txStream);
        Assert.False(txParsed.Headers.Contains(HeaderId.ListUnsubscribe));
        Assert.False(txParsed.Headers.Contains(HeaderId.ListUnsubscribePost));
    }

    [Fact]
    public async Task Cross_Brand_Unsubscribe_Token_Does_Not_Withdraw_Other_Brand_Consent()
    {
        var deltaBrand = Brands.Single(b => b.TenantId == "brand-delta");
        var gammaBrand = Brands.Single(b => b.TenantId == "brand-gamma");
        const string sharedRecipient = "shared-subscriber@example.invalid";

        await using (var seedCtx = _fixture.CreateContext(_fixture.ConnectionString))
        {
            var store = new ConsentStore(seedCtx);
            await store.RecordConsentAsync(ConsentRecord.Grant(
                deltaBrand.Scope, sharedRecipient, MarketingPurpose, 1, ConsentSourceKind.ExplicitOptIn, "delta-web", BaseTime));
            await store.RecordConsentAsync(ConsentRecord.Grant(
                gammaBrand.Scope, sharedRecipient, MarketingPurpose, 1, ConsentSourceKind.ExplicitOptIn, "gamma-web", BaseTime));
        }

        var deltaToken = _tokenService.Issue(new UnsubscribeTokenRequest(
            deltaBrand.Scope, sharedRecipient, MarketingPurpose, UnsubscribeTokenAction.OneClickUnsubscribe));

        using var postForm = new HttpRequestMessage(HttpMethod.Post, $"/v1/unsubscribe?token={Uri.EscapeDataString(deltaToken.Token)}")
        {
            Content = new StringContent("List-Unsubscribe=One-Click", Encoding.UTF8, "application/x-www-form-urlencoded")
        };
        var resp = await _http.SendAsync(postForm);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        await using var verifyCtx = _fixture.CreateContext(_fixture.ConnectionString);
        var verifyStore = new ConsentStore(verifyCtx);

        var deltaHistory = (await verifyStore.GetConsentHistoryAsync(deltaBrand.Scope, sharedRecipient, MarketingPurpose))
            .Select(r => r.ToDomainRecord()).ToList();
        var gammaHistory = (await verifyStore.GetConsentHistoryAsync(gammaBrand.Scope, sharedRecipient, MarketingPurpose))
            .Select(r => r.ToDomainRecord()).ToList();

        Assert.True(ConsentPolicy.Evaluate(deltaBrand.Scope, sharedRecipient, MarketingPurpose, deltaHistory).IsBlocked);
        Assert.True(ConsentPolicy.Evaluate(gammaBrand.Scope, sharedRecipient, MarketingPurpose, gammaHistory).IsAllowed);
    }

    private async Task<(ConsentPolicyDecision Decision, SubmissionResult? SubmissionResult)> TryDeliverMarketingAsync(
        Scope scope,
        string senderIdentityId,
        string fromAddress,
        string recipient,
        string messageId,
        string attemptId,
        MimeComposer composer,
        FakeEmailTransport transport)
    {
        await using var readContext = _fixture.CreateContext(_fixture.ConnectionString);
        var store = new ConsentStore(readContext);
        var history = (await store.GetConsentHistoryAsync(scope, recipient, MarketingPurpose))
            .Select(row => row.ToDomainRecord())
            .ToList();

        var decision = ConsentPolicy.Evaluate(scope, recipient, MarketingPurpose, history);
        if (decision.IsBlocked)
        {
            return (decision, null);
        }

        var issuedToken = _tokenService.Issue(new UnsubscribeTokenRequest(
            scope,
            recipient,
            MarketingPurpose,
            UnsubscribeTokenAction.OneClickUnsubscribe));

        var composed = composer.Compose(new MimeComposerRequest
        {
            From = fromAddress,
            EnvelopeFrom = $"bounce@{scope.Tenant.Value}.invalid",
            To = recipient,
            Subject = "Brand Delta Newsletter",
            PlainText = "Hello subscriber.",
            HtmlText = "<p>Hello subscriber.</p>",
            Date = BaseTime,
            MessageId = $"{messageId}@{scope.Tenant.Value}.invalid",
            Unsubscribe = new UnsubscribeHeaderRequest
            {
                MailClass = UnsubscribeMailClass.Marketing,
                EndpointUri = new Uri("https://api.mailer.invalid/v1/unsubscribe"),
                SignedToken = issuedToken.Token
            }
        });

        var result = await transport.SubmitAsync(
            new TransportSubmission
            {
                TenantId = scope.Tenant.Value,
                MessageId = messageId,
                AttemptId = attemptId,
                RouteVersionId = RouteVersionId,
                SenderIdentityId = senderIdentityId,
                Recipient = new TransportRecipient { RecipientId = $"rcpt-{attemptId}", Address = recipient },
                ContentRef = $"content-{messageId}",
                ContentHash = composed.ContentHash,
                RenderedMime = composed.Bytes,
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
                Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [TransportSubmission.TransportMetadataKeys.CorrelationId] = $"corr-{attemptId}"
                }
            },
            CancellationToken.None);

        return (decision, result);
    }

    private MailerClient CreateSdkClient(string apiKey) =>
        new(_factory.Server.CreateHandler(), _factory.Server.BaseAddress.ToString(), apiKey);

    private WebApplicationFactory<Program> CreateFactory() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Mailer:Endpoints:UnsubscribeEnabled", "true");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IApiCredentialLookup>();
                services.AddSingleton<IApiCredentialLookup>(new FixedCredentialLookup(
                    Brands.Select(b => ApiCredential.Create(b.CredentialId, b.Scope, b.ApiKey)).ToArray()));

                services.AddDbContext<MailerDbContext>(options => options.UseNpgsql(_fixture.ConnectionString));

                services.AddScoped<IIntakeStore>(sp => new IntakeStoreAdapter(
                    new IntakeStore(sp.GetRequiredService<MailerDbContext>())));
                services.AddScoped<IIntakeQuota>(sp => new QuotaAdapter(
                    new QuotaReservationStore(sp.GetRequiredService<MailerDbContext>()),
                    1000));
                services.AddScoped<ITemplateVersionReader>(_ => new FourBrandTemplateReader(Brands));
                services.AddSingleton<ISenderIdentityLookup>(new FakeSenderLookup(
                    Brands.Select(b => (b.SenderIdentityId, SenderIdentity.Create(b.Scope, SenderVerificationStatus.Verified, "dkim"))).ToArray()));
                services.AddScoped<IMessageStatusReader>(sp => new StatusReaderAdapter(
                    new MessageStatusReader(sp.GetRequiredService<MailerDbContext>())));
                services.AddScoped<EventQueryEndpoints.IEventQueryReader>(sp => new EventQueryReaderAdapter(
                    new EventQueryReader(sp.GetRequiredService<MailerDbContext>())));

                services.RemoveAll<UnsubscribeTokenService>();
                services.AddSingleton(_tokenService);
                services.RemoveAll<UnsubscribeEndpoints.IUnsubscribeConsentWriter>();
                services.AddSingleton<UnsubscribeEndpoints.IUnsubscribeConsentWriter>(
                    new PostgresUnsubscribeConsentWriter(_fixture));
            });
        });

    private async Task EnsureMigrationAsync(string tableName, string migrationFile)
    {
        if (await _fixture.ScalarAsync<long>(
                $"SELECT count(*) FROM information_schema.tables WHERE table_schema = current_schema() AND table_name = '{tableName}'") == 0)
        {
            await _fixture.ExecuteAsync(_fixture.ReadMigration(migrationFile));
        }
    }

    private async Task SeedFourBrandsAsync()
    {
        foreach (var brand in Brands)
        {
            await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("""
                INSERT INTO mailer_tenants (tenant_id, created_at) VALUES (@tenant, now());
                INSERT INTO mailer_applications (tenant_id, app_id, created_at) VALUES (@tenant, @app, now());
                INSERT INTO mailer_streams (tenant_id, app_id, stream_id, created_at) VALUES (@tenant, @app, @stream, now());
                INSERT INTO mailer_sender_identities
                    (id, tenant_id, app_id, stream_id, verification_status, verification_method, created_at)
                VALUES (@senderId, @tenant, @app, @stream, 1, 'dkim', now());
                """, conn);
            cmd.Parameters.AddWithValue("tenant", brand.TenantId);
            cmd.Parameters.AddWithValue("app", brand.AppId);
            cmd.Parameters.AddWithValue("stream", brand.StreamId);
            cmd.Parameters.AddWithValue("senderId", Guid.Parse(brand.SenderIdentityId));
            await cmd.ExecuteNonQueryAsync();
        }
    }

    private async Task InsertDeliveryEventAsync(DeliveryEvent deliveryEvent)
    {
        var row = DeliveryEventRow.CreateRow(deliveryEvent, deliveryEvent.ObservedAt);
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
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

    private static UnsubscribeTokenOptions CreateTokenOptions()
    {
        var key = new byte[UnsubscribeTokenOptions.RequiredKeySizeBytes];
        for (var i = 0; i < key.Length; i++)
        {
            key[i] = (byte)(i + 1);
        }

        return new UnsubscribeTokenOptions(key);
    }

    private sealed record BrandFixture(
        string TenantId,
        string AppId,
        string StreamId,
        string SenderIdentityId,
        Guid CredentialId,
        string ApiKey,
        string TemplateId,
        string RecipientAddress,
        string FromAddress,
        bool IsMarketingFixture)
    {
        public Scope Scope => Scope.Create(
            Mailer.Domain.Tenancy.TenantId.Create(TenantId),
            Mailer.Domain.Tenancy.AppId.Create(AppId),
            Mailer.Domain.Tenancy.StreamId.Create(StreamId));
    }

    private sealed class RelayOutboxStore(OutboxStore inner) : Mailer.Worker.IOutboxDispatchStore
    {
        public async Task<Mailer.Worker.OutboxClaimResult> ClaimAsync(
            string tenantId, string leaseOwner, TimeSpan leaseDuration, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            Mailer.Persistence.PostgreSql.OutboxClaimResult result = await inner.ClaimAsync(
                tenantId, leaseOwner, leaseDuration, now, cancellationToken);
            if (!result.IsClaimed || result.Claim is null)
            {
                return new Mailer.Worker.OutboxClaimResult(Mailer.Worker.OutboxClaimStatus.NotAvailable, null, result.Reason);
            }

            Mailer.Persistence.PostgreSql.OutboxClaim source = result.Claim;
            var dispatch = new Mailer.Worker.OutboxDispatch(
                source.DispatchId, source.MessageId, source.RecipientId, source.Sequence, source.LeaseExpiresAt);
            return new Mailer.Worker.OutboxClaimResult(
                Mailer.Worker.OutboxClaimStatus.Claimed,
                new Mailer.Worker.OutboxClaim(dispatch, leaseOwner, source.LeaseId, source.LeaseExpiresAt),
                null);
        }

        public async Task<Mailer.Worker.OutboxCompletionResult> CompleteSentAsync(
            Guid dispatchId, Guid leaseId, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            Mailer.Persistence.PostgreSql.OutboxCompletionResult result = await inner.CompleteAsync(
                new OutboxCompletionRequest { DispatchId = dispatchId, LeaseId = leaseId, Outcome = OutboxOutcome.Sent },
                now,
                cancellationToken);

            var status = result.Status switch
            {
                Mailer.Persistence.PostgreSql.OutboxCompletionStatus.Recorded
                    or Mailer.Persistence.PostgreSql.OutboxCompletionStatus.AlreadyRecorded
                    => Mailer.Worker.OutboxCompletionStatus.Recorded,
                Mailer.Persistence.PostgreSql.OutboxCompletionStatus.LeaseLost
                    => Mailer.Worker.OutboxCompletionStatus.LeaseLost,
                _ => Mailer.Worker.OutboxCompletionStatus.Rejected
            };

            return new Mailer.Worker.OutboxCompletionResult(status, dispatchId, result.Reason);
        }
    }

    private sealed class FixedCredentialLookup : IApiCredentialLookup
    {
        private readonly Dictionary<string, ApiCredential> _credentials;

        public FixedCredentialLookup(params ApiCredential[] credentials) =>
            _credentials = credentials.ToDictionary(c => c.KeyHash, StringComparer.Ordinal);

        public ApiCredential? FindByPresentedKey(string? presentedKey) =>
            string.IsNullOrEmpty(presentedKey)
                ? null
                : _credentials.GetValueOrDefault(ApiCredential.ComputeKeyHash(presentedKey));
    }

    private sealed class FakeSenderLookup : ISenderIdentityLookup
    {
        private readonly Dictionary<string, SenderIdentity> _identities;

        public FakeSenderLookup(params (string Key, SenderIdentity Identity)[] identities) =>
            _identities = identities.ToDictionary(x => x.Key, x => x.Identity, StringComparer.Ordinal);

        public bool TryGet(string? senderIdentityId, out SenderIdentity identity)
        {
            if (senderIdentityId is not null && _identities.TryGetValue(senderIdentityId, out SenderIdentity found))
            {
                identity = found;
                return true;
            }

            identity = default;
            return false;
        }
    }

    private sealed class FourBrandTemplateReader : ITemplateVersionReader
    {
        private readonly Dictionary<string, TemplateVersion> _versions = new(StringComparer.Ordinal);
        private readonly TemplateVariableSchema _schema = TemplateVariableSchema.Create(
            [TemplateVariableDefinition.Create("name", TemplateVariableType.String, true, 4096)]);

        public FourBrandTemplateReader(IEnumerable<BrandFixture> brands)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow.AddMinutes(-10);
            foreach (var brand in brands)
            {
                TemplateDefinition def = TemplateDefinition.Create(brand.TemplateId, brand.Scope, now);
                TemplateVersion draft = TemplateVersion.CreateDraft(def, 1, "Hello {{name}}", now.AddMinutes(-5));
                _versions[brand.TemplateId] = TemplateVersion.Publish(draft, "admin", brand.Scope, now.AddMinutes(-4));
            }
        }

        public Task<TemplateVersion?> GetPublishedVersionAsync(string templateId, int templateVersion, CancellationToken cancellationToken = default) =>
            Task.FromResult(_versions.GetValueOrDefault(templateId));

        public Task<TemplateVariableSchema?> GetSchemaAsync(string templateId, int templateVersion, CancellationToken cancellationToken = default) =>
            Task.FromResult<TemplateVariableSchema?>(_schema);
    }

    private sealed class IntakeStoreAdapter(IntakeStore inner) : IIntakeStore
    {
        public async Task<IntakeResult> SubmitAsync(IntakeCommand command, CancellationToken cancellationToken = default)
        {
            IntakeStoreResult result = await inner
                .SubmitAsync(command.Message, command.IdempotencyKey, command.KeyExpiresAt, command.Now, cancellationToken)
                .ConfigureAwait(false);

            return new IntakeResult(
                result.MessageId,
                result.ContentHash,
                result.ObservedAt,
                result.Decision switch
                {
                    IntakeStoreDecision.Accepted => IntakeDecision.Accepted,
                    IntakeStoreDecision.Duplicate => IntakeDecision.Duplicate,
                    _ => IntakeDecision.Conflict
                });
        }
    }

    private sealed class QuotaAdapter(QuotaReservationStore store, int limit) : IIntakeQuota
    {
        public Task<QuotaReservationResult> ReserveAsync(
            Scope scope, string reservationKey, int units, DateTimeOffset now, CancellationToken cancellationToken = default) =>
            store.ReserveAsync(scope, reservationKey, units, limit, now, cancellationToken);
    }

    private sealed class StatusReaderAdapter(MessageStatusReader reader) : IMessageStatusReader
    {
        public async Task<MessageStatus?> ReadAsync(MessageStatusQuery query, CancellationToken cancellationToken = default)
        {
            Mailer.Persistence.PostgreSql.MessageStatusResult? result = await reader
                .ReadAsync(query.MessageId, query.Tenant, query.App, cancellationToken)
                .ConfigureAwait(false);

            return result is null
                ? null
                : new MessageStatus(
                    result.MessageId,
                    result.Recipients.Select(row => new RecipientStatus
                    {
                        MessageId = row.MessageId,
                        RecipientId = row.RecipientId,
                        Status = row.Status,
                        LastAttemptId = row.LastAttemptId,
                        UpdatedAt = row.UpdatedAt
                    }).ToList());
        }
    }

    private sealed class EventQueryReaderAdapter(EventQueryReader inner) : EventQueryEndpoints.IEventQueryReader
    {
        public async Task<EventQueryEndpoints.EventQueryResponse> ReadAsync(
            EventQueryEndpoints.EventQueryRequest query, CancellationToken cancellationToken = default)
        {
            var page = await inner.ReadAsync(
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

    private sealed class PostgresUnsubscribeConsentWriter(IntakeMigrationFixture fixture) : UnsubscribeEndpoints.IUnsubscribeConsentWriter
    {
        public async Task<bool> IsWithdrawnAsync(UnsubscribeTokenPayload payload, CancellationToken cancellationToken = default)
        {
            await using var context = fixture.CreateContext();
            var store = new ConsentStore(context);
            var history = await store.GetConsentHistoryAsync(payload.Scope, payload.Recipient, payload.Purpose, cancellationToken);
            if (history.Count == 0)
            {
                return false;
            }

            var latest = history[^1];
            return latest.Status == ConsentStatus.Withdrawn || latest.WithdrawnAt is not null;
        }

        public async Task<UnsubscribeEndpoints.ConsentWithdrawalOutcome> WithdrawIdempotentAsync(
            UnsubscribeTokenPayload payload, string withdrawalSource, string? withdrawalReason, CancellationToken cancellationToken = default)
        {
            var now = DateTimeOffset.UtcNow;
            await using var context = fixture.CreateContext();
            var store = new ConsentStore(context);
            var write = await store.WithdrawConsentIdempotentAsync(
                payload.Scope, payload.Recipient, payload.Purpose, withdrawalSource, withdrawalReason, now, cancellationToken);

            return write.Status switch
            {
                ConsentWriteStatus.Recorded => new UnsubscribeEndpoints.ConsentWithdrawalOutcome(true, false, now),
                ConsentWriteStatus.Idempotent => new UnsubscribeEndpoints.ConsentWithdrawalOutcome(true, true, now),
                _ => new UnsubscribeEndpoints.ConsentWithdrawalOutcome(false, false, now, write.Reason)
            };
        }
    }
}
