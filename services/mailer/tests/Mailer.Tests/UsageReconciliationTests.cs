using System;
using System.Collections.Generic;
using System.Linq;
using Mailer.Application.Usage;
using Mailer.Domain.Tenancy;
using Mailer.Domain.Usage;
using Xunit;

namespace Mailer.Tests;

public sealed class UsageReconciliationTests
{
    private static readonly Scope DefaultScope = Scope.Create(
        TenantId.Create("tenant-alpha"),
        AppId.Create("app-core"),
        StreamId.Create("transactional"));

    private static readonly Scope OtherScope = Scope.Create(
        TenantId.Create("tenant-beta"),
        AppId.Create("app-core"),
        StreamId.Create("transactional"));

    private static readonly DateTimeOffset DayStart = new(2026, 12, 26, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset NextDayStart = DayStart.AddDays(1);
    private const string DefaultAttribution = "local-synthetic-fixture-v1";

    [Fact]
    public void Bounded_valid_synthetic_fixture_reconciles_within_threshold()
    {
        var summary = CreateSummary(
            DefaultScope,
            acceptedEvents: 100,
            rejectedEvents: 10,
            suppressedEvents: 5,
            distinctAccepted: 80,
            distinctRejected: 8,
            distinctSuppressed: 5,
            distinctTotal: 90);

        var request = CreateRequest(
            DefaultScope,
            DayStart,
            NextDayStart,
            UsageMetricBasis.AcceptedEvents,
            threshold: 5,
            summary: summary,
            lines:
            [
                new SyntheticBillingLine("transactional-accepted", 97m),
                new SyntheticBillingLine("transactional-retry-fee", 0m)
            ]);

        var result = UsageReconciler.Reconcile(request);

        Assert.Equal(UsageReconciliationStatus.ReconciledWithinThreshold, result.Status);
        Assert.Equal(UsageReconciliationFailureCode.None, result.FailureCode);
        Assert.True(result.IsReconciled);
        Assert.False(result.ThresholdExceeded);
        Assert.False(result.AlertTriggered);
        Assert.Equal(100L, result.LocalUnits);
        Assert.Equal(97L, result.ProviderBilledUnits);
        Assert.Equal(-3L, result.SignedDiscrepancy);
        Assert.Equal(3L, result.AbsoluteDiscrepancy);
        Assert.Equal(5L, result.DiscrepancyThreshold);
    }

    [Fact]
    public void Below_equal_and_above_threshold_produce_expected_signals()
    {
        var summary = CreateSummary(DefaultScope, 100, 0, 0, 100, 0, 0, 100);

        var below = UsageReconciler.Reconcile(CreateRequest(
            DefaultScope,
            DayStart,
            NextDayStart,
            UsageMetricBasis.AcceptedEvents,
            threshold: 5,
            summary: summary,
            lines: [new SyntheticBillingLine("accepted", 104m)]));

        var equal = UsageReconciler.Reconcile(CreateRequest(
            DefaultScope,
            DayStart,
            NextDayStart,
            UsageMetricBasis.AcceptedEvents,
            threshold: 5,
            summary: summary,
            lines: [new SyntheticBillingLine("accepted", 105m)]));

        var above = UsageReconciler.Reconcile(CreateRequest(
            DefaultScope,
            DayStart,
            NextDayStart,
            UsageMetricBasis.AcceptedEvents,
            threshold: 5,
            summary: summary,
            lines: [new SyntheticBillingLine("accepted", 106m)]));

        Assert.Equal(UsageReconciliationStatus.ReconciledWithinThreshold, below.Status);
        Assert.False(below.ThresholdExceeded);
        Assert.False(below.AlertTriggered);
        Assert.Equal(4L, below.AbsoluteDiscrepancy);

        Assert.Equal(UsageReconciliationStatus.ReconciledWithinThreshold, equal.Status);
        Assert.False(equal.ThresholdExceeded);
        Assert.False(equal.AlertTriggered);
        Assert.Equal(5L, equal.AbsoluteDiscrepancy);

        Assert.Equal(UsageReconciliationStatus.DiscrepancyThresholdExceeded, above.Status);
        Assert.True(above.IsReconciled);
        Assert.True(above.ThresholdExceeded);
        Assert.True(above.AlertTriggered);
        Assert.Equal(6L, above.AbsoluteDiscrepancy);
    }

    [Fact]
    public void Categories_and_repeated_recipient_metric_bases_are_distinct()
    {
        // 120 accepted events across only 40 distinct accepted recipients, plus 15 rejected and 5 suppressed.
        var summary = CreateSummary(
            DefaultScope,
            acceptedEvents: 120,
            rejectedEvents: 15,
            suppressedEvents: 5,
            distinctAccepted: 40,
            distinctRejected: 12,
            distinctSuppressed: 5,
            distinctTotal: 55);

        var acceptedEventsResult = UsageReconciler.Reconcile(CreateRequest(
            DefaultScope, DayStart, NextDayStart, UsageMetricBasis.AcceptedEvents, 0, summary,
            [new SyntheticBillingLine("accepted-events", 120m)]));

        var distinctAcceptedResult = UsageReconciler.Reconcile(CreateRequest(
            DefaultScope, DayStart, NextDayStart, UsageMetricBasis.DistinctAcceptedRecipients, 0, summary,
            [new SyntheticBillingLine("distinct-accepted", 40m)]));

        var rejectedEventsResult = UsageReconciler.Reconcile(CreateRequest(
            DefaultScope, DayStart, NextDayStart, UsageMetricBasis.RejectedEvents, 0, summary,
            [new SyntheticBillingLine("rejected-events", 15m)]));

        var suppressedEventsResult = UsageReconciler.Reconcile(CreateRequest(
            DefaultScope, DayStart, NextDayStart, UsageMetricBasis.SuppressedEvents, 0, summary,
            [new SyntheticBillingLine("suppressed-events", 5m)]));

        var totalEventsResult = UsageReconciler.Reconcile(CreateRequest(
            DefaultScope, DayStart, NextDayStart, UsageMetricBasis.TotalEvents, 0, summary,
            [new SyntheticBillingLine("total-events", 140m)]));

        var distinctTotalResult = UsageReconciler.Reconcile(CreateRequest(
            DefaultScope, DayStart, NextDayStart, UsageMetricBasis.DistinctRecipients, 0, summary,
            [new SyntheticBillingLine("distinct-total", 55m)]));

        Assert.All(
            new[]
            {
                acceptedEventsResult,
                distinctAcceptedResult,
                rejectedEventsResult,
                suppressedEventsResult,
                totalEventsResult,
                distinctTotalResult
            },
            result =>
            {
                Assert.Equal(UsageReconciliationStatus.ReconciledWithinThreshold, result.Status);
                Assert.Equal(0L, result.AbsoluteDiscrepancy);
            });

        // Comparing DistinctAcceptedRecipients against an AcceptedEvents-sized bill surfaces the 80-unit gap.
        var confusedMetricResult = UsageReconciler.Reconcile(CreateRequest(
            DefaultScope, DayStart, NextDayStart, UsageMetricBasis.DistinctAcceptedRecipients, 0, summary,
            [new SyntheticBillingLine("billed", 120m)]));

        Assert.Equal(UsageReconciliationStatus.DiscrepancyThresholdExceeded, confusedMetricResult.Status);
        Assert.Equal(40L, confusedMetricResult.LocalUnits);
        Assert.Equal(120L, confusedMetricResult.ProviderBilledUnits);
        Assert.Equal(80L, confusedMetricResult.AbsoluteDiscrepancy);
    }

    [Fact]
    public void Zero_complete_activity_reconciles_to_zero_while_missing_coverage_is_unreconciled()
    {
        var zeroSummary = CreateSummary(DefaultScope, 0, 0, 0, 0, 0, 0, 0);

        var completeZero = UsageReconciler.Reconcile(CreateRequest(
            DefaultScope,
            DayStart,
            NextDayStart,
            UsageMetricBasis.AcceptedEvents,
            threshold: 0,
            summary: zeroSummary,
            lines: [new SyntheticBillingLine("none", 0m)],
            localCoverage: UsageReconciliationCoverage.Complete,
            fixtureCoverage: UsageReconciliationCoverage.Complete));

        var missingLocal = UsageReconciler.Reconcile(CreateRequest(
            DefaultScope,
            DayStart,
            NextDayStart,
            UsageMetricBasis.AcceptedEvents,
            threshold: 0,
            summary: zeroSummary,
            lines: [new SyntheticBillingLine("none", 0m)],
            localCoverage: UsageReconciliationCoverage.Missing,
            fixtureCoverage: UsageReconciliationCoverage.Complete));

        var partialFixture = UsageReconciler.Reconcile(CreateRequest(
            DefaultScope,
            DayStart,
            NextDayStart,
            UsageMetricBasis.AcceptedEvents,
            threshold: 0,
            summary: zeroSummary,
            lines: [new SyntheticBillingLine("none", 0m)],
            localCoverage: UsageReconciliationCoverage.Complete,
            fixtureCoverage: UsageReconciliationCoverage.Partial));

        Assert.Equal(UsageReconciliationStatus.ReconciledWithinThreshold, completeZero.Status);
        Assert.Equal(0L, completeZero.AbsoluteDiscrepancy);

        Assert.Equal(UsageReconciliationStatus.Unreconciled, missingLocal.Status);
        Assert.Equal(UsageReconciliationFailureCode.CoverageIncompleteOrMissing, missingLocal.FailureCode);
        Assert.False(missingLocal.IsReconciled);
        Assert.Null(missingLocal.AbsoluteDiscrepancy);

        Assert.Equal(UsageReconciliationStatus.Unreconciled, partialFixture.Status);
        Assert.Equal(UsageReconciliationFailureCode.CoverageIncompleteOrMissing, partialFixture.FailureCode);
    }

    [Fact]
    public void Scope_day_unit_and_attribution_mismatches_yield_typed_unreconciled()
    {
        var summary = CreateSummary(DefaultScope, 10, 0, 0, 10, 0, 0, 10);

        var scopeMismatch = UsageReconciler.Reconcile(new UsageReconciliationRequest(
            DefaultScope,
            DayStart,
            NextDayStart,
            UsageMetricBasis.AcceptedEvents,
            0,
            new LocalUsageObservation(summary, DayStart, NextDayStart, UsageReconciliationCoverage.Complete, DefaultAttribution),
            new SyntheticBillingFixture(true, OtherScope, DayStart, NextDayStart, UsageMetricBasis.AcceptedEvents, UsageReconciliationCoverage.Complete, DefaultAttribution, [new SyntheticBillingLine("a", 10m)])));

        var dayMismatch = UsageReconciler.Reconcile(new UsageReconciliationRequest(
            DefaultScope,
            DayStart,
            NextDayStart,
            UsageMetricBasis.AcceptedEvents,
            0,
            new LocalUsageObservation(summary, DayStart, NextDayStart, UsageReconciliationCoverage.Complete, DefaultAttribution),
            new SyntheticBillingFixture(true, DefaultScope, DayStart.AddDays(1), NextDayStart.AddDays(1), UsageMetricBasis.AcceptedEvents, UsageReconciliationCoverage.Complete, DefaultAttribution, [new SyntheticBillingLine("a", 10m)])));

        var unitMismatch = UsageReconciler.Reconcile(new UsageReconciliationRequest(
            DefaultScope,
            DayStart,
            NextDayStart,
            UsageMetricBasis.AcceptedEvents,
            0,
            new LocalUsageObservation(summary, DayStart, NextDayStart, UsageReconciliationCoverage.Complete, DefaultAttribution),
            new SyntheticBillingFixture(true, DefaultScope, DayStart, NextDayStart, UsageMetricBasis.TotalEvents, UsageReconciliationCoverage.Complete, DefaultAttribution, [new SyntheticBillingLine("a", 10m)])));

        var attributionMismatch = UsageReconciler.Reconcile(new UsageReconciliationRequest(
            DefaultScope,
            DayStart,
            NextDayStart,
            UsageMetricBasis.AcceptedEvents,
            0,
            new LocalUsageObservation(summary, DayStart, NextDayStart, UsageReconciliationCoverage.Complete, DefaultAttribution),
            new SyntheticBillingFixture(true, DefaultScope, DayStart, NextDayStart, UsageMetricBasis.AcceptedEvents, UsageReconciliationCoverage.Complete, "different-source", [new SyntheticBillingLine("a", 10m)])));

        var mixedAttribution = UsageReconciler.Reconcile(new UsageReconciliationRequest(
            DefaultScope,
            DayStart,
            NextDayStart,
            UsageMetricBasis.AcceptedEvents,
            0,
            new LocalUsageObservation(summary, DayStart, NextDayStart, UsageReconciliationCoverage.Complete, "mixed"),
            new SyntheticBillingFixture(true, DefaultScope, DayStart, NextDayStart, UsageMetricBasis.AcceptedEvents, UsageReconciliationCoverage.Complete, "mixed", [new SyntheticBillingLine("a", 10m)])));

        Assert.Equal(UsageReconciliationStatus.Unreconciled, scopeMismatch.Status);
        Assert.Equal(UsageReconciliationFailureCode.ScopeMismatch, scopeMismatch.FailureCode);

        Assert.Equal(UsageReconciliationStatus.Unreconciled, dayMismatch.Status);
        Assert.Equal(UsageReconciliationFailureCode.WindowMismatch, dayMismatch.FailureCode);

        Assert.Equal(UsageReconciliationStatus.Unreconciled, unitMismatch.Status);
        Assert.Equal(UsageReconciliationFailureCode.MetricBasisMismatch, unitMismatch.FailureCode);

        Assert.Equal(UsageReconciliationStatus.Unreconciled, attributionMismatch.Status);
        Assert.Equal(UsageReconciliationFailureCode.AttributionMismatch, attributionMismatch.FailureCode);

        Assert.Equal(UsageReconciliationStatus.Unreconciled, mixedAttribution.Status);
        Assert.Equal(UsageReconciliationFailureCode.AttributionMismatch, mixedAttribution.FailureCode);
    }

    [Fact]
    public void Utc_window_boundaries_must_be_exact_midnight_to_midnight_utc()
    {
        var summary = CreateSummary(DefaultScope, 10, 0, 0, 10, 0, 0, 10);

        var nonUtcOffset = UsageReconciler.Reconcile(CreateRequest(
            DefaultScope,
            new DateTimeOffset(2026, 12, 26, 0, 0, 0, TimeSpan.FromHours(5)),
            new DateTimeOffset(2026, 12, 27, 0, 0, 0, TimeSpan.FromHours(5)),
            UsageMetricBasis.AcceptedEvents,
            0,
            summary,
            [new SyntheticBillingLine("a", 10m)]));

        var nonMidnight = UsageReconciler.Reconcile(CreateRequest(
            DefaultScope,
            DayStart.AddHours(1),
            NextDayStart.AddHours(1),
            UsageMetricBasis.AcceptedEvents,
            0,
            summary,
            [new SyntheticBillingLine("a", 10m)]));

        var partialDay = UsageReconciler.Reconcile(CreateRequest(
            DefaultScope,
            DayStart,
            DayStart.AddHours(12),
            UsageMetricBasis.AcceptedEvents,
            0,
            summary,
            [new SyntheticBillingLine("a", 10m)]));

        var multiDay = UsageReconciler.Reconcile(CreateRequest(
            DefaultScope,
            DayStart,
            DayStart.AddDays(2),
            UsageMetricBasis.AcceptedEvents,
            0,
            summary,
            [new SyntheticBillingLine("a", 10m)]));

        var reversedWindow = UsageReconciler.Reconcile(CreateRequest(
            DefaultScope,
            DayStart,
            DayStart.AddDays(-1),
            UsageMetricBasis.AcceptedEvents,
            0,
            summary,
            [new SyntheticBillingLine("a", 10m)]));

        var maxUtcDayStart = new DateTimeOffset(9999, 12, 31, 0, 0, 0, TimeSpan.Zero);
        var maxDateRequestWindow = UsageReconciler.Reconcile(CreateRequest(
            DefaultScope,
            maxUtcDayStart,
            maxUtcDayStart,
            UsageMetricBasis.AcceptedEvents,
            0,
            summary,
            [new SyntheticBillingLine("a", 10m)]));

        var maxDateLocalWindow = UsageReconciler.Reconcile(new UsageReconciliationRequest(
            DefaultScope,
            DayStart,
            NextDayStart,
            UsageMetricBasis.AcceptedEvents,
            0,
            new LocalUsageObservation(summary, maxUtcDayStart, maxUtcDayStart, UsageReconciliationCoverage.Complete, DefaultAttribution),
            new SyntheticBillingFixture(true, DefaultScope, DayStart, NextDayStart, UsageMetricBasis.AcceptedEvents, UsageReconciliationCoverage.Complete, DefaultAttribution, [new SyntheticBillingLine("a", 10m)])));

        var maxDateFixtureWindow = UsageReconciler.Reconcile(new UsageReconciliationRequest(
            DefaultScope,
            DayStart,
            NextDayStart,
            UsageMetricBasis.AcceptedEvents,
            0,
            new LocalUsageObservation(summary, DayStart, NextDayStart, UsageReconciliationCoverage.Complete, DefaultAttribution),
            new SyntheticBillingFixture(true, DefaultScope, maxUtcDayStart, maxUtcDayStart, UsageMetricBasis.AcceptedEvents, UsageReconciliationCoverage.Complete, DefaultAttribution, [new SyntheticBillingLine("a", 10m)])));

        Assert.All(
            new[]
            {
                nonUtcOffset,
                nonMidnight,
                partialDay,
                multiDay,
                reversedWindow,
                maxDateRequestWindow,
                maxDateLocalWindow,
                maxDateFixtureWindow
            },
            result =>
            {
                Assert.Equal(UsageReconciliationStatus.InvalidInput, result.Status);
                Assert.Equal(UsageReconciliationFailureCode.InvalidWindow, result.FailureCode);
            });

        var penultDayStart = new DateTimeOffset(9999, 12, 30, 0, 0, 0, TimeSpan.Zero);
        var validMaxBoundaryWindow = UsageReconciler.Reconcile(CreateRequest(
            DefaultScope,
            penultDayStart,
            maxUtcDayStart,
            UsageMetricBasis.AcceptedEvents,
            0,
            summary,
            [new SyntheticBillingLine("a", 10m)]));

        Assert.Equal(UsageReconciliationStatus.ReconciledWithinThreshold, validMaxBoundaryWindow.Status);
        Assert.Equal(0L, validMaxBoundaryWindow.AbsoluteDiscrepancy);
    }

    [Fact]
    public void Negative_nonintegral_overflow_units_and_invalid_threshold_are_rejected()
    {
        var summary = CreateSummary(DefaultScope, 10, 0, 0, 10, 0, 0, 10);

        var negativeUnits = UsageReconciler.Reconcile(CreateRequest(
            DefaultScope, DayStart, NextDayStart, UsageMetricBasis.AcceptedEvents, 0, summary,
            [new SyntheticBillingLine("a", -1m)]));

        var nonIntegralUnits = UsageReconciler.Reconcile(CreateRequest(
            DefaultScope, DayStart, NextDayStart, UsageMetricBasis.AcceptedEvents, 0, summary,
            [new SyntheticBillingLine("a", 10.5m)]));

        var overflowUnits = UsageReconciler.Reconcile(CreateRequest(
            DefaultScope, DayStart, NextDayStart, UsageMetricBasis.AcceptedEvents, 0, summary,
            [
                new SyntheticBillingLine("a", long.MaxValue),
                new SyntheticBillingLine("b", 1m)
            ]));

        var invalidThreshold = UsageReconciler.Reconcile(CreateRequest(
            DefaultScope, DayStart, NextDayStart, UsageMetricBasis.AcceptedEvents, -1, summary,
            [new SyntheticBillingLine("a", 10m)]));

        Assert.Equal(UsageReconciliationFailureCode.InvalidUnitValue, negativeUnits.FailureCode);
        Assert.Equal(UsageReconciliationFailureCode.InvalidUnitValue, nonIntegralUnits.FailureCode);
        Assert.Equal(UsageReconciliationFailureCode.NumericOverflow, overflowUnits.FailureCode);
        Assert.Equal(UsageReconciliationFailureCode.InvalidThreshold, invalidThreshold.FailureCode);
    }

    [Fact]
    public void Malformed_and_oversized_inline_json_fixtures_are_rejected()
    {
        var summary = CreateSummary(DefaultScope, 10, 0, 0, 10, 0, 0, 10);
        var local = new LocalUsageObservation(
            summary, DayStart, NextDayStart, UsageReconciliationCoverage.Complete, DefaultAttribution);

        var malformed = UsageReconciler.ReconcileInlineJsonFixture(
            DefaultScope, DayStart, NextDayStart, UsageMetricBasis.AcceptedEvents, 0, local, "{not-valid-json");

        var oversizedJson = new string('a', UsageReconciler.MaxFixtureJsonBytes + 1);
        var oversized = UsageReconciler.ReconcileInlineJsonFixture(
            DefaultScope, DayStart, NextDayStart, UsageMetricBasis.AcceptedEvents, 0, local, oversizedJson);

        var tooManyLines = Enumerable.Range(0, UsageReconciler.MaxFixtureLines + 1)
            .Select(i => new SyntheticBillingLine($"line-{i}", 1m))
            .ToArray();
        var oversizedLines = UsageReconciler.Reconcile(CreateRequest(
            DefaultScope, DayStart, NextDayStart, UsageMetricBasis.AcceptedEvents, 0, summary, tooManyLines));

        var validJson = """
            {
              "isSyntheticFixture": true,
              "tenant": "tenant-alpha",
              "app": "app-core",
              "stream": "transactional",
              "dayStartUtc": "2026-12-26T00:00:00Z",
              "nextDayStartUtc": "2026-12-27T00:00:00Z",
              "metricBasis": "AcceptedEvents",
              "coverage": "Complete",
              "attribution": "local-synthetic-fixture-v1",
              "lines": [
                { "categoryLabel": "accepted", "billedUnits": 10 }
              ]
            }
            """;

        var validFromJson = UsageReconciler.ReconcileInlineJsonFixture(
            DefaultScope, DayStart, NextDayStart, UsageMetricBasis.AcceptedEvents, 0, local, validJson);

        Assert.Equal(UsageReconciliationStatus.InvalidInput, malformed.Status);
        Assert.Equal(UsageReconciliationFailureCode.InvalidInputStructure, malformed.FailureCode);

        Assert.Equal(UsageReconciliationStatus.InvalidInput, oversized.Status);
        Assert.Equal(UsageReconciliationFailureCode.InputSizeExceeded, oversized.FailureCode);

        Assert.Equal(UsageReconciliationStatus.InvalidInput, oversizedLines.Status);
        Assert.Equal(UsageReconciliationFailureCode.InputSizeExceeded, oversizedLines.FailureCode);

        Assert.Equal(UsageReconciliationStatus.ReconciledWithinThreshold, validFromJson.Status);
        Assert.Equal(0L, validFromJson.AbsoluteDiscrepancy);
    }

    [Fact]
    public void Replay_is_deterministic_and_result_equality_is_structural()
    {
        var summary = CreateSummary(DefaultScope, 50, 2, 1, 45, 2, 1, 48);
        var request = CreateRequest(
            DefaultScope,
            DayStart,
            NextDayStart,
            UsageMetricBasis.AcceptedEvents,
            threshold: 3,
            summary: summary,
            lines: [new SyntheticBillingLine("accepted", 55m)]);

        var first = UsageReconciler.Reconcile(request);
        var second = UsageReconciler.Reconcile(request);
        var differentThreshold = UsageReconciler.Reconcile(request with { DiscrepancyThreshold = 10 });

        Assert.Equal(first, second);
        Assert.True(first == second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
        Assert.NotEqual(first, differentThreshold);
        Assert.True(first != differentThreshold);
    }

    private static UsageSummary CreateSummary(
        Scope scope,
        long acceptedEvents,
        long rejectedEvents,
        long suppressedEvents,
        long distinctAccepted,
        long distinctRejected,
        long distinctSuppressed,
        long distinctTotal) =>
        new(
            scope,
            acceptedEvents,
            rejectedEvents,
            suppressedEvents,
            acceptedEvents + rejectedEvents + suppressedEvents,
            distinctAccepted,
            distinctRejected,
            distinctSuppressed,
            distinctTotal);

    private static UsageReconciliationRequest CreateRequest(
        Scope scope,
        DateTimeOffset dayStart,
        DateTimeOffset nextDayStart,
        UsageMetricBasis metricBasis,
        long threshold,
        UsageSummary summary,
        IReadOnlyList<SyntheticBillingLine> lines,
        UsageReconciliationCoverage localCoverage = UsageReconciliationCoverage.Complete,
        UsageReconciliationCoverage fixtureCoverage = UsageReconciliationCoverage.Complete) =>
        new(
            scope,
            dayStart,
            nextDayStart,
            metricBasis,
            threshold,
            new LocalUsageObservation(summary, dayStart, nextDayStart, localCoverage, DefaultAttribution),
            new SyntheticBillingFixture(true, scope, dayStart, nextDayStart, metricBasis, fixtureCoverage, DefaultAttribution, lines));
}
