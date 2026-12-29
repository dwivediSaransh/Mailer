using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Domain.Tenancy;
using Mailer.Domain.Usage;

namespace Mailer.Application.Usage;

/// <summary>
/// Pure ordering and continuation cursor for a scoped recipient usage query.
/// Orders usage buckets deterministically by UTC date ascending, then stream identifier ascending.
/// </summary>
public sealed record UsagePageCursor : IComparable<UsagePageCursor>
{
    private const string TokenVersion = "v1";

    /// <summary>Default page size when no limit is specified.</summary>
    public const int DefaultPageSize = 50;

    /// <summary>Maximum allowed page size for a single usage query page.</summary>
    public const int MaxPageSize = 200;

    private UsagePageCursor(DateOnly periodDate, string bucketKey)
    {
        PeriodDate = periodDate;
        BucketKey = bucketKey;
    }

    /// <summary>The UTC calendar date at the page boundary.</summary>
    public DateOnly PeriodDate { get; }

    /// <summary>The tie-breaking bucket key (stream identifier) at the page boundary.</summary>
    public string BucketKey { get; }

    /// <summary>
    /// Creates a validated cursor from a UTC date and bucket key.
    /// </summary>
    public static UsagePageCursor Create(DateOnly periodDate, string bucketKey)
    {
        if (periodDate == default)
        {
            throw new ArgumentException("A usage cursor requires a non-default period date.", nameof(periodDate));
        }

        if (string.IsNullOrWhiteSpace(bucketKey))
        {
            throw new ArgumentException("A usage cursor requires a non-empty bucket key.", nameof(bucketKey));
        }

        if (!string.Equals(bucketKey, bucketKey.Trim(), StringComparison.Ordinal))
        {
            throw new ArgumentException("Bucket key must not have leading or trailing whitespace.", nameof(bucketKey));
        }

        foreach (char ch in bucketKey)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch) || ch == '|')
            {
                throw new ArgumentException(
                    "Bucket key must not contain whitespace, control characters, or '|'.",
                    nameof(bucketKey));
            }
        }

        return new UsagePageCursor(periodDate, bucketKey);
    }

    /// <summary>
    /// Validates and resolves a requested page limit against <see cref="DefaultPageSize"/> and
    /// <see cref="MaxPageSize"/>.
    /// </summary>
    public static int ResolveLimit(int? limit)
    {
        if (limit is null)
        {
            return DefaultPageSize;
        }

        if (limit.Value < 1 || limit.Value > MaxPageSize)
        {
            throw new ArgumentOutOfRangeException(
                nameof(limit),
                limit.Value,
                $"Page limit must be between 1 and {MaxPageSize}.");
        }

        return limit.Value;
    }

    /// <summary>
    /// Encodes this cursor as an opaque URL-safe continuation token.
    /// </summary>
    public string Encode()
    {
        string payload = string.Create(
            CultureInfo.InvariantCulture,
            $"{TokenVersion}|{PeriodDate:yyyy-MM-dd}|{BucketKey}");

        byte[] bytes = Encoding.UTF8.GetBytes(payload);
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    /// <summary>
    /// Parses an opaque continuation token into a <see cref="UsagePageCursor"/>.
    /// </summary>
    public static bool TryParse(string? token, out UsagePageCursor? cursor)
    {
        cursor = null;
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        string normalized = token.Replace('-', '+').Replace('_', '/');
        int mod = normalized.Length % 4;
        if (mod == 1)
        {
            return false;
        }

        if (mod > 1)
        {
            normalized = normalized + new string('=', 4 - mod);
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(normalized);
        }
        catch (FormatException)
        {
            return false;
        }

        string payload = Encoding.UTF8.GetString(bytes);
        string[] parts = payload.Split('|', 3, StringSplitOptions.None);
        if (parts.Length != 3 || !string.Equals(parts[0], TokenVersion, StringComparison.Ordinal))
        {
            return false;
        }

        if (!DateOnly.TryParseExact(parts[1], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly periodDate) ||
            periodDate == default)
        {
            return false;
        }

        try
        {
            cursor = Create(periodDate, parts[2]);
            return true;
        }
        catch (ArgumentException)
        {
            cursor = null;
            return false;
        }
    }

    public int CompareTo(UsagePageCursor? other)
    {
        if (other is null)
        {
            return 1;
        }

        int dateComparison = PeriodDate.CompareTo(other.PeriodDate);
        return dateComparison != 0
            ? dateComparison
            : string.CompareOrdinal(BucketKey, other.BucketKey);
    }
}

