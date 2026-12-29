using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Mailer.Application.Feedback;
using Mailer.Application.Usage;
using Mailer.Contracts;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused tests for MLR-0274: pure UTC daily recipient KPI calculation from local recorded facts.
/// Covers UTC day bucketing, unique recipient-level outcome reconciliation, accepted denominators,
/// source-specific complaint rates, low-volume visibility, and explicit unknown coverage.
/// </summary>
public sealed class KpiRollupTests
{
    private static readonly DateTimeOffset DayOneStart = DateTimeOffset.Parse(
        "2026-12-28T00:00:00Z",
        CultureInfo.InvariantCulture,
        DateTimeStyles.RoundtripKind);

    private const string TenantAlpha = "tenant_alpha";
    private const string TenantBeta = "tenant_beta";

    [Fact]
    public void Reconciles_Utc_Daily_Unique_Outcomes_And_Accepted_Denominators()
    {
        EventLedger ledger = new();

        // Day 1 (UTC): 3 unique (MessageId, RecipientId) outcomes in TenantAlpha:
        // - (msg_1, rcp_1): transient failure then terminal AcceptedByTransport (counted once as Accepted)
        // - (msg_1, rcp_2): NotAcceptedPermanent
        // - (msg_2, rcp_1): PolicyBlocked (same RecipientId, different MessageId -> distinct outcome)
        // Note: 2026-12-28T23:30:00-02:00 is 2026-12-29T01:30:00Z -> Day 2 in UTC!
        Assert.True(ledger.Append(MakeEvent(
            TenantAlpha, "msg_1", "rcp_1", "atm_1",
            DeliveryEventType.NotAcceptedTransient,
            DayOneStart.AddHours(1),
            DeliveryProvenanceClass.ServerObserved,
            "mailer-worker", "src_1")).Appended);

        Assert.True(ledger.Append(MakeEvent(
            TenantAlpha, "msg_1", "rcp_1", "atm_2",
            DeliveryEventType.AcceptedByTransport,
            DayOneStart.AddHours(2),
            DeliveryProvenanceClass.ServerObserved,
            "mailer-worker", "src_2")).Appended);

        Assert.True(ledger.Append(MakeEvent(
            TenantAlpha, "msg_1", "rcp_1", "atm_2",
            DeliveryEventType.RemoteAccepted,
            DayOneStart.AddHours(3),
            DeliveryProvenanceClass.TransportRemote,
            "ses-feedback", "src_3")).Appended);

        Assert.True(ledger.Append(MakeEvent(
            TenantAlpha, "msg_1", "rcp_2", "atm_3",
            DeliveryEventType.NotAcceptedPermanent,
            DayOneStart.AddHours(4),
            DeliveryProvenanceClass.ServerObserved,
            "mailer-worker", "src_4")).Appended);

        Assert.True(ledger.Append(MakeEvent(
            TenantAlpha, "msg_2", "rcp_1", "atm_4",
            DeliveryEventType.PolicyBlocked,
            DayOneStart.AddHours(5),
            DeliveryProvenanceClass.ServerObserved,
            "mailer-worker", "src_5")).Appended);

        // Positive offset that crosses UTC midnight into 2026-12-29
        DateTimeOffset dayTwoWithOffset = DateTimeOffset.Parse(
            "2026-12-28T23:30:00-02:00",
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind);

        Assert.True(ledger.Append(MakeEvent(
            TenantAlpha, "msg_3", "rcp_3", "atm_5",
            DeliveryEventType.AcceptedByTransport,
            dayTwoWithOffset,
            DeliveryProvenanceClass.ServerObserved,
            "mailer-worker", "src_6")).Appended);

        KpiRollupResult result = KpiRollup.Calculate(ledger, KpiCoverage.Complete);

        Assert.Equal(KpiCoverage.Complete, result.OverallCoverage);
        Assert.False(result.HasUnknownCoverage);
        Assert.Equal(2, result.DailyRollups.Count);

        DailyRecipientKpi day1 = result.DailyRollups[0];
        Assert.Equal(TenantAlpha, day1.TenantId);
        Assert.Equal(new DateOnly(2026, 12, 28), day1.UtcDate);
        Assert.Equal(5, day1.TotalEventCount);
        Assert.Equal(5, day1.TrustedEventCount);
        Assert.Equal(0, day1.QuarantinedEventCount);
        Assert.Equal(3, day1.UniqueRecipientOutcomes);
        Assert.Equal(2, day1.DistinctRecipients);
        Assert.Equal(1, day1.AcceptedCount);
        Assert.Equal(1, day1.AcceptedDenominator);
        Assert.Equal(0, day1.NotAcceptedTransientCount);
        Assert.Equal(1, day1.NotAcceptedPermanentCount);
        Assert.Equal(1, day1.PolicyBlockedCount);
        Assert.Equal(0, day1.UnknownOutcomeCount);
        Assert.Equal(0, day1.NoSubmissionOutcomeCount);
        Assert.Equal(1, day1.RemoteAcceptedCount);
        Assert.True(day1.OutcomesReconcile);

        DailyRecipientKpi day2 = result.DailyRollups[1];
        Assert.Equal(new DateOnly(2026, 12, 29), day2.UtcDate);
        Assert.Equal(1, day2.UniqueRecipientOutcomes);
        Assert.Equal(1, day2.AcceptedDenominator);
        Assert.True(day2.OutcomesReconcile);
    }

