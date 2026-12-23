using System;
using Mailer.Application.Dispatch;
using Mailer.Ports;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for the bounded deterministic retry schedule: only a proven preacceptance
/// transient non-acceptance with an explicit resend authorization schedules anything; accepted,
/// permanent, policy-blocked, unknown and unmatched outcomes never retry; the delay doubles from
/// a base up to a ceiling; jitter comes from the injected random; the attempt cap and the absolute
/// window expiry both refuse; and a contradictory record is refused rather than treated as
/// permissive. Pure policy decisions with an injected clock and seeded random; no database or
/// transport.
/// </summary>
public sealed class RetryPolicyTests
{
    private static readonly DateTimeOffset WindowStart = new(2026, 12, 21, 9, 0, 0, TimeSpan.Zero);

    private static readonly DateTimeOffset WindowEnd = WindowStart.AddHours(4);

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static ReconciliationResult Transient(int attempt, bool authorized = true) => new()
    {
        Status = ReconciliationStatus.ReconciledNotAcceptedTransient,
        Disposition = ReconciliationDisposition.RecordNotAccepted,
        AttemptId = $"attempt-{attempt}",
        TransportInstanceId = "transport-1",
        ResendAuthorized = authorized
    };

    private static RetryScheduleInput Input(
        ReconciliationResult result,
        int attempt,
        DateTimeOffset lastAttemptAt,
        DateTimeOffset expiresAt) => new(result, attempt, lastAttemptAt, expiresAt);

    private static RetrySchedulePlan Plan(
        ReconciliationResult result,
        int attempt,
        DateTimeOffset lastAttemptAt,
        DateTimeOffset expiresAt,
        TimeProvider? clock = null,
        int seed = 1234,
        RetryScheduleOptions? options = null) =>
        RetrySchedule.CreatePlan(
            Input(result, attempt, lastAttemptAt, expiresAt),
            clock ?? new FixedTimeProvider(DateTimeOffset.MaxValue),
            new Random(seed),
            options);

    [Fact]
    public void Plan_ReprovenTransient_Schedules_NextAttempt_Before_Window_End()
    {
        var plan = Plan(
            Transient(1),
            attempt: 1,
            lastAttemptAt: WindowStart,
            expiresAt: WindowEnd);

        Assert.True(plan.IsRetry);
        Assert.Equal(2, plan.AttemptNumber);
        Assert.NotNull(plan.NextAttemptAt);
        Assert.NotNull(plan.Delay);

        // Base 30s plus up to 25% jitter, always after the attempt that produced the result.
        Assert.InRange(plan.Delay!.Value, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(37));
        Assert.Equal(WindowStart.Add(plan.Delay.Value), plan.NextAttemptAt);
        Assert.True(plan.NextAttemptAt < WindowEnd);
    }

