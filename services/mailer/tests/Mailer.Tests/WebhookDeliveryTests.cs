using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Webhooks;
using Mailer.Contracts;
using Mailer.Infrastructure.Webhooks;
using Mailer.Persistence.PostgreSql;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for MLR-0165: idempotent webhook delivery IDs, capped retry/DLQ,
/// audited replay, and SSRF enforcement with mocked transport/DNS and PostgreSQL fixture.
/// </summary>
public sealed class WebhookDeliveryTests : IClassFixture<IntakeMigrationFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
    private static readonly IPAddress RoutablePublicIp = IPAddress.Parse("93.184.216.34");

    private readonly IntakeMigrationFixture _fixture;

    public WebhookDeliveryTests(IntakeMigrationFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await _fixture.ResetAsync();
        if (await _fixture.ScalarAsync<long>(
                "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name = 'mailer_webhook_deliveries'") == 0)
        {
            await _fixture.ExecuteAsync(_fixture.ReadMigration("014_webhooks.sql"));
        }

        await _fixture.ExecuteAsync("TRUNCATE mailer_webhook_replay_audit, mailer_webhook_deliveries;");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public void DeliveryId_Is_Deterministic_For_Same_Key_And_Distinct_Across_Endpoints()
    {
        Guid first = WebhookDeliveryId.Create("ten_alpha", "ep_1", "evt_001");
        Guid second = WebhookDeliveryId.Create("ten_alpha", "ep_1", "evt_001");
        Guid otherEndpoint = WebhookDeliveryId.Create("ten_alpha", "ep_2", "evt_001");
        Guid otherEvent = WebhookDeliveryId.Create("ten_alpha", "ep_1", "evt_002");

        Assert.Equal(first, second);
        Assert.NotEqual(Guid.Empty, first);
        Assert.NotEqual(first, otherEndpoint);
        Assert.NotEqual(first, otherEvent);
    }

    [Fact]
    public async Task Enqueue_Is_Idempotent_And_Rejects_Conflicting_Destination()
    {
        var store = NewStore();
        Guid deliveryId = WebhookDeliveryId.Create("ten_alpha", "ep_1", "evt_idem_01");

        var first = await store.EnqueueAsync(new WebhookDeliveryEnqueueRequest(
            deliveryId,
            "ten_alpha",
            "ep_1",
            "evt_idem_01",
            "hooks.example.test",
            MaxAttempts: 3,
            BaseTime));

        Assert.Equal(WebhookDeliveryWriteStatus.Recorded, first.Status);
        Assert.Equal(deliveryId, first.DeliveryId);
        Assert.Equal("Pending", first.Delivery!.Status);

        var duplicate = await store.EnqueueAsync(new WebhookDeliveryEnqueueRequest(
            deliveryId,
            "ten_alpha",
            "ep_1",
            "evt_idem_01",
            "hooks.example.test",
            MaxAttempts: 3,
            BaseTime.AddMinutes(1)));

        Assert.Equal(WebhookDeliveryWriteStatus.AlreadyRecorded, duplicate.Status);
        Assert.Equal(deliveryId, duplicate.DeliveryId);

        var conflicting = await store.EnqueueAsync(new WebhookDeliveryEnqueueRequest(
            deliveryId,
            "ten_alpha",
            "ep_1",
            "evt_idem_01",
            "other.example.test",
            MaxAttempts: 3,
            BaseTime.AddMinutes(2)));

        Assert.Equal(WebhookDeliveryWriteStatus.Rejected, conflicting.Status);
        Assert.Equal("hooks.example.test", (await store.GetAsync(deliveryId))!.DestinationHost);
    }

    [Fact]
    public void RetryPolicy_Caps_Attempts_And_DeadLetters_When_Budget_Exhausted()
    {
        var options = new WebhookRetryOptions(
            TimeSpan.FromSeconds(10),
            TimeSpan.FromMinutes(2),
            maxAttempts: 3,
            jitterFraction: 0.2,
            replayWindow: TimeSpan.FromHours(12));
        var random = new Random(42);
        DateTimeOffset expiresAt = BaseTime.AddHours(1);

        WebhookDeliveryDecision attempt1 = WebhookDeliveryPolicy.EvaluateAttempt(
            new WebhookDeliveryAttemptInput(WebhookDeliveryAttemptOutcome.TransientFailure, 1, BaseTime, expiresAt, "503"),
            random,
            options);
        Assert.Equal(WebhookDeliveryDisposition.RetryScheduled, attempt1.Disposition);
        Assert.Equal(2, attempt1.AttemptNumber);
        Assert.NotNull(attempt1.NextAttemptAt);

        WebhookDeliveryDecision attempt2 = WebhookDeliveryPolicy.EvaluateAttempt(
            new WebhookDeliveryAttemptInput(WebhookDeliveryAttemptOutcome.TransientFailure, 2, attempt1.NextAttemptAt!.Value, expiresAt, "503"),
            random,
            options);
        Assert.Equal(WebhookDeliveryDisposition.RetryScheduled, attempt2.Disposition);
        Assert.Equal(3, attempt2.AttemptNumber);

        WebhookDeliveryDecision attempt3 = WebhookDeliveryPolicy.EvaluateAttempt(
            new WebhookDeliveryAttemptInput(WebhookDeliveryAttemptOutcome.TransientFailure, 3, attempt2.NextAttemptAt!.Value, expiresAt, "503"),
            random,
            options);
        Assert.Equal(WebhookDeliveryDisposition.DeadLettered, attempt3.Disposition);
        Assert.Equal(WebhookDeadLetterReason.RetryBudgetExhausted, attempt3.DeadLetterReason);
        Assert.Equal(attempt2.NextAttemptAt!.Value + options.ReplayWindow, attempt3.ReplayExpiresAt);
    }

    [Fact]
    public void Policy_Blocks_Ssrf_Destinations_At_Application_Boundary()
    {
        var allowedHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "hooks.example.test" };

        Assert.True(WebhookDeliveryPolicy.TryValidateDestinationUri(
            new Uri("https://hooks.example.test/v1/events"),
            allowedHosts,
            null,
            out string? okError));
        Assert.Null(okError);

        Assert.False(WebhookDeliveryPolicy.TryValidateDestinationUri(
            new Uri("http://hooks.example.test/v1/events"),
            allowedHosts,
            null,
            out _));
        Assert.False(WebhookDeliveryPolicy.TryValidateDestinationUri(
            new Uri("https://127.0.0.1/v1/events"),
            allowedHosts,
            null,
            out _));
        Assert.False(WebhookDeliveryPolicy.TryValidateDestinationUri(
            new Uri("https://169.254.169.254/latest/meta-data"),
            allowedHosts,
            null,
            out _));
        Assert.False(WebhookDeliveryPolicy.TryValidateDestinationUri(
            new Uri("https://user:pass@hooks.example.test/v1/events"),
            allowedHosts,
            null,
            out _));
    }

    [Fact]
    public async Task Dispatcher_Ssrf_Block_DeadLetters_Immediately_And_Rejects_Replay_With_Audit()
    {
        var store = NewStore();
        Guid deliveryId = WebhookDeliveryId.Create("ten_alpha", "ep_ssrf", "evt_ssrf_01");
        await store.EnqueueAsync(new WebhookDeliveryEnqueueRequest(
            deliveryId,
            "ten_alpha",
            "ep_ssrf",
            "evt_ssrf_01",
            "hooks.example.test",
            MaxAttempts: 3,
            BaseTime));

        var dispatcher = new WebhookDispatcher(
            new WebhookDispatchOptions(["hooks.example.test"]),
            CreateSigner(),
            new StubDnsResolver((_, _) => Task.FromResult<IReadOnlyList<IPAddress>>([IPAddress.Parse("169.254.169.254")])),
            new RecordingTransport((_, _) => Task.FromResult(new WebhookTransportResponse { StatusCode = 200 })),
            new FixedTimeProvider(BaseTime));

        WebhookDispatchResult dispatchResult = await dispatcher.DispatchAsync(
            new Uri("https://hooks.example.test/v1/events"),
            SampleWebhookEvent("evt_ssrf_01"));

        Assert.Equal(WebhookDispatchStatus.Blocked, dispatchResult.Status);
        Assert.Equal(WebhookDispatchBlockReason.PrivateAddressBlocked, dispatchResult.BlockReason);

        WebhookDeliveryDecision policyDecision = WebhookDeliveryPolicy.EvaluateAttempt(
            new WebhookDeliveryAttemptInput(
                WebhookDeliveryAttemptOutcome.SsrfBlocked,
                1,
                BaseTime,
                BaseTime.AddHours(1),
                dispatchResult.Diagnostic),
            new Random(1));

        Assert.Equal(WebhookDeliveryDisposition.DeadLettered, policyDecision.Disposition);
        Assert.Equal(WebhookDeadLetterReason.SsrfBlocked, policyDecision.DeadLetterReason);

        WebhookAttemptUpdateResult update = await store.RecordAttemptAsync(new WebhookDeliveryAttemptUpdate(
            deliveryId,
            1,
            WebhookDeliveryAttemptOutcome.SsrfBlocked.ToString(),
            null,
            dispatchResult.Diagnostic,
            "DeadLettered",
            null,
            WebhookDeadLetterReason.SsrfBlocked.ToString(),
            BaseTime,
            null,
            null,
            BaseTime));

        Assert.Equal(WebhookAttemptUpdateStatus.Updated, update.Status);
        Assert.Equal("DeadLettered", update.Delivery!.Status);

        WebhookReplayAuditResult replay = await store.AuthorizeReplayAsync(new WebhookReplayAuditRequest(
            Guid.NewGuid(),
            deliveryId,
            ReplayAuthorized: true,
            Actor: "ops:sec-review",
            Reason: "attempting replay of blocked target",
            RequestedAt: BaseTime.AddMinutes(5)));

        Assert.Equal(WebhookReplayAuditDecision.Rejected, replay.Decision);
        Assert.Equal("DeadLettered", replay.Delivery!.Status);

        IReadOnlyList<WebhookReplayAuditEntry> audit = await store.GetReplayAuditAsync(deliveryId);
        Assert.Single(audit);
        Assert.Equal("Rejected", audit[0].Decision);
        Assert.Equal("ops:sec-review", audit[0].Actor);
    }

    [Fact]
    public async Task DeadLettered_Transient_Delivery_Can_Be_Audited_Replayed_And_Delivered()
    {
        var store = NewStore();
        Guid deliveryId = WebhookDeliveryId.Create("ten_alpha", "ep_1", "evt_replay_01");
        await store.EnqueueAsync(new WebhookDeliveryEnqueueRequest(
            deliveryId,
            "ten_alpha",
            "ep_1",
            "evt_replay_01",
            "hooks.example.test",
            MaxAttempts: 1,
            BaseTime));

        var options = new WebhookRetryOptions(
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMinutes(5),
            maxAttempts: 1,
            jitterFraction: 0.0,
            replayWindow: TimeSpan.FromHours(6));

        WebhookDeliveryDecision dlqDecision = WebhookDeliveryPolicy.EvaluateAttempt(
            new WebhookDeliveryAttemptInput(WebhookDeliveryAttemptOutcome.TransientFailure, 1, BaseTime, BaseTime.AddHours(1), "503"),
            new Random(7),
            options);

        Assert.Equal(WebhookDeliveryDisposition.DeadLettered, dlqDecision.Disposition);

        await store.RecordAttemptAsync(new WebhookDeliveryAttemptUpdate(
            deliveryId,
            1,
            WebhookDeliveryAttemptOutcome.TransientFailure.ToString(),
            503,
            "remote 503",
            "DeadLettered",
            null,
            dlqDecision.DeadLetterReason!.Value.ToString(),
            BaseTime,
            dlqDecision.ReplayExpiresAt,
            null,
            BaseTime));

        // Expired replay attempt is rejected and audited.
        Guid expiredAuditId = Guid.NewGuid();
        WebhookReplayAuditResult expiredReplay = await store.AuthorizeReplayAsync(new WebhookReplayAuditRequest(
            expiredAuditId,
            deliveryId,
            ReplayAuthorized: true,
            Actor: "ops:oncall-1",
            Reason: "late replay",
            RequestedAt: dlqDecision.ReplayExpiresAt!.Value.AddMinutes(1)));
        Assert.Equal(WebhookReplayAuditDecision.Rejected, expiredReplay.Decision);

        // Authorized replay inside window requeues to Pending and records audit entry.
        Guid authorizedAuditId = Guid.NewGuid();
        DateTimeOffset replayAt = BaseTime.AddMinutes(10);
        WebhookReplayAuditResult authorizedReplay = await store.AuthorizeReplayAsync(new WebhookReplayAuditRequest(
            authorizedAuditId,
            deliveryId,
            ReplayAuthorized: true,
            Actor: "ops:oncall-1",
            Reason: "endpoint recovered after incident-42",
            RequestedAt: replayAt));

        Assert.Equal(WebhookReplayAuditDecision.Authorized, authorizedReplay.Decision);
        Assert.Equal("Pending", authorizedReplay.Delivery!.Status);
        Assert.Equal(2, authorizedReplay.Delivery.MaxAttempts);

        // Replay dispatch succeeds using mocked public IP transport.
        var dispatcher = new WebhookDispatcher(
            new WebhookDispatchOptions(["hooks.example.test"]),
            CreateSigner(),
            new StubDnsResolver((_, _) => Task.FromResult<IReadOnlyList<IPAddress>>([RoutablePublicIp])),
            new RecordingTransport((_, _) => Task.FromResult(new WebhookTransportResponse
            {
                StatusCode = 202,
                ConnectedAddress = RoutablePublicIp
            })),
            new FixedTimeProvider(replayAt.AddSeconds(1)));

        WebhookDispatchResult delivered = await dispatcher.DispatchAsync(
            new Uri("https://hooks.example.test/v1/events"),
            SampleWebhookEvent("evt_replay_01"));
        Assert.True(delivered.IsDelivered);

        WebhookAttemptUpdateResult finalUpdate = await store.RecordAttemptAsync(new WebhookDeliveryAttemptUpdate(
            deliveryId,
            2,
            WebhookDeliveryAttemptOutcome.Delivered.ToString(),
            delivered.StatusCode,
            null,
            "Delivered",
            null,
            null,
            null,
            null,
            replayAt.AddSeconds(1),
            replayAt.AddSeconds(1)));

        Assert.Equal(WebhookAttemptUpdateStatus.Updated, finalUpdate.Status);
        Assert.Equal("Delivered", finalUpdate.Delivery!.Status);

        IReadOnlyList<WebhookReplayAuditEntry> audit = await store.GetReplayAuditAsync(deliveryId);
        Assert.Equal(2, audit.Count);
        Assert.Contains(audit, entry => entry.AuditId == expiredAuditId && entry.Decision == "Rejected");
        Assert.Contains(audit, entry =>
            entry.AuditId == authorizedAuditId
            && entry.Decision == "Authorized"
            && entry.Reason == "endpoint recovered after incident-42");
    }

    private WebhookDeliveryStore NewStore() => new(_fixture.CreateContext());

    private static WebhookSigner CreateSigner()
    {
        var key = new byte[WebhookSigningOptions.RequiredKeySizeBytes];
        for (int i = 0; i < key.Length; i++)
        {
            key[i] = (byte)(0x31 + i);
        }

        return new WebhookSigner(new WebhookSigningOptions(key), new FixedTimeProvider(BaseTime));
    }

    private static WebhookEvent SampleWebhookEvent(string eventId) =>
        WebhookEvent.FromDeliveryEvent(new DeliveryEvent
        {
            EventId = eventId,
            TenantId = "ten_alpha",
            MessageId = "msg_001",
            RecipientId = "rcp_001",
            AttemptId = "atm_001",
            RouteVersionId = "rte_v1",
            Type = DeliveryEventType.AcceptedByTransport,
            OccurredAt = BaseTime.AddSeconds(-5),
            ObservedAt = BaseTime,
            ProvenanceClass = DeliveryProvenanceClass.ServerObserved,
            SourceNamespace = "mailer.local.fixture",
            SourceEventId = "src_001",
            Quarantined = false
        }, correlationId: "corr-webhook-01");

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class StubDnsResolver(Func<string, CancellationToken, Task<IReadOnlyList<IPAddress>>> handler)
        : IWebhookDnsResolver
    {
        public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken cancellationToken) =>
            handler(host, cancellationToken);
    }

    private sealed class RecordingTransport(Func<WebhookTransportRequest, CancellationToken, Task<WebhookTransportResponse>> handler)
        : IWebhookTransport
    {
        public Task<WebhookTransportResponse> SendAsync(WebhookTransportRequest request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
