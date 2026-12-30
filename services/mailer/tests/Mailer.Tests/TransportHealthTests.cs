using System;
using System.Collections.Generic;
using System.Globalization;
using Mailer.Application.Feedback;
using Mailer.Application.Usage;
using Mailer.Contracts;
using Mailer.Domain.Routing;
using Mailer.Domain.Tenancy;
using Mailer.Domain.Usage;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused tests for MLR-0178: route-specific cost and health facts.
/// Verifies explicit accepted and remote outcome counts, explicit billed units,
/// explicit infra and ops effort, and no synthetic zero complaint rate.
/// </summary>
public sealed class TransportHealthTests
{
    private static readonly Scope AlphaScope = Scope.Create(
        TenantId.Create("tenant_alpha"),
        AppId.Create("app_main"),
        StreamId.Create("transactional"));

    private static readonly RouteVersionId PrimaryRoute = RouteVersionId.Create("route_ses_v1");
    private static readonly RouteVersionId SecondaryRoute = RouteVersionId.Create("route_smtp_v2");
    private static readonly DateOnly DayOne = new(2026, 12, 28);
    private static readonly DateTimeOffset DayOneStart = DateTimeOffset.Parse(
        "2026-12-28T00:00:00Z",
        CultureInfo.InvariantCulture,
        DateTimeStyles.RoundtripKind);

    [Fact]
    public void TransportUsageFact_Models_Explicit_Counts_BilledUnits_Effort_And_ComplaintRate()
    {
        TransportEffort effort = TransportEffort.Create(infraEffortUnits: 1.5m, opsEffortUnits: 0.25m);

        TransportUsageFact fact = TransportUsageFact.Create(
            Guid.NewGuid(),
            AlphaScope,
            PrimaryRoute,
            DayOne,
            acceptedCount: 100,
            notAcceptedTransientCount: 3,
            notAcceptedPermanentCount: 2,
            policyBlockedCount: 1,
            unknownOutcomeCount: 0,
            remoteAcceptedCount: 95,
            delayCount: 4,
            bounceCount: 2,
            complaintCount: 1,
            BillingUnitBasis.Synthetic,
            billedUnits: 100,
            effort);

        Assert.Equal(106, fact.TotalSubmissionOutcomes);
        Assert.Equal(102, fact.TotalRemoteOutcomes);
        Assert.Equal(100, fact.AcceptedCount);
        Assert.Equal(95, fact.RemoteAcceptedCount);
        Assert.Equal(BillingUnitBasis.Synthetic, fact.BillingBasis);
        Assert.Equal(100, fact.BilledUnits);
        Assert.Equal(1.5m, fact.Effort.InfraEffortUnits);
        Assert.Equal(0.25m, fact.Effort.OpsEffortUnits);
        Assert.True(fact.Effort.IsFullyKnown);
        Assert.False(fact.HasUnknownBilling);
        Assert.False(fact.HasUnknownEffort);
        Assert.Equal(0.01m, fact.ComplaintRate);
    }

    [Fact]
    public void TransportUsageFact_Preserves_Unknown_Billing_And_Effort_And_Null_ComplaintRate_When_Accepted_Is_Zero()
    {
        TransportUsageFact fact = TransportUsageFact.Create(
            Guid.NewGuid(),
            AlphaScope,
            PrimaryRoute,
            DayOne,
            acceptedCount: 0,
            notAcceptedTransientCount: 1,
            notAcceptedPermanentCount: 0,
            policyBlockedCount: 0,
            unknownOutcomeCount: 0,
            remoteAcceptedCount: 5,
            delayCount: 0,
            bounceCount: 0,
            complaintCount: 0,
            BillingUnitBasis.Unknown,
            billedUnits: null,
            TransportEffort.Unknown);

        Assert.Null(fact.BilledUnits);
        Assert.Null(fact.Effort.InfraEffortUnits);
        Assert.Null(fact.Effort.OpsEffortUnits);
        Assert.True(fact.HasUnknownBilling);
        Assert.True(fact.HasUnknownEffort);
        Assert.Null(fact.ComplaintRate);
    }

