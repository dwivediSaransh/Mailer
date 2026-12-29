using System;
using System.Collections.Generic;
using System.Linq;
using Mailer.Application.Feedback;
using Mailer.Contracts;
using Mailer.Domain.Messages;
using Mailer.Domain.Routing;
using Mailer.Domain.Tenancy;
using Mailer.Domain.Usage;

namespace Mailer.Application.Usage;

/// <summary>
/// Optional caller-supplied route cost and effort input for local/synthetic transport health rollups.
/// </summary>
public sealed record RouteCostInput
{
    public BillingUnitBasis BillingBasis { get; }

    public long? BilledUnits { get; }

    public TransportEffort Effort { get; }

    private RouteCostInput(BillingUnitBasis billingBasis, long? billedUnits, TransportEffort effort)
    {
        BillingBasis = billingBasis;
        BilledUnits = billedUnits;
        Effort = effort;
    }

    public static RouteCostInput Unknown => new(BillingUnitBasis.Unknown, null, TransportEffort.Unknown);

    public static RouteCostInput Create(
        BillingUnitBasis billingBasis,
        long? billedUnits,
        decimal? infraEffortUnits,
        decimal? opsEffortUnits)
    {
        if (!Enum.IsDefined(billingBasis))
        {
            throw new ArgumentException($"Unknown billing unit basis '{billingBasis}'.", nameof(billingBasis));
        }

        if (billingBasis == BillingUnitBasis.Unknown && billedUnits.HasValue)
        {
            throw new ArgumentException(
                "Billed units must be null when billing unit basis is Unknown.",
                nameof(billedUnits));
        }

        if (billingBasis != BillingUnitBasis.Unknown && !billedUnits.HasValue)
        {
            throw new ArgumentException(
                "Billed units must be provided when billing unit basis is specified.",
                nameof(billedUnits));
        }

        if (billedUnits is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(billedUnits), billedUnits, "Billed units must not be negative.");
        }

        return new RouteCostInput(
            billingBasis,
            billedUnits,
            TransportEffort.Create(infraEffortUnits, opsEffortUnits));
    }
}

/// <summary>
/// Route-specific daily cost and health summary for a tenant, route version, and UTC date.
/// Keeps local transport acceptance separate from remote outcomes, preserves unknown billing
/// and effort as <see langword="null"/>, and never fabricates a synthetic zero complaint rate.
/// </summary>
public sealed record RouteHealthSummary(
    string TenantId,
    RouteVersionId RouteVersionId,
    DateOnly UtcDate,
    long TotalEventCount,
    long TrustedEventCount,
    long QuarantinedEventCount,
    long UniqueRecipientOutcomes,
    long AcceptedCount,
    long NotAcceptedTransientCount,
    long NotAcceptedPermanentCount,
    long PolicyBlockedCount,
    long UnknownOutcomeCount,
    long NoSubmissionOutcomeCount,
    long RemoteAcceptedCount,
    long DelayCount,
    long BounceCount,
    long ComplaintCount,
    decimal? ComplaintRate,
    BillingUnitBasis BillingBasis,
    long? BilledUnits,
    TransportEffort Effort,
    KpiCoverage HealthCoverage,
    string CoverageReason)
{
    public long AcceptedDenominator => AcceptedCount;

    public bool OutcomesReconcile =>
        AcceptedCount
        + NotAcceptedTransientCount
        + NotAcceptedPermanentCount
        + PolicyBlockedCount
        + UnknownOutcomeCount
        + NoSubmissionOutcomeCount == UniqueRecipientOutcomes;

    public bool HasUnknownBilling => BillingBasis == BillingUnitBasis.Unknown || !BilledUnits.HasValue;

    public bool HasUnknownEffort => !Effort.IsFullyKnown;

    public bool HasUnknownCoverage =>
        HealthCoverage != KpiCoverage.Complete
        || UnknownOutcomeCount > 0
        || NoSubmissionOutcomeCount > 0
        || QuarantinedEventCount > 0
        || HasUnknownBilling
        || HasUnknownEffort;
}