    [Fact]
    public void Computes_Source_Specific_Complaint_Rates_And_Deduplicates_Repeated_Complaints()
    {
        List<DeliveryEvent> events =
        [
            MakeEvent(TenantAlpha, "msg_1", "rcp_1", "atm_1", DeliveryEventType.AcceptedByTransport, DayOneStart.AddMinutes(10), DeliveryProvenanceClass.ServerObserved, "mailer-worker", "w_1"),
            MakeEvent(TenantAlpha, "msg_1", "rcp_2", "atm_2", DeliveryEventType.AcceptedByTransport, DayOneStart.AddMinutes(11), DeliveryProvenanceClass.ServerObserved, "mailer-worker", "w_2"),
            MakeEvent(TenantAlpha, "msg_1", "rcp_3", "atm_3", DeliveryEventType.AcceptedByTransport, DayOneStart.AddMinutes(12), DeliveryProvenanceClass.ServerObserved, "mailer-worker", "w_3"),
            MakeEvent(TenantAlpha, "msg_1", "rcp_4", "atm_4", DeliveryEventType.AcceptedByTransport, DayOneStart.AddMinutes(13), DeliveryProvenanceClass.ServerObserved, "mailer-worker", "w_4"),

            // Two complaint events from ses-feedback for the same (msg_1, rcp_1) -> counted once
            MakeEvent(TenantAlpha, "msg_1", "rcp_1", "atm_1", DeliveryEventType.Complaint, DayOneStart.AddMinutes(20), DeliveryProvenanceClass.TransportRemote, "ses-feedback", "ses_1"),
            MakeEvent(TenantAlpha, "msg_1", "rcp_1", "atm_1", DeliveryEventType.Complaint, DayOneStart.AddMinutes(21), DeliveryProvenanceClass.TransportRemote, "ses-feedback", "ses_2"),

            // One complaint from postal-webhook for (msg_1, rcp_2)
            MakeEvent(TenantAlpha, "msg_1", "rcp_2", "atm_2", DeliveryEventType.Complaint, DayOneStart.AddMinutes(22), DeliveryProvenanceClass.TransportRemote, "postal-webhook", "pst_1"),

            // Quarantined complaint from forged source must not be counted in rates
            MakeEvent(
                TenantAlpha, "msg_1", "rcp_3", null, DeliveryEventType.Complaint,
                DayOneStart.AddMinutes(23), DeliveryProvenanceClass.TransportRemote,
                "forged-source", "frg_1", quarantined: true, quarantineReason: DeliveryQuarantineReasons.UnknownSourceNamespace)
        ];

        KpiRollupResult result = KpiRollup.Calculate(events, KpiCoverage.Complete);
        DailyRecipientKpi day = Assert.Single(result.DailyRollups);

        Assert.Equal(4, day.AcceptedDenominator);
        Assert.Equal(2, day.ComplaintCount);
        Assert.Equal(0.5m, day.OverallComplaintRate);
        Assert.Equal(1, day.QuarantinedEventCount);
        Assert.Equal(KpiCoverage.Partial, day.Coverage);

        Assert.Equal(2, day.SourceComplaintRates.Count);
        Assert.Equal("postal-webhook", day.SourceComplaintRates[0].SourceNamespace);
        Assert.Equal(1, day.SourceComplaintRates[0].ComplaintCount);
        Assert.Equal(4, day.SourceComplaintRates[0].AcceptedDenominator);
        Assert.Equal(0.25m, day.SourceComplaintRates[0].ComplaintRate);

        Assert.Equal("ses-feedback", day.SourceComplaintRates[1].SourceNamespace);
        Assert.Equal(1, day.SourceComplaintRates[1].ComplaintCount);
        Assert.Equal(4, day.SourceComplaintRates[1].AcceptedDenominator);
        Assert.Equal(0.25m, day.SourceComplaintRates[1].ComplaintRate);
    }