    [Fact]
    public void TransportUsageFact_Rejects_Invalid_Billing_Effort_And_Negative_Counts()
    {
        TransportEffort validEffort = TransportEffort.Create(1m, 1m);

        Assert.Throws<ArgumentException>(() => TransportUsageFact.Create(
            Guid.NewGuid(),
            AlphaScope,
            PrimaryRoute,
            DayOne,
            acceptedCount: 1,
            notAcceptedTransientCount: 0,
            notAcceptedPermanentCount: 0,
            policyBlockedCount: 0,
            unknownOutcomeCount: 0,
            remoteAcceptedCount: 0,
            delayCount: 0,
            bounceCount: 0,
            complaintCount: 0,
            BillingUnitBasis.Unknown,
            billedUnits: 0,
            validEffort));

        Assert.Throws<ArgumentException>(() => TransportUsageFact.Create(
            Guid.NewGuid(),
            AlphaScope,
            PrimaryRoute,
            DayOne,
            acceptedCount: 1,
            notAcceptedTransientCount: 0,
            notAcceptedPermanentCount: 0,
            policyBlockedCount: 0,
            unknownOutcomeCount: 0,
            remoteAcceptedCount: 0,
            delayCount: 0,
            bounceCount: 0,
            complaintCount: 0,
            BillingUnitBasis.Synthetic,
            billedUnits: null,
            validEffort));

        Assert.Throws<ArgumentOutOfRangeException>(() => TransportUsageFact.Create(
            Guid.NewGuid(),
            AlphaScope,
            PrimaryRoute,
            DayOne,
            acceptedCount: -1,
            notAcceptedTransientCount: 0,
            notAcceptedPermanentCount: 0,
            policyBlockedCount: 0,
            unknownOutcomeCount: 0,
            remoteAcceptedCount: 0,
            delayCount: 0,
            bounceCount: 0,
            complaintCount: 0,
            BillingUnitBasis.Synthetic,
            billedUnits: 0,
            validEffort));

        Assert.Throws<ArgumentOutOfRangeException>(() => TransportEffort.Create(-0.1m, 0m));
        Assert.Throws<ArgumentOutOfRangeException>(() => TransportEffort.Create(0m, -0.1m));
    }

