using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Api.Security;
using Mailer.Application.Feedback;
using Mailer.Application.Intake;
using Mailer.Application.Security;
using Mailer.Application.Status;
using Mailer.Application.Templates;
using Mailer.Contracts;
using Mailer.Clients.DotNet;
using Mailer.Domain.Messages;
using Mailer.Domain.Security;
using Mailer.Domain.Tenancy;
using Mailer.Domain.Usage;
using Mailer.Domain.Templates;
using Mailer.Persistence.PostgreSql;
using Mailer.Ports;
using Mailer.Tests.Fixtures;
using Mailer.Transport.Ses;
using Mailer.Worker;
using Mailer.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for the MLR-0101 local vertical slice: the typed .NET SDK posts an intake to
/// the real API host, which commits it durably (message, recipients, outbox dispatches, quota and
/// idempotency) in the shared PostgreSQL test database. A fake worker then claims each due
/// dispatch through the real outbox store, publishes the id-only notification to the local fake
/// queue, submits the rendered handoff to the mock SES seam, and completes the dispatch only
/// after the acknowledgement. The normalized facts are appended to the in-memory event ledger and
/// projected, and the same message is read back through the SDK's scoped status call. Everything
/// is local fake/mock PostgreSQL and the mock transport; no live SES, DNS, network or provider.
/// </summary>
[Collection("IntakeMigration")]
public sealed class LocalVerticalSliceTests : IAsyncLifetime
{
    private const string RawApiKey = "test_key_slice_01J8Z3K4Q5R6S7T8V9W0X1Y2";
    private const string ForeignApiKey = "test_key_foreign_slice_01J8Z3K4Q5R6S7T8V9W0X1Y3";
    private const string SeededSenderId = "11111111-1111-1111-1111-111111111111";
    private const string RouteVersionId = "route-slice-v1";
    private const string LeaseOwner = "worker-slice-fake";

    private static readonly Guid CredentialId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid ForeignCredentialId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly TenantId Tenant = TenantId.Create("acme");
    private static readonly AppId App = AppId.Create("billing");
    private static readonly Scope Scope = Scope.Create(Tenant, App, StreamId.Create("transactional"));
    private static readonly Scope ForeignScope = Scope.Create(
        TenantId.Create("globex"), App, StreamId.Create("transactional"));
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(2);

    private readonly IntakeMigrationFixture _fixture;

    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _http = null!;

