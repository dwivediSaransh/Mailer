using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Feedback;
using Mailer.Contracts;
using Mailer.Domain.Messages;

namespace Mailer.Application.Usage;

/// <summary>
/// Explicit coverage classification for a recipient KPI calculation.
/// Defaults to <see cref="Unknown"/> when caller coverage is unspecified, and never reports
/// <see cref="Complete"/> when unknown outcomes, missing submission outcomes, or quarantined
/// evidence are present.
/// </summary>
public enum KpiCoverage
{
    Unknown = 0,
    Complete = 1,
    Partial = 2,
    Missing = 3
}

/// <summary>
/// Complaint rate for a single feedback <see cref="SourceNamespace"/> against the UTC day's
/// accepted recipient denominator.
/// </summary>
/// <param name="SourceNamespace">Feedback source namespace that reported the complaints.</param>
/// <param name="ComplaintCount">Unique (MessageId, RecipientId) pairs with a trusted complaint from this source.</param>
/// <param name="AcceptedDenominator">Unique (MessageId, RecipientId) pairs accepted by transport in the same UTC day.</param>
/// <param name="ComplaintRate">
/// <c>ComplaintCount / AcceptedDenominator</c> when <paramref name="AcceptedDenominator"/> is greater than zero;
/// <see langword="null"/> when the denominator is zero so low-volume or unaccepted days never fabricate a zero rate.
/// </param>
public sealed record SourceComplaintRate(
    string SourceNamespace,
    long ComplaintCount,
    long AcceptedDenominator,
    decimal? ComplaintRate);

/// <summary>
/// Pure UTC daily recipient KPI rollup for a single tenant and UTC date.
/// </summary>
public sealed record DailyRecipientKpi(
    string TenantId,
    DateOnly UtcDate,
    long TotalEventCount,
    long TrustedEventCount,
    long QuarantinedEventCount,
    long UniqueRecipientOutcomes,
    long DistinctRecipients,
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
    decimal? OverallComplaintRate,
    IReadOnlyList<SourceComplaintRate> SourceComplaintRates,
    KpiCoverage Coverage,
    string CoverageReason)
{
    /// <summary>
    /// Accepted recipient-level denominator for rate calculations (local transport acceptance only,
    /// never remote acceptance or inbox delivery).
    /// </summary>
    public long AcceptedDenominator => AcceptedCount;

    /// <summary>
    /// True when the mutually exclusive recipient-level outcome buckets sum exactly to
    /// <see cref="UniqueRecipientOutcomes"/>.
    /// </summary>
    public bool OutcomesReconcile =>
        AcceptedCount
        + NotAcceptedTransientCount
        + NotAcceptedPermanentCount
        + PolicyBlockedCount
        + UnknownOutcomeCount
        + NoSubmissionOutcomeCount == UniqueRecipientOutcomes;

    /// <summary>
    /// True when coverage is not <see cref="KpiCoverage.Complete"/> or when unknown/quarantined/incomplete
    /// facts are present.
    /// </summary>
    public bool HasUnknownCoverage =>
        Coverage != KpiCoverage.Complete
        || UnknownOutcomeCount > 0
        || NoSubmissionOutcomeCount > 0
        || QuarantinedEventCount > 0;
}

/// <summary>
/// Result of calculating pure recipient KPIs across one or more UTC days from local recorded facts.
/// </summary>
public sealed record KpiRollupResult(
    IReadOnlyList<DailyRecipientKpi> DailyRollups,
    KpiCoverage OverallCoverage)
{
    public bool HasUnknownCoverage =>
        OverallCoverage != KpiCoverage.Complete
        || DailyRollups.Any(day => day.HasUnknownCoverage);
}