/// <summary>
/// Validated half-open UTC query period <c>[FromInclusive, ToExclusive)</c> for usage queries.
/// </summary>
public sealed record UsagePeriod
{
    /// <summary>Maximum allowed period span in days for a single usage query.</summary>
    public const int MaxPeriodDays = 366;

    private UsagePeriod(DateTimeOffset? fromInclusive, DateTimeOffset? toExclusive)
    {
        FromInclusive = fromInclusive;
        ToExclusive = toExclusive;
    }

    public DateTimeOffset? FromInclusive { get; }

    public DateTimeOffset? ToExclusive { get; }

    /// <summary>
    /// Validates and normalizes an optional UTC period.
    /// </summary>
    public static UsagePeriod Create(DateTimeOffset? fromInclusive = null, DateTimeOffset? toExclusive = null)
    {
        if (fromInclusive == default(DateTimeOffset))
        {
            throw new ArgumentException("Period start must not be default.", nameof(fromInclusive));
        }

        if (toExclusive == default(DateTimeOffset))
        {
            throw new ArgumentException("Period end must not be default.", nameof(toExclusive));
        }

        DateTimeOffset? fromUtc = fromInclusive?.ToUniversalTime();
        DateTimeOffset? toUtc = toExclusive?.ToUniversalTime();

        if (fromUtc.HasValue && toUtc.HasValue)
        {
            if (fromUtc.Value >= toUtc.Value)
            {
                throw new ArgumentException(
                    "Period start 'from' must be strictly earlier than period end 'to'.",
                    nameof(fromInclusive));
            }

            if (toUtc.Value - fromUtc.Value > TimeSpan.FromDays(MaxPeriodDays))
            {
                throw new ArgumentException(
                    $"Period span must not exceed {MaxPeriodDays} days.",
                    nameof(toExclusive));
            }
        }

        return new UsagePeriod(fromUtc, toUtc);
    }

    public bool Contains(DateTimeOffset timestamp)
    {
        DateTimeOffset utc = timestamp.ToUniversalTime();
        if (FromInclusive.HasValue && utc < FromInclusive.Value)
        {
            return false;
        }

        if (ToExclusive.HasValue && utc >= ToExclusive.Value)
        {
            return false;
        }

        return true;
    }
}

/// <summary>
/// Validated scoped usage query passed to <see cref="IUsageQueryReader"/>.
/// </summary>
public sealed record UsageQuery
{
    private UsageQuery(
        Scope scope,
        UsagePeriod period,
        UsagePageCursor? cursor,
        int limit)
    {
        Scope = scope;
        Period = period;
        Cursor = cursor;
        Limit = limit;
    }

    public Scope Scope { get; }

    public UsagePeriod Period { get; }

    public UsagePageCursor? Cursor { get; }

    public int Limit { get; }

