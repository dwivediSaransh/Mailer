using System;
using Mailer.Application.Security;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for the source-specific abuse threshold policy: per-source thresholds decide
/// which source pauses and which does not on identical metrics, the absolute complaint-count
/// threshold works independently of the rate, the rate is only conclusive at sufficient volume,
/// a threshold boundary pauses, zero observations and missing counts are indeterminate rather
/// than inferred as a zero rate or as abuse, an unconfigured source has no global default, and
/// a pause carries no fallback route or source. Pure in-memory coverage; no database, transport
/// or live mail.
/// </summary>
public sealed class AbuseSignalTests
{
    private static readonly DateTimeOffset WindowStart = new(2026, 12, 22, 0, 0, 0, TimeSpan.Zero);

    private static readonly DateTimeOffset WindowEnd = WindowStart.AddHours(1);

    [Fact]
    public void Rate_Threshold_Pauses_Only_The_Source_That_Exceeds_Its_Own_Rate()
    {
        var policy = AbuseSignalPolicy.From(
            new AbuseSourceThreshold("feedback.local", 0.05, 50, 100),
            new AbuseSourceThreshold("transactional", 0.20, 50, 100));

        // Both sources have identical metrics: 15 complaints in 200 sends (7.5%).
        var feedback = AbuseSignalPolicy.Evaluate(Input("feedback.local", 200, 15), policy);
        var transactional = AbuseSignalPolicy.Evaluate(Input("transactional", 200, 15), policy);

        Assert.True(feedback.IsPaused);
        Assert.False(feedback.IsAllowed);
        Assert.False(feedback.IsIndeterminate);
        Assert.Equal("feedback.local", feedback.Source);
        Assert.Contains("complaint_rate=0.075>=0.05", feedback.AuditReason, StringComparison.Ordinal);
        Assert.Single(feedback.BreachReasons);

        Assert.True(transactional.IsAllowed);
        Assert.Empty(transactional.BreachReasons);
        Assert.Equal(0.075, transactional.ComplaintRate!.Value, 10);
        Assert.DoesNotContain("complaint_rate", transactional.AuditReason, StringComparison.Ordinal);
    }

    [Fact]
    public void Absolute_Complaint_Count_Pauses_Even_Below_The_Rate_Threshold()
    {
        var policy = AbuseSignalPolicy.From(
            new AbuseSourceThreshold("support-mail", 0.50, 3, 1000));

        // 3 complaints in 20 sends is 15%, well under the 50% rate threshold, but the absolute
        // complaint threshold of 3 is met, so the source still pauses.
        var decision = AbuseSignalPolicy.Evaluate(Input("support-mail", 20, 3), policy);

        Assert.True(decision.IsPaused);
        Assert.Single(decision.BreachReasons);
        Assert.StartsWith("complaint_count=3>=3", decision.BreachReasons[0], StringComparison.Ordinal);
        Assert.DoesNotContain("complaint_rate", decision.BreachReasons[0], StringComparison.Ordinal);
        Assert.Contains("complaint_count=3>=3", decision.AuditReason, StringComparison.Ordinal);
    }

    [Fact]
    public void Low_Volume_Does_Not_Evaluate_The_Rate_So_Noise_Does_Not_Pause()
    {
        var policy = AbuseSignalPolicy.From(
            new AbuseSourceThreshold("beta-campaign", 0.05, 5, 1000));

        // 1 complaint in 10 sends is 10%, above the rate threshold, but the window is far below
        // the 1000 sends needed for a conclusive rate, so the rate is not evaluated and the
        // absolute count threshold of 5 is not met either.
        var decision = AbuseSignalPolicy.Evaluate(Input("beta-campaign", 10, 1), policy);

        Assert.True(decision.IsAllowed);
        Assert.Empty(decision.BreachReasons);
        Assert.Contains("minimum_sends=1000", decision.AuditReason, StringComparison.Ordinal);
        Assert.Equal(0.10, decision.ComplaintRate!.Value, 10);
    }

