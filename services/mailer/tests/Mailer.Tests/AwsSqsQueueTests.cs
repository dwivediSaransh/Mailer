using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Amazon.SQS;
using Amazon.SQS.Model;
using Mailer.Infrastructure;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused tests for <see cref="AwsSqsQueueClient"/> against an injected SDK seam and a fake
/// <see cref="IAmazonSQS"/>. The fake models send idempotency, receive leases, visibility expiry,
/// delete and fencing; every assertion is local and synthetic. No AWS endpoint, credential or
/// network call is made, and the local guard is asserted to refuse a real endpoint before the
/// SDK factory is invoked.
/// </summary>
public sealed class AwsSqsQueueTests
{
    private const string Tenant = "tenant_local_fixture";

    private const string OtherTenant = "tenant_other_fixture";

    private const string ContentHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private const string QueueUrl = "https://sqs.local/queue";

    private static readonly DateTimeOffset Started = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Send_sends_an_id_only_envelope_and_returns_the_provider_id()
    {
        FakeAwsSqsProxy fake = CreateFake(out IAmazonSQS sqs);
        var client = new AwsSqsQueueClient(sqs);

        SqsSendReceipt receipt = await client.SendMessageAsync(SendRequest("dispatch-1"), CancellationToken.None);

        Assert.Equal("sqs-fixture-0001", receipt.MessageId);
        Assert.False(receipt.IsDuplicate);
        Assert.True(receipt.SentAt > DateTimeOffset.MinValue);

        SendMessageRequest sent = Assert.Single(fake.Sent);
        Assert.Equal(QueueUrl, sent.QueueUrl);
        Assert.Equal("dispatch-1", sent.MessageDeduplicationId);

        using JsonDocument document = JsonDocument.Parse(sent.MessageBody);
        JsonElement root = document.RootElement;

        string[] expected =
        [
            "AttemptId", "ContentHash", "DispatchKey", "MessageId", "NotBefore", "RecipientId", "RouteVersionId", "TenantId"
        ];

        Assert.Equal(
            expected.OrderBy(value => value, StringComparer.Ordinal),
            root.EnumerateObject().Select(property => property.Name).OrderBy(value => value, StringComparer.Ordinal));

        Assert.Equal("dispatch-1", root.GetProperty("DispatchKey").GetString());
        Assert.Equal(Tenant, root.GetProperty("TenantId").GetString());
        Assert.Equal("message-1", root.GetProperty("MessageId").GetString());
        Assert.Equal("attempt-1", root.GetProperty("AttemptId").GetString());
        Assert.Equal("route-v1", root.GetProperty("RouteVersionId").GetString());
        Assert.Equal("recipient-1", root.GetProperty("RecipientId").GetString());
        Assert.Equal(ContentHash, root.GetProperty("ContentHash").GetString());
        Assert.Equal(Started, root.GetProperty("NotBefore").GetDateTimeOffset());

        Assert.DoesNotContain("@", sent.MessageBody);
        Assert.DoesNotContain("Subject:", sent.MessageBody);
        Assert.DoesNotContain("body", sent.MessageBody);
    }