/// <summary>
/// Pure Application calculator for UTC daily recipient KPIs from local recorded
/// <see cref="DeliveryEvent"/> facts.
/// </summary>
public static class KpiRollup
{
    /// <summary>
    /// Calculates UTC daily recipient KPIs from the current snapshot of an <see cref="EventLedger"/>.
    /// </summary>
    public static KpiRollupResult Calculate(
        EventLedger ledger,
        KpiCoverage declaredCoverage = KpiCoverage.Unknown)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        return Calculate(ledger.Snapshot(), declaredCoverage);
    }

    /// <summary>
    /// Calculates UTC daily recipient KPIs from an asynchronous persisted event source,
    /// retaining explicit <see cref="KpiCoverage.Unknown"/> coverage by default.
    /// </summary>
    public static async Task<KpiRollupResult> CalculateAsync(
        Func<CancellationToken, Task<IReadOnlyList<DeliveryEvent>>> readEventsAsync,
        KpiCoverage declaredCoverage = KpiCoverage.Unknown,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(readEventsAsync);
        IReadOnlyList<DeliveryEvent> events = await readEventsAsync(cancellationToken).ConfigureAwait(false);
        return Calculate(events, declaredCoverage);
    }

    /// <summary>
    /// Calculates UTC daily recipient KPIs from local recorded <see cref="DeliveryEvent"/> facts.
    /// Groups facts by <c>(TenantId, UtcDate)</c> using <see cref="DeliveryEvent.OccurredAt"/> in UTC,
    /// deduplicates per <c>(MessageId, RecipientId)</c> using terminal transport acceptance or latest
    /// submission outcome, keeps remote facts separate from submission outcomes, and reports
    /// source-specific complaint rates and explicit unknown coverage.
    /// </summary>
    public static KpiRollupResult Calculate(
        IEnumerable<DeliveryEvent> events,
        KpiCoverage declaredCoverage = KpiCoverage.Unknown)
    {
        ArgumentNullException.ThrowIfNull(events);

        if (!Enum.IsDefined(declaredCoverage))
        {
            throw new ArgumentException($"Unknown KPI coverage '{declaredCoverage}'.", nameof(declaredCoverage));
        }

        List<DeliveryEvent> validated = new();
        foreach (DeliveryEvent deliveryEvent in events)
        {
            if (deliveryEvent is null)
            {
                throw new ArgumentException("Delivery event collection must not contain null entries.", nameof(events));
            }

            DeliveryEventInvariants.Validate(deliveryEvent);
            validated.Add(deliveryEvent);
        }

        if (validated.Count == 0)
        {
            KpiCoverage emptyCoverage = declaredCoverage == KpiCoverage.Missing
                ? KpiCoverage.Missing
                : KpiCoverage.Unknown;
            return new KpiRollupResult(Array.Empty<DailyRecipientKpi>(), emptyCoverage);
        }

        List<DailyRecipientKpi> daily = validated
            .GroupBy(e => (e.TenantId, UtcDate: DateOnly.FromDateTime(e.OccurredAt.UtcDateTime)))
            .OrderBy(g => g.Key.TenantId, StringComparer.Ordinal)
            .ThenBy(g => g.Key.UtcDate)
            .Select(g => RollUpDay(g.Key.TenantId, g.Key.UtcDate, g.ToList(), declaredCoverage))
            .ToList();

        KpiCoverage overallCoverage = ResolveOverallCoverage(daily, declaredCoverage);
        return new KpiRollupResult(daily, overallCoverage);
    }

    private static DailyRecipientKpi RollUpDay(
        string tenantId,
        DateOnly utcDate,
        IReadOnlyList<DeliveryEvent> dayEvents,
        KpiCoverage declaredCoverage)
    {
        long totalCount = dayEvents.Count;
        long quarantinedCount = dayEvents.Count(e => e.Quarantined);
        List<DeliveryEvent> trusted = dayEvents.Where(DeliveryEventFacts.IsTrustedFact).ToList();
        long trustedCount = trusted.Count;

        // Group by unique recipient-message pair within the UTC day so retries/replays/multiple
        // lifecycle events for the same delivery never inflate outcomes or denominators.
        var recipientPairs = dayEvents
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

        HashSet<string> distinctRecipients = new(StringComparer.Ordinal);
        Dictionary<string, HashSet<(string MessageId, string RecipientId)>> complaintsBySource =
            new(StringComparer.Ordinal);

        foreach (var pair in recipientPairs)
        {
            distinctRecipients.Add(pair.Key.RecipientId);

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

            List<DeliveryEvent> pairComplaints = pairTrusted
                .Where(e => e.Type == DeliveryEventType.Complaint)
                .ToList();

            if (pairComplaints.Count > 0)
            {
                complaintCount++;
                foreach (DeliveryEvent complaint in pairComplaints)
                {
                    if (!complaintsBySource.TryGetValue(complaint.SourceNamespace, out var affectedPairs))
                    {
                        affectedPairs = new HashSet<(string MessageId, string RecipientId)>();
                        complaintsBySource[complaint.SourceNamespace] = affectedPairs;
                    }

                    affectedPairs.Add(pair.Key);
                }
            }
        }

        decimal? overallComplaintRate = acceptedCount > 0
            ? (decimal)complaintCount / acceptedCount
            : null;

        List<SourceComplaintRate> sourceRates = complaintsBySource
            .OrderBy(kvp => kvp.Key, StringComparer.Ordinal)
            .Select(kvp => new SourceComplaintRate(
                kvp.Key,
                kvp.Value.Count,
                acceptedCount,
                acceptedCount > 0 ? (decimal)kvp.Value.Count / acceptedCount : null))
            .ToList();

        (KpiCoverage coverage, string coverageReason) = ResolveDayCoverage(
            declaredCoverage,
            trustedCount,
            quarantinedCount,
            unknownOutcomeCount,
            noSubmissionOutcomeCount);

        return new DailyRecipientKpi(
            tenantId,
            utcDate,
            totalCount,
            trustedCount,
            quarantinedCount,
            recipientPairs.Count,
            distinctRecipients.Count,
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
            overallComplaintRate,
            sourceRates,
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

    private static (KpiCoverage Coverage, string Reason) ResolveDayCoverage(
        KpiCoverage declaredCoverage,
        long trustedCount,
        long quarantinedCount,
        long unknownOutcomeCount,
        long noSubmissionOutcomeCount)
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
            return (KpiCoverage.Unknown, "Only quarantined evidence is present for this UTC day; no trusted facts exist.");
        }

        if (quarantinedCount > 0 || unknownOutcomeCount > 0 || noSubmissionOutcomeCount > 0)
        {
            return (
                KpiCoverage.Partial,
                $"Partial coverage: unknownOutcomes={unknownOutcomeCount}, noSubmissionOutcomes={noSubmissionOutcomeCount}, quarantinedEvents={quarantinedCount}.");
        }

        if (declaredCoverage == KpiCoverage.Partial)
        {
            return (KpiCoverage.Partial, "Caller declared partial fact coverage.");
        }

        return (KpiCoverage.Complete, "All recorded facts are trusted with known submission outcomes.");
    }

    private static KpiCoverage ResolveOverallCoverage(
        IReadOnlyList<DailyRecipientKpi> daily,
        KpiCoverage declaredCoverage)
    {
        if (declaredCoverage == KpiCoverage.Missing)
        {
            return KpiCoverage.Missing;
        }

        if (declaredCoverage == KpiCoverage.Unknown || daily.Any(d => d.Coverage == KpiCoverage.Unknown))
        {
            return KpiCoverage.Unknown;
        }

        if (daily.Any(d => d.Coverage is KpiCoverage.Partial or KpiCoverage.Missing))
        {
            return KpiCoverage.Partial;
        }

        return KpiCoverage.Complete;
    }
}
