using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Mailer.Infrastructure;
using Mailer.Ports;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused tests for the local id-only dispatch queue: at-least-once id notifications,
/// idempotent duplicate publish, harmless duplicate acknowledgement, fenced stale completions,
/// terminal Unknown quarantine and the absence of bodies or addresses across the queue.
/// Local fixture only; no network and no real recipient.
/// </summary>
public sealed class LocalQueueTests
{
    private const string ContentHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private const string Tenant = "tenant_local_fixture";

    private static readonly DateTimeOffset Start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private sealed class TestClock
    {
        public DateTimeOffset Now { get; private set; }

        public TestClock(DateTimeOffset start) => Now = start;

        public void Advance(TimeSpan delta) => Now += delta;
    }

    private static LocalDispatchQueue CreateQueue(TestClock clock) => new(() => clock.Now);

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
        LocalDispatchQueue queue,
        string tenantId = Tenant,
        string owner = "worker_local",
        TimeSpan? leaseDuration = null)
    {
        DispatchClaimResult result = await queue.ClaimAsync(
            tenantId,
            owner,
            leaseDuration ?? TimeSpan.FromMinutes(2),
            CancellationToken.None);

        Assert.Equal(DispatchClaimStatus.Claimed, result.Status);
        Assert.NotNull(result.Lease);
        return result.Lease!;
    }

    private static async Task<DispatchClaimResult> ClaimExpectUnavailableAsync(
        LocalDispatchQueue queue,
        string tenantId = Tenant,
        string owner = "worker_x") =>
        await queue.ClaimAsync(tenantId, owner, TimeSpan.FromMinutes(2), CancellationToken.None);

    private static Task<DispatchCompletionResult> CompleteAsync(
        LocalDispatchQueue queue,
        DispatchLease lease,
        SubmissionOutcome outcome,
        string? receiptId = null) =>
        queue.CompleteAsync(
            new DispatchCompletionRequest
            {
                DispatchId = lease.DispatchId,
                LeaseId = lease.LeaseId,
                FencingToken = lease.FencingToken,
                Outcome = outcome,
                TransportReceiptId = receiptId
            },
            CancellationToken.None);

    [Fact]
    public async Task Enqueue_Then_Claim_Notifies_With_Ids_And_No_Payload()
    {
        LocalDispatchQueue queue = CreateQueue(new TestClock(Start));

        DispatchEnqueueResult enqueued = await queue.EnqueueAsync(Request("key_local_1"), CancellationToken.None);
        Assert.Equal(DispatchEnqueueStatus.Enqueued, enqueued.Status);
        Assert.False(string.IsNullOrWhiteSpace(enqueued.DispatchId));

        DispatchLease lease = await ClaimAsync(queue);

        Assert.Equal(enqueued.DispatchId, lease.DispatchId);
        Assert.Equal("attempt_local_fixture", lease.AttemptId);
        Assert.Equal("route_local_v1", lease.RouteVersionId);
        Assert.True(lease.ExpiresAt > Start);
        Assert.True(lease.FencingToken > 0);

        // The queue's request and lease records carry ids, a hash and timestamps only.
        Assert.Equal(
            new[] { "AttemptId", "ContentHash", "DispatchKey", "MessageId", "NotBefore", "RecipientId", "RouteVersionId", "TenantId" },
            typeof(DispatchEnqueueRequest).GetProperties().Select(property => property.Name).OrderBy(name => name, StringComparer.Ordinal));
        Assert.Equal(
            new[] { "AttemptId", "DispatchId", "ExpiresAt", "FencingToken", "LeaseId", "RouteVersionId" },
            typeof(DispatchLease).GetProperties().Select(property => property.Name).OrderBy(name => name, StringComparer.Ordinal));

        Assert.Equal(1, queue.DispatchCount);
    }

    [Fact]
    public async Task Duplicate_DispatchKey_Is_Idempotent_And_Keeps_The_Original_Dispatch()
    {
        LocalDispatchQueue queue = CreateQueue(new TestClock(Start));

        DispatchEnqueueResult first = await queue.EnqueueAsync(Request("key_duplicate", attemptId: "attempt_first"), CancellationToken.None);
        DispatchEnqueueResult second = await queue.EnqueueAsync(Request("key_duplicate", attemptId: "attempt_second"), CancellationToken.None);

        Assert.Equal(DispatchEnqueueStatus.Enqueued, first.Status);
        Assert.Equal(DispatchEnqueueStatus.AlreadyEnqueued, second.Status);
        Assert.Equal(first.DispatchId, second.DispatchId);

        // The later publish does not replace the stored dispatch or create a second entry.
        DispatchLease lease = await ClaimAsync(queue);
        Assert.Equal("attempt_first", lease.AttemptId);
        Assert.Equal(1, queue.DispatchCount);
    }

    [Fact]
    public async Task Claims_Are_Exclusive_And_FIFO_Within_A_Tenant()
    {
        LocalDispatchQueue queue = CreateQueue(new TestClock(Start));

        await queue.EnqueueAsync(Request("key_fifo_1", attemptId: "attempt_fifo_1"), CancellationToken.None);
        await queue.EnqueueAsync(Request("key_fifo_2", attemptId: "attempt_fifo_2"), CancellationToken.None);
        await queue.EnqueueAsync(Request("key_fifo_3", attemptId: "attempt_fifo_3"), CancellationToken.None);

        DispatchLease first = await ClaimAsync(queue, owner: "worker_a");
        DispatchLease second = await ClaimAsync(queue, owner: "worker_b");
        DispatchLease third = await ClaimAsync(queue, owner: "worker_c");

        Assert.Equal("attempt_fifo_1", first.AttemptId);
        Assert.Equal("attempt_fifo_2", second.AttemptId);
        Assert.Equal("attempt_fifo_3", third.AttemptId);
        Assert.NotEqual(first.DispatchId, second.DispatchId);
        Assert.NotEqual(second.DispatchId, third.DispatchId);

        // Every live lease is exclusive: a fourth claim finds nothing free.
        DispatchClaimResult fourth = await ClaimExpectUnavailableAsync(queue, owner: "worker_d");
        Assert.Equal(DispatchClaimStatus.LeaseUnavailable, fourth.Status);

        // Queues are scoped by tenant: a foreign tenant cannot claim this work.
        DispatchClaimResult foreign = await ClaimExpectUnavailableAsync(queue, tenantId: "tenant_other", owner: "worker_d");
        Assert.Equal(DispatchClaimStatus.LeaseUnavailable, foreign.Status);
    }

    [Fact]
    public async Task Future_NotBefore_Is_Not_Claimable_Until_It_Elapses()
    {
        TestClock clock = new(Start);
        LocalDispatchQueue queue = CreateQueue(clock);

        DispatchEnqueueResult enqueued = await queue.EnqueueAsync(
            Request("key_deferred", notBefore: Start.AddMinutes(5)),
            CancellationToken.None);

        Assert.Equal(DispatchClaimStatus.LeaseUnavailable, (await ClaimExpectUnavailableAsync(queue)).Status);

        clock.Advance(TimeSpan.FromMinutes(4));
        Assert.Equal(DispatchClaimStatus.LeaseUnavailable, (await ClaimExpectUnavailableAsync(queue)).Status);

        clock.Advance(TimeSpan.FromMinutes(1));
        DispatchLease lease = await ClaimAsync(queue);
        Assert.Equal(enqueued.DispatchId, lease.DispatchId);
    }

    [Fact]
    public async Task Duplicate_Completion_Is_Harmless_And_Does_Not_Reopen_The_Dispatch()
    {
        LocalDispatchQueue queue = CreateQueue(new TestClock(Start));
        await queue.EnqueueAsync(Request("key_duplicate_completion"), CancellationToken.None);
        DispatchLease lease = await ClaimAsync(queue);

        DispatchCompletionResult first = await CompleteAsync(queue, lease, SubmissionOutcome.AcceptedByTransport, "receipt_local_1");
        Assert.Equal(DispatchCompletionStatus.Recorded, first.Status);

        DispatchCompletionResult duplicate = await CompleteAsync(queue, lease, SubmissionOutcome.AcceptedByTransport, "receipt_local_2");
        Assert.Equal(DispatchCompletionStatus.AlreadyCompleted, duplicate.Status);
        Assert.Equal(lease.DispatchId, duplicate.DispatchId);

        // The duplicate ack neither changes the outcome nor frees the dispatch.
        Assert.Equal(DispatchClaimStatus.LeaseUnavailable, (await ClaimExpectUnavailableAsync(queue)).Status);
        Assert.Equal(1, queue.DispatchCount);
    }

    [Fact]
    public async Task Stale_Fencing_Token_Is_Fenced_And_Does_Not_Overwrite_The_New_Owner_Outcome()
    {
        TestClock clock = new(Start);
        LocalDispatchQueue queue = CreateQueue(clock);

        await queue.EnqueueAsync(Request("key_fence"), CancellationToken.None);

        DispatchLease stale = await ClaimAsync(queue, owner: "worker_old", leaseDuration: TimeSpan.FromSeconds(30));
        clock.Advance(TimeSpan.FromMinutes(1));

        DispatchLease current = await ClaimAsync(queue, owner: "worker_new");
        Assert.Equal(stale.DispatchId, current.DispatchId);
        Assert.NotEqual(stale.FencingToken, current.FencingToken);
        Assert.NotEqual(stale.LeaseId, current.LeaseId);

        DispatchCompletionResult fenced = await CompleteAsync(queue, stale, SubmissionOutcome.AcceptedByTransport, "receipt_stale");
        Assert.Equal(DispatchCompletionStatus.LeaseFenced, fenced.Status);

        DispatchCompletionResult accepted = await CompleteAsync(queue, current, SubmissionOutcome.AcceptedByTransport, "receipt_current");
        Assert.Equal(DispatchCompletionStatus.Recorded, accepted.Status);

        // The stale outcome never wins: the dispatch is terminal under the current lease.
        Assert.Equal(DispatchClaimStatus.LeaseUnavailable, (await ClaimExpectUnavailableAsync(queue)).Status);
    }

    [Fact]
    public async Task Unknown_Outcome_Is_Terminal_And_Never_Requeued()
    {
        LocalDispatchQueue queue = CreateQueue(new TestClock(Start));
        await queue.EnqueueAsync(Request("key_unknown"), CancellationToken.None);
        DispatchLease lease = await ClaimAsync(queue);

        DispatchCompletionResult result = await CompleteAsync(queue, lease, SubmissionOutcome.Unknown, null);
        Assert.Equal(DispatchCompletionStatus.Recorded, result.Status);

        // No blind resend and no failover: the ambiguous dispatch stays terminal and unclaimed.
        Assert.Equal(DispatchClaimStatus.LeaseUnavailable, (await ClaimExpectUnavailableAsync(queue)).Status);
        Assert.Equal(1, queue.DispatchCount);
    }

    [Fact]
    public async Task Transient_Outcome_Is_Recorded_Without_Auto_Requeue_And_New_Attempt_Is_Claimable()
    {
        LocalDispatchQueue queue = CreateQueue(new TestClock(Start));
        await queue.EnqueueAsync(Request("key_transient"), CancellationToken.None);
        DispatchLease lease = await ClaimAsync(queue);

        DispatchCompletionResult result = await CompleteAsync(queue, lease, SubmissionOutcome.NotAcceptedTransient, null);
        Assert.Equal(DispatchCompletionStatus.Recorded, result.Status);

        // The queue itself never retries; a retry is a new attempt with a new dispatch key.
        Assert.Equal(DispatchClaimStatus.LeaseUnavailable, (await ClaimExpectUnavailableAsync(queue)).Status);

        DispatchEnqueueResult retry = await queue.EnqueueAsync(
            Request("key_retry_1", attemptId: "attempt_retry_1"),
            CancellationToken.None);
        Assert.Equal(DispatchEnqueueStatus.Enqueued, retry.Status);
        Assert.NotEqual(lease.DispatchId, retry.DispatchId);

        DispatchLease retried = await ClaimAsync(queue, owner: "worker_retry");
        Assert.Equal("attempt_retry_1", retried.AttemptId);
    }

    [Fact]
    public async Task Invalid_Enqueue_Or_Claim_Is_Rejected_Before_Any_Record()
    {
        LocalDispatchQueue queue = CreateQueue(new TestClock(Start));

        await Assert.ThrowsAsync<ArgumentException>(
            () => queue.EnqueueAsync(Request("key_invalid") with { MessageId = "  " }, CancellationToken.None));

        DispatchClaimResult badClaim = await queue.ClaimAsync("", "worker_a", TimeSpan.FromMinutes(2), CancellationToken.None);
        Assert.Equal(DispatchClaimStatus.Rejected, badClaim.Status);
        Assert.False(string.IsNullOrWhiteSpace(badClaim.Reason));

        DispatchCompletionResult unknown = await queue.CompleteAsync(
            new DispatchCompletionRequest
            {
                DispatchId = "dispatch_does_not_exist",
                LeaseId = "lease_local",
                FencingToken = 1,
                Outcome = SubmissionOutcome.AcceptedByTransport
            },
            CancellationToken.None);

        Assert.Equal(DispatchCompletionStatus.Rejected, unknown.Status);
        Assert.Equal(0, queue.DispatchCount);
    }

    [Fact]
    public void Queue_Holds_No_Network_Client()
    {
        BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        Type[] networkTypes =
        [
            typeof(System.Net.Http.HttpClient),
            typeof(System.Net.Sockets.TcpClient),
            typeof(System.Net.Sockets.Socket),
            typeof(System.Uri)
        ];

        foreach (FieldInfo field in typeof(LocalDispatchQueue).GetFields(flags))
        {
            Assert.DoesNotContain(networkTypes, network => network.IsAssignableFrom(field.FieldType));
        }

        foreach (PropertyInfo property in typeof(LocalDispatchQueue).GetProperties(flags))
        {
            Assert.DoesNotContain(networkTypes, network => network.IsAssignableFrom(property.PropertyType));
        }
    }
}