    [Fact]
    public async Task Receive_maps_ids_handle_fencing_token_and_visibility()
    {
        FakeAwsSqsProxy fake = CreateFake(out IAmazonSQS sqs);
        var client = new AwsSqsQueueClient(sqs);
        SqsSendReceipt sent = await client.SendMessageAsync(SendRequest("dispatch-2"), CancellationToken.None);

        SqsReceivedMessage received = Assert.Single(await client.ReceiveMessagesAsync(Receive(1), CancellationToken.None));

        Assert.Equal(sent.MessageId, received.MessageId);
        Assert.Equal("dispatch-2", received.Envelope.DispatchKey);
        Assert.Equal(Tenant, received.Envelope.TenantId);
        Assert.Equal("message-1", received.Envelope.MessageId);
        Assert.Equal("attempt-1", received.Envelope.AttemptId);
        Assert.Equal("route-v1", received.Envelope.RouteVersionId);
        Assert.Equal("recipient-1", received.Envelope.RecipientId);
        Assert.Equal(ContentHash, received.Envelope.ContentHash);
        Assert.Equal(Started, received.Envelope.NotBefore);
        Assert.StartsWith("rh-", received.ReceiptHandle);
        Assert.Equal(1, received.FencingToken);
        Assert.Equal(1, received.ReceiveCount);
        Assert.InRange(received.ExpiresAt, DateTimeOffset.UtcNow.AddSeconds(25), DateTimeOffset.UtcNow.AddSeconds(35));

        ReceiveMessageRequest request = Assert.Single(fake.Receives);
        Assert.Equal(QueueUrl, request.QueueUrl);
        Assert.Equal(1, request.MaxNumberOfMessages);
        Assert.Equal(30, request.VisibilityTimeout.GetValueOrDefault());
    }

    [Fact]
    public async Task Redelivery_fences_the_old_lease_and_delete_acks_once()
    {
        FakeAwsSqsProxy fake = CreateFake(out IAmazonSQS sqs);
        var client = new AwsSqsQueueClient(sqs);
        await client.SendMessageAsync(SendRequest("dispatch-3"), CancellationToken.None);

        SqsReceivedMessage first = Assert.Single(await client.ReceiveMessagesAsync(Receive(1), CancellationToken.None));
        fake.ExpireFirst();
        SqsReceivedMessage second = Assert.Single(await client.ReceiveMessagesAsync(Receive(1), CancellationToken.None));

        Assert.NotEqual(first.ReceiptHandle, second.ReceiptHandle);
        Assert.Equal(2, second.FencingToken);
        Assert.Equal(2, second.ReceiveCount);

        SqsDeleteReceipt stale = await client.DeleteMessageAsync(Delete(first), CancellationToken.None);
        Assert.True(stale.LeaseFenced);
        Assert.False(stale.Deleted);
        Assert.Empty(fake.Deletes);

        SqsDeleteReceipt ack = await client.DeleteMessageAsync(Delete(second), CancellationToken.None);
        Assert.True(ack.Deleted);
        Assert.False(ack.LeaseFenced);

        SqsDeleteReceipt duplicate = await client.DeleteMessageAsync(Delete(second), CancellationToken.None);
        Assert.True(duplicate.AlreadyCompleted);
                Assert.False(duplicate.Deleted);
                Assert.Single(fake.Deletes);
    }

    [Fact]
    public async Task Stale_tokens_are_fenced_and_visibility_requires_the_current_lease()
    {
        FakeAwsSqsProxy fake = CreateFake(out IAmazonSQS sqs);
        var client = new AwsSqsQueueClient(sqs);
        await client.SendMessageAsync(SendRequest("dispatch-4"), CancellationToken.None);
        SqsReceivedMessage received = Assert.Single(await client.ReceiveMessagesAsync(Receive(1), CancellationToken.None));

        SqsDeleteReceipt staleDelete = await client.DeleteMessageAsync(new SqsDeleteRequest
        {
            QueueUrl = QueueUrl,
            ReceiptHandle = received.ReceiptHandle,
            DispatchId = received.MessageId,
            FencingToken = received.FencingToken + 999
        }, CancellationToken.None);
        Assert.True(staleDelete.LeaseFenced);
        Assert.False(staleDelete.Deleted);
        Assert.Empty(fake.Deletes);

        Assert.False(await client.ChangeMessageVisibilityAsync(new SqsVisibilityRequest
        {
            QueueUrl = QueueUrl,
            ReceiptHandle = received.ReceiptHandle,
            FencingToken = received.FencingToken + 999,
            VisibilityTimeout = TimeSpan.FromSeconds(60)
        }, CancellationToken.None));
        Assert.Empty(fake.VisibilityChanges);

        Assert.True(await client.ChangeMessageVisibilityAsync(new SqsVisibilityRequest
        {
            QueueUrl = QueueUrl,
            ReceiptHandle = received.ReceiptHandle,
            FencingToken = received.FencingToken,
            VisibilityTimeout = TimeSpan.FromSeconds(60)
        }, CancellationToken.None));

        ChangeMessageVisibilityRequest change = Assert.Single(fake.VisibilityChanges);
        Assert.Equal(received.ReceiptHandle, change.ReceiptHandle);
        Assert.Equal(60, change.VisibilityTimeout.GetValueOrDefault());
    }

