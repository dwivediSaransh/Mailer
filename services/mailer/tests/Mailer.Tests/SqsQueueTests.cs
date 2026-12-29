using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Amazon.SQS;
using Mailer.Feedback.Worker;
using Mailer.Infrastructure;
using Mailer.Ports;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused tests for the SQS client seam and the dispatch adapter: an in-memory SQS-shaped fake
/// implements send, receive, delete (ack) and visibility, including visibility expiry and redelivery
/// with a new receipt handle and fencing token. Everything is local and synthetic; no network, no
/// cloud call, no AWS SDK and no real recipient.
/// </summary>
public sealed class SqsQueueTests
{
    private const string ContentHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private const string Tenant = "tenant_local_fixture";

    private const string OtherTenant = "tenant_other_fixture";

    private static readonly DateTimeOffset Start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private sealed class TestClock
    {
        public DateTimeOffset Now { get; private set; }

        public TestClock(DateTimeOffset start) => Now = start;

        public void Advance(TimeSpan delta) => Now += delta;
    }

    /// <summary>
    /// In-memory SQS-shaped fake: send is idempotent per deduplication id, receive hands out a
    /// visible message with a receipt handle and increments the fencing token, delete acks or reports
    /// a duplicate/fenced lease, and visibility extends or expires the deadline.
    /// </summary>
    private sealed class FakeSqsQueue : ISqsQueueClient
    {
        private sealed record Record(
            string MessageId,
            SqsMessageEnvelope Envelope,
            long FencingToken,
            int ReceiveCount,
            DateTimeOffset? VisibleUntil,
            string? CurrentHandle,
            bool Completed = false);

        private readonly TestClock _clock;
        private readonly Dictionary<string, Record> _byId = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Record> _byHandle = new(StringComparer.Ordinal);
        private readonly List<string> _order = new();
        private readonly HashSet<string> _completedKeys = new(StringComparer.Ordinal);
        private int _counter;

        public FakeSqsQueue(TestClock clock) => _clock = clock;

        public bool FailAll { get; set; }

        public int SendCalls { get; private set; }

        public int ReceiveCalls { get; private set; }

        public int DeleteCalls { get; private set; }

        public int VisibilityCalls { get; private set; }

        public int MessageCount => _order.Count;

        public int CompletedCount => _completedKeys.Count;

        public Task<SqsSendReceipt> SendMessageAsync(SqsSendRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (FailAll)
            {
                throw new SqsQueueUnavailableException("provider endpoint unavailable while sending");
            }

            SendCalls++;

            foreach (string id in _order)
            {
                Record existing = _byId[id];

                if (existing.Completed)
                {
                    continue;
                }

                if (string.Equals(existing.Envelope.DispatchKey, request.MessageDeduplicationId, StringComparison.Ordinal))
                {
                    return Task.FromResult(new SqsSendReceipt
                    {
                        MessageId = existing.MessageId,
                        IsDuplicate = true,
                        SentAt = _clock.Now
                    });
                }
            }

            string messageId = "msg_" + (++_counter).ToString("D");
            var record = new Record(
                messageId,
                request.Envelope,
                FencingToken: 0,
                ReceiveCount: 0,
                VisibleUntil: null,
                CurrentHandle: null);

            _byId[messageId] = record;
            _order.Add(messageId);

            return Task.FromResult(new SqsSendReceipt
            {
                MessageId = messageId,
                IsDuplicate = false,
                SentAt = _clock.Now
            });
        }