    [Fact]
    public void Zero_Accepted_Denominator_Keeps_Complaint_Rate_Null_With_Counts_Visible()
    {
        List<DeliveryEvent> events =
        [
            MakeEvent(TenantAlpha, "msg_1", "rcp_1", "atm_1", DeliveryEventType.NotAcceptedPermanent, DayOneStart.AddMinutes(5), DeliveryProvenanceClass.ServerObserved, "mailer-worker", "w_1"),
            MakeEvent(TenantAlpha, "msg_0", "rcp_9", "atm_0", DeliveryEventType.Complaint, DayOneStart.AddMinutes(10), DeliveryProvenanceClass.TransportRemote, "ses-feedback", "ses_late_1")
        ];

        KpiRollupResult result = KpiRollup.Calculate(events, KpiCoverage.Complete);
        DailyRecipientKpi day = Assert.Single(result.DailyRollups);

        Assert.Equal(0, day.AcceptedDenominator);
        Assert.Equal(1, day.ComplaintCount);
        Assert.Null(day.OverallComplaintRate);
        SourceComplaintRate sesRate = Assert.Single(day.SourceComplaintRates);
        Assert.Equal("ses-feedback", sesRate.SourceNamespace);
        Assert.Equal(1, sesRate.ComplaintCount);
        Assert.Equal(0, sesRate.AcceptedDenominator);
        Assert.Null(sesRate.ComplaintRate);
        Assert.True(day.OutcomesReconcile);
    }

    [Fact]
    public void Explicit_Unknown_Coverage_Is_Preserved_By_Default_And_On_Unknown_Outcomes()
    {
        List<DeliveryEvent> events =
        [
            MakeEvent(TenantAlpha, "msg_1", "rcp_1", "atm_1", DeliveryEventType.AcceptedByTransport, DayOneStart.AddMinutes(5), DeliveryProvenanceClass.ServerObserved, "mailer-worker", "w_1"),
            MakeEvent(TenantAlpha, "msg_1", "rcp_2", "atm_2", DeliveryEventType.Unknown, DayOneStart.AddMinutes(6), DeliveryProvenanceClass.ServerObserved, "mailer-worker", "w_2")
        ];

        // Default coverage without explicit Complete stays Unknown
        KpiRollupResult defaultResult = KpiRollup.Calculate(events);
        Assert.Equal(KpiCoverage.Unknown, defaultResult.OverallCoverage);
        Assert.True(defaultResult.HasUnknownCoverage);
        DailyRecipientKpi defaultDay = Assert.Single(defaultResult.DailyRollups);
        Assert.Equal(KpiCoverage.Unknown, defaultDay.Coverage);
        Assert.Equal(1, defaultDay.UnknownOutcomeCount);
        Assert.True(defaultDay.HasUnknownCoverage);
        Assert.True(defaultDay.OutcomesReconcile);

        // Even if caller declares Complete, an Unknown submission outcome downgrades coverage to Partial
        KpiRollupResult declaredComplete = KpiRollup.Calculate(events, KpiCoverage.Complete);
        Assert.Equal(KpiCoverage.Partial, declaredComplete.OverallCoverage);
        Assert.True(declaredComplete.HasUnknownCoverage);
        Assert.Contains("unknownOutcomes=1", declaredComplete.DailyRollups[0].CoverageReason, StringComparison.Ordinal);
    }

    [Fact]
    public void Empty_And_Tenant_Separated_Inputs_Behave_Deterministically()
    {
        KpiRollupResult empty = KpiRollup.Calculate(Array.Empty<DeliveryEvent>());
        Assert.Empty(empty.DailyRollups);
        Assert.Equal(KpiCoverage.Unknown, empty.OverallCoverage);
        Assert.True(empty.HasUnknownCoverage);

        List<DeliveryEvent> multiTenant =
        [
            MakeEvent(TenantBeta, "msg_b", "rcp_1", "atm_b", DeliveryEventType.AcceptedByTransport, DayOneStart.AddMinutes(1), DeliveryProvenanceClass.ServerObserved, "mailer-worker", "b_1"),
            MakeEvent(TenantAlpha, "msg_a", "rcp_1", "atm_a", DeliveryEventType.AcceptedByTransport, DayOneStart.AddMinutes(2), DeliveryProvenanceClass.ServerObserved, "mailer-worker", "a_1")
        ];

        KpiRollupResult separated = KpiRollup.Calculate(multiTenant, KpiCoverage.Complete);
        Assert.Equal(2, separated.DailyRollups.Count);
        Assert.Equal(TenantAlpha, separated.DailyRollups[0].TenantId);
        Assert.Equal(TenantBeta, separated.DailyRollups[1].TenantId);
        Assert.All(separated.DailyRollups, d => Assert.True(d.OutcomesReconcile));
    }

    private static DeliveryEvent MakeEvent(
        string tenantId,
        string messageId,
        string recipientId,
        string? attemptId,
        DeliveryEventType type,
        DateTimeOffset occurredAt,
        DeliveryProvenanceClass provenance,
        string sourceNamespace,
        string sourceEventId,
        bool quarantined = false,
        string? quarantineReason = null) =>
        new()
        {
            EventId = $"evt_{sourceNamespace}_{sourceEventId}",
            TenantId = tenantId,
            MessageId = messageId,
            RecipientId = recipientId,
            AttemptId = attemptId,
            RouteVersionId = "rv_fixture_1",
            Type = type,
            OccurredAt = occurredAt,
            ObservedAt = occurredAt.AddSeconds(1),
            ProvenanceClass = provenance,
            SourceNamespace = sourceNamespace,
            SourceEventId = sourceEventId,
            Quarantined = quarantined,
            QuarantineReason = quarantineReason
        };
}