/// <summary>
/// Result of rolling up route-specific cost and health facts across routes and UTC days.
/// </summary>
public sealed record TransportHealthRollupResult(
    IReadOnlyList<RouteHealthSummary> RouteSummaries,
    KpiCoverage OverallCoverage)
{
    public bool HasUnknownCoverage =>
        OverallCoverage != KpiCoverage.Complete
        || RouteSummaries.Any(summary => summary.HasUnknownCoverage);
}

/// <summary>
/// Aggregated route-specific cost and health summary derived from <see cref="TransportUsageFact"/>
/// domain records. Unknown billed units or effort in any constituent fact propagate as
/// <see langword="null"/> rather than synthetic zeros.
/// </summary>
public sealed record AggregatedTransportFactSummary(
    Scope Scope,
    RouteVersionId RouteVersionId,
    long FactCount,
    long AcceptedCount,
    long NotAcceptedTransientCount,
    long NotAcceptedPermanentCount,
    long PolicyBlockedCount,
    long UnknownOutcomeCount,
    long RemoteAcceptedCount,
    long DelayCount,
    long BounceCount,
    long ComplaintCount,
    decimal? ComplaintRate,
    BillingUnitBasis? BillingBasis,
    long? BilledUnits,
    decimal? InfraEffortUnits,
    decimal? OpsEffortUnits,
    bool HasUnknownBilling,
    bool HasUnknownEffort);