    [Fact]
    public async Task Send_repeat_with_the_same_deduplication_id_reports_the_original_id()
    {
        FakeAwsSqsProxy fake = CreateFake(out IAmazonSQS sqs);
        var client = new AwsSqsQueueClient(sqs);

        SqsSendReceipt first = await client.SendMessageAsync(SendRequest("dispatch-5"), CancellationToken.None);
        SqsSendReceipt second = await client.SendMessageAsync(SendRequest("dispatch-5"), CancellationToken.None);

        Assert.Equal(first.MessageId, second.MessageId);
        Assert.False(first.IsDuplicate);
        Assert.True(second.IsDuplicate);
        Assert.Equal(2, fake.Sent.Count);
    }

    [Fact]
    public async Task Provider_failures_are_wrapped_as_queue_unavailable()
    {
        FakeAwsSqsProxy fake = CreateFake(out IAmazonSQS sqs);
        fake.FailSend = true;
        var client = new AwsSqsQueueClient(sqs);

        await Assert.ThrowsAsync<SqsQueueUnavailableException>(
            () => client.SendMessageAsync(SendRequest("dispatch-6"), CancellationToken.None));
    }

    [Fact]
    public void Local_guard_refuses_a_public_endpoint_before_constructing_a_client()
    {
        bool constructed = false;

        LocalTransportGuardException exception = Assert.Throws<LocalTransportGuardException>(() =>
            AwsSqsQueueClient.Create(RuntimeMode.Local, "https://sqs.us-east-1.amazonaws.com", () =>
            {
                constructed = true;
                throw new InvalidOperationException("the client must not be constructed");
            }));

        Assert.False(constructed);
        Assert.Contains("not loopback/private", exception.Reasons[0]);
    }

    [Fact]
    public void Local_guard_refuses_a_blank_endpoint_before_constructing_a_client()
    {
        bool constructed = false;

        Assert.Throws<LocalTransportGuardException>(() =>
            AwsSqsQueueClient.Create(RuntimeMode.Local, "   ", () =>
            {
                constructed = true;
                throw new InvalidOperationException("the client must not be constructed");
            }));

        Assert.False(constructed);
    }

    [Fact]
    public async Task Receive_does_not_lease_another_tenants_message()
    {
        FakeAwsSqsProxy fake = CreateFake(out IAmazonSQS sqs);
        var client = new AwsSqsQueueClient(sqs);
        SqsSendReceipt foreign = await client.SendMessageAsync(
            SendRequest("dispatch-9", OtherTenant, "foreign-message"), CancellationToken.None);
        SqsSendReceipt local = await client.SendMessageAsync(
            SendRequest("dispatch-10", Tenant, "local-message"), CancellationToken.None);

        IReadOnlyList<SqsReceivedMessage> received = await client.ReceiveMessagesAsync(Receive(2), CancellationToken.None);

        SqsReceivedMessage single = Assert.Single(received);
        Assert.Equal(local.MessageId, single.MessageId);
        Assert.Equal(Tenant, single.Envelope.TenantId);
        Assert.NotEqual(foreign.MessageId, single.MessageId);
    }