    [Fact]
    public void Rate_Threshold_Boundary_Is_Paused_When_The_Rate_Equals_The_Threshold()
    {
        var policy = AbuseSignalPolicy.From(
            new AbuseSourceThreshold("boundary", 0.05, 100, 100));

        // Exactly 10 complaints in 200 sends is exactly 5%: the comparison is inclusive.
        var decision = AbuseSignalPolicy.Evaluate(Input("boundary", 200, 10), policy);

        Assert.True(decision.IsPaused);
        Assert.Contains("complaint_rate=0.05>=0.05", decision.AuditReason, StringComparison.Ordinal);
        Assert.Single(decision.BreachReasons);
    }

    [Fact]
    public void Clean_Source_Is_Allowed_With_No_Breaches()
    {
        var policy = AbuseSignalPolicy.From(
            new AbuseSourceThreshold("clean", 0.05, 50, 100));

        var decision = AbuseSignalPolicy.Evaluate(Input("clean", 1000, 10), policy);

        Assert.True(decision.IsAllowed);
        Assert.False(decision.IsPaused);
        Assert.False(decision.IsIndeterminate);
        Assert.Empty(decision.BreachReasons);
        Assert.Equal(1000, decision.SendCount);
        Assert.Equal(10, decision.ComplaintCount);
        Assert.Equal(0.01, decision.ComplaintRate!.Value, 10);
        Assert.Contains("abuse_signal_allowed", decision.AuditReason, StringComparison.Ordinal);
        Assert.Contains("window=", decision.AuditReason, StringComparison.Ordinal);
    }

    [Fact]
    public void Zero_Observations_Are_Indeterminate_Not_A_Zero_Rate_And_Not_A_Pause()
    {
        var policy = AbuseSignalPolicy.From(
            new AbuseSourceThreshold("quiet", 0.01, 1, 1));

        // 0 sends and 0 complaints is 0/0, not a 0% rate and not abuse. Treating it as a zero
        // rate would allow; treating it as a breach would pause. Neither inference is allowed.
        var decision = AbuseSignalPolicy.Evaluate(Input("quiet", 0, 0), policy);

        Assert.True(decision.IsIndeterminate);
        Assert.False(decision.IsPaused);
        Assert.False(decision.IsAllowed);
        Assert.Null(decision.ComplaintRate);
        Assert.Contains("no_observations", decision.AuditReason, StringComparison.Ordinal);
        Assert.Contains("0/0", decision.AuditReason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, 10)]
    [InlineData(10, null)]
    [InlineData(null, null)]
    public void Missing_Counts_Are_Indeterminate_Without_Inference(int? sends, int? complaints)
    {
        var policy = AbuseSignalPolicy.From(
            new AbuseSourceThreshold("partial-metrics", 0.01, 1, 1));

        var decision = AbuseSignalPolicy.Evaluate(Input("partial-metrics", sends, complaints), policy);

        Assert.True(decision.IsIndeterminate);
        Assert.False(decision.IsPaused);
        Assert.False(decision.IsAllowed);
        Assert.Equal(sends, decision.SendCount);
        Assert.Equal(complaints, decision.ComplaintCount);
    }

    [Fact]
    public void Unconfigured_Source_Is_Indeterminate_Not_A_Global_Default_And_Not_A_Pause()
    {
        var policy = AbuseSignalPolicy.From(
            new AbuseSourceThreshold("feedback.local", 0.05, 5, 100));

        // Huge volume and many complaints would breach any plausible threshold, but the policy
        // has no source-specific entry for this source, so it must not invent one or pause.
        var decision = AbuseSignalPolicy.Evaluate(Input("newsletter.example", 10_000, 500), policy);

        Assert.True(decision.IsIndeterminate);
        Assert.False(decision.IsPaused);
        Assert.False(decision.IsAllowed);
        Assert.Contains("threshold_missing", decision.AuditReason, StringComparison.Ordinal);
        Assert.Contains("newsletter.example", decision.AuditReason, StringComparison.Ordinal);
    }