/// <summary>
/// Pure Application calculator for route-specific cost and health facts from local recorded
/// <see cref="DeliveryEvent"/>s and <see cref="TransportUsageFact"/>s.
/// </summary>
public static class TransportHealthRollup
{
    public static TransportHealthRollupResult Calculate(
        EventLedger ledger,
        IReadOnlyDictionary<RouteVersionId, RouteCostInput>? costInputs = null,
        KpiCoverage declaredCoverage = KpiCoverage.Unknown)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        return Calculate(ledger.Snapshot(), costInputs, declaredCoverage);
    }

    public static TransportHealthRollupResult Calculate(
        IEnumerable<DeliveryEvent> events,
        IReadOnlyDictionary<RouteVersionId, RouteCostInput>? costInputs = null,
        KpiCoverage declaredCoverage = KpiCoverage.Unknown)
    {
        ArgumentNullException.ThrowIfNull(events);

        if (!Enum.IsDefined(declaredCoverage))
        {
            throw new ArgumentException($"Unknown KPI coverage '{declaredCoverage}'.", nameof(declaredCoverage));
        }

        List<(DeliveryEvent Event, RouteVersionId RouteId)> validated = new();
        foreach (DeliveryEvent deliveryEvent in events)
        {
            if (deliveryEvent is null)
            {
                throw new ArgumentException("Delivery event collection must not contain null entries.", nameof(events));
            }

            DeliveryEventInvariants.Validate(deliveryEvent);
            RouteVersionId routeId = RouteVersionId.Create(deliveryEvent.RouteVersionId);
            validated.Add((deliveryEvent, routeId));
        }

        if (validated.Count == 0)
        {
            KpiCoverage emptyCoverage = declaredCoverage == KpiCoverage.Missing
                ? KpiCoverage.Missing
                : KpiCoverage.Unknown;
            return new TransportHealthRollupResult(Array.Empty<RouteHealthSummary>(), emptyCoverage);
        }

        List<RouteHealthSummary> summaries = validated
            .GroupBy(item => (
                item.Event.TenantId,
                item.RouteId,
                UtcDate: DateOnly.FromDateTime(item.Event.OccurredAt.UtcDateTime)))
            .OrderBy(g => g.Key.TenantId, StringComparer.Ordinal)
            .ThenBy(g => g.Key.RouteId.Value, StringComparer.Ordinal)
            .ThenBy(g => g.Key.UtcDate)
            .Select(g =>
            {
                RouteCostInput cost = costInputs is not null && costInputs.TryGetValue(g.Key.RouteId, out RouteCostInput? found)
                    ? found
                    : RouteCostInput.Unknown;

                return RollUpRouteDay(
                    g.Key.TenantId,
                    g.Key.RouteId,
                    g.Key.UtcDate,
                    g.Select(item => item.Event).ToList(),
                    cost,
                    declaredCoverage);
            })
            .ToList();

        KpiCoverage overallCoverage = ResolveOverallCoverage(summaries, declaredCoverage);
        return new TransportHealthRollupResult(summaries, overallCoverage);
    }

    public static IReadOnlyList<AggregatedTransportFactSummary> AggregateFacts(
        IEnumerable<TransportUsageFact> facts)
    {
        ArgumentNullException.ThrowIfNull(facts);

        List<TransportUsageFact> validated = new();
        foreach (TransportUsageFact fact in facts)
        {
            if (fact is null)
            {
                throw new ArgumentException("Transport usage fact collection must not contain null entries.", nameof(facts));
            }

            validated.Add(fact);
        }

        if (validated.Count == 0)
        {
            return Array.Empty<AggregatedTransportFactSummary>();
        }

        return validated
            .GroupBy(f => (f.Scope, f.RouteVersionId))
            .OrderBy(g => g.Key.Scope.Tenant.Value, StringComparer.Ordinal)
            .ThenBy(g => g.Key.Scope.App.Value, StringComparer.Ordinal)
            .ThenBy(g => g.Key.Scope.Stream.Value, StringComparer.Ordinal)
            .ThenBy(g => g.Key.RouteVersionId.Value, StringComparer.Ordinal)
            .Select(g => AggregateGroup(g.Key.Scope, g.Key.RouteVersionId, g.ToList()))
            .ToList();
    }

    private static AggregatedTransportFactSummary AggregateGroup(
        Scope scope,
        RouteVersionId routeVersionId,
        IReadOnlyList<TransportUsageFact> group)
    {
        long accepted = 0;
        long transient = 0;
        long permanent = 0;
        long blocked = 0;
        long unknown = 0;
        long remoteAccepted = 0;
        long delay = 0;
        long bounce = 0;
        long complaint = 0;

        bool hasUnknownBilling = false;
        long billedSum = 0;
        BillingUnitBasis? commonBasis = group[0].BillingBasis;

        bool hasUnknownInfra = false;
        decimal infraSum = 0m;
        bool hasUnknownOps = false;
        decimal opsSum = 0m;

        foreach (TransportUsageFact fact in group)
        {
            checked
            {
                accepted += fact.AcceptedCount;
                transient += fact.NotAcceptedTransientCount;
                permanent += fact.NotAcceptedPermanentCount;
                blocked += fact.PolicyBlockedCount;
                unknown += fact.UnknownOutcomeCount;
                remoteAccepted += fact.RemoteAcceptedCount;
                delay += fact.DelayCount;
                bounce += fact.BounceCount;
                complaint += fact.ComplaintCount;
            }

            if (fact.HasUnknownBilling)
            {
                hasUnknownBilling = true;
            }
            else
            {
                if (commonBasis != fact.BillingBasis)
                {
                    commonBasis = null;
                }

                billedSum = checked(billedSum + fact.BilledUnits!.Value);
            }

            if (!fact.Effort.IsInfraKnown)
            {
                hasUnknownInfra = true;
            }
            else
            {
                infraSum += fact.Effort.InfraEffortUnits!.Value;
            }

            if (!fact.Effort.IsOpsKnown)
            {
                hasUnknownOps = true;
            }
            else
            {
                opsSum += fact.Effort.OpsEffortUnits!.Value;
            }
        }

        if (hasUnknownBilling)
        {
            commonBasis = BillingUnitBasis.Unknown;
        }

        decimal? complaintRate = accepted > 0
            ? (decimal)complaint / accepted
            : null;

        long? totalBilled = hasUnknownBilling || commonBasis is null
            ? null
            : billedSum;

        decimal? totalInfra = hasUnknownInfra ? null : infraSum;
        decimal? totalOps = hasUnknownOps ? null : opsSum;

        return new AggregatedTransportFactSummary(
            scope,
            routeVersionId,
            group.Count,
            accepted,
            transient,
            permanent,
            blocked,
            unknown,
            remoteAccepted,
            delay,
            bounce,
            complaint,
            complaintRate,
            commonBasis,
            totalBilled,
            totalInfra,
            totalOps,
            hasUnknownBilling || commonBasis is null,
            hasUnknownInfra || hasUnknownOps);
    }

    private static RouteHealthSummary RollUpRouteDay(
        string tenantId,
        RouteVersionId routeVersionId,
        DateOnly utcDate,
        IReadOnlyList<DeliveryEvent> routeDayEvents,
        RouteCostInput costInput,
        KpiCoverage declaredCoverage)
    {
        long totalCount = routeDayEvents.Count;
        long quarantinedCount = routeDayEvents.Count(e => e.Quarantined);
        long trustedCount = routeDayEvents.Count(DeliveryEventFacts.IsTrustedFact);

        var recipientPairs = routeDayEvents
            .GroupBy(e => (e.MessageId, e.RecipientId))
            .ToList();

        long acceptedCount = 0;
        long notAcceptedTransientCount = 0;
        long notAcceptedPermanentCount = 0;
        long policyBlockedCount = 0;
        long unknownOutcomeCount = 0;
        long noSubmissionOutcomeCount = 0;

        long remoteAcceptedCount = 0;
        long delayCount = 0;
        long bounceCount = 0;
        long complaintCount = 0;

        foreach (var pair in recipientPairs)
        {
            List<DeliveryEvent> pairTrusted = pair.Where(DeliveryEventFacts.IsTrustedFact).ToList();
            SendAttemptStatus? outcome = DetermineSubmissionOutcome(pairTrusted);

            switch (outcome)
            {
                case SendAttemptStatus.AcceptedByTransport:
                    acceptedCount++;
                    break;
                case SendAttemptStatus.NotAcceptedTransient:
                    notAcceptedTransientCount++;
                    break;
                case SendAttemptStatus.NotAcceptedPermanent:
                    notAcceptedPermanentCount++;
                    break;
                case SendAttemptStatus.PolicyBlocked:
                    policyBlockedCount++;
                    break;
                case SendAttemptStatus.Unknown:
                    unknownOutcomeCount++;
                    break;
                case null:
                    noSubmissionOutcomeCount++;
                    break;
            }

            if (pairTrusted.Any(DeliveryEventFacts.IsRemoteAcceptance))
            {
                remoteAcceptedCount++;
            }

            if (pairTrusted.Any(e => e.Type == DeliveryEventType.Delay))
            {
                delayCount++;
            }

            if (pairTrusted.Any(e => e.Type == DeliveryEventType.Bounce))
            {
                bounceCount++;
            }

            if (pairTrusted.Any(e => e.Type == DeliveryEventType.Complaint))
            {
                complaintCount++;
            }
        }

        decimal? complaintRate = acceptedCount > 0
            ? (decimal)complaintCount / acceptedCount
            : null;

        (KpiCoverage coverage, string coverageReason) = ResolveCoverage(
            declaredCoverage,
            trustedCount,
            quarantinedCount,
            unknownOutcomeCount,
            noSubmissionOutcomeCount,
            costInput);

        return new RouteHealthSummary(
            tenantId,
            routeVersionId,
            utcDate,
            totalCount,
            trustedCount,
            quarantinedCount,
            recipientPairs.Count,
            acceptedCount,
            notAcceptedTransientCount,
            notAcceptedPermanentCount,
            policyBlockedCount,
            unknownOutcomeCount,
            noSubmissionOutcomeCount,
            remoteAcceptedCount,
            delayCount,
            bounceCount,
            complaintCount,
            complaintRate,
            costInput.BillingBasis,
            costInput.BilledUnits,
            costInput.Effort,
            coverage,
            coverageReason);
    }

    private static SendAttemptStatus? DetermineSubmissionOutcome(IReadOnlyList<DeliveryEvent> trustedEvents)
    {
        List<DeliveryEvent> submissions = trustedEvents
            .Where(DeliveryEventFacts.IsSubmissionOutcome)
            .ToList();

        if (submissions.Count == 0)
        {
            return null;
        }

        DeliveryEvent? accepted = submissions
            .Where(e => e.Type == DeliveryEventType.AcceptedByTransport)
            .OrderByDescending(e => e.OccurredAt)
            .ThenByDescending(DeterministicOrder, StringComparer.Ordinal)
            .FirstOrDefault();

        DeliveryEvent determining = accepted ?? submissions
            .OrderByDescending(e => e.OccurredAt)
            .ThenByDescending(DeterministicOrder, StringComparer.Ordinal)
            .First();

        return determining.Type switch
        {
            DeliveryEventType.AcceptedByTransport => SendAttemptStatus.AcceptedByTransport,
            DeliveryEventType.NotAcceptedTransient => SendAttemptStatus.NotAcceptedTransient,
            DeliveryEventType.NotAcceptedPermanent => SendAttemptStatus.NotAcceptedPermanent,
            DeliveryEventType.PolicyBlocked => SendAttemptStatus.PolicyBlocked,
            DeliveryEventType.Unknown => SendAttemptStatus.Unknown,
            _ => null
        };
    }

    private static string DeterministicOrder(DeliveryEvent deliveryEvent) =>
        string.Join(
            "\u001f",
            deliveryEvent.SourceNamespace,
            deliveryEvent.SourceEventId,
            deliveryEvent.EventId);

    private static (KpiCoverage Coverage, string Reason) ResolveCoverage(
        KpiCoverage declaredCoverage,
        long trustedCount,
        long quarantinedCount,
        long unknownOutcomeCount,
        long noSubmissionOutcomeCount,
        RouteCostInput costInput)
    {
        if (declaredCoverage == KpiCoverage.Missing)
        {
            return (KpiCoverage.Missing, "Caller declared missing fact coverage.");
        }

        if (declaredCoverage == KpiCoverage.Unknown)
        {
            return (KpiCoverage.Unknown, "Fact coverage is explicitly unknown.");
        }

        if (trustedCount == 0 && quarantinedCount > 0)
        {
            return (KpiCoverage.Unknown, "Only quarantined evidence is present for this route and UTC day; no trusted facts exist.");
        }

        bool unknownCostOrEffort = costInput.BillingBasis == BillingUnitBasis.Unknown
            || !costInput.BilledUnits.HasValue
            || !costInput.Effort.IsFullyKnown;

        if (quarantinedCount > 0 || unknownOutcomeCount > 0 || noSubmissionOutcomeCount > 0 || unknownCostOrEffort)
        {
            return (
                KpiCoverage.Partial,
                $"Partial coverage: unknownOutcomes={unknownOutcomeCount}, noSubmissionOutcomes={noSubmissionOutcomeCount}, quarantinedEvents={quarantinedCount}, unknownBillingOrEffort={unknownCostOrEffort}.");
        }

        if (declaredCoverage == KpiCoverage.Partial)
        {
            return (KpiCoverage.Partial, "Caller declared partial fact coverage.");
        }

        return (KpiCoverage.Complete, "All recorded route facts, billing units, and effort are explicit.");
    }

    private static KpiCoverage ResolveOverallCoverage(
        IReadOnlyList<RouteHealthSummary> summaries,
        KpiCoverage declaredCoverage)
    {
        if (declaredCoverage == KpiCoverage.Missing)
        {
            return KpiCoverage.Missing;
        }

        if (declaredCoverage == KpiCoverage.Unknown || summaries.Any(s => s.HealthCoverage == KpiCoverage.Unknown))
        {
            return KpiCoverage.Unknown;
        }

        if (summaries.Any(s => s.HealthCoverage is KpiCoverage.Partial or KpiCoverage.Missing))
        {
            return KpiCoverage.Partial;
        }

        return KpiCoverage.Complete;
    }
}
