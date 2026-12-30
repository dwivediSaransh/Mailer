using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Api.Endpoints;
using Mailer.Api.Security;
using Mailer.Application.Dispatch;
using Mailer.Application.Feedback;
using Mailer.Application.Intake;
using Mailer.Application.Routing;
using Mailer.Application.Security;
using Mailer.Application.Status;
using Mailer.Application.Templates;
using Mailer.Clients.DotNet;
using Mailer.Contracts;
using Mailer.Domain.Messages;
using Mailer.Domain.Routing;
using Mailer.Domain.Security;
using Mailer.Domain.Templates;
using Mailer.Domain.Tenancy;
using Mailer.Domain.Usage;
using Mailer.Infrastructure;
using Mailer.Infrastructure.Feedback;
using Mailer.Persistence.PostgreSql;
using Mailer.Ports;
using Mailer.Tests.Fixtures;
using Mailer.Transport.Fake;
using Mailer.Transport.Ses;
using Mailer.Worker;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;
using AppRouting = Mailer.Application.Routing;
using Persist = Mailer.Persistence.PostgreSql;

namespace Mailer.Tests;

/// <summary>
/// Regression tests for MLR-0170: verifies restart persistence, duplicate callback
/// idempotency, late out-of-order callback non-rollback, and safe unsent-only route
/// rollback against the isolated PostgreSQL fixture, real API host, and fake transport.
/// </summary>
[Collection("IntakeMigration")]
public sealed class RestartAndReplayE2eTests : IAsyncLifetime
{
    private static readonly DateTimeOffset BaseTime = DateTimeOffset.UtcNow;

    private const string TenantId = "restart-tenant";
    private const string AppId = "core";
    private const string StreamId = "transactional";
    private const string SenderIdentityId = "50000000-0000-0000-0000-000000000001";
    private static readonly Guid CredentialId = Guid.Parse("50000000-0000-0000-0000-000000000101");
    private const string ApiKey = "test_key_restart_01J8Z3K4Q5R6S7T8V9W0X1E1";
    private const string TemplateId = "restart-welcome";
    private const string LeaseOwner = "worker-restart-e2e";
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(2);

    private const string CanaryRouteId = "route-canary-v1";
    private const string CanaryInstanceId = "fake-instance-canary-1";
    private const string SafeRouteId = "route-safe-v2";
    private const string SafeInstanceId = "fake-instance-safe-2";
    private const string UnverifiedRouteId = "route-unverified-v3";
    private const string UnverifiedInstanceId = "fake-instance-unverified-3";

    private const string AccountId = "123456789012";
    private const string Region = "us-east-1";
    private const string TopicArn = "arn:aws:sns:us-east-1:123456789012:synthetic-restart-topic";
    private const string QueueArn = "arn:aws:sqs:us-east-1:123456789012:synthetic-restart-queue";
    private const string SourceNamespace = "mailer.synthetic.restart";
    private const string SignatureFixture = "synthetic-restart-signature-v1";

    private static readonly Scope TestScope = Scope.Create(
        Mailer.Domain.Tenancy.TenantId.Create(TenantId),
        Mailer.Domain.Tenancy.AppId.Create(AppId),
        Mailer.Domain.Tenancy.StreamId.Create(StreamId));

    private readonly IntakeMigrationFixture _fixture;
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _http = null!;

