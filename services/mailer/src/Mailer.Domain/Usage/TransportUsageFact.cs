using System;
using Mailer.Domain.Routing;
using Mailer.Domain.Tenancy;

namespace Mailer.Domain.Usage;

/// <summary>
/// Explicit basis for billed units on a route-specific usage fact.
/// <see cref="Unknown"/> requires <see cref="TransportUsageFact.BilledUnits"/> to be <see langword="null"/>
/// so missing billing data is never represented as a synthetic zero.
/// </summary>
public enum BillingUnitBasis
{
    Unknown = 0,
    Synthetic = 1,
    AcceptedRecipients = 2,
    DispatchAttempts = 3
}

/// <summary>
/// Explicit infrastructure and operational effort attributed to a route.
/// Null values indicate unknown/unmeasured effort rather than zero effort.
/// </summary>
public sealed record TransportEffort
{
    public decimal? InfraEffortUnits { get; }

    public decimal? OpsEffortUnits { get; }

    public bool IsInfraKnown => InfraEffortUnits.HasValue;

    public bool IsOpsKnown => OpsEffortUnits.HasValue;

    public bool IsFullyKnown => IsInfraKnown && IsOpsKnown;

    private TransportEffort(decimal? infraEffortUnits, decimal? opsEffortUnits)
    {
        InfraEffortUnits = infraEffortUnits;
        OpsEffortUnits = opsEffortUnits;
    }

    public static TransportEffort Unknown => new(null, null);

    public static TransportEffort Create(decimal? infraEffortUnits, decimal? opsEffortUnits)
    {
        if (infraEffortUnits is < 0m)
        {
            throw new ArgumentOutOfRangeException(
                nameof(infraEffortUnits),
                infraEffortUnits,
                "Infrastructure effort units must not be negative.");
        }

        if (opsEffortUnits is < 0m)
        {
            throw new ArgumentOutOfRangeException(
                nameof(opsEffortUnits),
                opsEffortUnits,
                "Operational effort units must not be negative.");
        }

        return new TransportEffort(infraEffortUnits, opsEffortUnits);
    }
}

/// <summary>
/// Immutable route-specific cost and health fact for a tenancy scope, route version, and UTC date.
/// Keeps local transport acceptance separate from remote outcomes, models billed units and
/// infra/ops effort explicitly (allowing unknown/null without fabricating zeros), and never
/// produces a synthetic zero complaint rate when accepted count is zero.
/// </summary>
public sealed record TransportUsageFact
{
    public Guid Id { get; }

    public Scope Scope { get; }

    public RouteVersionId RouteVersionId { get; }

    public DateOnly UtcDate { get; }

    public long AcceptedCount { get; }

    public long NotAcceptedTransientCount { get; }

    public long NotAcceptedPermanentCount { get; }

    public long PolicyBlockedCount { get; }

    public long UnknownOutcomeCount { get; }

    public long RemoteAcceptedCount { get; }

    public long DelayCount { get; }

    public long BounceCount { get; }

    public long ComplaintCount { get; }

    public BillingUnitBasis BillingBasis { get; }

    public long? BilledUnits { get; }

    public TransportEffort Effort { get; }

    public long TotalSubmissionOutcomes =>
        checked(AcceptedCount
            + NotAcceptedTransientCount
            + NotAcceptedPermanentCount
            + PolicyBlockedCount
            + UnknownOutcomeCount);

    public long TotalRemoteOutcomes =>
        checked(RemoteAcceptedCount
            + DelayCount
            + BounceCount
            + ComplaintCount);

    /// <summary>
    /// Complaint rate against local transport acceptance (<see cref="AcceptedCount"/>).
    /// Returns <see langword="null"/> when <see cref="AcceptedCount"/> is zero so low-volume or
    /// unaccepted routes never fabricate a synthetic zero complaint rate.
    /// </summary>
    public decimal? ComplaintRate => AcceptedCount > 0
        ? (decimal)ComplaintCount / AcceptedCount
        : null;

    public bool HasUnknownBilling => BillingBasis == BillingUnitBasis.Unknown || !BilledUnits.HasValue;

    public bool HasUnknownEffort => !Effort.IsFullyKnown;