    public LocalVerticalSliceTests(IntakeMigrationFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        // The shared intake fixture applies 001-003 only; the intake endpoint commits quota
        // reservations and counters through 004, so ensure that schema exists first.
        if (await _fixture.ScalarAsync<long>(
                "SELECT count(*) FROM information_schema.tables WHERE table_schema = current_schema() AND table_name = 'mailer_quota_reservations'") == 0)
        {
            await _fixture.ExecuteAsync(_fixture.ReadMigration("004_quota.sql"));
        }

        if (await _fixture.ScalarAsync<long>(
                "SELECT count(*) FROM information_schema.tables WHERE table_schema = current_schema() AND table_name = 'mailer_attempt_leases'") == 0)
        {
            await _fixture.ExecuteAsync(_fixture.ReadMigration("005_attempt_lease.sql"));
        }

        await _fixture.ExecuteAsync(_fixture.ReadMigration("007_outbox_claim_fence.sql"));

        await _fixture.ExecuteAsync("TRUNCATE mailer_attempt_leases, mailer_quota_reservations, mailer_quota_counters;");
        await _fixture.ResetAsync();

        _factory = CreateFactory();
        _http = _factory.CreateClient();
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task Sdk_Post_Durable_Outbox_Fake_Worker_Ledger_Then_Status_Read()
    {
        using var client = new MailerClient(_factory.Server.CreateHandler(), _factory.Server.BaseAddress.ToString(), RawApiKey);

        MessageAcceptedDto accepted = await client.SubmitAsync(
            new MessageIntakeDto
            {
                SenderIdentityId = SeededSenderId,
                Recipients =
                [
                    new MessageRecipientDto { Address = "ada@invalid.test" },
                    new MessageRecipientDto { Address = "bob@invalid.test" }
                ],
                TemplateId = "welcome",
                TemplateVersion = 1,
                Variables = new Dictionary<string, string>(StringComparer.Ordinal) { ["name"] = "Ada" }
            },
            "slice-vertical-1");

        Assert.Equal("queued", accepted.Status);
        Assert.Equal(2, accepted.RecipientIds.Count);
        Guid messageId = Guid.Parse(accepted.MessageId);

        // Durable commit before any worker runs: one message, two recipients, two pending
        // dispatches, one idempotency record and one two-unit reservation.
        Assert.Equal(1, await CountAsync("mailer_messages"));
        Assert.Equal(2, await CountAsync("mailer_recipients"));
        Assert.Equal(2, await CountAsync("mailer_outbox"));
        Assert.Equal(0, await CountAsync("mailer_outbox WHERE state <> 0"));
        Assert.Equal(1, await CountAsync("mailer_idempotency"));
        Assert.Equal(1, await CountAsync("mailer_quota_reservations"));

        var connectionString = _fixture.ConnectionString;
        await using var context = _fixture.CreateContext(connectionString);
        var outbox = new OutboxStore(context);
        var leases = new AttemptLeaseStore(context);
        var outcomes = new AttemptOutcomeStore(context);
        var queue = new LocalDispatchQueue();
        var relay = new OutboxRelay(new RelayOutboxStore(outbox), queue, "acme", LeaseOwner, LeaseDuration, RouteVersionId);
        var submissions = new List<MockSesSubmitClient>();
        DateTimeOffset now = DateTimeOffset.UtcNow;

        var ledger = new EventLedger();

        for (int attempt = 0; attempt < 2; attempt++)
        {
            Mailer.Persistence.PostgreSql.OutboxClaimResult claim = await outbox.ClaimAsync("acme", LeaseOwner, LeaseDuration, now);
            Assert.True(claim.IsClaimed, "The fake worker must claim a due dispatch.");
            Assert.NotNull(claim.Claim);

            Mailer.Persistence.PostgreSql.OutboxClaim claimed = claim.Claim!;

            // The queue is id-only and fake; the fake worker consumes the notification.
            var workerDispatch = new OutboxDispatch(
                claimed.DispatchId, claimed.MessageId, claimed.RecipientId, claimed.Sequence, claimed.LeaseExpiresAt);
            var workerClaim = new Mailer.Worker.OutboxClaim(workerDispatch, LeaseOwner, claimed.LeaseId, claimed.LeaseExpiresAt);

            DispatchEnqueueResult published = await relay.PublishAsync(workerClaim);
            Assert.True(published.Status is DispatchEnqueueStatus.Enqueued or DispatchEnqueueStatus.AlreadyEnqueued,
                $"The queue must acknowledge the publish, got {published.Status}: {published.Reason}");

            // Build the handoff from durable rows only, submit it to the mock seam, and only then
            // complete the dispatch so the sent state is provably post-acknowledgement.
            (Guid durableMessageId, string address, string contentHash) = await ReadDispatchAsync(connectionString, claimed.DispatchId);
            Assert.Equal(messageId, durableMessageId);

            var submission = new TransportSubmission
            {
                TenantId = "acme",
                MessageId = messageId.ToString("D"),
                AttemptId = claimed.DispatchId.ToString("D"),
                RouteVersionId = RouteVersionId,
                SenderIdentityId = SeededSenderId,
                Recipient = new TransportRecipient
                {
                    RecipientId = claimed.RecipientId.ToString("D"),
                    Address = address
                },
                ContentRef = $"slice-content-{claimed.DispatchId:N}",
                ContentHash = contentHash,
                RenderedMime = Encoding.UTF8.GetBytes("Subject: welcome\r\n\r\nfixture body"),
                ExpiresAt = now.AddHours(1),
                Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [TransportSubmission.TransportMetadataKeys.CorrelationId] = $"slice-{claimed.DispatchId:N}"
                }
            };

            var ses = new MockSesSubmitClient();
            SesSubmitReceipt receipt = await ses.SubmitAsync(submission, CancellationToken.None);
            submissions.Add(ses);
            Assert.Equal(1, ses.CaptureCount);
            Assert.False(string.IsNullOrWhiteSpace(receipt.ReceiptId));

            Mailer.Persistence.PostgreSql.OutboxCompletionResult completed = await outbox.CompleteAsync(
                new OutboxCompletionRequest
                {
                    DispatchId = claimed.DispatchId,
                    LeaseId = claimed.LeaseId,
                    Outcome = OutboxOutcome.Sent
                },
                now);
            Assert.True(completed.Status is Mailer.Persistence.PostgreSql.OutboxCompletionStatus.Recorded
                or Mailer.Persistence.PostgreSql.OutboxCompletionStatus.AlreadyRecorded,
                $"The dispatch must complete after the acknowledgement, got {completed.Status}: {completed.Reason}");

            // The worker persists its terminal attempt outcome on the leased row with the same fence.
            AttemptLeaseResult lease = await leases.ClaimAsync(
                claimed.DispatchId, LeaseOwner, LeaseDuration, now);
            Assert.Equal(AttemptLeaseStatus.Claimed, lease.Status);
            Assert.NotNull(lease.Lease);

            var result = new SubmissionResult
            {
                Outcome = SubmissionOutcome.AcceptedByTransport,
                TransportInstanceId = ses.TransportInstanceId,
                TransportReceiptId = receipt.ReceiptId
            };

            Mailer.Persistence.PostgreSql.AttemptOutcomeWriteResult recorded = await outcomes.RecordOutcomeAsync(
                new Mailer.Persistence.PostgreSql.AttemptOutcomeWriteRequest(
                    claimed.DispatchId,
                    lease.Lease!.Fence,
                    LeaseOwner,
                    now,
                    Mailer.Persistence.PostgreSql.PersistedAttemptOutcome.AcceptedByTransport,
                    result));
            Assert.Equal(Mailer.Persistence.PostgreSql.AttemptOutcomeWriteStatus.Recorded, recorded.Status);

            ledger.Append(new DeliveryEvent
            {
                EventId = $"slice-accepted-{claimed.DispatchId:N}",
                TenantId = "acme",
                MessageId = messageId.ToString("D"),
                RecipientId = claimed.RecipientId.ToString("D"),
                AttemptId = claimed.DispatchId.ToString("D"),
                RouteVersionId = RouteVersionId,
                Type = DeliveryEventType.AcceptedByTransport,
                OccurredAt = now,
                ObservedAt = now,
                ProvenanceClass = DeliveryProvenanceClass.ServerObserved,
                SourceNamespace = "mailer.worker",
                SourceEventId = $"slice-{claimed.DispatchId:N}",
                Quarantined = false
            });
        }

        Assert.Equal(2, queue.DispatchCount);
        Assert.Equal(2, submissions.Sum(client => client.CaptureCount));
        Assert.Equal(0, await CountAsync("mailer_outbox WHERE state <> 2"));

        // The ledger holds exactly two applied, non-quarantined acceptance facts.
        MessageProjection projection = StatusProjector.Project(ledger);
        Assert.Equal(2, projection.EventCount);
        Assert.Equal(0, projection.QuarantinedCount);
        Assert.Equal(2, projection.Recipients.Count);
        Assert.All(projection.Recipients, recipient =>
        {
            Assert.Equal(SendAttemptStatus.AcceptedByTransport, recipient.Status);
            Assert.True(recipient.HasSubmission);
            Assert.False(recipient.HasQuarantine);
        });

        // The scoped HTTP read reflects the completed outbox, and the SDK sees the same ids.
        MessageStatusResponse status = await client.GetStatusAsync(messageId);
        Assert.Equal(messageId.ToString("D"), status.MessageId);
        Assert.Equal(2, status.Recipients.Count);
        Assert.All(status.Recipients, recipient => Assert.Equal("accepted_by_transport", recipient.Status));
        Assert.Equal(
            accepted.RecipientIds.OrderBy(id => id, StringComparer.Ordinal),
            status.Recipients.Select(recipient => recipient.RecipientId).OrderBy(id => id, StringComparer.Ordinal));

        // A replay of the relay after completion must find nothing claimable and must not resubmit.
        Mailer.Persistence.PostgreSql.OutboxClaimResult idle = await outbox.ClaimAsync("acme", LeaseOwner, LeaseDuration, now);
        Assert.False(idle.IsClaimed);
        Assert.Equal(2, queue.DispatchCount);
        Assert.Equal(2, submissions.Sum(client => client.CaptureCount));
    }