    public RestartAndReplayE2eTests(IntakeMigrationFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await EnsureMigrationAsync("mailer_quota_reservations", "004_quota.sql");
        await EnsureMigrationAsync("mailer_attempt_leases", "005_attempt_lease.sql");
        await _fixture.ExecuteAsync(_fixture.ReadMigration("007_outbox_claim_fence.sql"));
        await EnsureMigrationAsync("mailer_delivery_events", "007_events.sql");
        await EnsureMigrationAsync("mailer_suppressions", "008_suppression.sql");

        await _fixture.ExecuteAsync(
            "TRUNCATE mailer_delivery_events, mailer_attempt_leases, mailer_quota_reservations, mailer_quota_counters;");
        await _fixture.ResetAsync();
        await SeedTenantAsync();

        _factory = CreateFactory();
        _http = _factory.CreateClient();
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task Restart_Persists_Accepted_Message_And_Events_Without_Reclaiming_Dispatched_Work()
    {
        var acceptedAddress = $"ada@{FakeTransportFixture.AcceptedHost}";
        var transport = new FakeEmailTransport(CanaryInstanceId, clock: () => BaseTime);
        var queue = new LocalDispatchQueue();

        Guid messageId;
        Guid recipientId;
        Guid dispatchId;

        using (var client = CreateSdkClient())
        {
            MessageAcceptedDto accepted = await client.SubmitAsync(
                new MessageIntakeDto
                {
                    SenderIdentityId = SenderIdentityId,
                    Recipients = [new MessageRecipientDto { Address = acceptedAddress }],
                    TemplateId = TemplateId,
                    TemplateVersion = 1,
                    Variables = new Dictionary<string, string>(StringComparer.Ordinal) { ["name"] = "Ada" }
                },
                "restart-persist-key-1");

            Assert.Equal("queued", accepted.Status);
            messageId = Guid.Parse(accepted.MessageId);
            recipientId = Guid.Parse(Assert.Single(accepted.RecipientIds));
        }

        await using (var context = _fixture.CreateContext(_fixture.ConnectionString))
        {
            var outbox = new OutboxStore(context);
            var leases = new AttemptLeaseStore(context);
            var outcomes = new AttemptOutcomeStore(context);

            var relay = new OutboxRelay(
                new RelayOutboxStore(outbox),
                queue,
                TenantId,
                LeaseOwner,
                LeaseDuration,
                CanaryRouteId);

            var claimNow = DateTimeOffset.UtcNow.AddSeconds(1);
            Persist.OutboxClaimResult claim = await outbox.ClaimAsync(TenantId, LeaseOwner, LeaseDuration, claimNow);
            Assert.True(claim.IsClaimed);
            Persist.OutboxClaim claimed = claim.Claim!;
            dispatchId = claimed.DispatchId;

            var workerClaim = new Mailer.Worker.OutboxClaim(
                new OutboxDispatch(claimed.DispatchId, claimed.MessageId, claimed.RecipientId, claimed.Sequence, claimed.LeaseExpiresAt),
                LeaseOwner,
                claimed.LeaseId,
                claimed.LeaseExpiresAt);
            DispatchEnqueueResult published = await relay.PublishAsync(workerClaim);
            Assert.True(published.Status is DispatchEnqueueStatus.Enqueued or DispatchEnqueueStatus.AlreadyEnqueued);

            AttemptLeaseResult lease = await leases.ClaimAsync(dispatchId, LeaseOwner, LeaseDuration, BaseTime);
            Assert.Equal(AttemptLeaseStatus.Claimed, lease.Status);

            SubmissionResult result = await transport.SubmitAsync(
                CreateTransportSubmission(messageId, recipientId, dispatchId, CanaryRouteId, acceptedAddress, BaseTime),
                CancellationToken.None);
            Assert.Equal(SubmissionOutcome.AcceptedByTransport, result.Outcome);

            var outcomeWrite = await outcomes.RecordOutcomeAsync(new Persist.AttemptOutcomeWriteRequest(
                dispatchId,
                lease.Lease!.Fence,
                LeaseOwner,
                BaseTime.AddSeconds(1),
                Persist.PersistedAttemptOutcome.AcceptedByTransport,
                result));
            Assert.Equal(Persist.AttemptOutcomeWriteStatus.Recorded, outcomeWrite.Status);

            var complete = await outbox.CompleteAsync(
                new OutboxCompletionRequest { DispatchId = dispatchId, LeaseId = claimed.LeaseId, Outcome = OutboxOutcome.Sent },
                BaseTime.AddSeconds(2));
            Assert.Equal(Persist.OutboxCompletionStatus.Recorded, complete.Status);

            await InsertDeliveryEventAsync(new DeliveryEvent
            {
                EventId = "evt-restart-accepted-1",
                TenantId = TenantId,
                MessageId = messageId.ToString("D"),
                RecipientId = recipientId.ToString("D"),
                AttemptId = dispatchId.ToString("D"),
                RouteVersionId = CanaryRouteId,
                Type = DeliveryEventType.AcceptedByTransport,
                OccurredAt = BaseTime.AddSeconds(1),
                ObservedAt = BaseTime.AddSeconds(1),
                ProvenanceClass = DeliveryProvenanceClass.ServerObserved,
                SourceNamespace = "mailer.worker",
                SourceEventId = "src-restart-accepted-1",
                Quarantined = false
            });
        }

        // Simulate full API/worker restart against the same PostgreSQL database.
        await RestartHostAsync();

        using (var restartedClient = CreateSdkClient())
        {
            MessageStatusResponse status = await restartedClient.GetStatusAsync(messageId);
            Assert.Equal(messageId.ToString("D"), status.MessageId);
            RecipientStatusDto rcpt = Assert.Single(status.Recipients);
            Assert.Equal("accepted_by_transport", rcpt.Status);

            // Idempotent replay after restart returns the same message ID.
            MessageAcceptedDto replay = await restartedClient.SubmitAsync(
                new MessageIntakeDto
                {
                    SenderIdentityId = SenderIdentityId,
                    Recipients = [new MessageRecipientDto { Address = acceptedAddress }],
                    TemplateId = TemplateId,
                    TemplateVersion = 1,
                    Variables = new Dictionary<string, string>(StringComparer.Ordinal) { ["name"] = "Ada" }
                },
                "restart-persist-key-1");
            Assert.Equal(messageId.ToString("D"), replay.MessageId);

            // Conflicting payload with the same idempotency key after restart returns 409 Conflict.
            using var conflictReq = new HttpRequestMessage(HttpMethod.Post, "/v1/messages")
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new
                    {
                        senderIdentityId = SenderIdentityId,
                        recipients = new[] { new { address = acceptedAddress } },
                        templateId = TemplateId,
                        templateVersion = 1,
                        variables = new Dictionary<string, string> { ["name"] = "Changed" }
                    }),
                    Encoding.UTF8,
                    "application/json")
            };
            conflictReq.Headers.Add("X-Api-Key", ApiKey);
            conflictReq.Headers.Add("Idempotency-Key", "restart-persist-key-1");
            using var conflictResp = await _http.SendAsync(conflictReq);
            Assert.Equal(HttpStatusCode.Conflict, conflictResp.StatusCode);
        }

        using var eventsReq = new HttpRequestMessage(HttpMethod.Get, $"/v1/events?messageId={messageId:D}");
        eventsReq.Headers.Add("X-Api-Key", ApiKey);
        using var eventsResp = await _http.SendAsync(eventsReq);
        Assert.Equal(HttpStatusCode.OK, eventsResp.StatusCode);
        using var eventsDoc = JsonDocument.Parse(await eventsResp.Content.ReadAsStringAsync());
        var items = eventsDoc.RootElement.GetProperty("items").EnumerateArray().ToList();
        Assert.Single(items);
        Assert.Equal("evt-restart-accepted-1", items[0].GetProperty("eventId").GetString());

        // Restarted worker cannot re-claim completed outbox or completed attempt lease.
        await using var restartedContext = _fixture.CreateContext(_fixture.ConnectionString);
        var restartedOutbox = new OutboxStore(restartedContext);
        var restartedLeases = new AttemptLeaseStore(restartedContext);

        Persist.OutboxClaimResult reClaim = await restartedOutbox.ClaimAsync(
            TenantId, "worker-restarted", LeaseDuration, BaseTime.AddMinutes(5));
        Assert.False(reClaim.IsClaimed);

        AttemptLeaseResult reLease = await restartedLeases.ClaimAsync(
            dispatchId, "worker-restarted", LeaseDuration, BaseTime.AddMinutes(5));
        Assert.NotEqual(AttemptLeaseStatus.Claimed, reLease.Status);
    }

    [Fact]
    public async Task Duplicate_And_Untrusted_Callbacks_Across_Restart_Produce_Single_Durable_Effect()
    {
        var (messageId, recipientId, dispatchId) = await SubmitAndAcceptViaTransportAsync(
            $"bob@{FakeTransportFixture.AcceptedHost}",
            "cb-dup-key-1");

        var envelope = CreateEnvelope("cb-dup-delivery-001");
        var rawCallback = CreateRawFeedback("Delivery", "cb-dup-delivery-001", messageId, recipientId, BaseTime.AddSeconds(5));

        await using (var worker1 = await CallbackWorkerHost.CreateAsync(_fixture.ConnectionString, CreateSourcePolicy()))
        {
            var first = await worker1.ProcessSyntheticCallbackAsync(envelope, rawCallback, BaseTime.AddSeconds(6));
            Assert.Equal(CallbackOutcome.Applied, first.Outcome);

            var dupBeforeRestart = await worker1.PersistNormalizedEventAsync(first.Event!, BaseTime.AddSeconds(7));
            Assert.Equal(CallbackOutcome.Duplicate, dupBeforeRestart.Outcome);
        }

        await RestartHostAsync();

        await using (var worker2 = await CallbackWorkerHost.CreateAsync(_fixture.ConnectionString, CreateSourcePolicy()))
        {
            var dupAfterRestart = await worker2.ProcessSyntheticCallbackAsync(envelope, rawCallback, BaseTime.AddMinutes(1));
            Assert.Equal(CallbackOutcome.Duplicate, dupAfterRestart.Outcome);

            // Untrusted/forged callback is quarantined by normalizer and excluded from public events.
            var forgedEnvelope = new SyntheticSnsSqsEnvelope(
                AccountId, Region, TopicArn, QueueArn, "cb-forged-complaint-999", SignatureFixture, IsAuthenticatedFixture: false);
            var forgedAuth = new TrustedSesSource(CreateSourcePolicy(), new InMemorySyntheticReplayGuard()).Authenticate(forgedEnvelope);
            Assert.False(forgedAuth.IsTrusted);

            var forgedNormalized = SesEventNormalizer.Normalize(CreateRawFeedback(
                "Complaint", "cb-forged-complaint-999", messageId, recipientId, BaseTime.AddMinutes(2)) with
            {
                SourceTrusted = forgedAuth.IsTrusted,
                UntrustedReason = forgedAuth.QuarantineReason
            });
            Assert.NotNull(forgedNormalized);
            Assert.True(forgedNormalized!.Quarantined);

            await InsertDeliveryEventAsync(new DeliveryEvent
            {
                EventId = "evt-forged-quarantined-999",
                TenantId = TenantId,
                MessageId = messageId.ToString("D"),
                RecipientId = recipientId.ToString("D"),
                AttemptId = null,
                RouteVersionId = CanaryRouteId,
                Type = DeliveryEventType.Complaint,
                OccurredAt = BaseTime.AddMinutes(2),
                ObservedAt = BaseTime.AddMinutes(2).AddSeconds(1),
                ProvenanceClass = DeliveryProvenanceClass.TransportRemote,
                SourceNamespace = "untrusted.webhook",
                SourceEventId = "cb-forged-complaint-999",
                Quarantined = true,
                QuarantineReason = DeliveryQuarantineReasons.UnmatchedCorrelation
            });

            var projection = worker2.ProjectMessage(messageId);
            var rcpt = Assert.Single(projection.Recipients);
            Assert.True(rcpt.HasRemoteAcceptance);
            Assert.False(rcpt.HasComplaint);
            Assert.Single(rcpt.RemoteFacts);
        }

        Assert.Equal(1, await _fixture.ScalarAsync<long>(
            "SELECT count(*) FROM mailer_delivery_events WHERE source_event_id = 'cb-dup-delivery-001';"));

        using var eventsReq = new HttpRequestMessage(HttpMethod.Get, $"/v1/events?messageId={messageId:D}");
        eventsReq.Headers.Add("X-Api-Key", ApiKey);
        using var eventsResp = await _http.SendAsync(eventsReq);
        Assert.Equal(HttpStatusCode.OK, eventsResp.StatusCode);
        using var eventsDoc = JsonDocument.Parse(await eventsResp.Content.ReadAsStringAsync());
        var items = eventsDoc.RootElement.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(2, items.Count); // accepted_by_transport + single remote_accepted; forged quarantined excluded
    }

    [Fact]
    public async Task Concurrent_Callback_Redelivery_After_Restart_Persists_One_Event()
    {
        var (messageId, recipientId, _) = await SubmitAndAcceptViaTransportAsync(
            $"replay@{FakeTransportFixture.AcceptedHost}",
            "cb-concurrent-key-1");
        const string eventId = "cb-concurrent-delivery-001";
        var envelope = CreateEnvelope(eventId);
        var callback = CreateRawFeedback("Delivery", eventId, messageId, recipientId, BaseTime.AddSeconds(5));

        await RestartHostAsync();

        await using (var first = await CallbackWorkerHost.CreateAsync(_fixture.ConnectionString, CreateSourcePolicy()))
        await using (var second = await CallbackWorkerHost.CreateAsync(_fixture.ConnectionString, CreateSourcePolicy()))
        {
            var results = await Task.WhenAll(
                first.ProcessSyntheticCallbackAsync(envelope, callback, BaseTime.AddMinutes(1)),
                second.ProcessSyntheticCallbackAsync(envelope, callback, BaseTime.AddMinutes(1)));

            Assert.Single(results, result => result.Outcome == CallbackOutcome.Applied);
            Assert.Single(results, result => result.Outcome == CallbackOutcome.Duplicate);
        }

        Assert.Equal(1, await _fixture.ScalarAsync<long>(
            $"SELECT count(*) FROM mailer_delivery_events WHERE source_event_id = '{eventId}';"));

        await using var restartedWorker = await CallbackWorkerHost.CreateAsync(_fixture.ConnectionString, CreateSourcePolicy());
        var recipient = Assert.Single(restartedWorker.ProjectMessage(messageId).Recipients);
        Assert.True(recipient.HasRemoteAcceptance);
        Assert.Single(recipient.RemoteFacts);
    }

    [Fact]
    public async Task Late_Out_Of_Order_Callback_Across_Restart_Does_Not_Roll_Back_Accepted_State()
    {
        var (messageId, recipientId, dispatchId) = await SubmitAndAcceptViaTransportAsync(
            $"carol@{FakeTransportFixture.AcceptedHost}",
            "ooo-key-1");

        await using (var worker1 = await CallbackWorkerHost.CreateAsync(_fixture.ConnectionString, CreateSourcePolicy()))
        {
            var delivery = await worker1.ProcessSyntheticCallbackAsync(
                CreateEnvelope("cb-ooo-delivery-001"),
                CreateRawFeedback("Delivery", "cb-ooo-delivery-001", messageId, recipientId, BaseTime.AddMinutes(3)),
                BaseTime.AddMinutes(3).AddSeconds(1));
            Assert.Equal(CallbackOutcome.Applied, delivery.Outcome);
        }

        await RestartHostAsync();

        await using (var worker2 = await CallbackWorkerHost.CreateAsync(_fixture.ConnectionString, CreateSourcePolicy()))
        {
            // Late out-of-order transient failure occurred BEFORE acceptance.
            var lateTransient = new DeliveryEvent
            {
                EventId = "evt-ooo-late-transient",
                TenantId = TenantId,
                MessageId = messageId.ToString("D"),
                RecipientId = recipientId.ToString("D"),
                AttemptId = Guid.NewGuid().ToString("D"),
                RouteVersionId = CanaryRouteId,
                Type = DeliveryEventType.NotAcceptedTransient,
                OccurredAt = BaseTime.AddSeconds(-30),
                ObservedAt = BaseTime.AddMinutes(4),
                ProvenanceClass = DeliveryProvenanceClass.ServerObserved,
                SourceNamespace = "mailer.worker",
                SourceEventId = "src-ooo-late-transient",
                Quarantined = false
            };

            var transientRes = await worker2.PersistNormalizedEventAsync(lateTransient, BaseTime.AddMinutes(4));
            Assert.Equal(CallbackOutcome.Applied, transientRes.Outcome);

            // Late out-of-order Delay callback occurred BEFORE delivery.
            var delayRes = await worker2.ProcessSyntheticCallbackAsync(
                CreateEnvelope("cb-ooo-late-delay"),
                CreateRawFeedback("Delay", "cb-ooo-late-delay", messageId, recipientId, BaseTime.AddSeconds(30)),
                BaseTime.AddMinutes(4).AddSeconds(10));
            Assert.Equal(CallbackOutcome.Applied, delayRes.Outcome);

            // Projection must NOT roll back AcceptedByTransport or overwrite AttemptId.
            var projection = worker2.ProjectMessage(messageId);
            var rcpt = Assert.Single(projection.Recipients);
            Assert.Equal(SendAttemptStatus.AcceptedByTransport, rcpt.Status);
            Assert.Equal(dispatchId.ToString("D"), rcpt.LastAttemptId);
            Assert.True(rcpt.HasRemoteAcceptance);

            // Subsequent Complaint appends without erasing prior acceptance facts.
            var complaintRes = await worker2.ProcessSyntheticCallbackAsync(
                CreateEnvelope("cb-ooo-complaint"),
                CreateRawFeedback("Complaint", "cb-ooo-complaint", messageId, recipientId, BaseTime.AddMinutes(5)),
                BaseTime.AddMinutes(5).AddSeconds(1));
            Assert.Equal(CallbackOutcome.Applied, complaintRes.Outcome);

            var afterComplaint = worker2.ProjectMessage(messageId);
            var rcptAfterComplaint = Assert.Single(afterComplaint.Recipients);
            Assert.Equal(SendAttemptStatus.AcceptedByTransport, rcptAfterComplaint.Status);
            Assert.True(rcptAfterComplaint.HasRemoteAcceptance);
            Assert.True(rcptAfterComplaint.HasComplaint);
        }

        using var client = CreateSdkClient();
        MessageStatusResponse apiStatus = await client.GetStatusAsync(messageId);
        Assert.Equal("accepted_by_transport", Assert.Single(apiStatus.Recipients).Status);
    }

    [Fact]
    public async Task Rollback_Switches_Only_New_Unsent_Messages_And_Preserves_Sent_Or_Unknown_Attempts()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow.AddSeconds(1));
        var health = new AppRouting.RouteHealthService(clock);
        var pauses = new AppRouting.RoutePauseService(clock);
        var canaryTransport = new FakeEmailTransport(CanaryInstanceId, clock: () => clock.GetUtcNow());
        var safeTransport = new FakeEmailTransport(SafeInstanceId, clock: () => clock.GetUtcNow());

        var canaryRoute = CreateRoute(CanaryRouteId, CanaryInstanceId, RouteVerificationState.Verified);
        var safeRoute = CreateRoute(SafeRouteId, SafeInstanceId, RouteVerificationState.Verified);
        var unverifiedRoute = CreateRoute(UnverifiedRouteId, UnverifiedInstanceId, RouteVerificationState.Unverified);
        var routes = new[] { canaryRoute, safeRoute, unverifiedRoute };

        var acceptedAddr = $"sent@{FakeTransportFixture.AcceptedHost}";
        var unknownAddr = $"ambig@{FakeTransportFixture.AmbiguousHost}";
        var unsentAddr = $"unsent@{FakeTransportFixture.AcceptedHost}";

        Guid acceptedMsgId, acceptedRecId, unknownMsgId, unknownRecId, unsentMsgId, unsentRecId;
        Guid acceptedDispatchId;
        Guid unknownDispatchId;

        using (var client = CreateSdkClient())
        {
            var a = await SubmitMessageAsync(client, acceptedAddr, "rollback-accepted-1");
            acceptedMsgId = a.MessageId;
            acceptedRecId = a.RecipientId;
        }

        await using (var context = _fixture.CreateContext(_fixture.ConnectionString))
        {
            var outbox = new OutboxStore(context);
            var leases = new AttemptLeaseStore(context);
            var outcomes = new AttemptOutcomeStore(context);

            var c1 = await outbox.ClaimAsync(TenantId, LeaseOwner, LeaseDuration, DateTimeOffset.UtcNow.AddSeconds(2));
            Assert.True(c1.IsClaimed);
            Assert.Equal(acceptedMsgId, c1.Claim!.MessageId);
            acceptedDispatchId = c1.Claim.DispatchId;
            var l1 = await leases.ClaimAsync(acceptedDispatchId, LeaseOwner, LeaseDuration, clock.GetUtcNow());
            var r1 = await canaryTransport.SubmitAsync(
                CreateTransportSubmission(acceptedMsgId, acceptedRecId, acceptedDispatchId, CanaryRouteId, acceptedAddr, clock.GetUtcNow()),
                CancellationToken.None);
            Assert.Equal(SubmissionOutcome.AcceptedByTransport, r1.Outcome);
            await outcomes.RecordOutcomeAsync(new Persist.AttemptOutcomeWriteRequest(
                acceptedDispatchId, l1.Lease!.Fence, LeaseOwner, clock.GetUtcNow(), Persist.PersistedAttemptOutcome.AcceptedByTransport, r1));
            await outbox.CompleteAsync(new OutboxCompletionRequest { DispatchId = acceptedDispatchId, LeaseId = c1.Claim.LeaseId, Outcome = OutboxOutcome.Sent }, clock.GetUtcNow());
        }

        using (var client = CreateSdkClient())
        {
            var u = await SubmitMessageAsync(client, unknownAddr, "rollback-unknown-1");
            unknownMsgId = u.MessageId;
            unknownRecId = u.RecipientId;
        }

        clock.Advance(TimeSpan.FromSeconds(5));

        await using (var context = _fixture.CreateContext(_fixture.ConnectionString))
        {
            var outbox = new OutboxStore(context);
            var leases = new AttemptLeaseStore(context);
            var outcomes = new AttemptOutcomeStore(context);

            var c2 = await outbox.ClaimAsync(TenantId, LeaseOwner, LeaseDuration, DateTimeOffset.UtcNow.AddSeconds(2));
            Assert.True(c2.IsClaimed);
            Assert.Equal(unknownMsgId, c2.Claim!.MessageId);
            unknownDispatchId = c2.Claim.DispatchId;
            var l2 = await leases.ClaimAsync(unknownDispatchId, LeaseOwner, LeaseDuration, clock.GetUtcNow());
            var r2 = await canaryTransport.SubmitAsync(
                CreateTransportSubmission(unknownMsgId, unknownRecId, unknownDispatchId, CanaryRouteId, unknownAddr, clock.GetUtcNow()),
                CancellationToken.None);
            Assert.Equal(SubmissionOutcome.Unknown, r2.Outcome);
            await outcomes.RecordOutcomeAsync(new Persist.AttemptOutcomeWriteRequest(
                unknownDispatchId, l2.Lease!.Fence, LeaseOwner, clock.GetUtcNow(), Persist.PersistedAttemptOutcome.Unknown, r2));
            await outbox.CompleteAsync(new OutboxCompletionRequest { DispatchId = unknownDispatchId, LeaseId = c2.Claim.LeaseId, Outcome = OutboxOutcome.Unknown }, clock.GetUtcNow());
        }

        using (var client = CreateSdkClient())
        {
            var n = await SubmitMessageAsync(client, unsentAddr, "rollback-unsent-1");
            unsentMsgId = n.MessageId;
            unsentRecId = n.RecipientId;
        }

        var afterIntake = DateTimeOffset.UtcNow.AddSeconds(5);
        if (afterIntake > clock.GetUtcNow())
        {
            clock.Advance(afterIntake - clock.GetUtcNow());
        }

        // Pause canaryRoute (rollback) while safeRoute (verified) and unverifiedRoute (pending) exist.
        pauses.PauseRoute(canaryRoute, "ops-oncall", "canary_rollback");

        // 1. Accepted and Unknown attempts remain pinned to canaryRoute and are denied re-admission.
        var acceptedSelection = AppRouting.RouteSelectionService.Select(new AttemptRouteSelectionRequest(
            routes,
            TestScope,
            CreateIdentity(),
            CreateCapabilities(CanaryInstanceId),
            health,
            pauses,
            AttemptRouteLifecycle.AcceptedByTransport,
            PriorRoute: canaryRoute));
        Assert.True(acceptedSelection.IsTerminal);
        Assert.Equal(CanaryRouteId, acceptedSelection.Route!.Id.Value);

        var unknownSelection = AppRouting.RouteSelectionService.Select(new AttemptRouteSelectionRequest(
            routes,
            TestScope,
            CreateIdentity(),
            CreateCapabilities(CanaryInstanceId),
            health,
            pauses,
            AttemptRouteLifecycle.Unknown,
            PriorRoute: canaryRoute));
        Assert.True(unknownSelection.IsTerminal);
        Assert.Equal(CanaryRouteId, unknownSelection.Route!.Id.Value);

        await using (var admissionCtx = _fixture.CreateContext(_fixture.ConnectionString))
        {
            var admissionStore = new PostgresAdmissionStore(admissionCtx);
            var acceptedAdmission = await DispatchAdmission.EvaluateAsync(
                new AdmissionRequest(acceptedDispatchId, LeaseOwner, 1, safeRoute, TestScope, acceptedAddr),
                admissionStore, pauses, health, clock);
            Assert.True(acceptedAdmission.IsDenied);

            var unknownAdmission = await DispatchAdmission.EvaluateAsync(
                new AdmissionRequest(unknownDispatchId, LeaseOwner, 1, safeRoute, TestScope, unknownAddr),
                admissionStore, pauses, health, clock);
            Assert.True(unknownAdmission.IsDenied);
        }

        // 2. Unverified route and ambiguous multi-version registry are both refused;
        // only the explicitly replaced verified safeRoute is selected for NewUnsent.
        var unverifiedSelection = AppRouting.RouteSelectionService.Select(new AttemptRouteSelectionRequest(
            new[] { unverifiedRoute },
            TestScope,
            CreateIdentity(),
            CreateCapabilities(UnverifiedInstanceId),
            health,
            pauses,
            AttemptRouteLifecycle.NewUnsent));
        Assert.False(unverifiedSelection.IsAllowed);
        Assert.Contains(AppRouting.RouteSelectionDenial.Unverified, unverifiedSelection.Denials);

        var ambiguousSelection = AppRouting.RouteSelectionService.Select(new AttemptRouteSelectionRequest(
            new[] { canaryRoute, safeRoute },
            TestScope,
            CreateIdentity(),
            CreateCapabilities(SafeInstanceId),
            health,
            pauses,
            AttemptRouteLifecycle.NewUnsent));
        Assert.False(ambiguousSelection.IsAllowed);
        Assert.Contains(AppRouting.RouteSelectionDenial.Ambiguous, ambiguousSelection.Denials);

        var unsentSelection = AppRouting.RouteSelectionService.Select(new AttemptRouteSelectionRequest(
            new[] { safeRoute },
            TestScope,
            CreateIdentity(),
            CreateCapabilities(SafeInstanceId),
            health,
            pauses,
            AttemptRouteLifecycle.NewUnsent));
        Assert.True(unsentSelection.IsAllowed);
        Assert.Equal(SafeRouteId, unsentSelection.Route!.Id.Value);

        await using (var unsentCtx = _fixture.CreateContext(_fixture.ConnectionString))
        {
            var outbox = new OutboxStore(unsentCtx);
            var leases = new AttemptLeaseStore(unsentCtx);
            var outcomes = new AttemptOutcomeStore(unsentCtx);

            var c3 = await outbox.ClaimAsync(TenantId, LeaseOwner, LeaseDuration, clock.GetUtcNow());
            Assert.True(c3.IsClaimed);
            Assert.Equal(unsentMsgId, c3.Claim!.MessageId);
            Guid unsentDispatchId = c3.Claim.DispatchId;

            var l3 = await leases.ClaimAsync(unsentDispatchId, LeaseOwner, LeaseDuration, clock.GetUtcNow());
            Assert.Equal(AttemptLeaseStatus.Claimed, l3.Status);

            var unsentAdmission = await DispatchAdmission.EvaluateAsync(
                new AdmissionRequest(unsentDispatchId, LeaseOwner, l3.Lease!.Fence, safeRoute, TestScope, unsentAddr),
                new PostgresAdmissionStore(unsentCtx), pauses, health, clock);
            Assert.True(unsentAdmission.IsAllowed);

            var r3 = await safeTransport.SubmitAsync(
                CreateTransportSubmission(unsentMsgId, unsentRecId, unsentDispatchId, SafeRouteId, unsentAddr, clock.GetUtcNow()),
                CancellationToken.None);
            Assert.Equal(SubmissionOutcome.AcceptedByTransport, r3.Outcome);

            await outcomes.RecordOutcomeAsync(new Persist.AttemptOutcomeWriteRequest(
                unsentDispatchId, l3.Lease.Fence, LeaseOwner, clock.GetUtcNow(), Persist.PersistedAttemptOutcome.AcceptedByTransport, r3));
            await outbox.CompleteAsync(new OutboxCompletionRequest { DispatchId = unsentDispatchId, LeaseId = c3.Claim.LeaseId, Outcome = OutboxOutcome.Sent }, clock.GetUtcNow());
        }

        Assert.Equal(2, canaryTransport.ReceivedRequests.Count);
        Assert.Single(safeTransport.ReceivedRequests);

        using var verifyClient = CreateSdkClient();
        Assert.Equal("accepted_by_transport", Assert.Single((await verifyClient.GetStatusAsync(unsentMsgId)).Recipients).Status);
        Assert.Equal("unknown", Assert.Single((await verifyClient.GetStatusAsync(unknownMsgId)).Recipients).Status);
    }

    private async Task RestartHostAsync()
    {
        _http.Dispose();
        await _factory.DisposeAsync();
        _factory = CreateFactory();
        _http = _factory.CreateClient();
    }

    private async Task<(Guid MessageId, Guid RecipientId, Guid DispatchId)> SubmitAndAcceptViaTransportAsync(
        string recipientAddress,
        string idempotencyKey)
    {
        var transport = new FakeEmailTransport(CanaryInstanceId, clock: () => BaseTime);
        Guid messageId;
        Guid recipientId;

        using (var client = CreateSdkClient())
        {
            var submitted = await SubmitMessageAsync(client, recipientAddress, idempotencyKey);
            messageId = submitted.MessageId;
            recipientId = submitted.RecipientId;
        }

        await using var context = _fixture.CreateContext(_fixture.ConnectionString);
        var outbox = new OutboxStore(context);
        var leases = new AttemptLeaseStore(context);
        var outcomes = new AttemptOutcomeStore(context);

        var claimNow = DateTimeOffset.UtcNow.AddSeconds(1);
        var claim = await outbox.ClaimAsync(TenantId, LeaseOwner, LeaseDuration, claimNow);
        Assert.True(claim.IsClaimed);
        Guid dispatchId = claim.Claim!.DispatchId;

        var lease = await leases.ClaimAsync(dispatchId, LeaseOwner, LeaseDuration, BaseTime);
        Assert.Equal(AttemptLeaseStatus.Claimed, lease.Status);

        var result = await transport.SubmitAsync(
            CreateTransportSubmission(messageId, recipientId, dispatchId, CanaryRouteId, recipientAddress, BaseTime),
            CancellationToken.None);
        Assert.Equal(SubmissionOutcome.AcceptedByTransport, result.Outcome);

        await outcomes.RecordOutcomeAsync(new Persist.AttemptOutcomeWriteRequest(
            dispatchId, lease.Lease!.Fence, LeaseOwner, BaseTime, Persist.PersistedAttemptOutcome.AcceptedByTransport, result));
        await outbox.CompleteAsync(
            new OutboxCompletionRequest { DispatchId = dispatchId, LeaseId = claim.Claim.LeaseId, Outcome = OutboxOutcome.Sent },
            BaseTime);

        await InsertDeliveryEventAsync(new DeliveryEvent
        {
            EventId = $"evt-accepted-{dispatchId:N}",
            TenantId = TenantId,
            MessageId = messageId.ToString("D"),
            RecipientId = recipientId.ToString("D"),
            AttemptId = dispatchId.ToString("D"),
            RouteVersionId = CanaryRouteId,
            Type = DeliveryEventType.AcceptedByTransport,
            OccurredAt = BaseTime.AddMinutes(2),
            ObservedAt = BaseTime.AddMinutes(2),
            ProvenanceClass = DeliveryProvenanceClass.ServerObserved,
            SourceNamespace = "mailer.worker",
            SourceEventId = $"src-accepted-{dispatchId:N}",
            Quarantined = false
        });

        return (messageId, recipientId, dispatchId);
    }

    private static async Task<(Guid MessageId, Guid RecipientId)> SubmitMessageAsync(
        MailerClient client,
        string recipientAddress,
        string idempotencyKey)
    {
        MessageAcceptedDto accepted = await client.SubmitAsync(
            new MessageIntakeDto
            {
                SenderIdentityId = SenderIdentityId,
                Recipients = [new MessageRecipientDto { Address = recipientAddress }],
                TemplateId = TemplateId,
                TemplateVersion = 1,
                Variables = new Dictionary<string, string>(StringComparer.Ordinal) { ["name"] = "Fixture" }
            },
            idempotencyKey);

        return (Guid.Parse(accepted.MessageId), Guid.Parse(Assert.Single(accepted.RecipientIds)));
    }

    private static TransportSubmission CreateTransportSubmission(
        Guid messageId,
        Guid recipientId,
        Guid attemptId,
        string routeVersionId,
        string recipientAddress,
        DateTimeOffset now) => new()
        {
            TenantId = TenantId,
            MessageId = messageId.ToString("D"),
            AttemptId = attemptId.ToString("D"),
            RouteVersionId = routeVersionId,
            SenderIdentityId = SenderIdentityId,
            Recipient = new TransportRecipient
            {
                RecipientId = recipientId.ToString("D"),
                Address = recipientAddress
            },
            ContentRef = $"content-{attemptId:N}",
            ContentHash = "hash-restart-replay-e2e",
            RenderedMime = Encoding.UTF8.GetBytes("Subject: Restart E2E\r\n\r\nSynthetic fixture"),
            ExpiresAt = now.AddHours(1),
            Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [TransportSubmission.TransportMetadataKeys.CorrelationId] = $"corr-{attemptId:N}"
            }
        };

    private static RouteVersion CreateRoute(string routeId, string instanceId, RouteVerificationState verificationState) =>
        RouteVersion.Create(
            RouteVersionId.Create(routeId),
            TestScope,
            CreateIdentity(),
            "fake-transport",
            instanceId,
            $"vault/restart/{routeId}",
            $"options/restart/{routeId}",
            RouteLimits.Create(50, 1024 * 1024),
            verificationState,
            isEnabled: true);

    private static SenderIdentity CreateIdentity() =>
        SenderIdentity.Create(TestScope, SenderVerificationStatus.Verified, "dkim-dns");

    private static TransportCapabilities CreateCapabilities(string instanceId) =>
        new()
        {
            TransportInstanceId = instanceId,
            Capabilities =
            [
                new TransportCapability
                {
                    Name = TransportCapabilities.KnownCapabilityNames.Submit,
                    State = TransportCapabilityState.Supported
                }
            ]
        };

    private static TrustedSesSourcePolicy CreateSourcePolicy() =>
        new(AccountId, Region, TopicArn, QueueArn, SourceNamespace);

    private static SyntheticSnsSqsEnvelope CreateEnvelope(string sourceEventId) =>
        new(AccountId, Region, TopicArn, QueueArn, sourceEventId, SignatureFixture, IsAuthenticatedFixture: true);

    private static SesRawFeedbackEvent CreateRawFeedback(
        string eventType,
        string sourceEventId,
        Guid messageId,
        Guid recipientId,
        DateTimeOffset occurredAt,
        Guid? attemptId = null)
    {
        var tags = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [SesEventNormalizer.TenantTagKey] = TenantId,
            [SesEventNormalizer.MessageTagKey] = messageId.ToString("D"),
            [SesEventNormalizer.RecipientTagKey] = recipientId.ToString("D"),
            [SesEventNormalizer.RouteVersionTagKey] = CanaryRouteId
        };
        if (attemptId.HasValue)
        {
            tags[SesEventNormalizer.AttemptTagKey] = attemptId.Value.ToString("D");
        }

        return new SesRawFeedbackEvent(
            EventType: eventType,
            SourceNamespace: SourceNamespace,
            SourceEventId: sourceEventId,
            ProviderMessageId: null,
            Tags: tags,
            OccurredAt: occurredAt,
            ObservedAt: occurredAt.AddSeconds(1),
            SourceTrusted: true);
    }

    private MailerClient CreateSdkClient() =>
        new(_factory.Server.CreateHandler(), _factory.Server.BaseAddress.ToString(), ApiKey);

    private WebApplicationFactory<Program> CreateFactory() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IApiCredentialLookup>();
                services.AddSingleton<IApiCredentialLookup>(new FixedCredentialLookup(
                    ApiCredential.Create(CredentialId, TestScope, ApiKey)));

                services.AddDbContext<MailerDbContext>(options => options.UseNpgsql(_fixture.ConnectionString));
                services.AddScoped<IIntakeStore>(sp => new IntakeStoreAdapter(new IntakeStore(sp.GetRequiredService<MailerDbContext>())));
                services.AddScoped<IIntakeQuota>(sp => new QuotaAdapter(new QuotaReservationStore(sp.GetRequiredService<MailerDbContext>()), 1000));
                services.AddScoped<ITemplateVersionReader>(_ => new StaticTemplateReader());
                services.AddSingleton<ISenderIdentityLookup>(new FixedSenderLookup((SenderIdentityId, CreateIdentity())));
                services.AddScoped<IMessageStatusReader>(sp => new StatusReaderAdapter(new MessageStatusReader(sp.GetRequiredService<MailerDbContext>())));
                services.AddScoped<EventQueryEndpoints.IEventQueryReader>(sp => new EventQueryReaderAdapter(new EventQueryReader(sp.GetRequiredService<MailerDbContext>())));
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

    private async Task SeedTenantAsync()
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
        cmd.Parameters.AddWithValue("tenant", TenantId);
        cmd.Parameters.AddWithValue("app", AppId);
        cmd.Parameters.AddWithValue("stream", StreamId);
        cmd.Parameters.AddWithValue("senderId", Guid.Parse(SenderIdentityId));
        await cmd.ExecuteNonQueryAsync();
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

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class PostgresAdmissionStore(MailerDbContext context) : IDispatchAdmissionStore
    {
        private readonly DispatchAdmissionStore _inner = new(context);

        public async Task<AdmissionSnapshot> ReadSnapshotAsync(
            AdmissionRequest request,
            DateTimeOffset now,
            CancellationToken cancellationToken = default)
        {
            var snapshot = await _inner.ReadSnapshotAsync(
                request.AttemptId,
                request.LeaseOwner,
                request.Fence,
                request.Scope,
                request.Recipient,
                now,
                cancellationToken);

            return new AdmissionSnapshot(
                snapshot.LeaseExists,
                snapshot.LeaseOwner,
                snapshot.Fence,
                snapshot.LeaseExpiresAt,
                snapshot.IsTerminal,
                snapshot.SuppressionMatches);
        }
    }

    private enum CallbackOutcome { Applied, Duplicate, Suppressed }
    private sealed record CallbackResult(CallbackOutcome Outcome, DeliveryEvent? Event);

    private sealed class CallbackWorkerHost : IAsyncDisposable
    {
        private readonly string _connectionString;
        private readonly TrustedSesSource _source;
        private readonly EventLedger _ledger;

        private CallbackWorkerHost(string connectionString, TrustedSesSource source, EventLedger ledger)
        {
            _connectionString = connectionString;
            _source = source;
            _ledger = ledger;
        }

        public static async Task<CallbackWorkerHost> CreateAsync(string connectionString, TrustedSesSourcePolicy policy)
        {
            var source = new TrustedSesSource(policy, new InMemorySyntheticReplayGuard());
            await using var context = CreateContext(connectionString);
            List<DeliveryEventRow> existing = await context.Events
                .AsNoTracking()
                .OrderBy(r => r.CreatedAt)
                .ThenBy(r => r.Id)
                .ToListAsync();
            return new CallbackWorkerHost(connectionString, source, new EventLedger(existing.Select(r => r.ToDeliveryEvent())));
        }

        public async Task<CallbackResult> ProcessSyntheticCallbackAsync(
            SyntheticSnsSqsEnvelope envelope,
            SesRawFeedbackEvent rawEvent,
            DateTimeOffset recordedAt)
        {
            SourceAuthResult auth = _source.Authenticate(envelope);
            SesRawFeedbackEvent effective = rawEvent with
            {
                SourceTrusted = auth.IsTrusted,
                UntrustedReason = auth.QuarantineReason,
                SourceNamespace = auth.SourceNamespace ?? rawEvent.SourceNamespace
            };

            DeliveryEvent? normalized = SesEventNormalizer.Normalize(effective);
            if (normalized is null)
            {
                return new CallbackResult(CallbackOutcome.Suppressed, null);
            }

            return await PersistNormalizedEventAsync(normalized, recordedAt);
        }

        public async Task<CallbackResult> PersistNormalizedEventAsync(DeliveryEvent deliveryEvent, DateTimeOffset recordedAt)
        {
            DeliveryEventRow row = DeliveryEventRow.CreateRow(deliveryEvent, recordedAt);
            await using var context = CreateContext(_connectionString);
            context.Events.Add(row);

            try
            {
                await context.SaveChangesAsync();
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg &&
                                               pg.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                return new CallbackResult(CallbackOutcome.Duplicate, deliveryEvent);
            }

            EventAppendResult appended = _ledger.Append(deliveryEvent);
            return appended.Duplicate
                ? new CallbackResult(CallbackOutcome.Duplicate, deliveryEvent)
                : new CallbackResult(CallbackOutcome.Applied, deliveryEvent);
        }

        public MessageProjection ProjectMessage(Guid messageId)
        {
            string target = messageId.ToString("D");
            return StatusProjector.Project(_ledger.Snapshot()
                .Where(e => string.Equals(e.MessageId, target, StringComparison.Ordinal))
                .ToList());
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static CallbackEventDbContext CreateContext(string connectionString) =>
            new(new DbContextOptionsBuilder<CallbackEventDbContext>().UseNpgsql(connectionString).Options);
    }

    private sealed class CallbackEventDbContext(DbContextOptions<CallbackEventDbContext> options) : DbContext(options)
    {
        public DbSet<DeliveryEventRow> Events => Set<DeliveryEventRow>();

        protected override void OnModelCreating(ModelBuilder builder)
        {
            TenancyMapping.Apply(builder);
            MessageMapping.Apply(builder);
            EventMapping.Apply(builder);
        }
    }

    private sealed class RelayOutboxStore(OutboxStore inner) : Mailer.Worker.IOutboxDispatchStore
    {
        public async Task<Mailer.Worker.OutboxClaimResult> ClaimAsync(
            string tenantId, string leaseOwner, TimeSpan leaseDuration, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            Persist.OutboxClaimResult result = await inner.ClaimAsync(tenantId, leaseOwner, leaseDuration, now, cancellationToken);
            if (!result.IsClaimed || result.Claim is null)
            {
                return new Mailer.Worker.OutboxClaimResult(Mailer.Worker.OutboxClaimStatus.NotAvailable, null, result.Reason);
            }

            Persist.OutboxClaim s = result.Claim;
            var dispatch = new Mailer.Worker.OutboxDispatch(s.DispatchId, s.MessageId, s.RecipientId, s.Sequence, s.LeaseExpiresAt);
            return new Mailer.Worker.OutboxClaimResult(
                Mailer.Worker.OutboxClaimStatus.Claimed,
                new Mailer.Worker.OutboxClaim(dispatch, leaseOwner, s.LeaseId, s.LeaseExpiresAt),
                null);
        }

        public async Task<Mailer.Worker.OutboxCompletionResult> CompleteSentAsync(
            Guid dispatchId, Guid leaseId, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            Persist.OutboxCompletionResult result = await inner.CompleteAsync(
                new OutboxCompletionRequest { DispatchId = dispatchId, LeaseId = leaseId, Outcome = OutboxOutcome.Sent },
                now,
                cancellationToken);
            var status = result.Status switch
            {
                Persist.OutboxCompletionStatus.Recorded or Persist.OutboxCompletionStatus.AlreadyRecorded
                    => Mailer.Worker.OutboxCompletionStatus.Recorded,
                Persist.OutboxCompletionStatus.LeaseLost => Mailer.Worker.OutboxCompletionStatus.LeaseLost,
                _ => Mailer.Worker.OutboxCompletionStatus.Rejected
            };
            return new Mailer.Worker.OutboxCompletionResult(status, dispatchId, result.Reason);
        }
    }

    private sealed class FixedCredentialLookup(params ApiCredential[] credentials) : IApiCredentialLookup
    {
        private readonly Dictionary<string, ApiCredential> _credentials =
            credentials.ToDictionary(c => c.KeyHash, StringComparer.Ordinal);

        public ApiCredential? FindByPresentedKey(string? presentedKey) =>
            string.IsNullOrEmpty(presentedKey) ? null : _credentials.GetValueOrDefault(ApiCredential.ComputeKeyHash(presentedKey));
    }

    private sealed class FixedSenderLookup(params (string Key, SenderIdentity Identity)[] identities) : ISenderIdentityLookup
    {
        private readonly Dictionary<string, SenderIdentity> _identities =
            identities.ToDictionary(x => x.Key, x => x.Identity, StringComparer.Ordinal);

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

    private sealed class StaticTemplateReader : ITemplateVersionReader
    {
        private readonly TemplateVersion _version;
        private readonly TemplateVariableSchema _schema = TemplateVariableSchema.Create(
            [TemplateVariableDefinition.Create("name", TemplateVariableType.String, true, 4096)]);

        public StaticTemplateReader()
        {
            DateTimeOffset now = BaseTime.AddMinutes(-10);
            TemplateDefinition def = TemplateDefinition.Create(TemplateId, TestScope, now);
            TemplateVersion draft = TemplateVersion.CreateDraft(def, 1, "Hello {{name}}", now.AddMinutes(-5));
            _version = TemplateVersion.Publish(draft, "admin", TestScope, now.AddMinutes(-4));
        }

        public Task<TemplateVersion?> GetPublishedVersionAsync(string templateId, int templateVersion, CancellationToken cancellationToken = default) =>
            Task.FromResult<TemplateVersion?>(string.Equals(templateId, TemplateId, StringComparison.Ordinal) ? _version : null);

        public Task<TemplateVariableSchema?> GetSchemaAsync(string templateId, int templateVersion, CancellationToken cancellationToken = default) =>
            Task.FromResult<TemplateVariableSchema?>(_schema);
    }

    private sealed class IntakeStoreAdapter(IntakeStore inner) : IIntakeStore
    {
        public async Task<IntakeResult> SubmitAsync(IntakeCommand command, CancellationToken cancellationToken = default)
        {
            IntakeStoreResult result = await inner.SubmitAsync(
                command.Message, command.IdempotencyKey, command.KeyExpiresAt, command.Now, cancellationToken);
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
            Persist.MessageStatusResult? result = await reader.ReadAsync(query.MessageId, query.Tenant, query.App, cancellationToken);
            return result is null
                ? null
                : new MessageStatus(
                    result.MessageId,
                    result.Recipients.Select(r => new RecipientStatus
                    {
                        MessageId = r.MessageId,
                        RecipientId = r.RecipientId,
                        Status = r.Status,
                        LastAttemptId = r.LastAttemptId,
                        UpdatedAt = r.UpdatedAt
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
                cancellationToken);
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
}