    private TransportUsageFact(
        Guid id,
        Scope scope,
        RouteVersionId routeVersionId,
        DateOnly utcDate,
        long acceptedCount,
        long notAcceptedTransientCount,
        long notAcceptedPermanentCount,
        long policyBlockedCount,
        long unknownOutcomeCount,
        long remoteAcceptedCount,
        long delayCount,
        long bounceCount,
        long complaintCount,
        BillingUnitBasis billingBasis,
        long? billedUnits,
        TransportEffort effort)
    {
        Id = id;
        Scope = scope;
        RouteVersionId = routeVersionId;
        UtcDate = utcDate;
        AcceptedCount = acceptedCount;
        NotAcceptedTransientCount = notAcceptedTransientCount;
        NotAcceptedPermanentCount = notAcceptedPermanentCount;
        PolicyBlockedCount = policyBlockedCount;
        UnknownOutcomeCount = unknownOutcomeCount;
        RemoteAcceptedCount = remoteAcceptedCount;
        DelayCount = delayCount;
        BounceCount = bounceCount;
        ComplaintCount = complaintCount;
        BillingBasis = billingBasis;
        BilledUnits = billedUnits;
        Effort = effort;
    }

    public static TransportUsageFact Create(
        Guid id,
        Scope scope,
        RouteVersionId routeVersionId,
        DateOnly utcDate,
        long acceptedCount,
        long notAcceptedTransientCount,
        long notAcceptedPermanentCount,
        long policyBlockedCount,
        long unknownOutcomeCount,
        long remoteAcceptedCount,
        long delayCount,
        long bounceCount,
        long complaintCount,
        BillingUnitBasis billingBasis,
        long? billedUnits,
        TransportEffort effort)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("A transport usage fact requires a non-empty identity.", nameof(id));
        }

        if (scope == default)
        {
            throw new ArgumentException("A transport usage fact requires a non-default tenancy scope.", nameof(scope));
        }

        Scope.Create(scope.Tenant, scope.App, scope.Stream);

        if (routeVersionId == default)
        {
            throw new ArgumentException("A transport usage fact requires a non-default route version id.", nameof(routeVersionId));
        }

        RouteVersionId.Create(routeVersionId.Value);

        if (utcDate == default)
        {
            throw new ArgumentException("A transport usage fact requires a non-default UTC date.", nameof(utcDate));
        }

        RequireNonNegative(acceptedCount, nameof(acceptedCount));
        RequireNonNegative(notAcceptedTransientCount, nameof(notAcceptedTransientCount));
        RequireNonNegative(notAcceptedPermanentCount, nameof(notAcceptedPermanentCount));
        RequireNonNegative(policyBlockedCount, nameof(policyBlockedCount));
        RequireNonNegative(unknownOutcomeCount, nameof(unknownOutcomeCount));
        RequireNonNegative(remoteAcceptedCount, nameof(remoteAcceptedCount));
        RequireNonNegative(delayCount, nameof(delayCount));
        RequireNonNegative(bounceCount, nameof(bounceCount));
        RequireNonNegative(complaintCount, nameof(complaintCount));

        // Verify sums do not overflow Int64.
        _ = checked(acceptedCount + notAcceptedTransientCount + notAcceptedPermanentCount + policyBlockedCount + unknownOutcomeCount);
        _ = checked(remoteAcceptedCount + delayCount + bounceCount + complaintCount);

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
            throw new ArgumentOutOfRangeException(
                nameof(billedUnits),
                billedUnits,
                "Billed units must not be negative.");
        }

        ArgumentNullException.ThrowIfNull(effort);

        return new TransportUsageFact(
            id,
            scope,
            routeVersionId,
            utcDate,
            acceptedCount,
            notAcceptedTransientCount,
            notAcceptedPermanentCount,
            policyBlockedCount,
            unknownOutcomeCount,
            remoteAcceptedCount,
            delayCount,
            bounceCount,
            complaintCount,
            billingBasis,
            billedUnits,
            effort);
    }

    private static void RequireNonNegative(long value, string paramName)
    {
        if (value < 0)
        {
            throw new ArgumentOutOfRangeException(paramName, value, "Count must not be negative.");
        }
    }
}
