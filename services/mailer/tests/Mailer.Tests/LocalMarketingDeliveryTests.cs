using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Consent;
using Mailer.Domain.Consent;
using Mailer.Domain.Tenancy;
using Mailer.Infrastructure;
using Mailer.Persistence.PostgreSql;
using Mailer.Ports;
using Mailer.Transport.Fake;
using MimeKit;
using Npgsql;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused integration tests for MLR-0253: reads persisted consent from the isolated
/// PostgreSQL fixture, evaluates <see cref="ConsentPolicy"/>, composes MIME with
/// <see cref="MimeComposer"/>, and verifies <see cref="FakeEmailTransport"/> capture.
/// Proves one handoff for allowed marketing, zero handoffs after withdrawal or without
/// consent, and a transactional control case. Local test composition only; no live
/// sending, real recipients, or external providers.
/// </summary>
public sealed class LocalMarketingDeliveryTests : IClassFixture<IntakeMigrationFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
    private static readonly Scope MarketingScope = Scope.Create(
        TenantId.Create("acme"),
        AppId.Create("billing"),
        StreamId.Create("transactional"));

    private const string MarketingPurpose = "marketing-newsletter";
    private const string SenderAddress = "newsletter@mailer.invalid";
    private const string EnvelopeFromAddress = "bounce@route.mailer.invalid";
    private const string RecipientAddress = "subscriber@example.invalid";
    private const string RouteVersionId = "route-local-marketing-v1";
    private const string SenderIdentityId = "11111111-1111-1111-1111-111111111111";

    private readonly IntakeMigrationFixture _fixture;

    public LocalMarketingDeliveryTests(IntakeMigrationFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await _fixture.ResetAsync();
        if (!await TableExistsAsync("mailer_consents"))
        {
            await _fixture.ExecuteAsync(_fixture.ReadMigration("011_consent.sql"));
        }

        await _fixture.ExecuteAsync("TRUNCATE TABLE mailer_preference_versions, mailer_consents;");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Allowed_Marketing_Hands_Off_Once_And_Withdrawal_Blocks_Subsequent_Handoff()
    {
        var transport = new FakeEmailTransport();
        var composer = new MimeComposer();
        var tokenService = new UnsubscribeTokenService(CreateTokenOptions());

        // 1. Persist granted consent in PostgreSQL.
        await using (var seedContext = _fixture.CreateContext())
        {
            var seedStore = new ConsentStore(seedContext);
            var write = await seedStore.RecordConsentAsync(ConsentRecord.Grant(
                MarketingScope,
                RecipientAddress,
                MarketingPurpose,
                version: 1,
                ConsentSourceKind.DoubleOptIn,
                "signup-form-v1",
                BaseTime));
            Assert.Equal(ConsentWriteStatus.Recorded, write.Status);
        }

        // 2. Read persisted consent, evaluate policy, compose marketing MIME, and hand off once.
        var allowedOutcome = await TryDeliverMarketingAsync(
            RecipientAddress,
            "msg-marketing-allowed",
            "attempt-marketing-allowed",
            composer,
            tokenService,
            transport);

        Assert.True(allowedOutcome.Decision.IsAllowed);
        Assert.Equal(ConsentPolicyOutcome.Allowed, allowedOutcome.Decision.Outcome);
        Assert.NotNull(allowedOutcome.SubmissionResult);
        Assert.Equal(SubmissionOutcome.AcceptedByTransport, allowedOutcome.SubmissionResult!.Outcome);
        Assert.Single(transport.ReceivedRequests);

        using (var stream = new MemoryStream(transport.ReceivedRequests[0].RenderedMime))
        {
            var parsed = MimeMessage.Load(stream);
            Assert.Equal(RecipientAddress, Assert.IsType<MailboxAddress>(parsed.To[0]).Address);
            Assert.True(parsed.Headers.Contains(HeaderId.ListUnsubscribe));
            Assert.Equal("List-Unsubscribe=One-Click", parsed.Headers[HeaderId.ListUnsubscribePost]);
        }

        // 3. Withdraw persisted consent in PostgreSQL.
        await using (var withdrawContext = _fixture.CreateContext())
        {
            var withdrawStore = new ConsentStore(withdrawContext);
            var withdraw = await withdrawStore.WithdrawConsentIdempotentAsync(
                MarketingScope,
                RecipientAddress,
                MarketingPurpose,
                "one-click-unsubscribe",
                "User opted out",
                BaseTime.AddMinutes(5));
            Assert.Equal(ConsentWriteStatus.Recorded, withdraw.Status);
        }

        // 4. Re-read persisted consent and verify zero additional handoffs occur.
        var blockedOutcome = await TryDeliverMarketingAsync(
            RecipientAddress,
            "msg-marketing-withdrawn",
            "attempt-marketing-withdrawn",
            composer,
            tokenService,
            transport);

        Assert.True(blockedOutcome.Decision.IsBlocked);
        Assert.Equal(ConsentPolicyOutcome.Blocked, blockedOutcome.Decision.Outcome);
        Assert.StartsWith(ConsentPolicy.AuditConsentWithdrawn, blockedOutcome.Decision.AuditReason, StringComparison.Ordinal);
        Assert.Null(blockedOutcome.SubmissionResult);
        Assert.Single(transport.ReceivedRequests);
    }

    [Fact]
    public async Task Missing_Consent_Blocks_Marketing_With_Zero_Handoffs()
    {
        var transport = new FakeEmailTransport();
        var composer = new MimeComposer();
        var tokenService = new UnsubscribeTokenService(CreateTokenOptions());

        var outcome = await TryDeliverMarketingAsync(
            "no-consent@example.invalid",
            "msg-marketing-missing",
            "attempt-marketing-missing",
            composer,
            tokenService,
            transport);

        Assert.True(outcome.Decision.IsBlocked);
        Assert.Equal(ConsentPolicyOutcome.Blocked, outcome.Decision.Outcome);
        Assert.StartsWith(ConsentPolicy.AuditNoConsentRecord, outcome.Decision.AuditReason, StringComparison.Ordinal);
        Assert.Null(outcome.SubmissionResult);
        Assert.Empty(transport.ReceivedRequests);
    }

    [Fact]
    public async Task Transactional_Control_Hands_Off_Even_When_Marketing_Consent_Is_Withdrawn()
    {
        var transport = new FakeEmailTransport();
        var composer = new MimeComposer();
        var tokenService = new UnsubscribeTokenService(CreateTokenOptions());

        // Persist granted then withdrawn marketing consent for the same recipient.
        await using (var context = _fixture.CreateContext())
        {
            var store = new ConsentStore(context);
            await store.RecordConsentAsync(ConsentRecord.Grant(
                MarketingScope,
                RecipientAddress,
                MarketingPurpose,
                version: 1,
                ConsentSourceKind.ExplicitOptIn,
                "checkout-optin",
                BaseTime));
            await store.WithdrawConsentIdempotentAsync(
                MarketingScope,
                RecipientAddress,
                MarketingPurpose,
                "preference-center",
                "Opted out of marketing",
                BaseTime.AddMinutes(10));
        }

        // Marketing is blocked...
        var marketingOutcome = await TryDeliverMarketingAsync(
            RecipientAddress,
            "msg-marketing-blocked-control",
            "attempt-marketing-blocked-control",
            composer,
            tokenService,
            transport);

        Assert.True(marketingOutcome.Decision.IsBlocked);
        Assert.Null(marketingOutcome.SubmissionResult);
        Assert.Empty(transport.ReceivedRequests);

        // ...but transactional control delivery still composes MIME without marketing unsubscribe
        // headers and hands off once to the fake transport.
        var composed = composer.Compose(new MimeComposerRequest
        {
            From = SenderAddress,
            EnvelopeFrom = EnvelopeFromAddress,
            To = RecipientAddress,
            Subject = "Receipt for your order",
            PlainText = "Your transactional receipt.",
            HtmlText = "<p>Your transactional receipt.</p>",
            Date = BaseTime.AddMinutes(11),
            MessageId = "tx-control-1@mailer.invalid",
            Unsubscribe = new UnsubscribeHeaderRequest
            {
                MailClass = UnsubscribeMailClass.Transactional,
                EndpointUri = new Uri("https://api.mailer.invalid/v1/unsubscribe"),
                SignedToken = "unused-for-transactional"
            }
        });

        var submission = CreateSubmission(
            "msg-tx-control",
            "attempt-tx-control",
            RecipientAddress,
            composed);

        var result = await transport.SubmitAsync(submission, CancellationToken.None);

        Assert.Equal(SubmissionOutcome.AcceptedByTransport, result.Outcome);
        Assert.Single(transport.ReceivedRequests);

        using var stream = new MemoryStream(transport.ReceivedRequests[0].RenderedMime);
        var parsed = MimeMessage.Load(stream);
        Assert.Equal(RecipientAddress, Assert.IsType<MailboxAddress>(parsed.To[0]).Address);
        Assert.False(parsed.Headers.Contains(HeaderId.ListUnsubscribe));
        Assert.False(parsed.Headers.Contains(HeaderId.ListUnsubscribePost));
    }

    private async Task<(ConsentPolicyDecision Decision, SubmissionResult? SubmissionResult)> TryDeliverMarketingAsync(
        string recipient,
        string messageId,
        string attemptId,
        MimeComposer composer,
        UnsubscribeTokenService tokenService,
        FakeEmailTransport transport)
    {
        await using var readContext = _fixture.CreateContext();
        var store = new ConsentStore(readContext);
        var history = (await store.GetConsentHistoryAsync(MarketingScope, recipient, MarketingPurpose))
            .Select(row => row.ToDomainRecord())
            .ToList();

        var decision = ConsentPolicy.Evaluate(MarketingScope, recipient, MarketingPurpose, history);
        if (decision.IsBlocked)
        {
            return (decision, null);
        }

        var issuedToken = tokenService.Issue(new UnsubscribeTokenRequest(
            MarketingScope,
            recipient,
            MarketingPurpose,
            UnsubscribeTokenAction.OneClickUnsubscribe));

        var composed = composer.Compose(new MimeComposerRequest
        {
            From = SenderAddress,
            EnvelopeFrom = EnvelopeFromAddress,
            To = recipient,
            Subject = "Monthly updates",
            PlainText = "Hello subscriber.",
            HtmlText = "<p>Hello subscriber.</p>",
            Date = BaseTime,
            MessageId = $"{messageId}@mailer.invalid",
            Unsubscribe = new UnsubscribeHeaderRequest
            {
                MailClass = UnsubscribeMailClass.Marketing,
                EndpointUri = new Uri("https://api.mailer.invalid/v1/unsubscribe"),
                SignedToken = issuedToken.Token
            }
        });

        var submission = CreateSubmission(messageId, attemptId, recipient, composed);
        var result = await transport.SubmitAsync(submission, CancellationToken.None);
        return (decision, result);
    }

    private static TransportSubmission CreateSubmission(
        string messageId,
        string attemptId,
        string recipientAddress,
        ComposedMime composed) =>
        new()
        {
            TenantId = MarketingScope.Tenant.Value,
            MessageId = messageId,
            AttemptId = attemptId,
            RouteVersionId = RouteVersionId,
            SenderIdentityId = SenderIdentityId,
            Recipient = new TransportRecipient
            {
                RecipientId = $"rcpt-{attemptId}",
                Address = recipientAddress
            },
            ContentRef = $"content-{messageId}",
            ContentHash = composed.ContentHash,
            RenderedMime = composed.Bytes,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
            Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [TransportSubmission.TransportMetadataKeys.CorrelationId] = $"corr-{attemptId}"
            }
        };

    private async Task<bool> TableExistsAsync(string table)
    {
        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT to_regclass(@name) IS NOT NULL", connection);
        command.Parameters.AddWithValue("name", table);
        return (bool)(await command.ExecuteScalarAsync())!;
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
}
