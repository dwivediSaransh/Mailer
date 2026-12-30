using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Api.Endpoints;
using Mailer.Api.Security;
using Mailer.Application.Consent;
using Mailer.Application.Feedback;
using Mailer.Application.Intake;
using Mailer.Application.Usage;
using Mailer.Application.Webhooks;
using Mailer.Contracts;
using Mailer.Domain.Security;
using Mailer.Domain.Tenancy;
using Mailer.Domain.Usage;
using Mailer.Infrastructure.Feedback;
using Mailer.Infrastructure.Webhooks;
using Mailer.Transport.Ses;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Mailer.Tests;

public sealed class SecurityIsolationTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 29, 18, 0, 0, TimeSpan.Zero);
    private static readonly Scope Owner = Scope.Create(
        TenantId.Create("fixture-owner"), AppId.Create("billing"), StreamId.Create("transactional"));
    private const string Recipient = "subscriber@example.invalid";

    [Fact]
    public async Task ForeignScopeAndRevokedKeyStopBeforeTheUsageReaderAndCredentialsStayPrivate()
    {
        const string validKey = "fixture-current-credential";
        const string revokedKey = "fixture-revoked-credential";
        var active = ApiCredential.Create(Guid.NewGuid(), Owner, validKey);
        var revoked = ApiCredential.Create(Guid.NewGuid(), Owner, revokedKey, revokedAt: Start);
        var reader = new UsageReader();
        var builder = FixtureHost();
        builder.Services.AddAuthentication(ApiKeyAuthenticationOptions.DefaultSchemeName)
            .AddScheme<ApiKeyAuthenticationOptions, ApiKeyAuthenticationHandler>(ApiKeyAuthenticationOptions.DefaultSchemeName, _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<IApiCredentialLookup>(new FixtureKeys(active, revoked));
        builder.Services.AddSingleton<IUsageQueryReader>(reader);
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapUsageEndpoints();
        await app.StartAsync();

        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add(ApiKeyAuthenticationOptions.DefaultHeaderName, validKey);
        using var foreign = await client.GetAsync("/v1/usage?tenantId=fixture-other");
        Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode);
        Assert.Equal(0, reader.Calls);

        using var own = await client.GetAsync("/v1/usage");
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        Assert.Equal(1, reader.Calls);
        var body = await own.Content.ReadAsStringAsync();
        Assert.DoesNotContain(validKey, body, StringComparison.Ordinal);
        Assert.DoesNotContain(active.KeyHash, body, StringComparison.Ordinal);
        Assert.DoesNotContain(UsageReader.FactRecipient, body, StringComparison.Ordinal);
        Assert.DoesNotContain(validKey, active.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(active.KeyHash, active.ToString(), StringComparison.Ordinal);

        client.DefaultRequestHeaders.Remove(ApiKeyAuthenticationOptions.DefaultHeaderName);
        client.DefaultRequestHeaders.Add(ApiKeyAuthenticationOptions.DefaultHeaderName, revokedKey);
        using var denied = await client.GetAsync("/v1/usage");
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        Assert.Equal(1, reader.Calls);
        Assert.DoesNotContain(revokedKey, await denied.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public void UnauthenticatedFeedbackDoesNotBecomeAComplaintInTheDeliveryProjection()
    {
        const string account = "123456789012";
        const string region = "us-east-1";
        const string topic = "arn:aws:sns:us-east-1:123456789012:fixture-topic";
        const string queue = "arn:aws:sqs:us-east-1:123456789012:fixture-queue";
        const string source = "mailer.fixture.sns";
        var trust = new TrustedSesSource(new TrustedSesSourcePolicy(account, region, topic, queue, source),
            new InMemorySyntheticReplayGuard());
        var deliveryTrust = trust.Authenticate(new SyntheticSnsSqsEnvelope(account, region, topic, queue,
            "fixture-delivery", "fixture-signature", IsAuthenticatedFixture: true));
        var complaintTrust = trust.Authenticate(new SyntheticSnsSqsEnvelope(account, region, topic, queue,
            "fixture-complaint", "fixture-signature", IsAuthenticatedFixture: false));
        var tags = new Dictionary<string, string>
        {
            [SesEventNormalizer.TenantTagKey] = Owner.Tenant.Value,
            [SesEventNormalizer.MessageTagKey] = "fixture-message",
            [SesEventNormalizer.RecipientTagKey] = "fixture-recipient",
            [SesEventNormalizer.RouteVersionTagKey] = "fixture-route"
        };

        var delivery = Assert.IsType<DeliveryEvent>(SesEventNormalizer.Normalize(new SesRawFeedbackEvent(
            "Delivery", source, "fixture-delivery", null, tags, Start, Start, deliveryTrust.IsTrusted, deliveryTrust.QuarantineReason)));
        var complaint = Assert.IsType<DeliveryEvent>(SesEventNormalizer.Normalize(new SesRawFeedbackEvent(
            "Complaint", source, "fixture-complaint", null, tags, Start, Start, complaintTrust.IsTrusted, complaintTrust.QuarantineReason)));
        Assert.False(delivery.Quarantined);
        Assert.True(complaint.Quarantined);
        Assert.Equal(DeliveryEventType.Unknown, complaint.Type);

        var projected = Assert.Single(StatusProjector.Project(new[] { delivery, complaint }).Recipients);
        Assert.True(projected.HasRemoteAcceptance);
        Assert.False(projected.HasComplaint);
    }

    [Fact]
    public void RecipientValidationDoesNotAdmitHeaderControlCharacters()
    {
        Assert.True(RecipientValidator.Validate(new[] { Recipient }, RecipientValidationMode.Local).IsValid);
        var invalid = RecipientValidator.Validate(new[] { "subscriber\n@example.invalid" }, RecipientValidationMode.Local);
        Assert.Equal(RecipientValidationStatus.HeaderInjection, invalid.Status);
        Assert.Null(invalid.Recipients);
    }

    [Fact]
    public async Task AllowlistedWebhookWithANonPublicResolutionNeverCallsTheTransport()
    {
        var transport = new NoNetworkTransport();
        var dns = new LocalOnlyFixtureDns();
        var signer = new WebhookSigner(new WebhookSigningOptions(RandomNumberGenerator.GetBytes(WebhookSigningOptions.RequiredKeySizeBytes)),
            new FixtureClock());
        var dispatcher = new WebhookDispatcher(new WebhookDispatchOptions(new[] { "hooks.example.invalid" }, TimeSpan.FromSeconds(2)),
            signer, dns, transport, new FixtureClock());
        var webhook = WebhookEvent.FromDeliveryEvent(new DeliveryEvent
        {
            EventId = "fixture-event", TenantId = Owner.Tenant.Value, MessageId = "fixture-message",
            RecipientId = "fixture-recipient", AttemptId = "fixture-attempt", RouteVersionId = "fixture-route",
            Type = DeliveryEventType.AcceptedByTransport,
            OccurredAt = Start, ObservedAt = Start, ProvenanceClass = DeliveryProvenanceClass.ServerObserved,
            SourceNamespace = "mailer.fixture", SourceEventId = "fixture-source", Quarantined = false
        }, "fixture-correlation");

        var result = await dispatcher.DispatchAsync(new Uri("https://hooks.example.invalid/events"), webhook);
        Assert.Equal(WebhookDispatchBlockReason.PrivateAddressBlocked, result.BlockReason);
        Assert.Equal(1, dns.Calls);
        Assert.Equal(0, transport.Calls);
    }

    [Fact]
    public async Task AnonymousUnsubscribeCanOnlyMutateTheTokenGrantOnceAndDoesNotEchoTheToken()
    {
        var tokens = new UnsubscribeTokenService(new UnsubscribeTokenOptions(
            RandomNumberGenerator.GetBytes(UnsubscribeTokenOptions.RequiredKeySizeBytes)), new FixtureClock());
        var issued = tokens.Issue(new UnsubscribeTokenRequest(Owner, Recipient, "fixture-newsletter", UnsubscribeTokenAction.OneClickUnsubscribe));
        var writer = new RecordingConsentWriter();
        var builder = FixtureHost();
        builder.Services.AddSingleton(tokens);
        builder.Services.AddSingleton<UnsubscribeEndpoints.IUnsubscribeConsentWriter>(writer);
        await using var app = builder.Build();
        app.MapUnsubscribeEndpoints();
        await app.StartAsync();
        using var client = app.GetTestClient();

        using var invalid = await client.PostAsJsonAsync(UnsubscribeEndpoints.Path, new { token = "invalid-fixture-token" });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Empty(writer.Writes);

        var body = new { token = issued.Token, tenantId = "fixture-other", recipient = "other@example.invalid" };
        using var first = await client.PostAsJsonAsync(UnsubscribeEndpoints.Path, body);
        using var repeat = await client.PostAsJsonAsync(UnsubscribeEndpoints.Path, body);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
        var withdrawn = Assert.Single(writer.Writes);
        Assert.Equal(Owner, withdrawn.Scope);
        Assert.Equal(Recipient, withdrawn.Recipient);
        Assert.DoesNotContain(issued.Token, await first.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.DoesNotContain(Recipient, await repeat.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }

    private static WebApplicationBuilder FixtureHost()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        return builder;
    }

    private sealed class FixtureKeys(ApiCredential active, ApiCredential revoked) : IApiCredentialLookup
    {
        public ApiCredential? FindByPresentedKey(string? presentedKey)
        {
            if (active.MatchesKey(presentedKey))
                return active;
            return revoked.MatchesKey(presentedKey) ? revoked : null;
        }
    }

    private sealed class UsageReader : IUsageQueryReader
    {
        public const string FactRecipient = "fixture-opaque-recipient";
        public int Calls { get; private set; }

        public Task<UsageQueryResult> ReadAsync(UsageQuery query, CancellationToken cancellationToken = default)
        {
            Calls++;
            var fact = UsageFact.Create(Guid.NewGuid(), Owner, "fixture-source", "fixture-event", FactRecipient,
                UsageCategory.Accepted, "fixture-digest", Start);
            return Task.FromResult(UsageQueryProjector.Project(new[] { fact }, query));
        }
    }

    private sealed class LocalOnlyFixtureDns : IWebhookDnsResolver
    {
        public int Calls { get; private set; }

        public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult<IReadOnlyList<IPAddress>>(new[] { IPAddress.Loopback });
        }
    }

    private sealed class NoNetworkTransport : IWebhookTransport
    {
        public int Calls { get; private set; }

        public Task<WebhookTransportResponse> SendAsync(WebhookTransportRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            throw new InvalidOperationException("The fixture does not allow network transport.");
        }
    }

    private sealed class RecordingConsentWriter : UnsubscribeEndpoints.IUnsubscribeConsentWriter
    {
        public List<UnsubscribeTokenPayload> Writes { get; } = new();

        public Task<bool> IsWithdrawnAsync(UnsubscribeTokenPayload payload, CancellationToken cancellationToken = default) =>
            Task.FromResult(Writes.Count > 0);

        public Task<UnsubscribeEndpoints.ConsentWithdrawalOutcome> WithdrawIdempotentAsync(UnsubscribeTokenPayload payload,
            string withdrawalSource, string? withdrawalReason, CancellationToken cancellationToken = default)
        {
            Writes.Add(payload);
            return Task.FromResult(new UnsubscribeEndpoints.ConsentWithdrawalOutcome(true, false, Start));
        }
    }

    private sealed class FixtureClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Start;
    }
}