    /// <summary>
    /// Validates scope, period, cursor, and limit for a scoped recipient usage query.
    /// </summary>
    public static UsageQuery Create(
        Scope scope,
        DateTimeOffset? fromInclusive = null,
        DateTimeOffset? toExclusive = null,
        string? cursor = null,
        int? limit = null)
    {
        if (scope == default)
        {
            throw new ArgumentException("A usage query requires a non-default tenancy scope.", nameof(scope));
        }

        Scope validatedScope = Scope.Create(scope.Tenant, scope.App, scope.Stream);
        UsagePeriod validatedPeriod = UsagePeriod.Create(fromInclusive, toExclusive);

        UsagePageCursor? parsedCursor = null;
        if (cursor is not null)
        {
            if (!UsagePageCursor.TryParse(cursor, out parsedCursor))
            {
                throw new ArgumentException("The usage query cursor is malformed.", nameof(cursor));
            }
        }

        int resolvedLimit = UsagePageCursor.ResolveLimit(limit);
        return new UsageQuery(validatedScope, validatedPeriod, parsedCursor, resolvedLimit);
    }
}

/// <summary>
/// Recipient-based usage totals for a scope or bucket. Contains no provider charges or raw content.
/// </summary>
public sealed record UsageTotals(
    long AcceptedEvents,
    long RejectedEvents,
    long SuppressedEvents,
    long TotalEvents,
    long DistinctAcceptedRecipients,
    long DistinctRejectedRecipients,
    long DistinctSuppressedRecipients,
    long DistinctRecipients)
{
    public static UsageTotals Empty { get; } = new(0, 0, 0, 0, 0, 0, 0, 0);

    /// <summary>
    /// True when the mutually exclusive category event counts sum exactly to <see cref="TotalEvents"/>.
    /// </summary>
    public bool Reconciles =>
        AcceptedEvents >= 0
        && RejectedEvents >= 0
        && SuppressedEvents >= 0
        && DistinctAcceptedRecipients >= 0
        && DistinctRejectedRecipients >= 0
        && DistinctSuppressedRecipients >= 0
        && DistinctRecipients >= 0
        && AcceptedEvents + RejectedEvents + SuppressedEvents == TotalEvents
        && DistinctAcceptedRecipients <= DistinctRecipients
        && DistinctRejectedRecipients <= DistinctRecipients
        && DistinctSuppressedRecipients <= DistinctRecipients;

    public static UsageTotals FromSummary(UsageSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);

        return new UsageTotals(
            summary.AcceptedEvents,
            summary.RejectedEvents,
            summary.SuppressedEvents,
            summary.TotalEvents,
            summary.DistinctAcceptedRecipients,
            summary.DistinctRejectedRecipients,
            summary.DistinctSuppressedRecipients,
            summary.DistinctRecipients);
    }
}

/// <summary>
/// One UTC-day usage bucket within a tenancy scope.
/// </summary>
public sealed record UsageBucket(
    DateOnly PeriodDate,
    string TenantId,
    string AppId,
    string StreamId,
    UsageTotals Totals)
{
    public UsagePageCursor ToCursor() => UsagePageCursor.Create(PeriodDate, StreamId);
}

/// <summary>
/// Cursor-paginated, scope-reconciled recipient usage query result.
/// </summary>
public sealed record UsageQueryResult(
    Scope Scope,
    DateTimeOffset? FromInclusive,
    DateTimeOffset? ToExclusive,
    UsageTotals Totals,
    IReadOnlyList<UsageBucket> Items,
    string? NextCursor,
    bool HasMore,
    int Limit)
{
    /// <summary>
    /// True when both the scope-wide <see cref="Totals"/> and every returned bucket reconcile.
    /// </summary>
    public bool TotalsReconcile =>
        Totals.Reconciles && Items.All(bucket => bucket.Totals.Reconciles);
}