    [Fact]
    public async Task Local_guard_allows_an_explicit_loopback_endpoint_and_remote_allows_the_default()
    {
        FakeAwsSqsProxy fake = CreateFake(out IAmazonSQS sqs);

        AwsSqsQueueClient local = AwsSqsQueueClient.Create(
            RuntimeMode.Local, "http://localhost:4566", () => sqs);
        SqsSendReceipt localReceipt = await local.SendMessageAsync(SendRequest("dispatch-7"), CancellationToken.None);
        Assert.StartsWith("sqs-fixture-", localReceipt.MessageId);

        AwsSqsQueueClient remote = AwsSqsQueueClient.Create(
            RuntimeMode.Remote, "https://sqs.us-east-1.amazonaws.com", () => sqs);
        SqsSendReceipt remoteReceipt = await remote.SendMessageAsync(SendRequest("dispatch-8"), CancellationToken.None);
        Assert.StartsWith("sqs-fixture-", remoteReceipt.MessageId);
        Assert.NotEqual(localReceipt.MessageId, remoteReceipt.MessageId);
    }

    private static FakeAwsSqsProxy? Instance;

        private static FakeAwsSqsProxy CreateFake(out IAmazonSQS sqs)
        {
            FakeAwsSqsProxy fake = new();
            Instance = fake;
            sqs = DispatchProxy.Create<IAmazonSQS, FakeAwsSqsProxy>();
            return fake;
        }

    private static SqsSendRequest SendRequest(string dedupKey, string tenantId = Tenant, string messageId = "message-1") => new()
    {
        QueueUrl = QueueUrl,
        MessageDeduplicationId = dedupKey,
        Envelope = new SqsMessageEnvelope
        {
            DispatchKey = dedupKey,
            TenantId = tenantId,
            MessageId = messageId,
            AttemptId = "attempt-1",
            RouteVersionId = "route-v1",
            RecipientId = "recipient-1",
            ContentHash = ContentHash,
            NotBefore = Started
        }
    };

    private static SqsReceiveRequest Receive(int max) => new()
    {
        QueueUrl = QueueUrl,
        TenantId = Tenant,
        MaxNumberOfMessages = max,
        VisibilityTimeout = TimeSpan.FromSeconds(30)
    };

    private static SqsDeleteRequest Delete(SqsReceivedMessage message) => new()
    {
        QueueUrl = QueueUrl,
        ReceiptHandle = message.ReceiptHandle,
        DispatchId = message.MessageId,
        FencingToken = message.FencingToken
    };

    /// <summary>
    /// DispatchProxy fake for <see cref="IAmazonSQS"/>: only the four operations the client uses
    /// are implemented, with deterministic ids, receipt handles, receive counts and visibility.
    /// </summary>
    private class FakeAwsSqsProxy : DispatchProxy
    {
        private sealed class Recorded
        {
            public string Id = string.Empty;

            public string Body = string.Empty;

            public string? DedupId;

            public string ReceiptHandle = string.Empty;

            public long ReceiveCount;

            public DateTimeOffset VisibleUntil = DateTimeOffset.MinValue;

            public bool Deleted;
        }

        private readonly List<Recorded> _messages = new();

        private readonly Dictionary<string, Recorded> _byDedup = new(StringComparer.Ordinal);

        private int _counter;

        public bool FailSend { get; set; }

        public List<SendMessageRequest> Sent { get; } = new();

        public List<ReceiveMessageRequest> Receives { get; } = new();

        public List<DeleteMessageRequest> Deletes { get; } = new();

        public List<ChangeMessageVisibilityRequest> VisibilityChanges { get; } = new();