    [Fact]
    public void Rollup_Separates_Routes_Preserves_Counts_And_Computes_Complete_Coverage()
    {
        EventLedger ledger = new();

        // PrimaryRoute: 2 accepted, 1 remote accepted, 1 complaint -> rate = 0.5
        Assert.True(ledger.Append(MakeEvent(
            "tenant_alpha", PrimaryRoute.Value, "msg_1", "rcp_1", "atm_1",
            DeliveryEventType.AcceptedByTransport, DayOneStart.AddMinutes(10),
            DeliveryProvenanceClass.ServerObserved, "mailer-worker", "src_1")).Appended);

        Assert.True(ledger.Append(MakeEvent(
            "tenant_alpha", PrimaryRoute.Value, "msg_1", "rcp_1", "atm_1",
            DeliveryEventType.RemoteAccepted, DayOneStart.AddMinutes(11),
            DeliveryProvenanceClass.TransportRemote, "ses-feedback", "src_2")).Appended);

        Assert.True(ledger.Append(MakeEvent(
            "tenant_alpha", PrimaryRoute.Value, "msg_1", "rcp_2", "atm_2",
            DeliveryEventType.AcceptedByTransport, DayOneStart.AddMinutes(12),
            DeliveryProvenanceClass.ServerObserved, "mailer-worker", "src_3")).Appended);

        Assert.True(ledger.Append(MakeEvent(
            "tenant_alpha", PrimaryRoute.Value, "msg_1", "rcp_2", "atm_2",
            DeliveryEventType.Complaint, DayOneStart.AddMinutes(13),
            DeliveryProvenanceClass.TransportRemote, "ses-feedback", "src_4")).Appended);

        // SecondaryRoute: 0 accepted, 1 transient, 1 remote accepted -> ComplaintRate must be null (not 0m)
        Assert.True(ledger.Append(MakeEvent(
            "tenant_alpha", SecondaryRoute.Value, "msg_2", "rcp_3", "atm_3",
            DeliveryEventType.NotAcceptedTransient, DayOneStart.AddMinutes(14),
            DeliveryProvenanceClass.ServerObserved, "mailer-worker", "src_5")).Appended);

        Assert.True(ledger.Append(MakeEvent(
            "tenant_alpha", SecondaryRoute.Value, "msg_2", "rcp_3", "atm_3",
            DeliveryEventType.RemoteAccepted, DayOneStart.AddMinutes(15),
            DeliveryProvenanceClass.TransportRemote, "smtp-feedback", "src_6")).Appended);

        var costInputs = new Dictionary<RouteVersionId, RouteCostInput>
        {
            [PrimaryRoute] = RouteCostInput.Create(BillingUnitBasis.AcceptedRecipients, 2, 2.5m, 0.5m),
            [SecondaryRoute] = RouteCostInput.Create(BillingUnitBasis.DispatchAttempts, 1, 1.0m, 0.2m)
        };

        TransportHealthRollupResult result = TransportHealthRollup.Calculate(
            ledger,
            costInputs,
            KpiCoverage.Complete);

        Assert.Equal(KpiCoverage.Complete, result.OverallCoverage);
        Assert.False(result.HasUnknownCoverage);
        Assert.Equal(2, result.RouteSummaries.Count);

        RouteHealthSummary primary = result.RouteSummaries[0];
        Assert.Equal(PrimaryRoute, primary.RouteVersionId);
        Assert.Equal(2, primary.AcceptedCount);
        Assert.Equal(1, primary.RemoteAcceptedCount);
        Assert.Equal(1, primary.ComplaintCount);
        Assert.Equal(0.5m, primary.ComplaintRate);
        Assert.Equal(BillingUnitBasis.AcceptedRecipients, primary.BillingBasis);
        Assert.Equal(2, primary.BilledUnits);
        Assert.Equal(2.5m, primary.Effort.InfraEffortUnits);
        Assert.Equal(0.5m, primary.Effort.OpsEffortUnits);
        Assert.True(primary.OutcomesReconcile);

        RouteHealthSummary secondary = result.RouteSummaries[1];
        Assert.Equal(SecondaryRoute, secondary.RouteVersionId);
        Assert.Equal(0, secondary.AcceptedCount);
        Assert.Equal(1, secondary.NotAcceptedTransientCount);
        Assert.Equal(1, secondary.RemoteAcceptedCount);
        Assert.Null(secondary.ComplaintRate);
        Assert.Equal(BillingUnitBasis.DispatchAttempts, secondary.BillingBasis);
        Assert.Equal(1, secondary.BilledUnits);
        Assert.True(secondary.OutcomesReconcile);
    }

    [Fact]
    public void Rollup_Downgrades_Coverage_When_Billing_Or_Effort_Unknown_Or_Events_Quarantined()
    {
        DeliveryEvent[] events =
        [
            MakeEvent(
                "tenant_alpha", PrimaryRoute.Value, "msg_1", "rcp_1", "atm_1",
                DeliveryEventType.AcceptedByTransport, DayOneStart.AddMinutes(5),
                DeliveryProvenanceClass.ServerObserved, "mailer-worker", "src_1"),
            MakeEvent(
                "tenant_alpha", PrimaryRoute.Value, "msg_2", "rcp_2", "atm_2",
                DeliveryEventType.Complaint, DayOneStart.AddMinutes(6),
                DeliveryProvenanceClass.TransportRemote, "ses-feedback", "src_2",
                quarantined: true, quarantineReason: DeliveryQuarantineReasons.UnmatchedCorrelation)
        ];

        TransportHealthRollupResult result = TransportHealthRollup.Calculate(
            events,
            costInputs: null,
            declaredCoverage: KpiCoverage.Complete);

        Assert.Equal(KpiCoverage.Partial, result.OverallCoverage);
        Assert.True(result.HasUnknownCoverage);

        RouteHealthSummary summary = Assert.Single(result.RouteSummaries);
        Assert.Equal(1, summary.AcceptedCount);
        Assert.Equal(0, summary.ComplaintCount);
        Assert.Equal(1, summary.QuarantinedEventCount);
        Assert.Null(summary.BilledUnits);
        Assert.Null(summary.Effort.InfraEffortUnits);
        Assert.Null(summary.Effort.OpsEffortUnits);
        Assert.True(summary.HasUnknownBilling);
        Assert.True(summary.HasUnknownEffort);
        Assert.Equal(KpiCoverage.Partial, summary.HealthCoverage);
    }