/// <summary>
/// Persistence-independent port for reading scoped, cursor-paginated recipient usage totals.
/// </summary>
public interface IUsageQueryReader
{
    Task<UsageQueryResult> ReadAsync(
        UsageQuery query,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Pure Application projector that evaluates a <see cref="UsageQuery"/> over in-memory
/// <see cref="UsageFact"/> records, enforcing scope, period bounds, recipient-based reconciliation,
/// and deterministic cursor pagination without any raw content or provider charges.
/// </summary>
public static class UsageQueryProjector
{
    public static UsageQueryResult Project(IEnumerable<UsageFact> facts, UsageQuery query)
    {
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(query);

        // Deduplicate by the domain metering identity (Scope, SourceNamespace, SourceEventId, RecipientKey)
        // so replays cannot inflate recipient-based totals.
        var deduplicated = new Dictionary<(Scope Scope, string SourceNamespace, string SourceEventId, string RecipientKey), UsageFact>();
        foreach (UsageFact fact in facts)
        {
            if (fact is null)
            {
                continue;
            }

            if (fact.Scope != query.Scope || !query.Period.Contains(fact.OccurredAt))
            {
                continue;
            }

            var identity = (fact.Scope, fact.SourceNamespace, fact.SourceEventId, fact.RecipientKey);
            deduplicated.TryAdd(identity, fact);
        }

        IReadOnlyCollection<UsageFact> scopedFacts = deduplicated.Values;
        UsageTotals scopeTotals = ComputeTotals(scopedFacts);

        List<UsageBucket> allBuckets = scopedFacts
            .GroupBy(fact => (
                PeriodDate: DateOnly.FromDateTime(fact.OccurredAt.UtcDateTime),
                StreamId: fact.Scope.Stream.Value))
            .OrderBy(group => group.Key.PeriodDate)
            .ThenBy(group => group.Key.StreamId, StringComparer.Ordinal)
            .Select(group => new UsageBucket(
                group.Key.PeriodDate,
                query.Scope.Tenant.Value,
                query.Scope.App.Value,
                group.Key.StreamId,
                ComputeTotals(group)))
            .ToList();

        IEnumerable<UsageBucket> afterCursor = query.Cursor is null
            ? allBuckets
            : allBuckets.Where(bucket => bucket.ToCursor().CompareTo(query.Cursor) > 0);

        List<UsageBucket> window = afterCursor.Take(query.Limit + 1).ToList();
        bool hasMore = window.Count > query.Limit;
        List<UsageBucket> pageItems = hasMore ? window.Take(query.Limit).ToList() : window;
        string? nextCursor = hasMore ? pageItems[^1].ToCursor().Encode() : null;

        return new UsageQueryResult(
            query.Scope,
            query.Period.FromInclusive,
            query.Period.ToExclusive,
            scopeTotals,
            pageItems,
            nextCursor,
            hasMore,
            query.Limit);
    }

    private static UsageTotals ComputeTotals(IEnumerable<UsageFact> facts)
    {
        long acceptedEvents = 0;
        long rejectedEvents = 0;
        long suppressedEvents = 0;
        var acceptedRecipients = new HashSet<string>(StringComparer.Ordinal);
        var rejectedRecipients = new HashSet<string>(StringComparer.Ordinal);
        var suppressedRecipients = new HashSet<string>(StringComparer.Ordinal);
        var allRecipients = new HashSet<string>(StringComparer.Ordinal);

        foreach (UsageFact fact in facts)
        {
            allRecipients.Add(fact.RecipientKey);

            switch (fact.Category)
            {
                case UsageCategory.Accepted:
                    acceptedEvents++;
                    acceptedRecipients.Add(fact.RecipientKey);
                    break;
                case UsageCategory.Rejected:
                    rejectedEvents++;
                    rejectedRecipients.Add(fact.RecipientKey);
                    break;
                case UsageCategory.Suppressed:
                    suppressedEvents++;
                    suppressedRecipients.Add(fact.RecipientKey);
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported usage category '{fact.Category}'.");
            }
        }

        return new UsageTotals(
            acceptedEvents,
            rejectedEvents,
            suppressedEvents,
            acceptedEvents + rejectedEvents + suppressedEvents,
            acceptedRecipients.Count,
            rejectedRecipients.Count,
            suppressedRecipients.Count,
            allRecipients.Count);
    }
}
