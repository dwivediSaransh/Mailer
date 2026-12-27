using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Feedback;
using Mailer.Contracts;
using Mailer.Domain.Messages;
using Mailer.Infrastructure.Feedback;
using Mailer.Persistence.PostgreSql;
using Mailer.Transport.Ses;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused integration tests for MLR-0259: exercises normalized feedback and durable inbox
/// handling across worker restart against the isolated PostgreSQL fixture using the synthetic
/// callback input path (<see cref="TrustedSesSource"/>, <see cref="SesEventNormalizer"/>,
/// <see cref="DeliveryEventRow"/>, <see cref="EventLedger"/>, and <see cref="StatusProjector"/>).
/// No raw provider requests, secrets, hosted callbacks, or network resources are used.
/// </summary>
public sealed class LocalCallbackRestartTests : IClassFixture<IntakeMigrationFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 27, 15, 0, 0, TimeSpan.Zero);

    private const string TenantId = "acme";
    private const string AppId = "billing";
    private const string StreamId = "transactional";
    private const string RouteVersionId = "route-local-callback-v1";

    private const string AccountId = "123456789012";
    private const string Region = "us-east-1";
    private const string TopicArn = "arn:aws:sns:us-east-1:123456789012:synthetic-callback-topic";
    private const string QueueArn = "arn:aws:sqs:us-east-1:123456789012:synthetic-callback-queue";
    private const string SourceNamespace = "mailer.synthetic.callback";
    private const string SignatureFixture = "synthetic-fixture-signature-v1";

    private readonly IntakeMigrationFixture _fixture;

    public LocalCallbackRestartTests(IntakeMigrationFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await _fixture.ResetAsync();

        if (!await TableExistsAsync("mailer_delivery_events"))
        {
            await _fixture.ExecuteAsync(_fixture.ReadMigration("007_events.sql"));
        }

        await _fixture.ExecuteAsync("TRUNCATE TABLE mailer_delivery_events;");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Valid_Callback_Survives_Restart_And_Replay_Produces_One_Durable_Effect()
    {
        var seeded = await SeedMessageAndRecipientAsync();
        var envelope = CreateEnvelope("cb-evt-delivery-001");
        var rawCallback = CreateRawFeedback(
            "Delivery",
            "cb-evt-delivery-001",
            seeded,
            occurredAt: BaseTime,
            observedAt: BaseTime.AddSeconds(2));

        // 1. First composition processes the valid synthetic callback.
        await using (var firstWorker = await LocalCallbackComposition.CreateAsync(_fixture.ConnectionString, CreatePolicy()))
        {
            CallbackProcessResult first = await firstWorker.ProcessSyntheticCallbackAsync(
                envelope,
                rawCallback,
                BaseTime.AddSeconds(3));

            Assert.Equal(CallbackProcessOutcome.Applied, first.Outcome);
            Assert.NotNull(first.Event);
            Assert.Equal(DeliveryEventType.RemoteAccepted, first.Event!.Type);

            MessageProjection projection = firstWorker.ProjectMessage(seeded.MessageId);
            Assert.Equal(1, projection.EventCount);
            RecipientProjection recipient = Assert.Single(projection.Recipients);
            Assert.True(recipient.HasRemoteAcceptance);
            Assert.Single(recipient.RemoteFacts);
        }

        Assert.Equal(1, await CountDeliveryEventsAsync());

        // 2. Dispose and recreate composition against the same disposable database, then replay.
        await using (var restartedWorker = await LocalCallbackComposition.CreateAsync(_fixture.ConnectionString, CreatePolicy()))
        {
            CallbackProcessResult replay = await restartedWorker.ProcessSyntheticCallbackAsync(
                envelope,
                rawCallback,
                BaseTime.AddMinutes(1));

            Assert.Equal(CallbackProcessOutcome.Duplicate, replay.Outcome);
            Assert.Equal(1, await CountDeliveryEventsAsync());

            MessageProjection afterReplay = restartedWorker.ProjectMessage(seeded.MessageId);
            Assert.Equal(1, afterReplay.EventCount);
            RecipientProjection recipientAfterReplay = Assert.Single(afterReplay.Recipients);
            Assert.True(recipientAfterReplay.HasRemoteAcceptance);
            Assert.Single(recipientAfterReplay.RemoteFacts);

            // 3. A separate valid subsequent event can still be processed.
            var subsequentEnvelope = CreateEnvelope("cb-evt-complaint-002");
            var subsequentRaw = CreateRawFeedback(
                "Complaint",
                "cb-evt-complaint-002",
                seeded,
                occurredAt: BaseTime.AddMinutes(2),
                observedAt: BaseTime.AddMinutes(2).AddSeconds(1));

            CallbackProcessResult subsequent = await restartedWorker.ProcessSyntheticCallbackAsync(
                subsequentEnvelope,
                subsequentRaw,
                BaseTime.AddMinutes(2).AddSeconds(2));

            Assert.Equal(CallbackProcessOutcome.Applied, subsequent.Outcome);
            Assert.Equal(2, await CountDeliveryEventsAsync());

            MessageProjection afterSubsequent = restartedWorker.ProjectMessage(seeded.MessageId);
            Assert.Equal(2, afterSubsequent.EventCount);
            RecipientProjection recipientAfterSubsequent = Assert.Single(afterSubsequent.Recipients);
            Assert.True(recipientAfterSubsequent.HasRemoteAcceptance);
            Assert.True(recipientAfterSubsequent.HasComplaint);
            Assert.Equal(2, recipientAfterSubsequent.RemoteFacts.Count);
        }
    }

    [Fact]
    public async Task Older_Replay_Does_Not_Roll_Back_Later_Accepted_State_Across_Restart()
    {
        var seeded = await SeedMessageAndRecipientAsync();
        string olderAttemptId = Guid.NewGuid().ToString();
        string acceptedAttemptId = Guid.NewGuid().ToString();

        var olderTransient = new DeliveryEvent
        {
            EventId = "evt-sub-transient-001",
            TenantId = TenantId,
            MessageId = seeded.MessageId.ToString(),
            RecipientId = seeded.RecipientId.ToString(),
            AttemptId = olderAttemptId,
            RouteVersionId = RouteVersionId,
            Type = DeliveryEventType.NotAcceptedTransient,
            OccurredAt = BaseTime,
            ObservedAt = BaseTime.AddSeconds(1),
            ProvenanceClass = DeliveryProvenanceClass.ServerObserved,
            SourceNamespace = "local:submission",
            SourceEventId = "sub-transient-001",
            Quarantined = false
        };

        var laterAccepted = new DeliveryEvent
        {
            EventId = "evt-sub-accepted-002",
            TenantId = TenantId,
            MessageId = seeded.MessageId.ToString(),
            RecipientId = seeded.RecipientId.ToString(),
            AttemptId = acceptedAttemptId,
            RouteVersionId = RouteVersionId,
            Type = DeliveryEventType.AcceptedByTransport,
            OccurredAt = BaseTime.AddMinutes(2),
            ObservedAt = BaseTime.AddMinutes(2).AddSeconds(1),
            ProvenanceClass = DeliveryProvenanceClass.ServerObserved,
            SourceNamespace = "local:submission",
            SourceEventId = "sub-accepted-002",
            Quarantined = false
        };

        // 1. Apply an older transient state and a later accepted state in the first composition.
        await using (var firstWorker = await LocalCallbackComposition.CreateAsync(_fixture.ConnectionString, CreatePolicy()))
        {
            Assert.Equal(
                CallbackProcessOutcome.Applied,
                (await firstWorker.PersistNormalizedEventAsync(olderTransient, BaseTime.AddSeconds(2))).Outcome);
            Assert.Equal(
                CallbackProcessOutcome.Applied,
                (await firstWorker.PersistNormalizedEventAsync(laterAccepted, BaseTime.AddMinutes(2).AddSeconds(2))).Outcome);

            RecipientProjection initial = Assert.Single(firstWorker.ProjectMessage(seeded.MessageId).Recipients);
            Assert.Equal(SendAttemptStatus.AcceptedByTransport, initial.Status);
            Assert.Equal(acceptedAttemptId, initial.LastAttemptId);
        }

        Assert.Equal(2, await CountDeliveryEventsAsync());

        // 2. Dispose and recreate composition against the same disposable database.
        await using (var restartedWorker = await LocalCallbackComposition.CreateAsync(_fixture.ConnectionString, CreatePolicy()))
        {
            // Replay the older transient event: one durable effect, no rollback.
            CallbackProcessResult olderReplay = await restartedWorker.PersistNormalizedEventAsync(
                olderTransient with { EventId = "evt-sub-transient-001-replay" },
                BaseTime.AddMinutes(3));

            Assert.Equal(CallbackProcessOutcome.Duplicate, olderReplay.Outcome);
            Assert.Equal(2, await CountDeliveryEventsAsync());

            RecipientProjection afterOlderReplay = Assert.Single(restartedWorker.ProjectMessage(seeded.MessageId).Recipients);
            Assert.Equal(SendAttemptStatus.AcceptedByTransport, afterOlderReplay.Status);
            Assert.Equal(acceptedAttemptId, afterOlderReplay.LastAttemptId);

            // An older synthetic callback (Delay occurred at T+1m) also cannot roll back the accepted state.
            var olderDelayEnvelope = CreateEnvelope("cb-evt-delay-older-003");
            var olderDelayRaw = CreateRawFeedback(
                "Delay",
                "cb-evt-delay-older-003",
                seeded,
                occurredAt: BaseTime.AddMinutes(1),
                observedAt: BaseTime.AddMinutes(3).AddSeconds(1));

            CallbackProcessResult olderDelay = await restartedWorker.ProcessSyntheticCallbackAsync(
                olderDelayEnvelope,
                olderDelayRaw,
                BaseTime.AddMinutes(3).AddSeconds(2));

            Assert.Equal(CallbackProcessOutcome.Applied, olderDelay.Outcome);
            RecipientProjection afterOlderDelay = Assert.Single(restartedWorker.ProjectMessage(seeded.MessageId).Recipients);
            Assert.Equal(SendAttemptStatus.AcceptedByTransport, afterOlderDelay.Status);
            Assert.Equal(acceptedAttemptId, afterOlderDelay.LastAttemptId);
            Assert.Single(afterOlderDelay.RemoteFacts);

            // 3. A separate valid subsequent event can still be processed.
            var subsequentEnvelope = CreateEnvelope("cb-evt-delivery-004");
            var subsequentRaw = CreateRawFeedback(
                "Delivery",
                "cb-evt-delivery-004",
                seeded,
                occurredAt: BaseTime.AddMinutes(4),
                observedAt: BaseTime.AddMinutes(4).AddSeconds(1));

            CallbackProcessResult subsequent = await restartedWorker.ProcessSyntheticCallbackAsync(
                subsequentEnvelope,
                subsequentRaw,
                BaseTime.AddMinutes(4).AddSeconds(2));

            Assert.Equal(CallbackProcessOutcome.Applied, subsequent.Outcome);
            Assert.Equal(4, await CountDeliveryEventsAsync());

            RecipientProjection finalProjection = Assert.Single(restartedWorker.ProjectMessage(seeded.MessageId).Recipients);
            Assert.Equal(SendAttemptStatus.AcceptedByTransport, finalProjection.Status);
            Assert.True(finalProjection.HasRemoteAcceptance);
            Assert.Equal(2, finalProjection.RemoteFacts.Count);
        }
    }

    private static TrustedSesSourcePolicy CreatePolicy() => new(
        AccountId,
        Region,
        TopicArn,
        QueueArn,
        SourceNamespace);

    private static SyntheticSnsSqsEnvelope CreateEnvelope(string sourceEventId) => new(
        AccountId,
        Region,
        TopicArn,
        QueueArn,
        sourceEventId,
        SignatureFixture,
        IsAuthenticatedFixture: true);

    private static SesRawFeedbackEvent CreateRawFeedback(
        string eventType,
        string sourceEventId,
        SeededMessage seeded,
        DateTimeOffset occurredAt,
        DateTimeOffset observedAt) => new(
        EventType: eventType,
        SourceNamespace: SourceNamespace,
        SourceEventId: sourceEventId,
        ProviderMessageId: null,
        Tags: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [SesEventNormalizer.TenantTagKey] = TenantId,
            [SesEventNormalizer.MessageTagKey] = seeded.MessageId.ToString(),
            [SesEventNormalizer.RecipientTagKey] = seeded.RecipientId.ToString(),
            [SesEventNormalizer.RouteVersionTagKey] = RouteVersionId
        },
        OccurredAt: occurredAt,
        ObservedAt: observedAt,
        SourceTrusted: true);

    private async Task<SeededMessage> SeedMessageAndRecipientAsync()
    {
        var messageId = Guid.NewGuid();
        var recipientId = Guid.NewGuid();

        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO mailer_messages (
                id, tenant_id, app_id, stream_id, template_id,
                template_version, content_hash, variables, expires_at, created_at
            )
            VALUES (
                @messageId, @tenantId, @appId, @streamId, 'welcome',
                1, @contentHash, '{}', @expiresAt, @createdAt
            );

            INSERT INTO mailer_recipients (
                id, message_id, sequence, address, created_at
            )
            VALUES (
                @recipientId, @messageId, 0, 'recipient@example.invalid', @createdAt
            );
            """,
            connection);
        command.Parameters.AddWithValue("messageId", messageId);
        command.Parameters.AddWithValue("tenantId", TenantId);
        command.Parameters.AddWithValue("appId", AppId);
        command.Parameters.AddWithValue("streamId", StreamId);
        command.Parameters.AddWithValue("contentHash", new string('a', 64));
        command.Parameters.AddWithValue("expiresAt", BaseTime.AddDays(1));
        command.Parameters.AddWithValue("recipientId", recipientId);
        command.Parameters.AddWithValue("createdAt", BaseTime);
        await command.ExecuteNonQueryAsync();

        return new SeededMessage(messageId, recipientId);
    }

    private async Task<bool> TableExistsAsync(string tableName)
    {
        long count = await _fixture.ScalarAsync<long>(
            $"SELECT count(*) FROM information_schema.tables WHERE table_schema = current_schema() AND table_name = '{tableName}'");
        return count > 0;
    }

    private Task<long> CountDeliveryEventsAsync() =>
        _fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_delivery_events;");

    private sealed record SeededMessage(Guid MessageId, Guid RecipientId);

    private enum CallbackProcessOutcome
    {
        Applied,
        Duplicate,
        Suppressed
    }

    private sealed record CallbackProcessResult(CallbackProcessOutcome Outcome, DeliveryEvent? Event);

    private sealed class LocalCallbackComposition : IAsyncDisposable
    {
        private readonly string _connectionString;
        private readonly TrustedSesSource _source;
        private readonly EventLedger _ledger;

        private LocalCallbackComposition(string connectionString, TrustedSesSource source, EventLedger ledger)
        {
            _connectionString = connectionString;
            _source = source;
            _ledger = ledger;
        }

        public static async Task<LocalCallbackComposition> CreateAsync(
            string connectionString,
            TrustedSesSourcePolicy policy,
            CancellationToken cancellationToken = default)
        {
            var source = new TrustedSesSource(policy, new InMemorySyntheticReplayGuard());

            await using var context = CreateContext(connectionString);
            List<DeliveryEventRow> existingRows = await context.Events
                .AsNoTracking()
                .OrderBy(row => row.CreatedAt)
                .ThenBy(row => row.Id)
                .ToListAsync(cancellationToken);

            var ledger = new EventLedger(existingRows.Select(row => row.ToDeliveryEvent()));
            return new LocalCallbackComposition(connectionString, source, ledger);
        }

        public async Task<CallbackProcessResult> ProcessSyntheticCallbackAsync(
            SyntheticSnsSqsEnvelope envelope,
            SesRawFeedbackEvent rawEvent,
            DateTimeOffset recordedAt,
            CancellationToken cancellationToken = default)
        {
            SourceAuthResult auth = _source.Authenticate(envelope);
            SesRawFeedbackEvent effectiveRaw = rawEvent with
            {
                SourceTrusted = auth.IsTrusted,
                UntrustedReason = auth.QuarantineReason,
                SourceNamespace = auth.SourceNamespace ?? rawEvent.SourceNamespace
            };

            DeliveryEvent? normalized = SesEventNormalizer.Normalize(effectiveRaw);
            if (normalized is null)
            {
                return new CallbackProcessResult(CallbackProcessOutcome.Suppressed, null);
            }

            return await PersistNormalizedEventAsync(normalized, recordedAt, cancellationToken);
        }

        public async Task<CallbackProcessResult> PersistNormalizedEventAsync(
            DeliveryEvent deliveryEvent,
            DateTimeOffset recordedAt,
            CancellationToken cancellationToken = default)
        {
            DeliveryEventRow row = DeliveryEventRow.CreateRow(deliveryEvent, recordedAt);

            await using var context = CreateContext(_connectionString);
            context.Events.Add(row);

            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg &&
                                               pg.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                return new CallbackProcessResult(CallbackProcessOutcome.Duplicate, deliveryEvent);
            }

            EventAppendResult appended = _ledger.Append(deliveryEvent);
            return appended.Duplicate
                ? new CallbackProcessResult(CallbackProcessOutcome.Duplicate, deliveryEvent)
                : new CallbackProcessResult(CallbackProcessOutcome.Applied, deliveryEvent);
        }

        public MessageProjection ProjectMessage(Guid messageId)
        {
            string target = messageId.ToString();
            List<DeliveryEvent> messageEvents = _ledger.Snapshot()
                .Where(e => string.Equals(e.MessageId, target, StringComparison.Ordinal))
                .ToList();

            return StatusProjector.Project(messageEvents);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static CallbackEventDbContext CreateContext(string connectionString) =>
            new(new DbContextOptionsBuilder<CallbackEventDbContext>()
                .UseNpgsql(connectionString)
                .Options);
    }

    private sealed class CallbackEventDbContext : DbContext
    {
        public CallbackEventDbContext(DbContextOptions<CallbackEventDbContext> options) : base(options)
        {
        }

        public DbSet<DeliveryEventRow> Events => Set<DeliveryEventRow>();

        protected override void OnModelCreating(ModelBuilder builder)
        {
            TenancyMapping.Apply(builder);
            MessageMapping.Apply(builder);
            EventMapping.Apply(builder);
        }
    }
}
