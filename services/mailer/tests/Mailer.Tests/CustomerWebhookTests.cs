using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Webhooks;
using Mailer.Contracts;
using Mailer.Domain.Tenancy;
using Mailer.Infrastructure.Webhooks;
using Mailer.Persistence.PostgreSql;
using Xunit;

namespace Mailer.Tests;

public sealed class CustomerWebhookTests(IntakeMigrationFixture fixture) : IClassFixture<IntakeMigrationFixture>
{
    private static readonly DateTimeOffset Start = new(2026, 12, 30, 1, 0, 0, TimeSpan.Zero);
    private static readonly Scope Owner = NewScope("acme");
    private static readonly Scope OtherTenant = NewScope("globex");
    private static readonly Uri Destination = new("https://customer-hooks.example.invalid/events");

    [Fact]
    public async Task SignedDeliveryKeepsItsIdentityThroughRetryAndOneScopedReplay()
    {
        await fixture.ResetAsync();
        await fixture.ExecuteAsync(fixture.ReadMigration("014_webhooks.sql"));
        await using var context = fixture.CreateContext();
        var store = new WebhookDeliveryStore(context);
        var clock = new FixtureClock();
        var registry = new CustomerWebhookRegistry(new[] { new CustomerWebhookDestination(Owner, Destination) }, clock);
        var keyId = Guid.NewGuid();
        var endpoint = registry.Register(Owner, Destination, keyId);
        Assert.Equal(keyId, Assert.Single(registry.GetVerificationKeyIds(Owner, endpoint.Id)));
        Assert.Throws<KeyNotFoundException>(() => registry.GetVerificationKeyIds(OtherTenant, endpoint.Id));

        var key = RandomNumberGenerator.GetBytes(WebhookSigningOptions.RequiredKeySizeBytes);
        var signer = new WebhookSigner(new WebhookSigningOptions(key), clock);
        var transport = new FixtureTransport();
        var dispatcher = new WebhookDispatcher(new WebhookDispatchOptions(new[] { Destination.Host }),
            signer, new FixtureDns(), transport, clock);
        var callback = NewCallback();
        string endpointKey = endpoint.Id.ToString("D");
        var deliveryId = WebhookDeliveryId.Create(Owner.Tenant.Value, endpointKey, callback.EventId);
        var request = new WebhookDeliveryEnqueueRequest(deliveryId, Owner.Tenant.Value,
            endpointKey, callback.EventId, Destination.Host, 2, Start);

        Assert.Equal(WebhookDeliveryWriteStatus.Recorded, (await store.EnqueueAsync(request)).Status);
        var duplicate = await store.EnqueueAsync(request with { CreatedAt = Start.AddSeconds(1) });
        Assert.Equal(WebhookDeliveryWriteStatus.AlreadyRecorded, duplicate.Status);
        Assert.Equal(deliveryId, duplicate.DeliveryId);
        Assert.NotEqual(deliveryId, WebhookDeliveryId.Create(OtherTenant.Tenant.Value, endpointKey, callback.EventId));
        Assert.Null(await store.GetByKeyAsync(OtherTenant.Tenant.Value, endpointKey, callback.EventId));

        var retryOptions = new WebhookRetryOptions(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30),
            maxAttempts: 2, jitterFraction: 0, replayWindow: TimeSpan.FromDays(2));
        for (int attempt = 1; attempt <= retryOptions.MaxAttempts; attempt++)
        {
            var result = await dispatcher.DispatchAsync(endpoint.Destination, callback);
            Assert.Equal(503, result.StatusCode);
            var update = await RecordAsync(store, deliveryId, attempt, result.StatusCode!.Value, clock.Now, retryOptions);
            Assert.Equal(deliveryId, update.DeliveryId);
            if (attempt == 1)
            {
                Assert.Equal("RetryScheduled", update.Status);
                Assert.Equal(Start.AddSeconds(10), update.NextAttemptAt);
                clock.Now = update.NextAttemptAt!.Value;
            }
            else
            {
                Assert.Equal("DeadLettered", update.Status);
                Assert.Equal(WebhookDeadLetterReason.RetryBudgetExhausted.ToString(), update.DeadLetterReasonCode);
            }
        }

        var deadLetter = Assert.IsType<PersistedWebhookDelivery>(await store.GetAsync(deliveryId));
        var authorization = new WebhookReplayRequest(true, "fixture-owner", "Endpoint recovered");
        var replay = new CustomerWebhookReplay(Owner, endpoint.Id, deliveryId, WebhookDeadLetterReason.RetryBudgetExhausted,
            deadLetter.DeadLetteredAt!.Value, deadLetter.ReplayExpiresAt, authorization);
        Assert.Throws<KeyNotFoundException>(() => registry.ReserveReplay(OtherTenant, endpoint.Id, replay));
        clock.Now = clock.Now.AddMinutes(1);
        var granted = registry.ReserveReplay(Owner, endpoint.Id, replay);
        Assert.True(granted.IsAllowed);
        Assert.Equal(replay.DeadLetteredAt.Add(WebhookRetryOptions.Default.ReplayWindow), granted.ReplayExpiresAt);
        var repeated = registry.ReserveReplay(Owner, endpoint.Id, replay);
        Assert.False(repeated.IsAllowed);