    [Fact]
    public async Task Slice_Negative_Foreign_Credential_Cannot_Read_Back_The_Message()
    {
        using var client = new MailerClient(_factory.Server.CreateHandler(), _factory.Server.BaseAddress.ToString(), RawApiKey);

        MessageAcceptedDto accepted = await client.SubmitAsync(
            new MessageIntakeDto
            {
                SenderIdentityId = SeededSenderId,
                Recipients = [new MessageRecipientDto { Address = "carol@invalid.test" }],
                TemplateId = "welcome",
                TemplateVersion = 1,
                Variables = new Dictionary<string, string>(StringComparer.Ordinal) { ["name"] = "Carol" }
            },
            "slice-vertical-2");

        Assert.Equal("queued", accepted.Status);

        using var foreign = new MailerClient(
            _factory.Server.CreateHandler(), _factory.Server.BaseAddress.ToString(), ForeignApiKey);

        MailerClientException exception = await Assert.ThrowsAsync<MailerClientException>(
            () => foreign.GetStatusAsync(Guid.Parse(accepted.MessageId)));

        Assert.Equal(System.Net.HttpStatusCode.NotFound, exception.StatusCode);
        Assert.DoesNotContain("carol@invalid.test", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    private WebApplicationFactory<Program> CreateFactory() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IApiCredentialLookup>();
                services.AddSingleton<IApiCredentialLookup>(new FixedCredentialLookup(
                    ApiCredential.Create(CredentialId, Scope, RawApiKey),
                    ApiCredential.Create(ForeignCredentialId, ForeignScope, ForeignApiKey)));

                services.AddDbContext<MailerDbContext>(options => options.UseNpgsql(_fixture.ConnectionString));

                services.AddScoped<IIntakeStore>(serviceProvider => new IntakeStoreAdapter(
                    new IntakeStore(serviceProvider.GetRequiredService<MailerDbContext>())));
                services.AddScoped<IIntakeQuota>(serviceProvider => new QuotaAdapter(
                    new QuotaReservationStore(serviceProvider.GetRequiredService<MailerDbContext>()),
                    1000));
                services.AddScoped<ITemplateVersionReader>(_ => new FakeTemplateReader(
                    PublishTemplate("welcome", 1, "Hello {{name}}"),
                    TemplateVariableSchema.Create(
                        new[] { TemplateVariableDefinition.Create("name", TemplateVariableType.String, true, 4096) })));
                services.AddSingleton<ISenderIdentityLookup>(new FakeSenderLookup(
                    (SeededSenderId, SenderIdentity.Create(Scope, SenderVerificationStatus.Verified, "dkim"))));
                services.AddScoped<IMessageStatusReader>(serviceProvider => new StatusReaderAdapter(
                    new MessageStatusReader(serviceProvider.GetRequiredService<MailerDbContext>())));
            });
        });

    private static async Task<(Guid MessageId, string Address, string ContentHash)> ReadDispatchAsync(
        string connectionString,
        Guid dispatchId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();

        await using var command = new NpgsqlCommand("""
            SELECT o.message_id, r.address, m.content_hash
            FROM mailer_outbox o
            INNER JOIN mailer_recipients r ON r.id = o.recipient_id AND r.message_id = o.message_id
            INNER JOIN mailer_messages m ON m.id = o.message_id
            WHERE o.id = @dispatchId;
            """, connection);
        command.Parameters.AddWithValue("dispatchId", dispatchId);

        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            throw new InvalidOperationException($"The durable outbox row {dispatchId} was not found.");
        }

        return (reader.GetGuid(0), reader.GetString(1), reader.GetString(2));
    }

    private async Task<long> CountAsync(string where) =>
        await _fixture.ScalarAsync<long>($"SELECT count(*) FROM {where}");

    /// <summary>
    /// Adapts the durable outbox to the worker's narrow claim/complete port so the relay publishes
    /// the same id-only notification the fake worker consumes.
    /// </summary>
    private sealed class RelayOutboxStore(OutboxStore inner) : Mailer.Worker.IOutboxDispatchStore
    {
        public async Task<Mailer.Worker.OutboxClaimResult> ClaimAsync(
            string tenantId,
            string leaseOwner,
            TimeSpan leaseDuration,
            DateTimeOffset now,
            CancellationToken cancellationToken = default)
        {
            Mailer.Persistence.PostgreSql.OutboxClaimResult result = await inner.ClaimAsync(
                tenantId, leaseOwner, leaseDuration, now, cancellationToken);
            if (!result.IsClaimed || result.Claim is null)
            {
                var emptyStatus = result.Status == Mailer.Persistence.PostgreSql.OutboxClaimStatus.Claimed
                    ? Mailer.Worker.OutboxClaimStatus.Claimed
                    : Mailer.Worker.OutboxClaimStatus.NotAvailable;
                return new Mailer.Worker.OutboxClaimResult(emptyStatus, null, result.Reason);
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
            Guid dispatchId,
            Guid leaseId,
            DateTimeOffset now,
            CancellationToken cancellationToken = default)
        {
            Mailer.Persistence.PostgreSql.OutboxCompletionResult result = await inner.CompleteAsync(
                new OutboxCompletionRequest
                {
                    DispatchId = dispatchId,
                    LeaseId = leaseId,
                    Outcome = OutboxOutcome.Sent
                },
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
            _credentials = credentials.ToDictionary(credential => credential.KeyHash, StringComparer.Ordinal);

        public ApiCredential? FindByPresentedKey(string? presentedKey)
        {
            if (string.IsNullOrEmpty(presentedKey))
            {
                return null;
            }

            string digest = ApiCredential.ComputeKeyHash(presentedKey);
            return _credentials.TryGetValue(digest, out ApiCredential? credential) ? credential : null;
        }
    }

    private sealed class FakeSenderLookup : ISenderIdentityLookup
    {
        private readonly Dictionary<string, SenderIdentity> _identities = new(StringComparer.Ordinal);

        public FakeSenderLookup(params (string Key, SenderIdentity Identity)[] identities)
        {
            foreach ((string key, SenderIdentity identity) in identities)
            {
                _identities[key] = identity;
            }
        }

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

    private sealed class FakeTemplateReader : ITemplateVersionReader
    {
        public TemplateVersion? Published { get; set; }

        public TemplateVariableSchema? Schema { get; set; }

        public FakeTemplateReader(TemplateVersion published, TemplateVariableSchema schema)
        {
            Published = published;
            Schema = schema;
        }

        public Task<TemplateVersion?> GetPublishedVersionAsync(
            string templateId,
            int templateVersion,
            CancellationToken cancellationToken = default) => Task.FromResult(Published);

        public Task<TemplateVariableSchema?> GetSchemaAsync(
            string templateId,
            int templateVersion,
            CancellationToken cancellationToken = default) => Task.FromResult(Schema);
    }

    private static TemplateVersion PublishTemplate(string templateId, int version, string content)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow.AddMinutes(-10);
        TemplateDefinition definition = TemplateDefinition.Create(templateId, Scope, now);
        TemplateVersion draft = TemplateVersion.CreateDraft(definition, version, content, now.AddMinutes(-5));
        return TemplateVersion.Publish(draft, "admin", Scope, now.AddMinutes(-4));
    }

    private sealed class IntakeStoreAdapter : IIntakeStore
    {
        private readonly IntakeStore _inner;

        public IntakeStoreAdapter(IntakeStore inner) => _inner = inner;

        public async Task<IntakeResult> SubmitAsync(IntakeCommand command, CancellationToken cancellationToken = default)
        {
            IntakeStoreResult result = await _inner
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

    private sealed class QuotaAdapter : IIntakeQuota
    {
        private readonly QuotaReservationStore _store;
        private readonly int _limit;

        public QuotaAdapter(QuotaReservationStore store, int limit)
        {
            _store = store;
            _limit = limit;
        }

        public Task<QuotaReservationResult> ReserveAsync(
            Scope scope,
            string reservationKey,
            int units,
            DateTimeOffset now,
            CancellationToken cancellationToken = default) =>
            _store.ReserveAsync(scope, reservationKey, units, _limit, now, cancellationToken);
    }

    private sealed class StatusReaderAdapter : IMessageStatusReader
    {
        private readonly MessageStatusReader _reader;

        public StatusReaderAdapter(MessageStatusReader reader) => _reader = reader;

        public async Task<MessageStatus?> ReadAsync(
            MessageStatusQuery query,
            CancellationToken cancellationToken = default)
        {
            Mailer.Persistence.PostgreSql.MessageStatusResult? result = await _reader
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
}