    [Fact]
    public void Pause_Is_Source_Scoped_With_No_Fallback_Source_Or_Route()
    {
        var policy = AbuseSignalPolicy.From(
            new AbuseSourceThreshold("feedback.local", 0.05, 50, 100),
            new AbuseSourceThreshold("transactional", 0.20, 50, 100));

        var paused = AbuseSignalPolicy.Evaluate(Input("feedback.local", 200, 15), policy);
        var clean = AbuseSignalPolicy.Evaluate(Input("transactional", 200, 0), policy);

        Assert.True(paused.IsPaused);
        Assert.Equal("feedback.local", paused.Source);
        Assert.True(clean.IsAllowed);

        // The policy has no route or attempt input: repeating the paused evaluation is identical,
        // and the policy contains only the configured sources, never an implicit fallback source.
        var repeat = AbuseSignalPolicy.Evaluate(Input("feedback.local", 200, 15), policy);
        Assert.Equal(paused.AuditReason, repeat.AuditReason);
        Assert.Equal(paused.BreachReasons, repeat.BreachReasons);
        Assert.Equal(new[] { "feedback.local", "transactional" }, policy.Sources.OrderBy(source => source, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void Invalid_Input_Fails_Fast_Instead_Of_Being_Indeterminate()
    {
        var policy = AbuseSignalPolicy.From(
            new AbuseSourceThreshold("src", 0.10, 1, 1));

        Assert.Throws<ArgumentException>(() => AbuseSignalPolicy.Evaluate(Input("", 10, 0), policy));
        Assert.Throws<ArgumentException>(() => AbuseSignalPolicy.Evaluate(Input("   ", 10, 0), policy));
        Assert.Throws<ArgumentException>(() => AbuseSignalPolicy.Evaluate(Input("a b", 10, 0), policy));
        Assert.Throws<ArgumentException>(() => AbuseSignalPolicy.Evaluate(Input("a\tb", 10, 0), policy));
        Assert.Throws<ArgumentOutOfRangeException>(() => AbuseSignalPolicy.Evaluate(Input("src", -1, 0), policy));
        Assert.Throws<ArgumentOutOfRangeException>(() => AbuseSignalPolicy.Evaluate(Input("src", 0, -1), policy));
        Assert.Throws<ArgumentException>(() => AbuseSignalPolicy.Evaluate(Input("src", 10, 0, WindowEnd, WindowStart), policy));
        Assert.Throws<ArgumentException>(() => AbuseSignalPolicy.Evaluate(Input("src", 10, 0, DateTimeOffset.MinValue, WindowEnd), policy));
        Assert.Throws<ArgumentNullException>(() => AbuseSignalPolicy.Evaluate(null!, policy));
        Assert.Throws<ArgumentNullException>(() => AbuseSignalPolicy.Evaluate(Input("src", 10, 0), null!));
    }

    [Fact]
    public void Threshold_Configuration_Must_Be_Source_Specific_And_Well_Formed()
    {
        Assert.Throws<ArgumentException>(() => AbuseSignalPolicy.From(new AbuseSourceThreshold("", 0.10, 1, 1)));
        Assert.Throws<ArgumentException>(() => AbuseSignalPolicy.From(new AbuseSourceThreshold("a b", 0.10, 1, 1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => AbuseSignalPolicy.From(new AbuseSourceThreshold("a", 0, 1, 1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => AbuseSignalPolicy.From(new AbuseSourceThreshold("a", 1.01, 1, 1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => AbuseSignalPolicy.From(new AbuseSourceThreshold("a", 0.10, 0, 1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => AbuseSignalPolicy.From(new AbuseSourceThreshold("a", 0.10, 1, 0)));
        Assert.Throws<ArgumentException>(() => AbuseSignalPolicy.From(
            new AbuseSourceThreshold("a", 0.10, 1, 1),
            new AbuseSourceThreshold("a", 0.20, 1, 1)));
        Assert.Throws<ArgumentNullException>(() => AbuseSignalPolicy.From((AbuseSourceThreshold[]?)null!));
    }

    private static AbuseSignalInput Input(
        string source,
        int? sends,
        int? complaints,
        DateTimeOffset? start = null,
        DateTimeOffset? end = null) =>
        new(source, sends, complaints, start ?? WindowStart, end ?? WindowEnd);
}