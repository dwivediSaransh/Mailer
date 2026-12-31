using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Ports;
using Mailer.Tests.Fixtures.ProprietaryMta;
using Mailer.Transport.Fake;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// MLR-0240: focused verification of the isolated retry and destination-cap scheduler prototype
/// (<see cref="DeliveryScheduler"/>) using a deterministic clock, <see cref="FakeEmailTransport"/>,
/// bounded destination concurrency, retry and expiry, restart/replay, and loop prevention.
/// </summary>
public sealed class MtaSchedulerTests
{
    private const string FixtureSender = "bounce@mailer-sender.invalid";
    private static readonly DateTimeOffset BaseTime = new(2030, 1, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task BoundedDestinationConcurrency_CapsPerDomain_WhileAllowingOtherDestinations()
    {
        using var scratch = new FixtureScratchDirectory("mlr0240-concurrency");
        using var spool = new DurableSpool(new DurableSpoolOptions(scratch.FullPath));
        var clock = new DeterministicSchedulerClock(BaseTime);
        var fakeTransport = new FakeEmailTransport(clock: () => clock.GetUtcNow());
        var gatedTransport = new GatedFakeTransport(fakeTransport);

        var options = new DeliverySchedulerOptions(
            MaxConcurrencyPerDestination: 2,
            MaxGlobalConcurrency: 4);
        using var scheduler = new DeliveryScheduler(spool, gatedTransport, clock, options);

        // Enqueue 3 messages to dest-a.invalid and 2 messages to dest-b.invalid.
        for (int i = 1; i <= 3; i++)
        {
            await scheduler.EnqueueAsync(
                CreateEnvelope($"user{i}@dest-a.invalid", $"Subject: A{i}\r\n\r\nbody"),
                $"msg-a-{i}");
        }

        for (int i = 1; i <= 2; i++)
        {
            await scheduler.EnqueueAsync(
                CreateEnvelope($"user{i}@dest-b.invalid", $"Subject: B{i}\r\n\r\nbody"),
                $"msg-b-{i}");
        }

        // Hold dest-a.invalid deliveries at the transport gate; dest-b.invalid completes immediately.
        gatedTransport.HoldDomain("dest-a.invalid");

        Task<SchedulerPumpReport> firstPumpTask = scheduler.PumpOnceAsync();
        await gatedTransport.WaitForHeldCountAsync(2, TimeSpan.FromSeconds(5));
        await gatedTransport.WaitForDomainCompletedCountAsync("dest-b.invalid", 2, TimeSpan.FromSeconds(5));

        // While 2 dest-a.invalid deliveries are in flight, both dest-b.invalid deliveries have completed,
        // and the 3rd dest-a.invalid message must remain deferred by the destination cap.
        Assert.Equal(2, gatedTransport.GetActiveCount("dest-a.invalid"));
        Assert.Equal(2, gatedTransport.GetPeakConcurrency("dest-a.invalid"));
        Assert.Equal(2, fakeTransport.ReceivedRequests.Count(r => r.Recipient.Address.EndsWith("@dest-b.invalid", StringComparison.Ordinal)));

        gatedTransport.ReleaseAllHeld();
        SchedulerPumpReport firstReport = await firstPumpTask;

        Assert.Equal(4, firstReport.DispatchedCount);
        Assert.Equal(4, firstReport.DeliveredCount);
        Assert.Equal(1, firstReport.DeferredByDestinationCapCount);
        Assert.Equal(1, spool.QueuedCount);

        // Second pump drains the remaining 3rd dest-a.invalid message.
        SchedulerPumpReport secondReport = await scheduler.PumpOnceAsync();
        Assert.Equal(1, secondReport.DispatchedCount);
        Assert.Equal(1, secondReport.DeliveredCount);
        Assert.Equal(0, spool.QueuedCount);
        Assert.Equal(2, gatedTransport.GetPeakConcurrency("dest-a.invalid"));
    }

    [Fact]
    public async Task TransientRetry_RespectsDeterministicBackoff_AndDeliversWhenClockAdvances()
    {
        using var scratch = new FixtureScratchDirectory("mlr0240-retry");
        using var spool = new DurableSpool(new DurableSpoolOptions(scratch.FullPath));
        var clock = new DeterministicSchedulerClock(BaseTime);
        var fakeTransport = new FakeEmailTransport(clock: () => clock.GetUtcNow());
        var flakyTransport = new ScriptedTransientTransport(fakeTransport, transientFailuresBeforeSuccess: 2);

        var options = new DeliverySchedulerOptions(
            MaxAttempts: 4,
            BaseRetryDelay: TimeSpan.FromSeconds(10),
            MaxRetryDelay: TimeSpan.FromMinutes(2),
            DefaultMessageTtl: TimeSpan.FromMinutes(10));
        using var scheduler = new DeliveryScheduler(spool, flakyTransport, clock, options);

        ScheduledDeliveryRecord initial = await scheduler.EnqueueAsync(
            CreateEnvelope("user@accepted.invalid", "Subject: Retry\r\n\r\nhello"),
            "msg-retry-1");

        // Attempt 1: transient failure -> RetryScheduled at BaseTime + 10s.
        SchedulerPumpReport pass1 = await scheduler.PumpOnceAsync();
        Assert.Equal(1, pass1.DispatchedCount);
        Assert.Equal(1, pass1.RetryScheduledCount);

        ScheduledDeliveryRecord after1 = (await scheduler.GetRecordAsync(initial.SpoolId))!;
        Assert.Equal(ScheduledDeliveryState.RetryScheduled, after1.State);
        Assert.Equal(1, after1.AttemptCount);
        Assert.Equal(BaseTime.AddSeconds(10), after1.NextAttemptAtUtc);

        // Before backoff deadline: pump must not dispatch.
        clock.Advance(TimeSpan.FromSeconds(9));
        SchedulerPumpReport earlyPass = await scheduler.PumpOnceAsync();
        Assert.Equal(0, earlyPass.DispatchedCount);
        Assert.Equal(1, flakyTransport.TotalCalls);

        // Advance to deadline -> Attempt 2: transient failure -> RetryScheduled at +20s.
        clock.Advance(TimeSpan.FromSeconds(1));
        SchedulerPumpReport pass2 = await scheduler.PumpOnceAsync();
        Assert.Equal(1, pass2.DispatchedCount);
        Assert.Equal(1, pass2.RetryScheduledCount);

        ScheduledDeliveryRecord after2 = (await scheduler.GetRecordAsync(initial.SpoolId))!;
        Assert.Equal(2, after2.AttemptCount);
        Assert.Equal(BaseTime.AddSeconds(30), after2.NextAttemptAtUtc);

        // Advance to 2nd retry deadline -> Attempt 3: accepted by FakeEmailTransport.
        clock.Advance(TimeSpan.FromSeconds(20));
        SchedulerPumpReport pass3 = await scheduler.PumpOnceAsync();
        Assert.Equal(1, pass3.DispatchedCount);
        Assert.Equal(1, pass3.DeliveredCount);
        Assert.Equal(0, spool.QueuedCount);

        ScheduledDeliveryRecord after3 = (await scheduler.GetRecordAsync(initial.SpoolId))!;
        Assert.Equal(ScheduledDeliveryState.Delivered, after3.State);
        Assert.Equal(3, after3.AttemptCount);
        Assert.False(string.IsNullOrWhiteSpace(after3.TransportReceiptId));
        Assert.Single(fakeTransport.ReceivedRequests);
    }

    [Fact]
    public async Task ExpiryAndTerminalOutcomes_DeadLetterWithoutExtraRetries()
    {
        using var scratch = new FixtureScratchDirectory("mlr0240-expiry");
        using var spool = new DurableSpool(new DurableSpoolOptions(scratch.FullPath));
        var clock = new DeterministicSchedulerClock(BaseTime);
        var fakeTransport = new FakeEmailTransport(clock: () => clock.GetUtcNow());

        var options = new DeliverySchedulerOptions(
            MaxAttempts: 5,
            BaseRetryDelay: TimeSpan.FromSeconds(10),
            DefaultMessageTtl: TimeSpan.FromSeconds(25));
        using var scheduler = new DeliveryScheduler(spool, fakeTransport, clock, options);

        // 1. Throttled recipient (FakeEmailTransport returns NotAcceptedTransient with DeterministicDelay = 30s).
        ScheduledDeliveryRecord throttled = await scheduler.EnqueueAsync(
            CreateEnvelope("slow@throttled.invalid", "Subject: Expire\r\n\r\nbody"),
            "msg-expire-1",
            expiresAtUtc: BaseTime.AddSeconds(45));

        // 2. Permanent reject recipient (FakeEmailTransport returns NotAcceptedPermanent).
        ScheduledDeliveryRecord permanent = await scheduler.EnqueueAsync(
            CreateEnvelope("bad@terminal-reject.invalid", "Subject: Perm\r\n\r\nbody"),
            "msg-perm-1");

        // 3. Policy blocked recipient (FakeEmailTransport returns PolicyBlocked).
        ScheduledDeliveryRecord blocked = await scheduler.EnqueueAsync(
            CreateEnvelope("deny@policy-blocked.invalid", "Subject: Policy\r\n\r\nbody"),
            "msg-policy-1");

        // 4. Message that expires before its first dispatch attempt.
        ScheduledDeliveryRecord preExpired = await scheduler.EnqueueAsync(
            CreateEnvelope("late@accepted.invalid", "Subject: Late\r\n\r\nbody"),
            "msg-late-1",
            expiresAtUtc: BaseTime.AddSeconds(3));

        // Advance clock by 4s so msg-late-1 expires before dispatch, while others dispatch.
        clock.Advance(TimeSpan.FromSeconds(4));
        SchedulerPumpReport pass1 = await scheduler.PumpOnceAsync();

        Assert.Equal(3, pass1.DispatchedCount);
        Assert.Equal(1, pass1.RetryScheduledCount);
        Assert.Equal(2, pass1.TerminalFailedCount);
        Assert.Equal(1, pass1.ExpiredCount);

        Assert.Equal(ScheduledDeliveryState.FailedPermanent, (await scheduler.GetRecordAsync(permanent.SpoolId))!.State);
        Assert.Equal(ScheduledDeliveryState.PolicyBlocked, (await scheduler.GetRecordAsync(blocked.SpoolId))!.State);
        Assert.Equal(ScheduledDeliveryState.Expired, (await scheduler.GetRecordAsync(preExpired.SpoolId))!.State);

        // Throttled message next attempt is at 4s + 30s = 34s; dispatch at 34s -> next attempt 64s >= 45s TTL -> Expired!
        clock.Advance(TimeSpan.FromSeconds(30));
        SchedulerPumpReport pass2 = await scheduler.PumpOnceAsync();
        Assert.Equal(1, pass2.DispatchedCount);
        Assert.Equal(1, pass2.ExpiredCount);
        Assert.Equal(ScheduledDeliveryState.Expired, (await scheduler.GetRecordAsync(throttled.SpoolId))!.State);
        Assert.Equal(0, spool.QueuedCount);
    }

    [Fact]
    public async Task RestartAndReplay_PreservesRetryState_AndSuppressesDuplicateUpstreamDelivery()
    {
        using var scratch = new FixtureScratchDirectory("mlr0240-restart");
        var clock = new DeterministicSchedulerClock(BaseTime);
        var fakeTransport = new FakeEmailTransport(clock: () => clock.GetUtcNow());
        var flakyTransport = new ScriptedTransientTransport(fakeTransport, transientFailuresBeforeSuccess: 1);

        var options = new DeliverySchedulerOptions(
            MaxAttempts: 3,
            BaseRetryDelay: TimeSpan.FromSeconds(15));

        string pendingSpoolId;
        string deliveredSpoolId;

        using (var initialSpool = new DurableSpool(new DurableSpoolOptions(scratch.FullPath)))
        using (var initialScheduler = new DeliveryScheduler(initialSpool, flakyTransport, clock, options))
        {
            ScheduledDeliveryRecord rec1 = await initialScheduler.EnqueueAsync(
                CreateEnvelope("retry@accepted.invalid", "Subject: RestartRetry\r\n\r\nbody1"),
                "msg-restart-retry");
            pendingSpoolId = rec1.SpoolId;

            // Pump once: transient failure schedules retry at BaseTime + 15s.
            SchedulerPumpReport report1 = await initialScheduler.PumpOnceAsync();
            Assert.Equal(1, report1.RetryScheduledCount);

            // Enqueue and deliver a second message completely before restart.
            flakyTransport.ResetTransientFailures(0);
            ScheduledDeliveryRecord rec2 = await initialScheduler.EnqueueAsync(
                CreateEnvelope("done@accepted.invalid", "Subject: AlreadyDone\r\n\r\nbody2"),
                "msg-restart-done");
            deliveredSpoolId = rec2.SpoolId;

            clock.Advance(TimeSpan.FromSeconds(5));
            SchedulerPumpReport report2 = await initialScheduler.PumpOnceAsync();
            Assert.Equal(1, report2.DeliveredCount);
            Assert.Equal(1, initialSpool.QueuedCount);
        }

        // Restart spool & scheduler on the same directory.
        using var restartedSpool = new DurableSpool(new DurableSpoolOptions(scratch.FullPath));
        using var restartedScheduler = new DeliveryScheduler(restartedSpool, flakyTransport, clock, options);

        // Before NextAttemptAtUtc (BaseTime + 15s, currently at BaseTime + 5s): nothing dispatches.
        SchedulerPumpReport beforeDeadline = await restartedScheduler.PumpOnceAsync();
        Assert.Equal(0, beforeDeadline.DispatchedCount);

        // Re-submitting the already-delivered MessageId must be duplicate-suppressed with zero transport calls.
        int callsBeforeReplay = fakeTransport.ReceivedRequests.Count;
        ScheduledDeliveryRecord replayDelivered = await restartedScheduler.EnqueueAsync(
            CreateEnvelope("done@accepted.invalid", "Subject: AlreadyDone\r\n\r\nbody2"),
            "msg-restart-done");
        Assert.Equal(ScheduledDeliveryState.DuplicateSuppressed, replayDelivered.State);
        Assert.Equal(deliveredSpoolId, replayDelivered.SpoolId);
        Assert.Equal(callsBeforeReplay, fakeTransport.ReceivedRequests.Count);

        // Advance clock to BaseTime + 15s: recovered pending message completes on attempt 2.
        clock.Advance(TimeSpan.FromSeconds(10));
        SchedulerPumpReport afterDeadline = await restartedScheduler.PumpOnceAsync();
        Assert.Equal(1, afterDeadline.DispatchedCount);
        Assert.Equal(1, afterDeadline.DeliveredCount);
        Assert.Equal(0, restartedSpool.QueuedCount);

        ScheduledDeliveryRecord finalPending = (await restartedScheduler.GetRecordAsync(pendingSpoolId))!;
        Assert.Equal(ScheduledDeliveryState.Delivered, finalPending.State);
        Assert.Equal(2, finalPending.AttemptCount);
    }

    [Fact]
    public async Task LoopPrevention_RejectsSelfTraceAndExcessiveHops_WithoutCallingTransport()
    {
        using var scratch = new FixtureScratchDirectory("mlr0240-loop");
        using var spool = new DurableSpool(new DurableSpoolOptions(scratch.FullPath));
        var clock = new DeterministicSchedulerClock(BaseTime);
        var fakeTransport = new FakeEmailTransport(clock: () => clock.GetUtcNow());

        var options = new DeliverySchedulerOptions(
            MaxHops: 3,
            LocalMtaIdentity: "mta-local-fixture.invalid");
        using var scheduler = new DeliveryScheduler(spool, fakeTransport, clock, options);

        // 1. Received header already contains LocalMtaIdentity.
        ScheduledDeliveryRecord selfReceivedLoop = await scheduler.EnqueueAsync(
            CreateEnvelope(
                "user@accepted.invalid",
                "Received: from edge.invalid by mta-local-fixture.invalid; Thu, 31 Dec 2026 12:00:00 +0000\r\nSubject: Loop1\r\n\r\nbody"),
            "msg-loop-received");
        Assert.Equal(ScheduledDeliveryState.LoopDetected, selfReceivedLoop.State);

        // 2. X-Mailer-Loop-Trace contains LocalMtaIdentity.
        ScheduledDeliveryRecord traceLoop = await scheduler.EnqueueAsync(
            CreateEnvelope(
                "user@accepted.invalid",
                "X-Mailer-Loop-Trace: relay1.invalid, mta-local-fixture.invalid\r\nSubject: Loop2\r\n\r\nbody"),
            "msg-loop-trace");
        Assert.Equal(ScheduledDeliveryState.LoopDetected, traceLoop.State);

        // 3. Hop count >= MaxHops (3 Received headers).
        ScheduledDeliveryRecord maxHopsLoop = await scheduler.EnqueueAsync(
            CreateEnvelope(
                "user@accepted.invalid",
                "Received: from h1.invalid\r\nReceived: from h2.invalid\r\nReceived: from h3.invalid\r\nSubject: Loop3\r\n\r\nbody"),
            "msg-loop-maxhops");
        Assert.Equal(ScheduledDeliveryState.LoopDetected, maxHopsLoop.State);

        // Pump must not dispatch any of the loop-rejected messages.
        SchedulerPumpReport report = await scheduler.PumpOnceAsync();
        Assert.Equal(0, report.DispatchedCount);
        Assert.Equal(0, spool.QueuedCount);
        Assert.Empty(fakeTransport.ReceivedRequests);
    }

    private static PrivateSmtpEnvelope CreateEnvelope(string rcptTo, string mimeText) =>
        new(
            HeloDomain: "client.invalid",
            MailFrom: FixtureSender,
            RcptTo: rcptTo,
            UnstuffedMime: Encoding.UTF8.GetBytes(mimeText));

    private sealed class GatedFakeTransport(FakeEmailTransport inner) : IEmailTransport
    {
        private readonly ConcurrentDictionary<string, bool> _heldDomains = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, int> _activeByDomain = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, int> _peakByDomain = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, int> _completedByDomain = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<TaskCompletionSource<bool>> _waiters = [];
        private readonly object _gate = new();
        private int _heldCount;

        public void HoldDomain(string domain) => _heldDomains[domain] = true;

        public void ReleaseAllHeld()
        {
            List<TaskCompletionSource<bool>> toRelease;
            lock (_gate)
            {
                _heldDomains.Clear();
                toRelease = _waiters.ToList();
                _waiters.Clear();
            }

            foreach (TaskCompletionSource<bool> tcs in toRelease)
            {
                tcs.TrySetResult(true);
            }
        }

        public async Task WaitForHeldCountAsync(int expectedCount, TimeSpan timeout)
        {
            DateTime deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                lock (_gate)
                {
                    if (_heldCount >= expectedCount)
                    {
                        return;
                    }
                }

                await Task.Delay(10);
            }

            throw new TimeoutException($"Timed out waiting for {expectedCount} held deliveries.");
        }

        public async Task WaitForDomainCompletedCountAsync(string domain, int expectedCount, TimeSpan timeout)
        {
            DateTime deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                if (_completedByDomain.GetValueOrDefault(domain, 0) >= expectedCount)
                {
                    return;
                }

                await Task.Delay(10);
            }

            throw new TimeoutException($"Timed out waiting for {expectedCount} completed deliveries for {domain}.");
        }