    [Fact]
    public void AggregateFacts_Propagates_Unknown_Billing_And_Effort_Without_Fabricating_Zeros()
    {
        TransportUsageFact known = TransportUsageFact.Create(
            Guid.NewGuid(),
            AlphaScope,
            PrimaryRoute,
            DayOne,
            acceptedCount: 10,
            notAcceptedTransientCount: 0,
            notAcceptedPermanentCount: 0,
            policyBlockedCount: 0,
            unknownOutcomeCount: 0,
            remoteAcceptedCount: 8,
            delayCount: 0,
            bounceCount: 0,
            complaintCount: 1,
            BillingUnitBasis.Synthetic,
            billedUnits: 10,
            TransportEffort.Create(2m, 1m));

        TransportUsageFact unknownCost = TransportUsageFact.Create(
            Guid.NewGuid(),
            AlphaScope,
            PrimaryRoute,
            DayOne.AddDays(1),
            acceptedCount: 10,
            notAcceptedTransientCount: 1,
            notAcceptedPermanentCount: 0,
            policyBlockedCount: 0,
            unknownOutcomeCount: 0,
            remoteAcceptedCount: 9,
            delayCount: 0,
            bounceCount: 0,
            complaintCount: 0,
            BillingUnitBasis.Unknown,
            billedUnits: null,
            TransportEffort.Unknown);

        IReadOnlyList<AggregatedTransportFactSummary> aggregated = TransportHealthRollup.AggregateFacts([known, unknownCost]);
        AggregatedTransportFactSummary summary = Assert.Single(aggregated);

        Assert.Equal(2, summary.FactCount);
        Assert.Equal(20, summary.AcceptedCount);
        Assert.Equal(17, summary.RemoteAcceptedCount);
        Assert.Equal(0.05m, summary.ComplaintRate);
        Assert.True(summary.HasUnknownBilling);
        Assert.True(summary.HasUnknownEffort);
        Assert.Null(summary.BilledUnits);
        Assert.Null(summary.InfraEffortUnits);
        Assert.Null(summary.OpsEffortUnits);
    }

    private static DeliveryEvent MakeEvent(
        string tenantId,
        string routeVersionId,
        string messageId,
        string recipientId,
        string attemptId,
        DeliveryEventType type,
        DateTimeOffset occurredAt,
        DeliveryProvenanceClass provenanceClass,
        string sourceNamespace,
        string sourceEventId,
        bool quarantined = false,
        string? quarantineReason = null)
    {
        return new DeliveryEvent
        {
            EventId = $"evt_{sourceEventId}",
            TenantId = tenantId,
            MessageId = messageId,
            RecipientId = recipientId,
            AttemptId = attemptId,
            RouteVersionId = routeVersionId,
            Type = type,
            OccurredAt = occurredAt,
            ObservedAt = occurredAt.AddSeconds(1),
            ProvenanceClass = provenanceClass,
            SourceNamespace = sourceNamespace,
            SourceEventId = sourceEventId,
            Quarantined = quarantined,
            QuarantineReason = quarantineReason
        };
    }
}
