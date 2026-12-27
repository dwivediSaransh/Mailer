using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;

namespace Mailer.Application.Security;

/// <summary>
/// Outcome of one source-scoped abuse threshold evaluation. The policy is pure: it takes the
/// observed window counts and the per-source thresholds and nothing else, so it cannot read a
/// route, transport, attempt or provider decision and cannot be routed around.
/// </summary>
public enum AbuseSignalOutcome
{
    /// <summary>
    /// Counts were observed for the window and neither the source's complaint-rate threshold nor
    /// its absolute complaint-count threshold is met.
    /// </summary>
    Allowed = 0,

    /// <summary>
    /// At least one source-specific threshold is met. The source must be paused; the decision
    /// names no alternate route and no fallback source, and every candidate sees the same verdict.
    /// </summary>
    Paused = 1,

    /// <summary>
    /// No conclusion can be drawn: a count is missing, the window has no observations (so the
    /// rate is 0/0 and undefined), or the source has no configured threshold. Missing data is
    /// never inferred as abuse and never inferred as a clean bill of health.
    /// </summary>
    Indeterminate = 2
}

/// <summary>
/// One observed window for one source. Counts are nullable on purpose: <c>null</c> means the
/// metric was not collected, while <c>0</c> means the metric was collected and the value is zero.
/// Collapsing the two is exactly the missing-data inference this policy exists to prevent.
/// </summary>
public sealed record AbuseSignalInput(
    string Source,
    int? SendCount,
    int? ComplaintCount,
    DateTimeOffset WindowStart,
    DateTimeOffset WindowEnd);

/// <summary>
/// One source's thresholds. Every source must be configured explicitly: there is no global
/// default and no fallback threshold, so an unconfigured source is indeterminate rather than
/// silently judged against somebody else's numbers. Construction is validated by
/// <see cref="AbuseSignalPolicy"/>, which is the only way a policy can be assembled.
/// </summary>
public sealed record AbuseSourceThreshold(
    string Source,
    double ComplaintRateThreshold,
    int ComplaintCountThreshold,
    int MinimumSendsForRate);

/// <summary>
/// Result of one abuse threshold evaluation. <see cref="BreachReasons"/> is empty for
/// <see cref="AbuseSignalOutcome.Allowed"/>, contains the machine-readable breach descriptions
/// for <see cref="AbuseSignalOutcome.Paused"/>, and carries exactly the missing-data reason for
/// <see cref="AbuseSignalOutcome.Indeterminate"/>. <see cref="AuditReason"/> is the stable text
/// an audit or an alert can quote without recomputation.
/// </summary>
public sealed record AbuseSignalDecision(
    AbuseSignalOutcome Outcome,
    string Source,
    string WindowDescription,
    int? SendCount,
    int? ComplaintCount,
    double? ComplaintRate,
    IReadOnlyList<string> BreachReasons,
    string AuditReason)
{
    /// <summary>True when a source-specific threshold is met and the source must be paused.</summary>
    public bool IsPaused => Outcome == AbuseSignalOutcome.Paused;

    /// <summary>True when counts were observed and no threshold is met.</summary>
    public bool IsAllowed => Outcome == AbuseSignalOutcome.Allowed;

    /// <summary>True when the observation is incomplete and no verdict may be drawn.</summary>
    public bool IsIndeterminate => Outcome == AbuseSignalOutcome.Indeterminate;
}

/// <summary>
/// Source-specific abuse thresholds: a complaint-rate threshold and a complaint-count threshold
/// per source, with the minimum send volume below which the rate is not conclusive. Evaluation
/// never guesses a missing threshold, a missing count or an empty window; it returns
/// <see cref="AbuseSignalOutcome.Indeterminate"/> with the reason instead of inventing a zero
/// rate, a default threshold or a pause. A pause is a per-source verdict with no fallback route
/// or source, so a paused sender cannot be replaced by choosing another candidate.
/// </summary>
public sealed class AbuseSignalPolicy
{
    private readonly Dictionary<string, AbuseSourceThreshold> _thresholds;