        public int GetActiveCount(string domain) => _activeByDomain.GetValueOrDefault(domain, 0);

        public int GetPeakConcurrency(string domain) => _peakByDomain.GetValueOrDefault(domain, 0);

        public async Task<SubmissionResult> SubmitAsync(TransportSubmission request, CancellationToken cancellationToken)
        {
            string domain = request.Recipient.Address.Split('@')[1];
            int current = _activeByDomain.AddOrUpdate(domain, 1, (_, prev) => prev + 1);
            _peakByDomain.AddOrUpdate(domain, current, (_, prev) => Math.Max(prev, current));

            try
            {
                TaskCompletionSource<bool>? waiter = null;
                lock (_gate)
                {
                    if (_heldDomains.ContainsKey(domain))
                    {
                        waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        _waiters.Add(waiter);
                        _heldCount++;
                    }
                }

                if (waiter is not null)
                {
                    await waiter.Task.WaitAsync(cancellationToken);
                }

                SubmissionResult result = await inner.SubmitAsync(request, cancellationToken);
                _completedByDomain.AddOrUpdate(domain, 1, (_, prev) => prev + 1);
                return result;
            }
            finally
            {
                _activeByDomain.AddOrUpdate(domain, 0, (_, prev) => Math.Max(0, prev - 1));
            }
        }
    }

    private sealed class ScriptedTransientTransport(FakeEmailTransport inner, int transientFailuresBeforeSuccess) : IEmailTransport
    {
        private int _remainingTransientFailures = transientFailuresBeforeSuccess;
        private int _totalCalls;

        public int TotalCalls => Volatile.Read(ref _totalCalls);

        public void ResetTransientFailures(int count) => Interlocked.Exchange(ref _remainingTransientFailures, count);

        public Task<SubmissionResult> SubmitAsync(TransportSubmission request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _totalCalls);
            int remaining = Interlocked.Decrement(ref _remainingTransientFailures);
            if (remaining >= 0)
            {
                return Task.FromResult(new SubmissionResult
                {
                    Outcome = SubmissionOutcome.NotAcceptedTransient,
                    TransportInstanceId = inner.TransportInstanceId,
                    ProviderDiagnostic = "scripted_transient_failure",
                    PhaseEvidence = "fake_in_memory_delay"
                });
            }

            return inner.SubmitAsync(request, cancellationToken);
        }
    }
}
