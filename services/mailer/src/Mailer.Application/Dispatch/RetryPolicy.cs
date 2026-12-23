using System;
using Mailer.Ports;

namespace Mailer.Application.Dispatch;

/// <summary>
/// Outcome of scheduling the next attempt for one reconciled submission.
/// </summary>
public enum RetryScheduleOutcome
{
    /// <summary>A next attempt is scheduled under the cap and the retry window expiry.</summary>
    Retry,

    /// <summary>No retry is authorized; the handoff is settled or the budget is exhausted.</summary>
    DoNotRetry,

    /// <summary>The outcome is ambiguous; quarantine it and never blind-resend.</summary>
    QuarantineUnknown,

    /// <summary>The attempt cannot be matched to a known submission; escalate for review.</summary>
    EscalateForReview
}

/// <summary>
/// A scheduled next attempt. Only ids, the attempt number, timestamps and a delay cross the
/// boundary; no recipient, content or credential is carried.
/// </summary>
public sealed record RetrySchedulePlan(
    RetryScheduleOutcome Outcome,
    int AttemptNumber,
    DateTimeOffset? NextAttemptAt,
    TimeSpan? Delay,
    string Reason)
{
    /// <summary>True only when a concrete next attempt timestamp was scheduled.</summary>
    public bool IsRetry => Outcome == RetryScheduleOutcome.Retry;
}

/// <summary>
/// The facts one scheduling decision needs: the reconciled result, the one-based number of the
/// attempt that produced it, when that attempt ran, and the absolute end of the retry window.
/// </summary>
public sealed record RetryScheduleInput(
    ReconciliationResult Result,
    int AttemptNumber,
    DateTimeOffset LastAttemptAt,
    DateTimeOffset ExpiresAt);

/// <summary>
/// Bounded deterministic schedule configuration. The base delay doubles per attempt up to
/// <see cref="MaxDelay"/>; a fraction of the delay is added as jitter; <see cref="MaxAttempts"/>
/// caps the number of attempts; <see cref="ExpiresAt"/> in the input caps the window.
/// </summary>
public sealed class RetryScheduleOptions
{
    /// <summary>30s base, doubling to a 5-minute ceiling, five attempts, 25% jitter.</summary>
    public static RetryScheduleOptions Default { get; } = new(
        TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(5),
        5,
        0.25);

    public RetryScheduleOptions(
        TimeSpan baseDelay,
        TimeSpan maxDelay,
        int maxAttempts,
        double jitterFraction)
    {
        if (baseDelay <= TimeSpan.Zero)
        {
            throw new ArgumentException("The base delay must be positive.", nameof(baseDelay));
        }

        if (maxDelay < baseDelay)
        {
            throw new ArgumentException("The maximum delay must be at least the base delay.", nameof(maxDelay));
        }

        if (maxAttempts < 1)
        {
            throw new ArgumentException("The attempt cap must be at least one.", nameof(maxAttempts));
        }

        if (jitterFraction is < 0 or > 1)
        {
            throw new ArgumentException("The jitter fraction must be between 0 and 1.", nameof(jitterFraction));
        }

        BaseDelay = baseDelay;
        MaxDelay = maxDelay;
        MaxAttempts = maxAttempts;
        JitterFraction = jitterFraction;
    }

    public TimeSpan BaseDelay { get; }

    public TimeSpan MaxDelay { get; }

    public int MaxAttempts { get; }

    public double JitterFraction { get; }
}