        var replayAudit = await store.AuthorizeReplayAsync(new WebhookReplayAuditRequest(Guid.NewGuid(), deliveryId,
            granted.IsAllowed, authorization.Actor, authorization.Reason, clock.Now));
        Assert.Equal(WebhookReplayAuditDecision.Authorized, replayAudit.Decision);
        var repeatedAudit = await store.AuthorizeReplayAsync(new WebhookReplayAuditRequest(Guid.NewGuid(), deliveryId,
            repeated.IsAllowed, authorization.Actor, authorization.Reason, clock.Now.AddSeconds(1)));
        Assert.Equal(WebhookReplayAuditDecision.Rejected, repeatedAudit.Decision);

        clock.Now = clock.Now.AddSeconds(2);
        var delivered = await dispatcher.DispatchAsync(endpoint.Destination, callback);
        Assert.True(delivered.IsDelivered);
        var final = await RecordAsync(store, deliveryId, 3, delivered.StatusCode!.Value, clock.Now, retryOptions);
        Assert.Equal("Delivered", final.Status);
        Assert.Equal(3, final.AttemptCount);
        Assert.Equal(2, (await store.GetReplayAuditAsync(deliveryId)).Count);

        Assert.Equal(3, transport.Requests.Count);
        var otherReceiver = new WebhookSigner(new WebhookSigningOptions(
            RandomNumberGenerator.GetBytes(WebhookSigningOptions.RequiredKeySizeBytes)), clock);
        Assert.All(transport.Requests, sent =>
        {
            Assert.Equal(endpoint.Destination, sent.DestinationUri);
            Assert.Equal(callback.EventId, sent.Payload.EventId);
            var time = DateTimeOffset.FromUnixTimeSeconds(sent.Payload.Timestamp);
            var signingInput = string.Create(CultureInfo.InvariantCulture, $"{sent.Payload.Timestamp}.{sent.Payload.EventId}.{sent.Payload.Body}");
            var expectedSignature = "v1=" + Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(signingInput)));
            Assert.Equal(expectedSignature, sent.Payload.Signature);
            Assert.Equal(expectedSignature, sent.Headers[WebhookSignatureHeaders.Signature]);
            Assert.True(signer.Verify(sent.Payload, time).IsValid);
            Assert.Equal(WebhookVerificationFailure.InvalidSignature, otherReceiver.Verify(sent.Payload, time).Failure);
        });
    }

    private static async Task<PersistedWebhookDelivery> RecordAsync(WebhookDeliveryStore store, Guid deliveryId, int attempt,
        int status, DateTimeOffset now, WebhookRetryOptions options)
    {
        var outcome = WebhookDeliveryPolicy.ClassifyHttpStatus(status);
        var decision = WebhookDeliveryPolicy.EvaluateAttempt(new WebhookDeliveryAttemptInput(outcome, attempt, now, Start.AddHours(1)),
            new Random(1), options);
        var persisted = await store.RecordAttemptAsync(new WebhookDeliveryAttemptUpdate(deliveryId, attempt, outcome.ToString(), status,
            null, decision.Disposition.ToString(), decision.NextAttemptAt, decision.DeadLetterReason?.ToString(),
            decision.IsDeadLettered ? now : null, decision.ReplayExpiresAt,
            decision.Disposition == WebhookDeliveryDisposition.Delivered ? now : null, now));
        Assert.Equal(WebhookAttemptUpdateStatus.Updated, persisted.Status);
        return Assert.IsType<PersistedWebhookDelivery>(persisted.Delivery);
    }

    private static Scope NewScope(string tenant) => Scope.Create(TenantId.Create(tenant),
        AppId.Create("billing"), StreamId.Create("transactional"));

    private static WebhookEvent NewCallback() => WebhookEvent.FromDeliveryEvent(new DeliveryEvent
    {
        EventId = "customer-fixture-event", TenantId = Owner.Tenant.Value, MessageId = "fixture-message",
        RecipientId = "fixture-recipient", AttemptId = "fixture-attempt", RouteVersionId = "fixture-route",
        Type = DeliveryEventType.AcceptedByTransport, OccurredAt = Start, ObservedAt = Start,
        ProvenanceClass = DeliveryProvenanceClass.ServerObserved, SourceNamespace = "mailer.fixture",
        SourceEventId = "customer-fixture-source", Quarantined = false
    });

    private sealed class FixtureClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = Start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FixtureDns : IWebhookDnsResolver
    {
        public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<IPAddress>>(new[] { IPAddress.Parse("93.184.216.34") });
    }

    private sealed class FixtureTransport : IWebhookTransport
    {
        public List<WebhookTransportRequest> Requests { get; } = new();

        public Task<WebhookTransportResponse> SendAsync(WebhookTransportRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new WebhookTransportResponse
            {
                StatusCode = Requests.Count <= 2 ? 503 : 202,
                ConnectedAddress = Assert.Single(request.PinnedAddresses)
            });
        }
    }
}