        public Task<IReadOnlyList<SqsReceivedMessage>> ReceiveMessagesAsync(
            SqsReceiveRequest request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (FailAll)
            {
                throw new SqsQueueUnavailableException("provider endpoint unavailable while receiving");
            }

            ReceiveCalls++;

            DateTimeOffset now = _clock.Now;
            var received = new List<SqsReceivedMessage>();

            foreach (string id in _order)
            {
                if (received.Count == request.MaxNumberOfMessages)
                {
                    break;
                }

                Record record = _byId[id];

                if (record.Completed)
                {
                    continue;
                }

                if (!string.Equals(record.Envelope.TenantId, request.TenantId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (record.Envelope.NotBefore > now)
                {
                    continue;
                }

                if (record.VisibleUntil is { } deadline && deadline > now)
                {
                    continue;
                }

                string handle = "rh_" + (++_counter).ToString("D");

                if (record.CurrentHandle is not null)
                {
                    _byHandle[record.CurrentHandle] = record;
                }

                record = record with
                {
                    CurrentHandle = handle,
                    FencingToken = record.FencingToken + 1,
                    ReceiveCount = record.ReceiveCount + 1,
                    VisibleUntil = now + request.VisibilityTimeout
                };

                _byId[id] = record;
                _byHandle[handle] = record;

                received.Add(new SqsReceivedMessage
                {
                    MessageId = record.MessageId,
                    ReceiptHandle = handle,
                    FencingToken = record.FencingToken,
                    Envelope = record.Envelope,
                    ReceiveCount = record.ReceiveCount,
                    ExpiresAt = record.VisibleUntil.Value
                });
            }

            return Task.FromResult<IReadOnlyList<SqsReceivedMessage>>(received);
        }

        public Task<SqsDeleteReceipt> DeleteMessageAsync(SqsDeleteRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (FailAll)
            {
                throw new SqsQueueUnavailableException("provider endpoint unavailable while deleting");
            }

            DeleteCalls++;

            if (!_byHandle.TryGetValue(request.ReceiptHandle, out Record? record))
            {
                return Task.FromResult(new SqsDeleteReceipt
                {
                    ReceiptHandle = request.ReceiptHandle,
                    Deleted = false,
                    AlreadyCompleted = false,
                    LeaseFenced = false
                });
            }

            if (record.Completed)
            {
                return Task.FromResult(new SqsDeleteReceipt
                {
                    ReceiptHandle = request.ReceiptHandle,
                    Deleted = false,
                    AlreadyCompleted = true,
                    LeaseFenced = false
                });
            }

            if (record.FencingToken != request.FencingToken)
            {
                return Task.FromResult(new SqsDeleteReceipt
                {
                    ReceiptHandle = request.ReceiptHandle,
                    Deleted = false,
                    AlreadyCompleted = false,
                    LeaseFenced = true
                });
            }

            if (record.VisibleUntil is { } deadline && deadline <= _clock.Now)
            {
                return Task.FromResult(new SqsDeleteReceipt
                {
                    ReceiptHandle = request.ReceiptHandle,
                    Deleted = false,
                    AlreadyCompleted = false,
                    LeaseFenced = true
                });
            }

            record = record with { Completed = true, VisibleUntil = null };
            _byId[record.MessageId] = record;
            _byHandle[record.CurrentHandle!] = record;
            _completedKeys.Add(record.Envelope.DispatchKey);

            return Task.FromResult(new SqsDeleteReceipt
            {
                ReceiptHandle = request.ReceiptHandle,
                Deleted = true,
                AlreadyCompleted = false,
                LeaseFenced = false
            });
        }

        public Task<bool> ChangeMessageVisibilityAsync(
            SqsVisibilityRequest request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (FailAll)
            {
                throw new SqsQueueUnavailableException("provider endpoint unavailable while changing visibility");
            }

            VisibilityCalls++;

            if (!_byHandle.TryGetValue(request.ReceiptHandle, out Record? record))
            {
                return Task.FromResult(false);
            }

            if (record.Completed || record.FencingToken != request.FencingToken)
            {
                return Task.FromResult(false);
            }

            record = record with { VisibleUntil = _clock.Now + request.VisibilityTimeout };
            _byId[record.MessageId] = record;
            _byHandle[record.CurrentHandle!] = record;

            return Task.FromResult(true);
        }
    }

    private static SqsDispatchQueue CreateAdapter(FakeSqsQueue queue, TestClock clock) =>
        new(queue, "https://sqs.local/queue_local_fixture");

    private static DispatchEnqueueRequest Request(
        string dispatchKey,
        string attemptId = "attempt_local_fixture",
        string tenantId = Tenant,
        string messageId = "message_local_fixture",
        string routeVersionId = "route_local_v1",
        string recipientId = "recipient_local_fixture",
        DateTimeOffset? notBefore = null) =>
        new()
        {
            DispatchKey = dispatchKey,
            TenantId = tenantId,
            MessageId = messageId,
            AttemptId = attemptId,
            RouteVersionId = routeVersionId,
            RecipientId = recipientId,
            ContentHash = ContentHash,
            NotBefore = notBefore ?? DateTimeOffset.MinValue
        };

    private static async Task<DispatchLease> ClaimAsync(
        SqsDispatchQueue adapter,
        string tenantId = Tenant,
        string owner = "worker_local",
        TimeSpan? leaseDuration = null)
    {
        DispatchClaimResult result = await adapter.ClaimAsync(
            tenantId,
            owner,
            leaseDuration ?? TimeSpan.FromSeconds(30),
            CancellationToken.None);

        Assert.Equal(DispatchClaimStatus.Claimed, result.Status);
        Assert.NotNull(result.Lease);
        return result.Lease!;
    }

    private static async Task<DispatchClaimResult> ClaimExpectUnavailableAsync(
        SqsDispatchQueue adapter,
        string tenantId = Tenant,
        string owner = "worker_other") =>
        await adapter.ClaimAsync(tenantId, owner, TimeSpan.FromSeconds(30), CancellationToken.None);

    private static Task<DispatchCompletionResult> CompleteAsync(
        SqsDispatchQueue adapter,
        DispatchLease lease,
        SubmissionOutcome outcome,
        string? receiptId = null) =>
        adapter.CompleteAsync(
            new DispatchCompletionRequest
            {
                DispatchId = lease.DispatchId,
                LeaseId = lease.LeaseId,
                FencingToken = lease.FencingToken,
                Outcome = outcome,
                TransportReceiptId = receiptId
            },
            CancellationToken.None);

    private static SqsVisibilityRequest VisibilityRequest(DispatchLease lease, TimeSpan timeout) =>
        new()
        {
            QueueUrl = "https://sqs.local/queue_local_fixture",
            ReceiptHandle = lease.LeaseId,
            FencingToken = lease.FencingToken,
            VisibilityTimeout = timeout
        };

    [Fact]
    public async Task Enqueue_Then_Claim_Hands_Out_Ids_And_A_Visibility_Lease()
    {
        TestClock clock = new(Start);
        FakeSqsQueue queue = new(clock);
        SqsDispatchQueue adapter = CreateAdapter(queue, clock);

        DispatchEnqueueResult enqueued = await adapter.EnqueueAsync(
            Request("key_claim_1", attemptId: "attempt_claim_1"),
            CancellationToken.None);

        Assert.Equal(DispatchEnqueueStatus.Enqueued, enqueued.Status);
        Assert.False(string.IsNullOrWhiteSpace(enqueued.DispatchId));

        DispatchLease lease = await ClaimAsync(adapter);

        Assert.Equal(enqueued.DispatchId, lease.DispatchId);
        Assert.Equal("attempt_claim_1", lease.AttemptId);
        Assert.Equal("route_local_v1", lease.RouteVersionId);
        Assert.Equal(1, lease.FencingToken);
        Assert.Equal(TimeSpan.FromSeconds(30), lease.ExpiresAt - clock.Now);
        Assert.Equal(1, queue.MessageCount);
        Assert.Equal(1, queue.SendCalls);
        Assert.Equal(1, queue.ReceiveCalls);

        // The envelope and the lease carry ids, a hash and timestamps only: no body, address or payload.
        Assert.Equal(
            new[]
            {
                "AttemptId",
                "ContentHash",
                "DispatchKey",
                "MessageId",
                "NotBefore",
                "RecipientId",
                "RouteVersionId",
                "TenantId"
            },
            typeof(SqsMessageEnvelope).GetProperties().Select(property => property.Name).OrderBy(name => name, StringComparer.Ordinal));

        Assert.Equal(
            new[] { "AttemptId", "DispatchId", "ExpiresAt", "FencingToken", "LeaseId", "RouteVersionId" },
            typeof(DispatchLease).GetProperties().Select(property => property.Name).OrderBy(name => name, StringComparer.Ordinal));

        Assert.DoesNotContain(
            typeof(SqsMessageEnvelope).GetProperties(),
            property =>
                property.Name.Contains("Body", StringComparison.OrdinalIgnoreCase)
                || property.Name.Contains("Address", StringComparison.OrdinalIgnoreCase)
                || property.Name.Contains("Payload", StringComparison.OrdinalIgnoreCase)
                || property.Name.Contains("Text", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Duplicate_DispatchKey_Sends_Once_And_Keeps_The_Original_Dispatch()
    {
        TestClock clock = new(Start);
        FakeSqsQueue queue = new(clock);
        SqsDispatchQueue adapter = CreateAdapter(queue, clock);

        DispatchEnqueueResult first = await adapter.EnqueueAsync(
            Request("key_duplicate", attemptId: "attempt_first"),
            CancellationToken.None);
        DispatchEnqueueResult second = await adapter.EnqueueAsync(
            Request("key_duplicate", attemptId: "attempt_second"),
            CancellationToken.None);

        Assert.Equal(DispatchEnqueueStatus.Enqueued, first.Status);
        Assert.Equal(DispatchEnqueueStatus.AlreadyEnqueued, second.Status);
        Assert.Equal(first.DispatchId, second.DispatchId);
        Assert.False(string.IsNullOrWhiteSpace(second.Reason));

        // The seam deduplicated: one message, and the later attempt does not replace the first.
        Assert.Equal(2, queue.SendCalls);
        Assert.Equal(1, queue.MessageCount);

        DispatchLease lease = await ClaimAsync(adapter);
        Assert.Equal("attempt_first", lease.AttemptId);
    }

    [Fact]
    public async Task Claims_Are_Exclusive_And_Scoped_To_The_Tenant()
    {
        TestClock clock = new(Start);
        FakeSqsQueue queue = new(clock);
        SqsDispatchQueue adapter = CreateAdapter(queue, clock);

        await adapter.EnqueueAsync(Request("key_fifo_1", attemptId: "attempt_fifo_1"), CancellationToken.None);
        await adapter.EnqueueAsync(Request("key_fifo_2", attemptId: "attempt_fifo_2"), CancellationToken.None);
        await adapter.EnqueueAsync(
            Request("key_other", attemptId: "attempt_other", tenantId: OtherTenant),
            CancellationToken.None);

        DispatchLease first = await ClaimAsync(adapter, owner: "worker_a");
        DispatchLease second = await ClaimAsync(adapter, owner: "worker_b");
        DispatchClaimResult third = await ClaimExpectUnavailableAsync(adapter, owner: "worker_c");
        DispatchLease other = await ClaimAsync(adapter, tenantId: OtherTenant, owner: "worker_d");

        Assert.Equal("attempt_fifo_1", first.AttemptId);
        Assert.Equal("attempt_fifo_2", second.AttemptId);
        Assert.NotEqual(first.DispatchId, second.DispatchId);
        Assert.Equal(DispatchClaimStatus.LeaseUnavailable, third.Status);
        Assert.Equal("attempt_other", other.AttemptId);
        Assert.Equal(3, queue.MessageCount);
    }

    [Fact]
    public async Task Expired_Visibility_Redeselivers_With_A_New_Lease_And_Fencing_Token()
    {
        TestClock clock = new(Start);
        FakeSqsQueue queue = new(clock);
        SqsDispatchQueue adapter = CreateAdapter(queue, clock);

        await adapter.EnqueueAsync(Request("key_expire", attemptId: "attempt_expire"), CancellationToken.None);

        DispatchLease stale = await ClaimAsync(adapter, leaseDuration: TimeSpan.FromSeconds(30));
        clock.Advance(TimeSpan.FromSeconds(31));

        DispatchLease current = await ClaimAsync(adapter, owner: "worker_new", leaseDuration: TimeSpan.FromSeconds(30));

        Assert.Equal(stale.DispatchId, current.DispatchId);
        Assert.NotEqual(stale.LeaseId, current.LeaseId);
        Assert.True(current.FencingToken > stale.FencingToken);
        Assert.Equal(0, queue.CompletedCount); // not completed; redelivered, still live
        Assert.Equal(1, queue.MessageCount);

        // The stale lease is fenced and never removes or overwrites the current outcome.
        DispatchCompletionResult fenced = await CompleteAsync(adapter, stale, SubmissionOutcome.AcceptedByTransport, "receipt_stale");
        Assert.Equal(DispatchCompletionStatus.LeaseFenced, fenced.Status);

        DispatchCompletionResult accepted = await CompleteAsync(adapter, current, SubmissionOutcome.AcceptedByTransport, "receipt_current");
        Assert.Equal(DispatchCompletionStatus.Recorded, accepted.Status);
    }

    [Fact]
    public async Task Duplicate_Ack_Is_Harmless_And_Does_Not_Reopen_The_Dispatch()
    {
        TestClock clock = new(Start);
        FakeSqsQueue queue = new(clock);
        SqsDispatchQueue adapter = CreateAdapter(queue, clock);

        await adapter.EnqueueAsync(Request("key_duplicate_ack"), CancellationToken.None);
        DispatchLease lease = await ClaimAsync(adapter);

        DispatchCompletionResult first = await CompleteAsync(adapter, lease, SubmissionOutcome.AcceptedByTransport, "receipt_1");
        Assert.Equal(DispatchCompletionStatus.Recorded, first.Status);

        DispatchCompletionResult duplicate = await CompleteAsync(adapter, lease, SubmissionOutcome.AcceptedByTransport, "receipt_2");
        Assert.Equal(DispatchCompletionStatus.AlreadyCompleted, duplicate.Status);
        Assert.Equal(lease.DispatchId, duplicate.DispatchId);

        // The duplicate ack neither changes the outcome nor frees the dispatch.
        Assert.Equal(DispatchClaimStatus.LeaseUnavailable, (await ClaimExpectUnavailableAsync(adapter)).Status);
        Assert.Equal(1, queue.MessageCount);
        Assert.Equal(1, queue.CompletedCount);
    }

    [Fact]
    public async Task Unknown_Outcome_Is_Terminal_And_Never_Requeued()
    {
        TestClock clock = new(Start);
        FakeSqsQueue queue = new(clock);
        SqsDispatchQueue adapter = CreateAdapter(queue, clock);

        await adapter.EnqueueAsync(Request("key_unknown"), CancellationToken.None);
        DispatchLease lease = await ClaimAsync(adapter);

        DispatchCompletionResult result = await CompleteAsync(adapter, lease, SubmissionOutcome.Unknown);
        Assert.Equal(DispatchCompletionStatus.Recorded, result.Status);

        // No blind resend and no failover: the ambiguous dispatch is terminal and unclaimed.
        Assert.Equal(DispatchClaimStatus.LeaseUnavailable, (await ClaimExpectUnavailableAsync(adapter)).Status);
        Assert.Equal(1, queue.MessageCount);
        Assert.Equal(1, queue.CompletedCount);
    }

    [Fact]
    public async Task Transient_Outcome_Does_Not_Auto_Requeue_And_A_New_Attempt_Is_Claimable()
    {
        TestClock clock = new(Start);
        FakeSqsQueue queue = new(clock);
        SqsDispatchQueue adapter = CreateAdapter(queue, clock);

        await adapter.EnqueueAsync(Request("key_transient", attemptId: "attempt_transient"), CancellationToken.None);
        DispatchLease lease = await ClaimAsync(adapter);

        DispatchCompletionResult result = await CompleteAsync(adapter, lease, SubmissionOutcome.NotAcceptedTransient);
        Assert.Equal(DispatchCompletionStatus.Recorded, result.Status);

        // The adapter never retries; a retry is a new attempt with a new dispatch key.
        Assert.Equal(DispatchClaimStatus.LeaseUnavailable, (await ClaimExpectUnavailableAsync(adapter)).Status);

        DispatchEnqueueResult retry = await adapter.EnqueueAsync(
            Request("key_transient_retry", attemptId: "attempt_retry"),
            CancellationToken.None);
        Assert.Equal(DispatchEnqueueStatus.Enqueued, retry.Status);
        Assert.NotEqual(lease.DispatchId, retry.DispatchId);
        Assert.Equal(2, queue.MessageCount);

        DispatchLease retried = await ClaimAsync(adapter, owner: "worker_retry");
        Assert.Equal("attempt_retry", retried.AttemptId);
    }

    [Fact]
    public async Task Invalid_Enqueue_Is_Rejected_Before_Any_Send_And_Unavailable_Is_Typed_And_Redacted()
    {
        TestClock clock = new(Start);
        FakeSqsQueue queue = new(clock);
        SqsDispatchQueue adapter = CreateAdapter(queue, clock);

        await Assert.ThrowsAsync<ArgumentException>(
            () => adapter.EnqueueAsync(Request("key_invalid") with { MessageId = "  " }, CancellationToken.None));

        Assert.Equal(0, queue.SendCalls);
        Assert.Equal(0, queue.MessageCount);

        DispatchClaimResult badClaim = await adapter.ClaimAsync("", "worker_a", TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.Equal(DispatchClaimStatus.Rejected, badClaim.Status);
        Assert.False(string.IsNullOrWhiteSpace(badClaim.Reason));

        DispatchCompletionResult badCompletion = await adapter.CompleteAsync(
            new DispatchCompletionRequest
            {
                DispatchId = "dispatch_missing",
                LeaseId = "lease_local",
                FencingToken = 1,
                Outcome = SubmissionOutcome.AcceptedByTransport
            },
            CancellationToken.None);
        Assert.Equal(DispatchCompletionStatus.Rejected, badCompletion.Status);

        queue.FailAll = true;

        DispatchEnqueueResult unavailableEnqueue = await adapter.EnqueueAsync(
            Request("key_unavailable", recipientId: "recipient_secret_fixture"),
            CancellationToken.None);
        Assert.Equal(DispatchEnqueueStatus.QueueUnavailable, unavailableEnqueue.Status);
        Assert.Equal(string.Empty, unavailableEnqueue.DispatchId);
        Assert.Equal(
            "The queue is unavailable; the dispatch was not enqueued.",
            unavailableEnqueue.Reason);
        Assert.DoesNotContain("recipient_secret_fixture", unavailableEnqueue.Reason ?? string.Empty);
        Assert.DoesNotContain("key_unavailable", unavailableEnqueue.Reason ?? string.Empty);

        DispatchClaimResult unavailableClaim = await adapter.ClaimAsync(Tenant, "worker_a", TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.Equal(DispatchClaimStatus.QueueUnavailable, unavailableClaim.Status);
        Assert.Equal("The queue is unavailable; no lease was granted.", unavailableClaim.Reason);

        DispatchCompletionResult unavailableCompletion = await adapter.CompleteAsync(
            new DispatchCompletionRequest
            {
                DispatchId = "dispatch_unavailable",
                LeaseId = "lease_local",
                FencingToken = 1,
                Outcome = SubmissionOutcome.AcceptedByTransport
            },
            CancellationToken.None);
        Assert.Equal(DispatchCompletionStatus.QueueUnavailable, unavailableCompletion.Status);
        Assert.Equal("The queue is unavailable; the outcome was not recorded.", unavailableCompletion.Reason);
    }

    [Fact]
    public async Task Change_Visibility_Extends_The_Lease_Until_It_Expires_Then_Redeselivers()
    {
        TestClock clock = new(Start);
        FakeSqsQueue queue = new(clock);
        SqsDispatchQueue adapter = CreateAdapter(queue, clock);

        await adapter.EnqueueAsync(Request("key_visibility", attemptId: "attempt_visibility"), CancellationToken.None);

        DispatchLease lease = await ClaimAsync(adapter, leaseDuration: TimeSpan.FromSeconds(30));

        Assert.True(
            await adapter.Client.ChangeMessageVisibilityAsync(
                VisibilityRequest(lease, TimeSpan.FromMinutes(10)),
                CancellationToken.None));

        // Still inside the extended lease: nothing is claimable, and no redelivery happened.
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(DispatchClaimStatus.LeaseUnavailable, (await ClaimExpectUnavailableAsync(adapter)).Status);
        Assert.Equal(1, queue.MessageCount);

        // Past the extended deadline: redelivery with a new receipt handle and fencing token.
        clock.Advance(TimeSpan.FromMinutes(9));
        DispatchLease redelivered = await ClaimAsync(adapter, owner: "worker_new");

        Assert.Equal(lease.DispatchId, redelivered.DispatchId);
        Assert.NotEqual(lease.LeaseId, redelivered.LeaseId);
        Assert.True(redelivered.FencingToken > lease.FencingToken);
        Assert.Equal(1, queue.MessageCount);
        Assert.Equal(0, queue.CompletedCount);
    }

    [Fact]
    public async Task Adapter_Holds_Only_The_Injected_Seam_And_No_Network_Or_Aws_Sdk_Type()
    {
        BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        Type[] networkTypes =
        [
            typeof(HttpClient),
            typeof(TcpClient),
            typeof(Socket),
            typeof(Uri)
        ];

        foreach (FieldInfo field in typeof(SqsDispatchQueue).GetFields(flags))
        {
            Assert.DoesNotContain(networkTypes, network => network.IsAssignableFrom(field.FieldType));
        }

        foreach (PropertyInfo property in typeof(SqsDispatchQueue).GetProperties(flags))
        {
            Assert.DoesNotContain(networkTypes, network => network.IsAssignableFrom(property.PropertyType));
        }

        Assert.IsAssignableFrom<IDispatchQueue>(new SqsDispatchQueue(
            new FakeSqsQueue(new TestClock(Start)),
            "https://sqs.local/queue_local_fixture"));

        Type[] seamTypes =
        [
            typeof(ISqsQueueClient),
            typeof(SqsMessageEnvelope),
            typeof(SqsSendRequest),
            typeof(SqsSendReceipt),
            typeof(SqsReceiveRequest),
            typeof(SqsReceivedMessage),
            typeof(SqsDeleteRequest),
            typeof(SqsDeleteReceipt),
            typeof(SqsVisibilityRequest)
        ];

        foreach (Type type in seamTypes.Append(typeof(SqsDispatchQueue)))
        {
            const BindingFlags members = BindingFlags.DeclaredOnly | BindingFlags.Instance |
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            var exposedTypes = type.GetFields(members).Select(field => field.FieldType)
                .Concat(type.GetProperties(members).Select(property => property.PropertyType))
                .Concat(type.GetConstructors(members).SelectMany(constructor =>
                    constructor.GetParameters().Select(parameter => parameter.ParameterType)))
                .Concat(type.GetMethods(members).SelectMany(method =>
                    method.GetParameters().Select(parameter => parameter.ParameterType).Append(method.ReturnType)));

            foreach (Type exposed in exposedTypes)
            {
                Assert.False(IsProviderSpecific(exposed), $"{type.Name} exposes or stores {exposed}.");
            }
        }

        bool IsProviderSpecific(Type type) =>
            networkTypes.Any(network => network.IsAssignableFrom(type)) ||
            (type.Assembly.GetName().Name?.StartsWith("AWSSDK", StringComparison.Ordinal) ?? false) ||
            (type.HasElementType && IsProviderSpecific(type.GetElementType()!)) ||
            (type.IsGenericType && type.GetGenericArguments().Any(IsProviderSpecific));
    }

    [Fact]
    public void Aws_Sdk_Is_Confined_To_The_Infrastructure_Client()
    {
        var directory = new System.IO.DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !System.IO.File.Exists(
            System.IO.Path.Combine(directory.FullName, "Mailer.sln")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        var source = System.IO.Path.Combine(directory.FullName, "src");
        var sdkReference = new System.Text.RegularExpressions.Regex(
            @"\bAmazon\s*\.|\bAWSSDK\.", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        Assert.NotEmpty(System.IO.Directory.GetFiles(source, "*.csproj", System.IO.SearchOption.AllDirectories));
        foreach (string file in System.IO.Directory.EnumerateFiles(source, "*", System.IO.SearchOption.AllDirectories))
        {
            var relative = System.IO.Path.GetRelativePath(source, file).Replace('\\', '/');
            if (relative.Split('/').Any(part => part is "bin" or "obj"))
            {
                continue;
            }

            // SQS remains confined to its original client and the feedback queue adapter
            // (MLR-0270). MLR-0076 explicitly permits only the SES v2 client and its provider
            // request/outcome mappers.
            if (relative is "Mailer.Infrastructure/AwsSqsQueueClient.cs" or
                "Mailer.Infrastructure/Mailer.Infrastructure.csproj" or
                "Mailer.Feedback.Worker/SesFeedbackQueue.cs" or
                "Mailer.Transport.Ses/AwsSesSubmitClient.cs" or
                "Mailer.Transport.Ses/SesRequestMapper.cs" or
                "Mailer.Transport.Ses/SesOutcomeMapper.cs" or
                "Mailer.Transport.Ses/Mailer.Transport.Ses.csproj")
            {
                continue;
            }

            if (file.EndsWith(".cs", StringComparison.Ordinal) || file.EndsWith(".csproj", StringComparison.Ordinal))
            {
                Assert.False(sdkReference.IsMatch(System.IO.File.ReadAllText(file)),
                    $"AWS SDK reference outside its approved infrastructure seam: {relative}.");
            }
        }
    }

    [Fact]
    public void Feedback_Queue_Default_Construction_Enforces_Guard_And_Client_Ownership()
    {
        Dictionary<string, string?> baseSettings = new(StringComparer.Ordinal)
        {
            ["Mailer:Feedback:Region"] = "us-east-1",
            ["Mailer:Feedback:QueueUrl"] = "https://sqs.us-east-1.amazonaws.com/123456789012/mailer-ses-feedback-dev",
            ["Mailer:Feedback:TopicArn"] = "arn:aws:sns:us-east-1:123456789012:mailer-ses-feedback-dev",
            ["Mailer:Feedback:ConfigurationSet"] = "mailer-dev-config",
            ["Mailer:Feedback:TenantId"] = "tenant_local_fixture",
            ["Mailer:Feedback:AppId"] = "app_local_fixture",
            ["Mailer:Feedback:StreamId"] = "stream_local_fixture",
            ["Mailer:Feedback:RouteVersionId"] = "route_v1",
            ["Mailer:Feedback:HandoffNamespace"] = "mailer.handoff.dev",
            ["Mailer:Feedback:CallbackNamespace"] = "mailer.callback.dev",
            ["Mailer:Feedback:ConnectionString"] = "Host=127.0.0.1;Database=mailer_test;Username=mailer_test"
        };

        SesFeedbackWorkerOptions localOptions = SesFeedbackWorkerOptions.Parse(baseSettings);
        int factoryCalls = 0;
        Assert.Throws<InvalidOperationException>(() => AwsSesFeedbackQueue.CreateDefault(
            localOptions,
            _ =>
            {
                factoryCalls++;
                return CreateTrackingSqsProxy(out TrackingSqsProxy _);
            }));
        Assert.Equal(0, factoryCalls);

        Dictionary<string, string?> remoteDisabledSettings = new(baseSettings, StringComparer.Ordinal)
        {
            ["Mailer:Feedback:RuntimeMode"] = "Remote",
            ["Mailer:Feedback:LiveProviderRouteEnabled"] = "false",
            ["Mailer:Feedback:ConnectionString"] = "Host=db.example.invalid;Database=mailer;Username=mailer;SslMode=Require"
        };
        SesFeedbackWorkerOptions remoteDisabledOptions = SesFeedbackWorkerOptions.Parse(remoteDisabledSettings);
        Assert.Throws<InvalidOperationException>(() => AwsSesFeedbackQueue.CreateDefault(
            remoteDisabledOptions,
            _ =>
            {
                factoryCalls++;
                return CreateTrackingSqsProxy(out TrackingSqsProxy _);
            }));
        Assert.Equal(0, factoryCalls);

        Dictionary<string, string?> remoteEnabledSettings = new(remoteDisabledSettings, StringComparer.Ordinal)
        {
            ["Mailer:Feedback:LiveProviderRouteEnabled"] = "true"
        };
        SesFeedbackWorkerOptions remoteEnabledOptions = SesFeedbackWorkerOptions.Parse(remoteEnabledSettings);

        IAmazonSQS ownedClient = CreateTrackingSqsProxy(out TrackingSqsProxy ownedTracker);
        using (AwsSesFeedbackQueue ownedQueue = AwsSesFeedbackQueue.CreateDefault(
            remoteEnabledOptions,
            _ =>
            {
                factoryCalls++;
                return ownedClient;
            }))
        {
            Assert.Equal(1, factoryCalls);
            Assert.Equal(0, ownedTracker.DisposeCalls);
        }

        Assert.Equal(1, ownedTracker.DisposeCalls);

        IAmazonSQS injectedClient = CreateTrackingSqsProxy(out TrackingSqsProxy injectedTracker);
        using (new AwsSesFeedbackQueue(injectedClient, remoteEnabledOptions))
        {
            Assert.Equal(0, injectedTracker.DisposeCalls);
        }

        Assert.Equal(0, injectedTracker.DisposeCalls);
    }

    private static IAmazonSQS CreateTrackingSqsProxy(out TrackingSqsProxy tracker)
    {
        IAmazonSQS proxy = DispatchProxy.Create<IAmazonSQS, TrackingSqsProxy>();
        tracker = (TrackingSqsProxy)(object)proxy;
        return proxy;
    }

    private class TrackingSqsProxy : DispatchProxy
    {
        public int DisposeCalls { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IDisposable.Dispose))
            {
                DisposeCalls++;
                return null;
            }

            throw new NotSupportedException($"Unexpected IAmazonSQS member call: {targetMethod?.Name}");
        }
    }
}