    [Fact]
    public void Plan_Doubles_Delay_Up_To_The_Ceiling_Then_Stays_There()
    {
        var options = new RetryScheduleOptions(
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMinutes(5),
            maxAttempts: 50,
            jitterFraction: 0);

        var delays = new List<TimeSpan>();
        for (var attempt = 1; attempt <= 8; attempt++)
        {
            delays.Add(Plan(Transient(attempt), attempt, WindowStart, WindowEnd, options: options).Delay!.Value);
        }

        Assert.Equal(
                    new[]
                    {
                        TimeSpan.FromSeconds(30),
                        TimeSpan.FromSeconds(60),
                        TimeSpan.FromSeconds(120),
                        TimeSpan.FromSeconds(240),
                        TimeSpan.FromMinutes(5),
                        TimeSpan.FromMinutes(5),
                        TimeSpan.FromMinutes(5),
                        TimeSpan.FromMinutes(5)
                    },
                    delays);

        Assert.Equal(delays, delays.OrderBy(d => d).ToArray());
        Assert.All(delays, d => Assert.True(d <= TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public void Plan_At_The_Attempt_Cap_Does_Not_Retry()
    {
        var options = new RetryScheduleOptions(
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMinutes(5),
            maxAttempts: 5,
            jitterFraction: 0);

        var plan = Plan(Transient(5), 5, WindowStart, WindowEnd, options: options);

        Assert.False(plan.IsRetry);
        Assert.Equal(RetryScheduleOutcome.DoNotRetry, plan.Outcome);
        Assert.Null(plan.NextAttemptAt);
        Assert.Null(plan.Delay);
        Assert.Contains("cap", plan.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Plan_Beyond_The_Attempt_Cap_Does_Not_Retry()
    {
        var plan = Plan(Transient(99), 99, WindowStart, WindowEnd);

        Assert.False(plan.IsRetry);
        Assert.Contains("cap", plan.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Plan_When_Next_Attempt_Would_Pass_Window_End_Does_Not_Retry()
    {
        var plan = Plan(Transient(1), 1, WindowEnd.AddSeconds(-20), WindowEnd);

        Assert.False(plan.IsRetry);
        Assert.Null(plan.NextAttemptAt);
        Assert.Contains("expiry", plan.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Plan_When_Next_Attempt_Lands_Exactly_On_Window_End_Allows_It()
    {
        var options = new RetryScheduleOptions(
            TimeSpan.FromSeconds(60),
            TimeSpan.FromSeconds(60),
            maxAttempts: 10,
            jitterFraction: 0);

        var plan = Plan(Transient(1), 1, WindowEnd.AddSeconds(-60), WindowEnd, options: options);

        Assert.True(plan.IsRetry);
        Assert.Equal(WindowEnd, plan.NextAttemptAt);
    }

    [Fact]
    public void Plan_When_Window_Is_Already_Closed_Does_Not_Retry()
    {
        var plan = Plan(Transient(1), 1, WindowEnd, WindowEnd);

        Assert.False(plan.IsRetry);
        Assert.Contains("closed", plan.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Plan_Accepted_By_Transport_Does_Not_Retry()
    {
        var plan = Plan(
            new ReconciliationResult
            {
                Status = ReconciliationStatus.ReconciledAcceptedByTransport,
                Disposition = ReconciliationDisposition.RecordAccepted,
                AttemptId = "attempt-1",
                TransportInstanceId = "transport-1",
                ResendAuthorized = false
            },
            attempt: 1,
            lastAttemptAt: WindowStart,
            expiresAt: WindowEnd);

        Assert.False(plan.IsRetry);
        Assert.Equal(RetryScheduleOutcome.DoNotRetry, plan.Outcome);
        Assert.Null(plan.NextAttemptAt);
    }

    [Fact]
    public void Plan_Permanent_Non_Acceptance_Does_Not_Retry()
    {
        var plan = Plan(
            new ReconciliationResult
            {
                Status = ReconciliationStatus.ReconciledNotAcceptedPermanent,
                Disposition = ReconciliationDisposition.RecordNotAccepted,
                AttemptId = "attempt-1",
                TransportInstanceId = "transport-1",
                ResendAuthorized = false
            },
            attempt: 1,
            lastAttemptAt: WindowStart,
            expiresAt: WindowEnd);

        Assert.False(plan.IsRetry);
        Assert.Equal(RetryScheduleOutcome.DoNotRetry, plan.Outcome);
    }

    [Fact]
    public void Plan_Policy_Blocked_Does_Not_Retry()
    {
        var plan = Plan(
            new ReconciliationResult
            {
                Status = ReconciliationStatus.ReconciledPolicyBlocked,
                Disposition = ReconciliationDisposition.RecordNotAccepted,
                AttemptId = "attempt-1",
                TransportInstanceId = "transport-1",
                ResendAuthorized = false
            },
            attempt: 1,
            lastAttemptAt: WindowStart,
            expiresAt: WindowEnd);

        Assert.False(plan.IsRetry);
        Assert.Equal(RetryScheduleOutcome.DoNotRetry, plan.Outcome);
    }

    [Fact]
    public void Plan_Unknown_Is_Quarantined_And_Unmatched_Is_Escalated()
    {
        var unknown = Plan(
            new ReconciliationResult
            {
                Status = ReconciliationStatus.StillUnknown,
                Disposition = ReconciliationDisposition.QuarantineUnknown,
                AttemptId = "attempt-1",
                TransportInstanceId = "transport-1",
                ResendAuthorized = false
            },
            attempt: 1,
            lastAttemptAt: WindowStart,
            expiresAt: WindowEnd);

        Assert.Equal(RetryScheduleOutcome.QuarantineUnknown, unknown.Outcome);
        Assert.Null(unknown.NextAttemptAt);
        Assert.Null(unknown.Delay);

        var unmatched = Plan(
            new ReconciliationResult
            {
                Status = ReconciliationStatus.Unmatched,
                Disposition = ReconciliationDisposition.EscalateForReview,
                AttemptId = "attempt-1",
                TransportInstanceId = "transport-1",
                ResendAuthorized = false
            },
            attempt: 1,
            lastAttemptAt: WindowStart,
            expiresAt: WindowEnd);

        Assert.Equal(RetryScheduleOutcome.EscalateForReview, unmatched.Outcome);
        Assert.Null(unmatched.NextAttemptAt);
        Assert.Null(unmatched.Delay);
    }

    [Fact]
    public void Plan_Contradictory_Resend_Flag_Does_Not_Retry()
    {
        // Accepted with a resend flag, and transient without one: both must refuse rather than throw
        // or retry.
        var accepted = Plan(
            new ReconciliationResult
            {
                Status = ReconciliationStatus.ReconciledAcceptedByTransport,
                Disposition = ReconciliationDisposition.RecordAccepted,
                AttemptId = "attempt-1",
                TransportInstanceId = "transport-1",
                ResendAuthorized = true
            },
            attempt: 1,
            lastAttemptAt: WindowStart,
            expiresAt: WindowEnd);

        Assert.False(accepted.IsRetry);
        Assert.Equal(RetryScheduleOutcome.DoNotRetry, accepted.Outcome);

        var transientWithoutAuthorization = Plan(Transient(1, authorized: false), 1, WindowStart, WindowEnd);

        Assert.False(transientWithoutAuthorization.IsRetry);
        Assert.Equal(RetryScheduleOutcome.DoNotRetry, transientWithoutAuthorization.Outcome);

        var unknownWithAuthorization = Plan(
            new ReconciliationResult
            {
                Status = ReconciliationStatus.StillUnknown,
                Disposition = ReconciliationDisposition.QuarantineUnknown,
                AttemptId = "attempt-1",
                TransportInstanceId = "transport-1",
                ResendAuthorized = true
            },
            attempt: 1,
            lastAttemptAt: WindowStart,
            expiresAt: WindowEnd);

        Assert.False(unknownWithAuthorization.IsRetry);
        Assert.Equal(RetryScheduleOutcome.DoNotRetry, unknownWithAuthorization.Outcome);
    }

    [Fact]
    public void Plan_Future_Attempt_Stamp_Does_Not_Retry()
    {
        var clock = new FixedTimeProvider(WindowStart);

        var plan = RetrySchedule.CreatePlan(
            Input(Transient(1), 1, WindowStart.AddHours(1), WindowEnd),
            clock,
            new Random(7));

        Assert.False(plan.IsRetry);
        Assert.Contains("future", plan.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Plan_With_Jitter_Is_Deterministic_For_A_Seed_And_Varies_Across_Seeds()
    {
        var options = new RetryScheduleOptions(
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMinutes(5),
            maxAttempts: 10,
            jitterFraction: 0.5);

        var first = Plan(Transient(1), 1, WindowStart, WindowEnd, seed: 4242, options: options);
        var second = Plan(Transient(1), 1, WindowStart, WindowEnd, seed: 4242, options: options);

        Assert.Equal(first.NextAttemptAt, second.NextAttemptAt);
        Assert.Equal(first.Delay, second.Delay);

        var delays = new HashSet<TimeSpan>();
        for (var seed = 0; seed < 20; seed++)
        {
            delays.Add(Plan(Transient(1), 1, WindowStart, WindowEnd, seed: seed, options: options).Delay!.Value);
        }

        Assert.True(delays.Count > 1, "Jitter with a 50% fraction must not produce a single constant delay.");
        Assert.All(delays, d => Assert.InRange(d, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(45)));
    }

    [Fact]
    public void Plan_Never_Schedules_Beyond_The_Ceiling_Or_Window_End_For_High_Attempts()
    {
        var options = new RetryScheduleOptions(
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMinutes(1),
            maxAttempts: 50,
            jitterFraction: 0);

        for (var attempt = 1; attempt <= 20; attempt++)
        {
            var plan = Plan(Transient(attempt), attempt, WindowStart, WindowEnd, options: options);

            if (plan.IsRetry)
            {
                Assert.Equal(attempt + 1, plan.AttemptNumber);
                Assert.True(plan.Delay!.Value <= options.MaxDelay);
                Assert.True(plan.NextAttemptAt <= WindowEnd);
            }
            else
            {
                Assert.Equal(RetryScheduleOutcome.DoNotRetry, plan.Outcome);
                Assert.Null(plan.NextAttemptAt);
            }
        }
    }

    [Fact]
    public void Plan_Rejects_Invalid_Inputs()
    {
        var options = new RetryScheduleOptions(
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMinutes(5),
            maxAttempts: 5,
            jitterFraction: 0);

        Assert.Throws<ArgumentException>(() =>
            Plan(Transient(0), 0, WindowStart, WindowEnd, options: options));

        Assert.Throws<ArgumentException>(() => new RetryScheduleOptions(
            TimeSpan.Zero,
            TimeSpan.FromMinutes(5),
            5,
            0));

        Assert.Throws<ArgumentException>(() => new RetryScheduleOptions(
            TimeSpan.FromSeconds(30),
            TimeSpan.FromSeconds(10),
            5,
            0));

        Assert.Throws<ArgumentException>(() => new RetryScheduleOptions(
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMinutes(5),
            0,
            0));

        Assert.Throws<ArgumentException>(() => new RetryScheduleOptions(
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMinutes(5),
            5,
            -0.1));

        Assert.Throws<ArgumentException>(() => new RetryScheduleOptions(
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMinutes(5),
            5,
            1.5));
    }
}