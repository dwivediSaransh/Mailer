using System;
using System.Collections.Generic;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Amazon.SQS;
using Amazon.SQS.Model;
using Mailer.Contracts;
using Mailer.Feedback.Worker;
using Mailer.Infrastructure;
using Mailer.Persistence.PostgreSql;
using Mailer.Transport.Ses;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused tests for MLR-0267: validates ECS configuration binding, PostgreSQL TLS enforcement,
/// exclusive SNS queue policy verification, disabled live provider route at release,
/// cancellation, failure after receive, DB commit before SQS acknowledgement, retried
/// acknowledgement, Send-after-handoff ignore, and replay after restart without AWS calls.
/// </summary>
public sealed class SesFeedbackWorkerTests : IClassFixture<IntakeMigrationFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

    private const string Region = "ap-south-1";
    private const string AccountId = "123456789012";
    private const string QueueName = "visionscan-ses-feedback";
    private const string QueueUrl = $"https://sqs.{Region}.amazonaws.com/{AccountId}/{QueueName}";
    private const string QueueArn = $"arn:aws:sqs:{Region}:{AccountId}:{QueueName}";
    private const string TopicArn = $"arn:aws:sns:{Region}:{AccountId}:visionscan-ses-events";
    private const string ConfigSet = "visionscan-transactional";
    private const string TenantId = "acme";
    private const string AppId = "billing";
    private const string StreamId = "transactional";
    private const string RouteVersionId = "route-ses-feedback-v1";
    private const string HandoffNamespace = "mailer:handoff:ses";
    private const string CallbackNamespace = "mailer:callback:ses";

    private readonly IntakeMigrationFixture _fixture;

    public SesFeedbackWorkerTests(IntakeMigrationFixture fixture) => _fixture = fixture;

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

        await _fixture.ExecuteAsync("TRUNCATE TABLE mailer_delivery_events;");
        await _fixture.ExecuteAsync("TRUNCATE TABLE mailer_attempt_leases;");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public void Parse_Rejects_Invalid_Or_Unpinned_Configuration_Before_Clients()
    {
        Dictionary<string, string?> missingQueue = CreateSettings();
        missingQueue.Remove("Mailer:Feedback:QueueUrl");
        Assert.Throws<InvalidOperationException>(() => SesFeedbackWorkerOptions.Parse(missingQueue));

        Dictionary<string, string?> mismatchedRegion = CreateSettings();
        mismatchedRegion["Mailer:Feedback:Region"] = "us-east-1";
        Assert.Throws<InvalidOperationException>(() => SesFeedbackWorkerOptions.Parse(mismatchedRegion));

        Dictionary<string, string?> mismatchedTopicAccount = CreateSettings();
        mismatchedTopicAccount["Mailer:Feedback:TopicArn"] = $"arn:aws:sns:{Region}:999999999999:other-topic";
        Assert.Throws<InvalidOperationException>(() => SesFeedbackWorkerOptions.Parse(mismatchedTopicAccount));

        Dictionary<string, string?> sameNamespaces = CreateSettings();
        sameNamespaces["Mailer:Feedback:CallbackNamespace"] = HandoffNamespace;
        Assert.Throws<InvalidOperationException>(() => SesFeedbackWorkerOptions.Parse(sameNamespaces));

        Dictionary<string, string?> nonTlsRemote = CreateSettings(runtimeMode: "Remote");
        nonTlsRemote["Mailer:Feedback:ConnectionString"] = "Host=db.example.invalid;Database=mailer;Username=mailer;SslMode=Disable";
        Assert.Throws<InvalidOperationException>(() => SesFeedbackWorkerOptions.Parse(nonTlsRemote));

        Dictionary<string, string?> tlsRemote = CreateSettings(runtimeMode: "Remote");
        tlsRemote["Mailer:Feedback:ConnectionString"] = "Host=db.example.invalid;Database=mailer;Username=mailer;SslMode=Require";
        SesFeedbackWorkerOptions parsedRemote = SesFeedbackWorkerOptions.Parse(tlsRemote);
        Assert.Equal(RuntimeMode.Remote, parsedRemote.RuntimeMode);
        Assert.False(parsedRemote.LiveProviderRouteEnabled);
    }

    [Fact]
    public void Parse_Keeps_Live_Provider_Route_Disabled_At_Release()
    {
        SesFeedbackWorkerOptions options = SesFeedbackWorkerOptions.Parse(CreateSettings());

        Assert.False(options.LiveProviderRouteEnabled);
        Assert.Equal(QueueArn, options.ExpectedQueueArn);
        Assert.Equal(AccountId, options.AccountId);
        Assert.Throws<InvalidOperationException>(() => AwsSesFeedbackQueue.CreateDefaultSqsClient(options));

        SesFeedbackWorkerOptions remoteDisabled = SesFeedbackWorkerOptions.Parse(
            CreateSettings(
                runtimeMode: "Remote",
                connectionString: "Host=db.example.invalid;Database=mailer;Username=mailer;SslMode=Require"));
        Assert.False(remoteDisabled.LiveProviderRouteEnabled);
        Assert.Throws<InvalidOperationException>(() => AwsSesFeedbackQueue.CreateDefaultSqsClient(remoteDisabled));
    }

    [Fact]
    public async Task VerifyExclusiveSnsPolicy_Accepts_Pinned_Topic_And_Rejects_Wildcard_Or_Foreign_Policy()
    {
        SesFeedbackWorkerOptions options = SesFeedbackWorkerOptions.Parse(CreateSettings());

        var validSqs = new FakeAmazonSqs(
            QueueArn,
            CreateExclusiveSnsPolicyJson(QueueArn, TopicArn, AccountId));
        var validQueue = new AwsSesFeedbackQueue(validSqs, options);
        await validQueue.VerifyExclusiveSnsPolicyAsync(CancellationToken.None);

        var wrongQueueArnSqs = new FakeAmazonSqs(
            $"arn:aws:sqs:{Region}:{AccountId}:other-queue",
            CreateExclusiveSnsPolicyJson(QueueArn, TopicArn, AccountId));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => new AwsSesFeedbackQueue(wrongQueueArnSqs, options).VerifyExclusiveSnsPolicyAsync(CancellationToken.None));

        var foreignTopicSqs = new FakeAmazonSqs(
            QueueArn,
            CreateExclusiveSnsPolicyJson(QueueArn, $"arn:aws:sns:{Region}:{AccountId}:wrong-topic", AccountId));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => new AwsSesFeedbackQueue(foreignTopicSqs, options).VerifyExclusiveSnsPolicyAsync(CancellationToken.None));

        string wildcardPolicy = """
            {
              "Version": "2012-10-17",
              "Statement": [
                {
                  "Effect": "Allow",
                  "Principal": "*",
                  "Action": "sqs:SendMessage",
                  "Resource": "*"
                }
              ]
            }
            """;
        var wildcardSqs = new FakeAmazonSqs(QueueArn, wildcardPolicy);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => new AwsSesFeedbackQueue(wildcardSqs, options).VerifyExclusiveSnsPolicyAsync(CancellationToken.None));
    }

    [Fact]
    public async Task RunAsync_Exits_Cleanly_On_Cancellation_Without_Acknowledging()
    {
        SesFeedbackWorkerOptions options = SesFeedbackWorkerOptions.Parse(CreateSettings());
        using var cts = new CancellationTokenSource();

        var queue = new InMemoryFeedbackQueue();
        queue.OnReceive = _ =>
        {
            cts.Cancel();
            return [];
        };

        var worker = new SesFeedbackWorker(
            options,
            queue,
            () => PostgresSesFeedbackPersistence.Create(options, new FixedClock(BaseTime.AddSeconds(10))),
            new FixedClock(BaseTime.AddSeconds(10)));

        await worker.RunAsync(cts.Token);

        Assert.True(queue.PolicyVerified);
        Assert.Empty(queue.AcknowledgedHandles);
    }

    [Fact]
    public async Task ProcessMessage_Leaves_Malformed_WrongTopic_And_Unmatched_Events_Unacknowledged()
    {
        SesFeedbackWorkerOptions options = SesFeedbackWorkerOptions.Parse(CreateSettings());
        var queue = new InMemoryFeedbackQueue();
        var worker = new SesFeedbackWorker(
            options,
            queue,
            () => PostgresSesFeedbackPersistence.Create(options, new FixedClock(BaseTime.AddSeconds(10))),
            new FixedClock(BaseTime.AddSeconds(10)));

        SesFeedbackMessageOutcome malformed = await worker.ProcessMessageAsync(
            new SesFeedbackQueueMessage("sqs-1", "rh-1", "{not-json", 1),
            CancellationToken.None);
        Assert.Equal(SesFeedbackMessageOutcome.RejectedUnacknowledged, malformed);

        string wrongTopicPayload = CreateSnsEnvelope(
            "sns-wrong-topic",
            $"arn:aws:sns:{Region}:{AccountId}:other-topic",
            CreateSesEventJson("Delivery", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), RouteVersionId, TenantId, ConfigSet));
        SesFeedbackMessageOutcome wrongTopic = await worker.ProcessMessageAsync(
            new SesFeedbackQueueMessage("sqs-2", "rh-2", wrongTopicPayload, 1),
            CancellationToken.None);
        Assert.Equal(SesFeedbackMessageOutcome.RejectedUnacknowledged, wrongTopic);

        string unmatchedPayload = CreateSnsEnvelope(
            "sns-unmatched",
            TopicArn,
            CreateSesEventJson("Delivery", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), RouteVersionId, TenantId, ConfigSet));
        SesFeedbackMessageOutcome unmatched = await worker.ProcessMessageAsync(
            new SesFeedbackQueueMessage("sqs-3", "rh-3", unmatchedPayload, 1),
            CancellationToken.None);
        Assert.Equal(SesFeedbackMessageOutcome.UnmatchedUnacknowledged, unmatched);

        Assert.Empty(queue.AcknowledgedHandles);
        Assert.Equal(0, await CountDeliveryEventsAsync());
    }

    [Fact]
    public async Task ProcessMessage_Acknowledges_Authenticated_Send_Only_After_Authoritative_Handoff()
    {
        SesFeedbackWorkerOptions options = SesFeedbackWorkerOptions.Parse(CreateSettings());
        var queue = new InMemoryFeedbackQueue();
        var worker = new SesFeedbackWorker(
            options,
            queue,
            () => PostgresSesFeedbackPersistence.Create(options, new FixedClock(BaseTime)),
            new FixedClock(BaseTime.AddSeconds(5)));

        Guid unseededMsg = Guid.NewGuid();
        Guid unseededRcp = Guid.NewGuid();
        Guid unseededAttempt = Guid.NewGuid();
        string sendWithoutHandoff = CreateSnsEnvelope(
            "sns-send-no-handoff",
            TopicArn,
            CreateSesEventJson("Send", unseededMsg, unseededRcp, unseededAttempt, RouteVersionId, TenantId, ConfigSet));

        SesFeedbackMessageOutcome beforeHandoff = await worker.ProcessMessageAsync(
            new SesFeedbackQueueMessage("sqs-send-1", "rh-send-1", sendWithoutHandoff, 1),
            CancellationToken.None);
        Assert.Equal(SesFeedbackMessageOutcome.UnmatchedUnacknowledged, beforeHandoff);
        Assert.Empty(queue.AcknowledgedHandles);

        SeededAttempt seeded = await SeedAuthoritativeHandoffAsync(options);
        string sendWithHandoff = CreateSnsEnvelope(
            "sns-send-with-handoff",
            TopicArn,
            CreateSesEventJson("Send", seeded.MessageId, seeded.RecipientId, seeded.AttemptId, RouteVersionId, TenantId, ConfigSet));

        SesFeedbackMessageOutcome afterHandoff = await worker.ProcessMessageAsync(
            new SesFeedbackQueueMessage("sqs-send-2", "rh-send-2", sendWithHandoff, 1),
            CancellationToken.None);
        Assert.Equal(SesFeedbackMessageOutcome.SendIgnoredAcknowledged, afterHandoff);
        Assert.Equal(["rh-send-2"], queue.AcknowledgedHandles);
        Assert.Equal(1, await CountDeliveryEventsAsync());
    }

    [Fact]
    public async Task ProcessMessage_Commits_Database_Before_Acknowledgement_And_Handles_Failure_After_Receive()
    {
        SesFeedbackWorkerOptions options = SesFeedbackWorkerOptions.Parse(CreateSettings());
        SeededAttempt seeded = await SeedAuthoritativeHandoffAsync(options);

        long callbackRowsAtAckTime = -1;
        var queue = new InMemoryFeedbackQueue();
        queue.OnAcknowledge = async _ =>
        {
            callbackRowsAtAckTime = await _fixture.ScalarAsync<long>(
                "SELECT count(*) FROM mailer_delivery_events WHERE provenance_class = 1;");
        };

        string validPayload = CreateSnsEnvelope(
            "sns-delivery-001",
            TopicArn,
            CreateSesEventJson("Delivery", seeded.MessageId, seeded.RecipientId, seeded.AttemptId, RouteVersionId, TenantId, ConfigSet));

        queue.Enqueue(new SesFeedbackQueueMessage("sqs-del-1", "rh-del-1", validPayload, 1));
        queue.Enqueue(new SesFeedbackQueueMessage("sqs-bad-2", "rh-bad-2", "{corrupt-after-receive", 1));

        var worker = new SesFeedbackWorker(
            options,
            queue,
            () => PostgresSesFeedbackPersistence.Create(options, new FixedClock(BaseTime.AddSeconds(10))),
            new FixedClock(BaseTime.AddSeconds(10)));

        IReadOnlyList<SesFeedbackMessageOutcome> outcomes = await worker.PollAndProcessBatchAsync(CancellationToken.None);

        Assert.Equal(
            [SesFeedbackMessageOutcome.RecordedAcknowledged, SesFeedbackMessageOutcome.RejectedUnacknowledged],
            outcomes);
        Assert.Equal(1, callbackRowsAtAckTime);
        Assert.Equal(["rh-del-1"], queue.AcknowledgedHandles);
        Assert.Equal(2, await CountDeliveryEventsAsync());
    }

    [Fact]
    public async Task ProcessMessage_Retries_Acknowledgement_And_Replay_After_Restart_Is_Idempotent()
    {
        SesFeedbackWorkerOptions options = SesFeedbackWorkerOptions.Parse(CreateSettings());
        SeededAttempt seeded = await SeedAuthoritativeHandoffAsync(options);

        string payload = CreateSnsEnvelope(
            "sns-delivery-retry-001",
            TopicArn,
            CreateSesEventJson("Delivery", seeded.MessageId, seeded.RecipientId, seeded.AttemptId, RouteVersionId, TenantId, ConfigSet));

        var firstQueue = new InMemoryFeedbackQueue { FailAckAttemptsRemaining = 1 };
        firstQueue.Enqueue(new SesFeedbackQueueMessage("sqs-retry-1", "rh-retry-1", payload, 1));

        var firstWorker = new SesFeedbackWorker(
            options,
            firstQueue,
            () => PostgresSesFeedbackPersistence.Create(options, new FixedClock(BaseTime.AddSeconds(15))),
            new FixedClock(BaseTime.AddSeconds(15)));

        IReadOnlyList<SesFeedbackMessageOutcome> firstRun = await firstWorker.PollAndProcessBatchAsync(CancellationToken.None);
        Assert.Equal([SesFeedbackMessageOutcome.RecordedAcknowledged], firstRun);
        Assert.Equal(2, firstQueue.AckAttempts);
        Assert.Equal(["rh-retry-1"], firstQueue.AcknowledgedHandles);
        Assert.Equal(2, await CountDeliveryEventsAsync());

        // Simulate worker restart with fresh queue and persistence factory against the same PostgreSQL database.
        var restartedQueue = new InMemoryFeedbackQueue();
        restartedQueue.Enqueue(new SesFeedbackQueueMessage("sqs-retry-1-redelivered", "rh-retry-2", payload, 2));

        var restartedWorker = new SesFeedbackWorker(
            options,
            restartedQueue,
            () => PostgresSesFeedbackPersistence.Create(options, new FixedClock(BaseTime.AddMinutes(1))),
            new FixedClock(BaseTime.AddMinutes(1)));

        IReadOnlyList<SesFeedbackMessageOutcome> replayRun = await restartedWorker.PollAndProcessBatchAsync(CancellationToken.None);
        Assert.Equal([SesFeedbackMessageOutcome.DuplicateAcknowledged], replayRun);
        Assert.Equal(["rh-retry-2"], restartedQueue.AcknowledgedHandles);
        Assert.Equal(2, await CountDeliveryEventsAsync());
    }

    private Dictionary<string, string?> CreateSettings(
        string runtimeMode = "Local",
        string? connectionString = null) => new(StringComparer.Ordinal)
    {
        ["Mailer:Feedback:RuntimeMode"] = runtimeMode,
        ["Mailer:Feedback:Region"] = Region,
        ["Mailer:Feedback:QueueUrl"] = QueueUrl,
        ["Mailer:Feedback:TopicArn"] = TopicArn,
        ["Mailer:Feedback:ConfigurationSet"] = ConfigSet,
        ["Mailer:Feedback:TenantId"] = TenantId,
        ["Mailer:Feedback:AppId"] = AppId,
        ["Mailer:Feedback:StreamId"] = StreamId,
        ["Mailer:Feedback:RouteVersionId"] = RouteVersionId,
        ["Mailer:Feedback:HandoffNamespace"] = HandoffNamespace,
        ["Mailer:Feedback:CallbackNamespace"] = CallbackNamespace,
        ["Mailer:Feedback:ConnectionString"] = connectionString ?? _fixture.ConnectionString
    };

    private async Task<SeededAttempt> SeedAuthoritativeHandoffAsync(SesFeedbackWorkerOptions options)
    {
        var messageId = Guid.NewGuid();
        var recipientId = Guid.NewGuid();
        var attemptId = Guid.NewGuid();

        await using (var connection = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var cmd = new NpgsqlCommand("""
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
            cmd.Parameters.AddWithValue("tenantId", TenantId);
            cmd.Parameters.AddWithValue("appId", AppId);
            cmd.Parameters.AddWithValue("streamId", StreamId);
            cmd.Parameters.AddWithValue("contentHash", new string('a', 64));
            cmd.Parameters.AddWithValue("expiresAt", BaseTime.AddDays(1));
            cmd.Parameters.AddWithValue("recipientId", recipientId);
            cmd.Parameters.AddWithValue("attemptId", attemptId);
            cmd.Parameters.AddWithValue("createdAt", BaseTime);
            await cmd.ExecuteNonQueryAsync();
        }

        DbContextOptions<MailerDbContext> dbOptions = new DbContextOptionsBuilder<MailerDbContext>()
            .UseNpgsql(_fixture.ConnectionString)
            .Options;

        await using var dbContext = new MailerDbContext(dbOptions);
        var store = new CallbackCorrelationStore(
            dbContext,
            options.CreateRouteVersion(),
            HandoffNamespace,
            CallbackNamespace,
            new FixedClock(BaseTime));

        CallbackWriteStatus status = await store.RecordHandoffAsync(new DeliveryEvent
        {
            EventId = $"evt-handoff-{attemptId:N}",
            TenantId = TenantId,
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

    private Task<long> CountDeliveryEventsAsync() =>
        _fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_delivery_events;");

    private static string CreateExclusiveSnsPolicyJson(string queueArn, string topicArn, string accountId) =>
        $$"""
        {
          "Version": "2012-10-17",
          "Statement": [
            {
              "Sid": "AllowExclusiveSnsTopic",
              "Effect": "Allow",
              "Principal": { "Service": "sns.amazonaws.com" },
              "Action": "sqs:SendMessage",
              "Resource": "{{queueArn}}",
              "Condition": {
                "ArnEquals": { "aws:SourceArn": "{{topicArn}}" },
                "StringEquals": { "aws:SourceAccount": "{{accountId}}" }
              }
            }
          ]
        }
        """;

    private static string CreateSnsEnvelope(string snsMessageId, string topicArn, string innerSesEventJson) =>
        JsonSerializer.Serialize(new
        {
            Type = "Notification",
            MessageId = snsMessageId,
            TopicArn = topicArn,
            Timestamp = BaseTime.ToString("O"),
            Message = innerSesEventJson
        });

    private static string CreateSesEventJson(
        string eventType,
        Guid messageId,
        Guid recipientId,
        Guid attemptId,
        string routeVersionId,
        string tenantId,
        string configSet)
    {
        var tags = new Dictionary<string, string[]>
        {
            [SesSnsNotificationReader.ConfigurationSetTagKey] = [configSet],
            [SesEventNormalizer.TenantTagKey] = [tenantId],
            [SesEventNormalizer.MessageTagKey] = [messageId.ToString("D")],
            [SesEventNormalizer.RecipientTagKey] = [recipientId.ToString("D")],
            [SesEventNormalizer.AttemptTagKey] = [attemptId.ToString("D")],
            [SesEventNormalizer.RouteVersionTagKey] = [routeVersionId],
        };

        var payload = new Dictionary<string, object?>
        {
            ["eventType"] = eventType,
            ["mail"] = new
            {
                timestamp = BaseTime.ToString("O"),
                messageId = $"ses-msg-{attemptId:N}",
                destination = new[] { "recipient@example.invalid" },
                tags
            }
        };

        if (string.Equals(eventType, "Delivery", StringComparison.OrdinalIgnoreCase))
        {
            payload["delivery"] = new
            {
                timestamp = BaseTime.AddSeconds(5).ToString("O"),
                recipients = new[] { "recipient@example.invalid" }
            };
        }
        else if (string.Equals(eventType, "Send", StringComparison.OrdinalIgnoreCase))
        {
            payload["send"] = new { };
        }

        return JsonSerializer.Serialize(payload);
    }

    private sealed record SeededAttempt(Guid MessageId, Guid RecipientId, Guid AttemptId);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class InMemoryFeedbackQueue : ISesFeedbackQueue
    {
        private readonly Queue<SesFeedbackQueueMessage> _messages = new();
        public bool PolicyVerified { get; private set; }
        public int AckAttempts { get; private set; }
        public int FailAckAttemptsRemaining { get; set; }
        public List<string> AcknowledgedHandles { get; } = [];
        public Func<CancellationToken, IReadOnlyList<SesFeedbackQueueMessage>>? OnReceive { get; set; }
        public Func<string, Task>? OnAcknowledge { get; set; }

        public void Enqueue(SesFeedbackQueueMessage message) => _messages.Enqueue(message);

        public Task VerifyExclusiveSnsPolicyAsync(CancellationToken cancellationToken)
        {
            PolicyVerified = true;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<SesFeedbackQueueMessage>> ReceiveAsync(CancellationToken cancellationToken)
        {
            if (OnReceive is not null)
            {
                return Task.FromResult(OnReceive(cancellationToken));
            }

            var batch = new List<SesFeedbackQueueMessage>();
            while (_messages.Count > 0)
            {
                batch.Add(_messages.Dequeue());
            }

            return Task.FromResult<IReadOnlyList<SesFeedbackQueueMessage>>(batch);
        }

        public async Task AcknowledgeAsync(string receiptHandle, CancellationToken cancellationToken)
        {
            AckAttempts++;
            if (FailAckAttemptsRemaining > 0)
            {
                FailAckAttemptsRemaining--;
                throw new InvalidOperationException("Simulated transient SQS delete failure.");
            }

            if (OnAcknowledge is not null)
            {
                await OnAcknowledge(receiptHandle).ConfigureAwait(false);
            }

            AcknowledgedHandles.Add(receiptHandle);
        }
    }

    private sealed class FakeAmazonSqs(string queueArn, string policyJson) : AmazonSQSClient(
        new Amazon.Runtime.AnonymousAWSCredentials(),
        new AmazonSQSConfig { ServiceURL = "http://127.0.0.1:4566" })
    {
        public override Task<GetQueueAttributesResponse> GetQueueAttributesAsync(
            GetQueueAttributesRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new GetQueueAttributesResponse
            {
                HttpStatusCode = HttpStatusCode.OK,
                Attributes = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["QueueArn"] = queueArn,
                    ["Policy"] = policyJson
                }
            });
        }
    }
}
