using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Dispatch;
using Mailer.Contracts;
using Mailer.Domain.Consent;
using Mailer.Domain.Suppression;
using Mailer.Domain.Tenancy;
using Mailer.Feedback.Worker;
using Mailer.Persistence.PostgreSql;
using Mailer.Transport.Ses;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused tests for MLR-0268: validates atomic suppression persistence on confirmed SES
/// complaints and permanent bounces, no suppression on transient/undetermined bounces,
/// preservation of stronger suppression, consent, and original routing, rejection of
/// malformed/foreign/untrusted/unmatched events without PII logging, recovery after
/// failure between writes, replay idempotency, cross-tenant collisions, and normalized
/// Reject/Send handling.
/// </summary>
public sealed class SesFeedbackSuppressionTests : IClassFixture<IntakeMigrationFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 28, 18, 0, 0, TimeSpan.Zero);

    private const string Region = "ap-south-1";
    private const string AccountId = "123456789012";
    private const string QueueUrl = $"https://sqs.{Region}.amazonaws.com/{AccountId}/visionscan-ses-feedback";
    private const string TopicArn = $"arn:aws:sns:{Region}:{AccountId}:visionscan-ses-events";
    private const string ConfigSet = "visionscan-transactional";
    private const string TenantId = "acme";
    private const string OtherTenantId = "globex";
    private const string AppId = "billing";
    private const string StreamId = "transactional";
    private const string RouteVersionId = "route-ses-feedback-v1";
    private const string HandoffNamespace = "mailer:handoff:ses";
    private const string CallbackNamespace = "mailer:callback:ses";
    private const string RecipientAddress = "victim@example.invalid";

    private readonly IntakeMigrationFixture _fixture;

    public SesFeedbackSuppressionTests(IntakeMigrationFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await _fixture.ResetAsync();

        if (!await TableExistsAsync("mailer_attempt_leases"))
        {
            await _fixture.ExecuteAsync(_fixture.ReadMigration("005_attempt_lease.sql"));
        }

        if (!await TableExistsAsync("mailer_delivery_events"))
        {
            await _fixture.ExecuteAsync(_fixture.ReadMigration("007_events.sql"));
        }

        if (!await TableExistsAsync("mailer_suppressions"))
        {
            await _fixture.ExecuteAsync(_fixture.ReadMigration("008_suppression.sql"));
        }

        if (!await TableExistsAsync("mailer_consents"))
        {
            await _fixture.ExecuteAsync(_fixture.ReadMigration("011_consent.sql"));
        }

        await _fixture.ExecuteAsync("TRUNCATE TABLE mailer_delivery_events, mailer_attempt_leases, mailer_suppressions, mailer_consents;");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Confirmed_Complaint_And_Permanent_Bounce_Persist_Event_And_Scoped_Suppression_Before_Ack()
    {
        SesFeedbackWorkerOptions options = SesFeedbackWorkerOptions.Parse(CreateSettings());
        SeededAttempt complaintSeed = await SeedAuthoritativeHandoffAsync(options, TenantId, RecipientAddress);
        SeededAttempt bounceSeed = await SeedAuthoritativeHandoffAsync(options, TenantId, "bounced@example.invalid");

        long suppressionsAtAck = -1;
        long callbacksAtAck = -1;
        var queue = new InMemoryFeedbackQueue();
        queue.OnAcknowledge = async _ =>
        {
            callbacksAtAck = await _fixture.ScalarAsync<long>(
                "SELECT count(*) FROM mailer_delivery_events WHERE provenance_class = 1;");
            suppressionsAtAck = await _fixture.ScalarAsync<long>(
                "SELECT count(*) FROM mailer_suppressions;");
        };

        string complaintPayload = CreateSnsEnvelope(
            "sns-complaint-001",
            TopicArn,
            CreateComplaintEventJson(complaintSeed, RecipientAddress));

        string permBouncePayload = CreateSnsEnvelope(
            "sns-perm-bounce-001",
            TopicArn,
            CreateBounceEventJson(bounceSeed, "bounced@example.invalid", "Permanent", "NoEmail"));

        var worker = new SesFeedbackWorker(
            options,
            queue,
            () => PostgresSesFeedbackPersistence.Create(options, new FixedClock(BaseTime.AddSeconds(10))),
            new FixedClock(BaseTime.AddSeconds(10)));

        SesFeedbackMessageOutcome complaintOutcome = await worker.ProcessMessageAsync(
            new SesFeedbackQueueMessage("sqs-cmp-1", "rh-cmp-1", complaintPayload, 1),
            CancellationToken.None);
        Assert.Equal(SesFeedbackMessageOutcome.RecordedAcknowledged, complaintOutcome);
        Assert.Equal(1, callbacksAtAck);
        Assert.Equal(1, suppressionsAtAck);

        SesFeedbackMessageOutcome bounceOutcome = await worker.ProcessMessageAsync(
            new SesFeedbackQueueMessage("sqs-bnc-1", "rh-bnc-1", permBouncePayload, 1),
            CancellationToken.None);
        Assert.Equal(SesFeedbackMessageOutcome.RecordedAcknowledged, bounceOutcome);
        Assert.Equal(2, callbacksAtAck);
        Assert.Equal(2, suppressionsAtAck);
        Assert.Equal(["rh-cmp-1", "rh-bnc-1"], queue.AcknowledgedHandles);

        await using var dbContext = CreateDbContext();
        var suppressionStore = new SuppressionStore(dbContext);
        var scope = Scope.Create(
            Domain.Tenancy.TenantId.Create(TenantId),
            Domain.Tenancy.AppId.Create(AppId),
            Domain.Tenancy.StreamId.Create(StreamId));

        SuppressionDecision complaintDecision = await suppressionStore.IsSuppressedAsync(scope, RecipientAddress);
        Assert.True(complaintDecision.IsSuppressed);
        Assert.Equal(SuppressionReason.Complaint, Assert.Single(complaintDecision.Matches).Reason);
        Assert.True(SuppressionPolicy.Evaluate(scope, RecipientAddress, complaintDecision.Matches).IsBlocked);

        SuppressionDecision bounceDecision = await suppressionStore.IsSuppressedAsync(scope, "bounced@example.invalid");
        Assert.True(bounceDecision.IsSuppressed);
        Assert.Equal(SuppressionReason.InvalidRecipient, Assert.Single(bounceDecision.Matches).Reason);
        Assert.True(SuppressionPolicy.Evaluate(scope, "bounced@example.invalid", bounceDecision.Matches).IsBlocked);
    }

    [Fact]
    public async Task Transient_And_Undetermined_Bounces_Record_Event_Without_Suppression()
    {
        SesFeedbackWorkerOptions options = SesFeedbackWorkerOptions.Parse(CreateSettings());
        SeededAttempt transientSeed = await SeedAuthoritativeHandoffAsync(options, TenantId, "transient@example.invalid");
        SeededAttempt undeterminedSeed = await SeedAuthoritativeHandoffAsync(options, TenantId, "undetermined@example.invalid");

        var queue = new InMemoryFeedbackQueue();
        var worker = new SesFeedbackWorker(
            options,
            queue,
            () => PostgresSesFeedbackPersistence.Create(options, new FixedClock(BaseTime.AddSeconds(10))),
            new FixedClock(BaseTime.AddSeconds(10)));

        string transientPayload = CreateSnsEnvelope(
            "sns-transient-001",
            TopicArn,
            CreateBounceEventJson(transientSeed, "transient@example.invalid", "Transient", "MailboxFull"));
        string undeterminedPayload = CreateSnsEnvelope(
            "sns-undetermined-001",
            TopicArn,
            CreateBounceEventJson(undeterminedSeed, "undetermined@example.invalid", "Undetermined", "General"));

        Assert.Equal(
            SesFeedbackMessageOutcome.RecordedAcknowledged,
            await worker.ProcessMessageAsync(new SesFeedbackQueueMessage("sqs-t1", "rh-t1", transientPayload, 1), CancellationToken.None));
        Assert.Equal(
            SesFeedbackMessageOutcome.RecordedAcknowledged,
            await worker.ProcessMessageAsync(new SesFeedbackQueueMessage("sqs-u1", "rh-u1", undeterminedPayload, 1), CancellationToken.None));

        Assert.Equal(["rh-t1", "rh-u1"], queue.AcknowledgedHandles);
        Assert.Equal(2, await _fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_delivery_events WHERE provenance_class = 1;"));
        Assert.Equal(0, await _fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_suppressions;"));
    }

    [Fact]
    public async Task Preserves_Stronger_Suppression_Existing_Consent_And_Original_Routing()
    {
        SesFeedbackWorkerOptions options = SesFeedbackWorkerOptions.Parse(CreateSettings());
        SeededAttempt seeded = await SeedAuthoritativeHandoffAsync(options, TenantId, RecipientAddress);

        await using (var setupContext = CreateDbContext())
        {
            var suppressionStore = new SuppressionStore(setupContext);
            SuppressionWriteResult globalWrite = await suppressionStore.RecordAsync(
                SuppressionRecord.CreateGlobal(RecipientAddress, SuppressionReason.Complaint, BaseTime.AddMinutes(-10)));
            Assert.Equal(SuppressionWriteStatus.Recorded, globalWrite.Status);

            var consentStore = new ConsentStore(setupContext);
            ConsentWriteResult consentWrite = await consentStore.RecordConsentAsync(ConsentRecord.Grant(
                Scope.Create(
                    Domain.Tenancy.TenantId.Create(TenantId),
                    Domain.Tenancy.AppId.Create(AppId),
                    Domain.Tenancy.StreamId.Create(StreamId)),
                RecipientAddress,
                "transactional_updates",
                version: 1,
                ConsentSourceKind.ExplicitOptIn,
                "consent-ref-1",
                BaseTime.AddMinutes(-5)));
            Assert.Equal(ConsentWriteStatus.Recorded, consentWrite.Status);
        }

        var queue = new InMemoryFeedbackQueue();
        var worker = new SesFeedbackWorker(
            options,
            queue,
            () => PostgresSesFeedbackPersistence.Create(options, new FixedClock(BaseTime.AddSeconds(10))),
            new FixedClock(BaseTime.AddSeconds(10)));

        string permBouncePayload = CreateSnsEnvelope(
            "sns-perm-preserve-001",
            TopicArn,
            CreateBounceEventJson(seeded, RecipientAddress, "Permanent", "General"));

        SesFeedbackMessageOutcome outcome = await worker.ProcessMessageAsync(
            new SesFeedbackQueueMessage("sqs-pres-1", "rh-pres-1", permBouncePayload, 1),
            CancellationToken.None);
        Assert.Equal(SesFeedbackMessageOutcome.RecordedAcknowledged, outcome);

        await using var verifyContext = CreateDbContext();
        var verifySuppression = new SuppressionStore(verifyContext);
        var scope = Scope.Create(
            Domain.Tenancy.TenantId.Create(TenantId),
            Domain.Tenancy.AppId.Create(AppId),
            Domain.Tenancy.StreamId.Create(StreamId));

        SuppressionDecision decision = await verifySuppression.IsSuppressedAsync(scope, RecipientAddress);
        Assert.True(decision.IsSuppressed);
        Assert.Contains(decision.Matches, m => m.ScopeKind == SuppressionScopeKind.Global && m.Reason == SuppressionReason.Complaint);
        Assert.Contains(decision.Matches, m => m.ScopeKind == SuppressionScopeKind.Stream && m.Reason == SuppressionReason.InvalidRecipient);

        long consentCount = await _fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_consents WHERE status = 'granted';");
        Assert.Equal(1, consentCount);

        long routedEventCount = await _fixture.ScalarAsync<long>(
            $"SELECT count(*) FROM mailer_delivery_events WHERE route_version_id = '{RouteVersionId}' AND provenance_class = 1;");
        Assert.Equal(1, routedEventCount);
    }

    [Fact]
    public async Task Malformed_Foreign_Untrusted_And_Unmatched_Events_Never_Change_Suppression_Or_Log_Pii()
    {
        SesFeedbackWorkerOptions options = SesFeedbackWorkerOptions.Parse(CreateSettings());
        var queue = new InMemoryFeedbackQueue();
        var logs = new List<string>();
        var worker = new SesFeedbackWorker(
            options,
            queue,
            () => PostgresSesFeedbackPersistence.Create(options, new FixedClock(BaseTime.AddSeconds(10))),
            new FixedClock(BaseTime.AddSeconds(10)),
            logs.Add);

        const string piiAddress = "sensitive-person@example.invalid";

        // Malformed envelope
        Assert.Equal(
            SesFeedbackMessageOutcome.RejectedUnacknowledged,
            await worker.ProcessMessageAsync(new SesFeedbackQueueMessage("sqs-mal", "rh-secret-1", "{bad-json", 1), CancellationToken.None));

        // Untrusted topic
        string wrongTopic = CreateSnsEnvelope(
            "sns-wrong-topic",
            $"arn:aws:sns:{Region}:{AccountId}:untrusted-topic",
            CreateComplaintEventJson(new SeededAttempt(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()), piiAddress));
        Assert.Equal(
            SesFeedbackMessageOutcome.RejectedUnacknowledged,
            await worker.ProcessMessageAsync(new SesFeedbackQueueMessage("sqs-top", "rh-secret-2", wrongTopic, 1), CancellationToken.None));

        // Foreign tenant
        string foreignTenant = CreateSnsEnvelope(
            "sns-foreign-tenant",
            TopicArn,
            CreateComplaintEventJson(
                new SeededAttempt(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()),
                piiAddress,
                tenantId: OtherTenantId));
        Assert.Equal(
            SesFeedbackMessageOutcome.ScopeMismatchUnacknowledged,
            await worker.ProcessMessageAsync(new SesFeedbackQueueMessage("sqs-for", "rh-secret-3", foreignTenant, 1), CancellationToken.None));

        // Unmatched correlation
        string unmatched = CreateSnsEnvelope(
            "sns-unmatched-cmp",
            TopicArn,
            CreateComplaintEventJson(new SeededAttempt(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()), piiAddress));
        Assert.Equal(
            SesFeedbackMessageOutcome.UnmatchedUnacknowledged,
            await worker.ProcessMessageAsync(new SesFeedbackQueueMessage("sqs-unm", "rh-secret-4", unmatched, 1), CancellationToken.None));

        Assert.Empty(queue.AcknowledgedHandles);
        Assert.Equal(0, await _fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_suppressions;"));
        Assert.Equal(0, await _fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_delivery_events;"));
        Assert.All(logs, entry =>
        {
            Assert.DoesNotContain(piiAddress, entry, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("rh-secret-", entry, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public async Task Failure_Between_Writes_Rolls_Back_Atomically_And_Recovers_Idempotently_On_Retry()
    {
        SesFeedbackWorkerOptions options = SesFeedbackWorkerOptions.Parse(CreateSettings());
        SeededAttempt seeded = await SeedAuthoritativeHandoffAsync(options, TenantId, RecipientAddress);
        string complaintPayload = CreateSnsEnvelope(
            "sns-crash-recovery-001",
            TopicArn,
            CreateComplaintEventJson(seeded, RecipientAddress));

        // Case 1: Simulated crash inside persistence transaction rolls back both event and suppression.
        var queue = new InMemoryFeedbackQueue();
        int attempt = 0;
        var worker = new SesFeedbackWorker(
            options,
            queue,
            () =>
            {
                attempt++;
                var inner = PostgresSesFeedbackPersistence.Create(options, new FixedClock(BaseTime.AddSeconds(10)));
                return attempt == 1 ? new FailingBeforeCommitPersistence(inner) : inner;
            },
            new FixedClock(BaseTime.AddSeconds(10)));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            worker.ProcessMessageAsync(new SesFeedbackQueueMessage("sqs-crash-1", "rh-crash-1", complaintPayload, 1), CancellationToken.None));

        Assert.Empty(queue.AcknowledgedHandles);
        Assert.Equal(0, await _fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_delivery_events WHERE provenance_class = 1;"));
        Assert.Equal(0, await _fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_suppressions;"));

        // Retry succeeds atomically.
        SesFeedbackMessageOutcome retryOutcome = await worker.ProcessMessageAsync(
            new SesFeedbackQueueMessage("sqs-crash-1", "rh-crash-1", complaintPayload, 2),
            CancellationToken.None);
        Assert.Equal(SesFeedbackMessageOutcome.RecordedAcknowledged, retryOutcome);
        Assert.Equal(["rh-crash-1"], queue.AcknowledgedHandles);
        Assert.Equal(1, await _fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_delivery_events WHERE provenance_class = 1;"));
        Assert.Equal(1, await _fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_suppressions;"));

        // Case 2: Recovery if event was previously persisted without suppression (partial write before crash).
        SeededAttempt partialSeed = await SeedAuthoritativeHandoffAsync(options, TenantId, "partial@example.invalid");
        string partialPayload = CreateSnsEnvelope(
            "sns-partial-002",
            TopicArn,
            CreateBounceEventJson(partialSeed, "partial@example.invalid", "Permanent", "NoEmail"));

        await using (var partialContext = CreateDbContext())
        {
            var store = new CallbackCorrelationStore(
                partialContext,
                options.CreateRouteVersion(),
                HandoffNamespace,
                CallbackNamespace,
                new FixedClock(BaseTime.AddSeconds(10)));
            var reader = new SesSnsNotificationReader(options.CreateReaderOptions());
            DeliveryEvent ev = reader.Read(partialPayload, BaseTime.AddSeconds(10)).NormalizedEvent!;
            Assert.Equal(CallbackWriteStatus.Recorded, await store.RecordCallbackAsync(ev));
        }

        Assert.Equal(1, await _fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_suppressions;"));

        SesFeedbackMessageOutcome recoveredOutcome = await worker.ProcessMessageAsync(
            new SesFeedbackQueueMessage("sqs-partial-2", "rh-partial-2", partialPayload, 1),
            CancellationToken.None);
        Assert.Equal(SesFeedbackMessageOutcome.DuplicateAcknowledged, recoveredOutcome);
        Assert.Equal(2, await _fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_suppressions;"));
    }

    [Fact]
    public async Task Replay_After_Restart_Is_Idempotent_For_Event_And_Suppression()
    {
        SesFeedbackWorkerOptions options = SesFeedbackWorkerOptions.Parse(CreateSettings());
        SeededAttempt seeded = await SeedAuthoritativeHandoffAsync(options, TenantId, RecipientAddress);
        string payload = CreateSnsEnvelope(
            "sns-replay-cmp-001",
            TopicArn,
            CreateComplaintEventJson(seeded, RecipientAddress));

        var firstQueue = new InMemoryFeedbackQueue();
        var firstWorker = new SesFeedbackWorker(
            options,
            firstQueue,
            () => PostgresSesFeedbackPersistence.Create(options, new FixedClock(BaseTime.AddSeconds(10))),
            new FixedClock(BaseTime.AddSeconds(10)));

        Assert.Equal(
            SesFeedbackMessageOutcome.RecordedAcknowledged,
            await firstWorker.ProcessMessageAsync(new SesFeedbackQueueMessage("sqs-r1", "rh-r1", payload, 1), CancellationToken.None));

        var restartedQueue = new InMemoryFeedbackQueue();
        var restartedWorker = new SesFeedbackWorker(
            options,
            restartedQueue,
            () => PostgresSesFeedbackPersistence.Create(options, new FixedClock(BaseTime.AddMinutes(5))),
            new FixedClock(BaseTime.AddMinutes(5)));

        Assert.Equal(
            SesFeedbackMessageOutcome.DuplicateAcknowledged,
            await restartedWorker.ProcessMessageAsync(new SesFeedbackQueueMessage("sqs-r2", "rh-r2", payload, 2), CancellationToken.None));

        Assert.Equal(["rh-r2"], restartedQueue.AcknowledgedHandles);
        Assert.Equal(1, await _fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_delivery_events WHERE provenance_class = 1;"));
        Assert.Equal(1, await _fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_suppressions;"));
    }

    [Fact]
    public async Task Cross_Tenant_Collision_Does_Not_Overwrite_Or_Leak_Suppression()
    {
        SesFeedbackWorkerOptions tenantAOptions = SesFeedbackWorkerOptions.Parse(CreateSettings(TenantId));
        SesFeedbackWorkerOptions tenantBOptions = SesFeedbackWorkerOptions.Parse(CreateSettings(OtherTenantId));

        SeededAttempt seedA = await SeedAuthoritativeHandoffAsync(tenantAOptions, TenantId, "shared@example.invalid");
        SeededAttempt seedB = await SeedAuthoritativeHandoffAsync(tenantBOptions, OtherTenantId, "shared@example.invalid");

        var queueA = new InMemoryFeedbackQueue();
        var workerA = new SesFeedbackWorker(
            tenantAOptions,
            queueA,
            () => PostgresSesFeedbackPersistence.Create(tenantAOptions, new FixedClock(BaseTime.AddSeconds(10))),
            new FixedClock(BaseTime.AddSeconds(10)));

        string payloadA = CreateSnsEnvelope(
            "sns-colliding-id",
            TopicArn,
            CreateComplaintEventJson(seedA, "shared@example.invalid", tenantId: TenantId));

        Assert.Equal(
            SesFeedbackMessageOutcome.RecordedAcknowledged,
            await workerA.ProcessMessageAsync(new SesFeedbackQueueMessage("sqs-a", "rh-a", payloadA, 1), CancellationToken.None));

        var queueB = new InMemoryFeedbackQueue();
        var workerB = new SesFeedbackWorker(
            tenantBOptions,
            queueB,
            () => PostgresSesFeedbackPersistence.Create(tenantBOptions, new FixedClock(BaseTime.AddSeconds(15))),
            new FixedClock(BaseTime.AddSeconds(15)));

        string collidingPayloadB = CreateSnsEnvelope(
            "sns-colliding-id",
            TopicArn,
            CreateComplaintEventJson(seedB, "shared@example.invalid", tenantId: OtherTenantId));

        SesFeedbackMessageOutcome collisionOutcome = await workerB.ProcessMessageAsync(
            new SesFeedbackQueueMessage("sqs-b", "rh-b", collidingPayloadB, 1),
            CancellationToken.None);

        Assert.Equal(SesFeedbackMessageOutcome.PersistRejectedUnacknowledged, collisionOutcome);
        Assert.Empty(queueB.AcknowledgedHandles);
        Assert.Equal(1, await _fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_suppressions;"));

        await using var verifyContext = CreateDbContext();
        var suppressionStore = new SuppressionStore(verifyContext);
        Assert.True((await suppressionStore.IsSuppressedAsync(
            Scope.Create(Domain.Tenancy.TenantId.Create(TenantId), Domain.Tenancy.AppId.Create(AppId), Domain.Tenancy.StreamId.Create(StreamId)),
            "shared@example.invalid")).IsSuppressed);
        Assert.False((await suppressionStore.IsSuppressedAsync(
            Scope.Create(Domain.Tenancy.TenantId.Create(OtherTenantId), Domain.Tenancy.AppId.Create(AppId), Domain.Tenancy.StreamId.Create(StreamId)),
            "shared@example.invalid")).IsSuppressed);
    }

    [Fact]
    public async Task Normalized_Reject_And_Send_Follow_Ledger_Contract_Without_Suppressing()
    {
        SesFeedbackWorkerOptions options = SesFeedbackWorkerOptions.Parse(CreateSettings());
        SeededAttempt seeded = await SeedAuthoritativeHandoffAsync(options, TenantId, RecipientAddress);

        var queue = new InMemoryFeedbackQueue();
        var worker = new SesFeedbackWorker(
            options,
            queue,
            () => PostgresSesFeedbackPersistence.Create(options, new FixedClock(BaseTime.AddSeconds(10))),
            new FixedClock(BaseTime.AddSeconds(10)));

        string sendPayload = CreateSnsEnvelope(
            "sns-send-001",
            TopicArn,
            CreateSimpleEventJson("Send", seeded, RecipientAddress));
        Assert.Equal(
            SesFeedbackMessageOutcome.SendIgnoredAcknowledged,
            await worker.ProcessMessageAsync(new SesFeedbackQueueMessage("sqs-send", "rh-send", sendPayload, 1), CancellationToken.None));

        string rejectPayload = CreateSnsEnvelope(
            "sns-reject-001",
            TopicArn,
            CreateSimpleEventJson("Reject", seeded, RecipientAddress));
        Assert.Equal(
            SesFeedbackMessageOutcome.PersistRejectedUnacknowledged,
            await worker.ProcessMessageAsync(new SesFeedbackQueueMessage("sqs-reject", "rh-reject", rejectPayload, 1), CancellationToken.None));

        Assert.Equal(["rh-send"], queue.AcknowledgedHandles);
        Assert.Equal(0, await _fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_delivery_events WHERE provenance_class = 1;"));
        Assert.Equal(0, await _fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_suppressions;"));
    }

    private MailerDbContext CreateDbContext() => new(
        new DbContextOptionsBuilder<MailerDbContext>()
            .UseNpgsql(_fixture.ConnectionString)
            .Options);

    private Dictionary<string, string?> CreateSettings(string tenantId = TenantId) => new(StringComparer.Ordinal)
    {
        ["Mailer:Feedback:RuntimeMode"] = "Local",
        ["Mailer:Feedback:Region"] = Region,
        ["Mailer:Feedback:QueueUrl"] = QueueUrl,
        ["Mailer:Feedback:TopicArn"] = TopicArn,
        ["Mailer:Feedback:ConfigurationSet"] = ConfigSet,
        ["Mailer:Feedback:TenantId"] = tenantId,
        ["Mailer:Feedback:AppId"] = AppId,
        ["Mailer:Feedback:StreamId"] = StreamId,
        ["Mailer:Feedback:RouteVersionId"] = RouteVersionId,
        ["Mailer:Feedback:HandoffNamespace"] = HandoffNamespace,
        ["Mailer:Feedback:CallbackNamespace"] = CallbackNamespace,
        ["Mailer:Feedback:ConnectionString"] = _fixture.ConnectionString
    };

    private async Task<SeededAttempt> SeedAuthoritativeHandoffAsync(
        SesFeedbackWorkerOptions options,
        string tenantId,
        string recipientAddress)
    {
        var messageId = Guid.NewGuid();
        var recipientId = Guid.NewGuid();
        var attemptId = Guid.NewGuid();

        await using (var connection = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var cmd = new NpgsqlCommand("""
                INSERT INTO mailer_tenants (tenant_id, created_at)
                VALUES (@tenantId, @createdAt)
                ON CONFLICT (tenant_id) DO NOTHING;

                INSERT INTO mailer_applications (tenant_id, app_id, created_at)
                VALUES (@tenantId, @appId, @createdAt)
                ON CONFLICT (tenant_id, app_id) DO NOTHING;

                INSERT INTO mailer_streams (tenant_id, app_id, stream_id, created_at)
                VALUES (@tenantId, @appId, @streamId, @createdAt)
                ON CONFLICT (tenant_id, app_id, stream_id) DO NOTHING;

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
                    @recipientId, @messageId, 0, @address, @createdAt
                );

                INSERT INTO mailer_attempt_leases (
                    attempt_id, fence, lease_owner, claimed_at, lease_expires_at,
                    state, completed_at, terminal_outcome
                )
                VALUES (
                    @attemptId, 1, 'worker-fixture', @createdAt, @expiresAt,
                    1, @createdAt, 0
                );
                """, connection);

            cmd.Parameters.AddWithValue("messageId", messageId);
            cmd.Parameters.AddWithValue("tenantId", tenantId);
            cmd.Parameters.AddWithValue("appId", AppId);
            cmd.Parameters.AddWithValue("streamId", StreamId);
            cmd.Parameters.AddWithValue("contentHash", new string('a', 64));
            cmd.Parameters.AddWithValue("expiresAt", BaseTime.AddDays(1));
            cmd.Parameters.AddWithValue("recipientId", recipientId);
            cmd.Parameters.AddWithValue("address", recipientAddress);
            cmd.Parameters.AddWithValue("attemptId", attemptId);
            cmd.Parameters.AddWithValue("createdAt", BaseTime);
            await cmd.ExecuteNonQueryAsync();
        }

        await using var dbContext = CreateDbContext();
        var store = new CallbackCorrelationStore(
            dbContext,
            options.CreateRouteVersion(),
            HandoffNamespace,
            CallbackNamespace,
            new FixedClock(BaseTime));

        CallbackWriteStatus status = await store.RecordHandoffAsync(new DeliveryEvent
        {
            EventId = $"evt-handoff-{attemptId:N}",
            TenantId = tenantId,
            MessageId = messageId.ToString("D"),
            RecipientId = recipientId.ToString("D"),
            AttemptId = attemptId.ToString("D"),
            RouteVersionId = RouteVersionId,
            Type = DeliveryEventType.AcceptedByTransport,
            OccurredAt = BaseTime,
            ObservedAt = BaseTime,
            ProvenanceClass = DeliveryProvenanceClass.ServerObserved,
            SourceNamespace = HandoffNamespace,
            SourceEventId = $"handoff-{attemptId:N}",
            Quarantined = false
        });

        Assert.Equal(CallbackWriteStatus.Recorded, status);
        return new SeededAttempt(messageId, recipientId, attemptId);
    }

    private async Task<bool> TableExistsAsync(string tableName)
    {
        long count = await _fixture.ScalarAsync<long>(
            $"SELECT count(*) FROM information_schema.tables WHERE table_schema = current_schema() AND table_name = '{tableName}'");
        return count > 0;
    }

    private static string CreateSnsEnvelope(string snsMessageId, string topicArn, string innerSesEventJson) =>
        JsonSerializer.Serialize(new
        {
            Type = "Notification",
            MessageId = snsMessageId,
            TopicArn = topicArn,
            Timestamp = BaseTime.ToString("O"),
            Message = innerSesEventJson
        });

    private static string CreateComplaintEventJson(
        SeededAttempt seeded,
        string recipient,
        string tenantId = TenantId) =>
        JsonSerializer.Serialize(new
        {
            eventType = "Complaint",
            mail = CreateMailObject(seeded, recipient, tenantId),
            complaint = new
            {
                timestamp = BaseTime.AddSeconds(5).ToString("O"),
                complaintFeedbackType = "abuse",
                complainedRecipients = new[] { new { emailAddress = recipient } }
            }
        });

    private static string CreateBounceEventJson(
        SeededAttempt seeded,
        string recipient,
        string bounceType,
        string bounceSubType,
        string tenantId = TenantId) =>
        JsonSerializer.Serialize(new
        {
            eventType = "Bounce",
            mail = CreateMailObject(seeded, recipient, tenantId),
            bounce = new
            {
                timestamp = BaseTime.AddSeconds(5).ToString("O"),
                bounceType,
                bounceSubType,
                bouncedRecipients = new[] { new { emailAddress = recipient } }
            }
        });

    private static string CreateSimpleEventJson(
        string eventType,
        SeededAttempt seeded,
        string recipient,
        string tenantId = TenantId) =>
        JsonSerializer.Serialize(new
        {
            eventType,
            mail = CreateMailObject(seeded, recipient, tenantId),
        });

    private static object CreateMailObject(SeededAttempt seeded, string recipient, string tenantId) => new
    {
        timestamp = BaseTime.ToString("O"),
        messageId = $"ses-msg-{seeded.AttemptId:N}",
        destination = new[] { recipient },
        tags = new Dictionary<string, string[]>
        {
            [SesSnsNotificationReader.ConfigurationSetTagKey] = [ConfigSet],
            [SesEventNormalizer.TenantTagKey] = [tenantId],
            [SesEventNormalizer.MessageTagKey] = [seeded.MessageId.ToString("D")],
            [SesEventNormalizer.RecipientTagKey] = [seeded.RecipientId.ToString("D")],
            [SesEventNormalizer.AttemptTagKey] = [seeded.AttemptId.ToString("D")],
            [SesEventNormalizer.RouteVersionTagKey] = [RouteVersionId],
        }
    };

    private sealed record SeededAttempt(Guid MessageId, Guid RecipientId, Guid AttemptId);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FailingBeforeCommitPersistence(ISesFeedbackPersistence inner) : ISesFeedbackPersistence
    {
        public Task<CallbackWriteStatus> RecordCallbackAsync(DeliveryEvent callback, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Simulated failure between event and suppression writes.");

        public Task<CallbackWriteStatus> RecordCallbackAsync(
            DeliveryEvent callback,
            SuppressionReason? suppressionReason,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Simulated failure between event and suppression writes.");

        public Task<bool> HasAuthoritativeHandoffAsync(
            string tenantId,
            Guid messageId,
            Guid recipientId,
            Guid attemptId,
            string routeVersionId,
            string handoffNamespace,
            CancellationToken cancellationToken) =>
            inner.HasAuthoritativeHandoffAsync(tenantId, messageId, recipientId, attemptId, routeVersionId, handoffNamespace, cancellationToken);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class InMemoryFeedbackQueue : ISesFeedbackQueue
    {
        public List<string> AcknowledgedHandles { get; } = [];
        public Func<string, Task>? OnAcknowledge { get; set; }

        public Task VerifyExclusiveSnsPolicyAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyList<SesFeedbackQueueMessage>> ReceiveAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<SesFeedbackQueueMessage>>([]);

        public async Task AcknowledgeAsync(string receiptHandle, CancellationToken cancellationToken)
        {
            if (OnAcknowledge is not null)
            {
                await OnAcknowledge(receiptHandle).ConfigureAwait(false);
            }

            AcknowledgedHandles.Add(receiptHandle);
        }
    }
}