    /// <summary>
    /// Builds a policy from an explicit list of source thresholds. Duplicate or empty sources
    /// are rejected so a later entry can never silently override an earlier one.
    /// </summary>
    /// <exception cref="ArgumentException">The sequence is null, contains a null entry, a duplicate source, or an invalid source.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Any threshold is outside its allowed bounds.</exception>
    public AbuseSignalPolicy(IEnumerable<AbuseSourceThreshold> thresholds)
    {
        if (thresholds is null)
        {
            throw new ArgumentNullException(nameof(thresholds));
        }

        var map = new Dictionary<string, AbuseSourceThreshold>(StringComparer.Ordinal);
        foreach (var threshold in thresholds)
        {
            if (threshold is null)
            {
                throw new ArgumentException("A source threshold must not be null.", nameof(thresholds));
            }

            ValidateThreshold(threshold);

            if (!map.TryAdd(threshold.Source, threshold))
            {
                throw new ArgumentException($"Duplicate threshold configured for source '{threshold.Source}'.", nameof(thresholds));
            }
        }

        _thresholds = map;
    }

    private static void ValidateThreshold(AbuseSourceThreshold threshold)
    {
        if (string.IsNullOrWhiteSpace(threshold.Source)
            || threshold.Source.Any(char.IsWhiteSpace)
            || threshold.Source.Any(char.IsControl))
        {
            throw new ArgumentException(
                "A source threshold requires a non-empty source without whitespace or control characters.",
                nameof(threshold));
        }

        if (threshold.ComplaintRateThreshold <= 0 || threshold.ComplaintRateThreshold > 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(threshold),
                threshold.ComplaintRateThreshold,
                "The complaint rate threshold must be greater than zero and at most one.");
        }