        public void ExpireFirst()
        {
            foreach (Recorded message in _messages)
            {
                message.VisibleUntil = DateTimeOffset.UtcNow.AddSeconds(-1);
                return;
            }
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
                {
                    FakeAwsSqsProxy fake = Instance ?? throw new InvalidOperationException("Fake SQS was not initialized.");
                    CancellationToken cancellationToken = args is { Length: > 1 } && args[1] is CancellationToken token
                        ? token
                        : CancellationToken.None;
                    cancellationToken.ThrowIfCancellationRequested();

                    if (fake.FailSend)
                    {
                        throw new QueueDoesNotExistException("queue missing");
                    }

                    return targetMethod!.Name switch
                    {
                        "SendMessageAsync" when args?[0] is SendMessageRequest request => Task.FromResult(fake.Send(request)),
                        "ReceiveMessageAsync" when args?[0] is ReceiveMessageRequest request => Task.FromResult(fake.Receive(request)),
                        "DeleteMessageAsync" when args?[0] is DeleteMessageRequest request => Task.FromResult(fake.Delete(request)),
                        "ChangeMessageVisibilityAsync" when args?[0] is ChangeMessageVisibilityRequest request =>
                            Task.FromResult(fake.ChangeVisibility(request)),
                        _ => throw new NotSupportedException($"The fake SQS seam does not implement {targetMethod.Name}.")
                    };
                }

        private SendMessageResponse Send(SendMessageRequest request)
        {
            Sent.Add(request);
            string dedup = request.MessageDeduplicationId ?? string.Empty;

            if (_byDedup.TryGetValue(dedup, out Recorded? existing) && !existing.Deleted)
            {
                return new SendMessageResponse { MessageId = existing.Id };
            }

            string id = "sqs-fixture-" + (++_counter).ToString("D4");
            var recorded = new Recorded
            {
                Id = id,
                Body = request.MessageBody ?? string.Empty,
                DedupId = dedup
            };

            _messages.Add(recorded);
            _byDedup[dedup] = recorded;
            return new SendMessageResponse { MessageId = id };
        }

        private ReceiveMessageResponse Receive(ReceiveMessageRequest request)
        {
            Receives.Add(request);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            var selected = new List<Recorded>();

            foreach (Recorded message in _messages)
            {
                if (selected.Count >= request.MaxNumberOfMessages)
                {
                    break;
                }

                if (message.Deleted || message.VisibleUntil > now)
                {
                    continue;
                }

                message.ReceiveCount++;
                message.ReceiptHandle = "rh-" + (++_counter).ToString("D4");
                message.VisibleUntil = now + TimeSpan.FromSeconds(request.VisibilityTimeout.GetValueOrDefault());
                selected.Add(message);
            }

            var response = new ReceiveMessageResponse();
                        response.Messages = new List<Message>();
                        foreach (Recorded message in selected)
            {
                response.Messages.Add(new Message
                {
                    MessageId = message.Id,
                    ReceiptHandle = message.ReceiptHandle,
                    Body = message.Body,
                    Attributes = new Dictionary<string, string>
                    {
                        [MessageSystemAttributeName.ApproximateReceiveCount.ToString()] =
                            message.ReceiveCount.ToString(CultureInfo.InvariantCulture)
                    }
                });
            }

            return response;
        }

        private DeleteMessageResponse Delete(DeleteMessageRequest request)
        {
            Deletes.Add(request);
            Recorded? message = _messages.FirstOrDefault(
                candidate => !candidate.Deleted && candidate.ReceiptHandle == request.ReceiptHandle);
            if (message is not null)
            {
                message.Deleted = true;
            }

            return new DeleteMessageResponse();
        }

        private ChangeMessageVisibilityResponse ChangeVisibility(ChangeMessageVisibilityRequest request)
        {
            VisibilityChanges.Add(request);
            Recorded? message = _messages.FirstOrDefault(
                candidate => !candidate.Deleted && candidate.ReceiptHandle == request.ReceiptHandle);
            if (message is null)
            {
                throw new ReceiptHandleIsInvalidException("receipt handle");
            }

            message.VisibleUntil = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(request.VisibilityTimeout.GetValueOrDefault());
            return new ChangeMessageVisibilityResponse();
        }
    }
}