/// <summary>
/// Turns a reconciled result into the next scheduled attempt, or into an explicit refusal.
///
/// The only retryable input is the predecessor's own authorization: a proven preacceptance
/// transient non-acceptance with <see cref="ReconciliationResult.ResendAuthorized"/> true.
/// Accepted, permanent, policy-blocked, unknown and unmatched outcomes are never retried, and a
/// record that contradicts its own status is refused rather than treated as permissive.
///
/// The schedule is deterministic given the injected clock and random: the delay doubles from the
/// base up to <see cref="RetryScheduleOptions.MaxDelay"/>, jitter is drawn from the injected
/// random, and no attempt is ever scheduled after the window expiry or past the attempt cap.
/// </summary>
public static class RetrySchedule
{
    /// <summary>
    /// Plans the next attempt for <paramref name="input"/>.
    /// </summary>
    /// <param name="input">The reconciled result and the attempt facts.</param>
    /// <param name="clock">The injected clock used for the skew check.</param>
    /// <param name="random">The injected random source for jitter; tests seed it.</param>
    /// <param name="options">Schedule bounds; defaults to <see cref="RetryScheduleOptions.Default"/>.</param>
    /// <returns>The plan, or a refusal carrying the reason. Never throws for an unsettled outcome.</returns>
    public static RetrySchedulePlan CreatePlan(
        RetryScheduleInput input,
        TimeProvider clock,
        Random random,
        RetryScheduleOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(random);

        options ??= RetryScheduleOptions.Default;

        if (input.AttemptNumber < 1)
        {
            throw new ArgumentException("The attempt number must be at least one.", nameof(input));
        }

        if (input.LastAttemptAt == default)
        {
            throw new ArgumentException("The last attempt timestamp is required.", nameof(input));
        }

        if (input.ExpiresAt == default)
        {
            throw new ArgumentException("The retry window expiry is required.", nameof(input));
        }

        // Reuse the predecessor's classification. A contradictory record is refused, not permissive.
        ReconciliationDecision decision;
        try
        {
            decision = ReconciliationPolicy.Decide(input.Result);
        }
        catch (ArgumentException)
        {
            return Refuse(
                input,
                "The reconciliation record is contradictory; no retry is authorized.");
        }

        if (decision.Action != ReconciliationAction.AllowRetry)
        {
            return decision.Action switch
            {
                ReconciliationAction.QuarantineUnknown => new RetrySchedulePlan(
                    RetryScheduleOutcome.QuarantineUnknown,
                    input.AttemptNumber,
                    null,
                    null,
                    decision.Reason),

                ReconciliationAction.EscalateForReview => new RetrySchedulePlan(
                    RetryScheduleOutcome.EscalateForReview,
                    input.AttemptNumber,
                    null,
                    null,
                    decision.Reason),

                _ => Refuse(input, decision.Reason)
            };
        }

        if (input.AttemptNumber >= options.MaxAttempts)
        {
            return Refuse(
                input,
                $"The attempt cap of {options.MaxAttempts} is reached; no retry is scheduled.");
        }

        if (input.LastAttemptAt > clock.GetUtcNow())
        {
            return Refuse(
                input,
                "The last attempt is stamped in the future relative to the injected clock; no retry is scheduled.");
        }

        if (input.LastAttemptAt >= input.ExpiresAt)
        {
            return Refuse(
                input,
                "The retry window closed before this attempt completed; no retry is scheduled.");
        }

        var delay = GrowingDelay(input.AttemptNumber, options);
        var jitter = (int)Math.Floor(options.JitterFraction * delay.TotalMilliseconds * random.NextDouble());
        delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds + jitter, options.MaxDelay.TotalMilliseconds));

        var nextAttemptAt = input.LastAttemptAt + delay;
        if (nextAttemptAt > input.ExpiresAt)
        {
            return Refuse(
                input,
                "The next attempt would fall after the retry window expiry; no retry is scheduled.");
        }

        return new RetrySchedulePlan(
            RetryScheduleOutcome.Retry,
            input.AttemptNumber + 1,
            nextAttemptAt,
            delay,
            "Proven preacceptance transient non-acceptance; retry scheduled under the cap and expiry window.");
    }

    /// <summary>
    /// The capped exponential delay for a one-based attempt number: the base doubles per attempt
    /// and never exceeds the configured ceiling. Overflow-free because the loop stops at the ceiling.
    /// </summary>
    private static TimeSpan GrowingDelay(int attemptNumber, RetryScheduleOptions options)
    {
        var delay = options.BaseDelay;

        for (var attempt = 1; attempt < attemptNumber && delay < options.MaxDelay; attempt++)
        {
            delay = delay > options.MaxDelay / 2 ? options.MaxDelay : delay * 2;
        }

        return delay > options.MaxDelay ? options.MaxDelay : delay;
    }

    private static RetrySchedulePlan Refuse(RetryScheduleInput input, string reason) =>
        new(RetryScheduleOutcome.DoNotRetry, input.AttemptNumber, null, null, reason);
}