        if (threshold.ComplaintCountThreshold < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(threshold),
                threshold.ComplaintCountThreshold,
                "The complaint count threshold must be at least one.");
        }

        if (threshold.MinimumSendsForRate < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(threshold),
                threshold.MinimumSendsForRate,
                "The minimum sends for a rate evaluation must be at least one.");
        }
    }

    /// <summary>Builds a policy from the supplied sources.</summary>
    public static AbuseSignalPolicy From(params AbuseSourceThreshold[] thresholds) => new(thresholds);

    /// <summary>The exact sources this policy knows; there is no implicit default source.</summary>
    public IReadOnlyCollection<string> Sources => _thresholds.Keys;

    /// <summary>
    /// Looks up the threshold for an exact source. A missing or blank source yields false and a
    /// null threshold; callers must treat that as indeterminate rather than applying a default.
    /// </summary>
    public bool TryGetThreshold(string source, [NotNullWhen(true)] out AbuseSourceThreshold? threshold)
    {
        threshold = null;
        if (string.IsNullOrWhiteSpace(source))
        {
            return false;
        }

        if (!_thresholds.TryGetValue(source, out var found))
        {
            return false;
        }

        threshold = found;
        return true;
    }

    /// <summary>
    /// Evaluates one source's window. A paused decision is identical for every candidate because
    /// the input carries no route or attempt; an indeterminate decision is never a pause and
    /// never an allow-with-evidence.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="input"/> or <paramref name="policy"/> is null.</exception>
    /// <exception cref="ArgumentException">The source is blank or malformed, the window is reversed, or a count is negative.</exception>
    public static AbuseSignalDecision Evaluate(AbuseSignalInput input, AbuseSignalPolicy policy)
    {
        if (input is null)
        {
            throw new ArgumentNullException(nameof(input));
        }

        if (policy is null)
        {
            throw new ArgumentNullException(nameof(policy));
        }

        ValidateInput(input);

        if (!policy.TryGetThreshold(input.Source, out var threshold))
        {
            return Indeterminate(
                input,
                "threshold_missing",
                $"No source-specific threshold is configured for '{input.Source}'; missing configuration must not be inferred as abuse or as permission to proceed.");
        }

        if (input.SendCount is null || input.ComplaintCount is null)
        {
            var missing = input.SendCount is null ? "send_count" : "complaint_count";
            return Indeterminate(
                input,
                $"{missing}_missing",
                $"The {missing} metric was not collected for the window; it must not be treated as zero or as abuse.");
        }

        var sends = input.SendCount.Value;
        var complaints = input.ComplaintCount.Value;

        if (sends == 0 && complaints == 0)
        {
            return Indeterminate(
                input,
                "no_observations",
                "The window has zero sends and zero complaints, so the complaint rate is 0/0 and undefined; missing data must not be inferred as a zero rate or as abuse.");
        }

        if (sends == 0)
        {
            return Indeterminate(
                input,
                "rate_undefined",
                $"Complaints were observed ({complaints}) but the window has zero sends, so the rate denominator is missing; the rate must not be inferred.");
        }

        var rate = (double)complaints / sends;
        var breaches = new List<string>();

        if (sends >= threshold.MinimumSendsForRate && rate >= threshold.ComplaintRateThreshold)
        {
            breaches.Add($"complaint_rate={rate.ToString("0.###", CultureInfo.InvariantCulture)}>={threshold.ComplaintRateThreshold.ToString("0.###", CultureInfo.InvariantCulture)}");
        }

        if (complaints >= threshold.ComplaintCountThreshold)
        {
            breaches.Add($"complaint_count={complaints}>={threshold.ComplaintCountThreshold}");
        }

        var outcome = breaches.Count == 0 ? AbuseSignalOutcome.Allowed : AbuseSignalOutcome.Paused;
        var audit = BuildAudit(input, threshold, rate, breaches, outcome);

        return new AbuseSignalDecision(
            outcome,
            input.Source,
            DescribeWindow(input),
            sends,
            complaints,
            rate,
            breaches,
            audit);
    }

    private static AbuseSignalDecision Indeterminate(
        AbuseSignalInput input,
        string reason,
        string explanation)
    {
        double? rate = null;
        if (input.SendCount is int sends && input.ComplaintCount is int complaints && sends > 0)
        {
            rate = (double)complaints / sends;
        }

        var audit = $"abuse_signal_indeterminate reason={reason} source={input.Source} window={DescribeWindow(input)} " +
                    $"sends={FormatCount(input.SendCount)} complaints={FormatCount(input.ComplaintCount)} " +
                    $"rate={FormatRate(rate)} detail=\"{explanation}\"";

        return new AbuseSignalDecision(
            AbuseSignalOutcome.Indeterminate,
            input.Source,
            DescribeWindow(input),
            input.SendCount,
            input.ComplaintCount,
            rate,
            new[] { reason },
            audit);
    }

    private static string BuildAudit(
        AbuseSignalInput input,
        AbuseSourceThreshold threshold,
        double rate,
        IReadOnlyList<string> breaches,
        AbuseSignalOutcome outcome)
    {
        var detail = breaches.Count == 0 ? "no source-specific threshold is met" : string.Join("; ", breaches);
        return $"abuse_signal_{outcome.ToString().ToLowerInvariant()} source={input.Source} window={DescribeWindow(input)} " +
               $"sends={input.SendCount} complaints={input.ComplaintCount} rate={rate.ToString("0.###", CultureInfo.InvariantCulture)} " +
               $"threshold_rate={threshold.ComplaintRateThreshold.ToString("0.###", CultureInfo.InvariantCulture)} " +
               $"threshold_count={threshold.ComplaintCountThreshold} minimum_sends={threshold.MinimumSendsForRate} breaches=\"{detail}\"";
    }

    private static void ValidateInput(AbuseSignalInput input)
    {
        if (string.IsNullOrWhiteSpace(input.Source) || input.Source.Any(char.IsWhiteSpace) || input.Source.Any(char.IsControl))
        {
            throw new ArgumentException(
                "An abuse signal requires a non-empty source without whitespace or control characters.",
                nameof(input));
        }

        if (input.WindowStart == default || input.WindowEnd == default)
        {
            throw new ArgumentException(
                "An abuse signal requires explicit non-default window bounds.",
                nameof(input));
        }

        if (input.WindowEnd <= input.WindowStart)
        {
            throw new ArgumentException(
                "The abuse signal window end must be after the window start.",
                nameof(input));
        }

        if (input.SendCount is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(input), "The send count cannot be negative.");
        }

        if (input.ComplaintCount is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(input), "The complaint count cannot be negative.");
        }
    }

    private static string DescribeWindow(AbuseSignalInput input) =>
        $"{input.WindowStart:O}..{input.WindowEnd:O}";

    private static string FormatCount(int? count) =>
        count?.ToString(CultureInfo.InvariantCulture) ?? "missing";

    private static string FormatRate(double? rate) =>
        rate is null ? "undefined" : rate.Value.ToString("0.###", CultureInfo.InvariantCulture);
}