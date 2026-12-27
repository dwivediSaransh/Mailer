using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Domain.Suppression;
using Mailer.Domain.Tenancy;

namespace Mailer.Application.Suppression;

/// <summary>
/// Read-only composition seam for loading suppression records visible to a caller scope without
/// coupling <c>Mailer.Application</c> or <c>Mailer.Api</c> to a specific persistence assembly.
/// </summary>
public interface ISuppressionQueryReader
{
    Task<IReadOnlyList<SuppressionRecord>> ListAsync(
        Scope scope,
        CancellationToken cancellationToken = default);

    Task<SuppressionRecord?> FindByIdAsync(
        Guid id,
        Scope scope,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Scoped filter criteria for searching or exporting suppression records.
/// </summary>
public sealed record SuppressionSearchFilter(
    SuppressionReason? Reason = null,
    SuppressionScopeKind? ScopeKind = null,
    string? RecipientQuery = null,
    DateTimeOffset? CreatedAfter = null,
    DateTimeOffset? CreatedBefore = null,
    bool IncludeGlobal = true);

/// <summary>
/// Masked suppression projection returned by search queries. Never exposes raw recipient PII.
/// </summary>
public sealed record SuppressionSearchItem(
    Guid Id,
    SuppressionScopeKind ScopeKind,
    string? TenantId,
    string? AppId,
    string? StreamId,
    string MaskedRecipient,
    string Reason,
    string Source,
    DateTimeOffset CreatedAt,
    bool CanOverride);

/// <summary>
/// Scoped suppression search result.
/// </summary>
public sealed record SuppressionSearchResult(
    string Scope,
    int TotalCount,
    IReadOnlyList<SuppressionSearchItem> Items);

/// <summary>
/// Decision for whether a suppression record may be overridden by a scoped caller.
/// Confirmed complaints can never be overridden.
/// </summary>
public sealed record SuppressionOverrideDecision(
    bool Allowed,
    string Code,
    string Detail);

/// <summary>
/// Scoped suppression search, recipient masking, CSV export with formula-injection protection,
/// and complaint-override enforcement.
/// </summary>
public static class SuppressionQuery
{
    public const string ComplaintOverrideForbiddenCode = "complaint_override_forbidden";
    public const string GlobalOverrideForbiddenCode = "global_override_forbidden";
    public const string OutOfScopeCode = "out_of_scope";
    public const string OverrideAllowedCode = "override_allowed";

    private static readonly string[] CsvHeaders =
    [
        "id",
        "scope_kind",
        "tenant_id",
        "app_id",
        "stream_id",
        "masked_recipient",
        "reason",
        "source",
        "created_at_utc"
    ];

    /// <summary>
    /// Searches <paramref name="records"/> within <paramref name="callerScope"/>, returning
    /// deterministically ordered masked entries. Foreign tenant, app, or stream rows are never
    /// returned.
    /// </summary>
    public static SuppressionSearchResult Search(
        Scope callerScope,
        SuppressionSearchFilter? filter,
        IEnumerable<SuppressionRecord> records)
    {
        if (callerScope == default)
        {
            throw new ArgumentException("A suppression search requires a non-default tenancy scope.", nameof(callerScope));
        }

        ArgumentNullException.ThrowIfNull(records);

        var effectiveFilter = filter ?? new SuppressionSearchFilter();
        var normalizedQuery = string.IsNullOrWhiteSpace(effectiveFilter.RecipientQuery)
            ? null
            : effectiveFilter.RecipientQuery.Trim();

        var matches = records
            .Where(record => record is not null && Matches(callerScope, effectiveFilter, normalizedQuery, record))
            .OrderBy(record => record.CreatedAt)
            .ThenBy(record => record.Id)
            .Select(ToSearchItem)
            .ToList();

        return new SuppressionSearchResult(
            DescribeScope(callerScope),
            matches.Count,
            matches);
    }

    /// <summary>
    /// Exports matching scoped suppression records as RFC 4180 CSV with masked recipients and
    /// spreadsheet formula-injection neutralization.
    /// </summary>
    public static string ExportCsv(
        Scope callerScope,
        SuppressionSearchFilter? filter,
        IEnumerable<SuppressionRecord> records)
    {
        var result = Search(callerScope, filter, records);
        var builder = new StringBuilder();
        builder.Append(string.Join(",", CsvHeaders)).Append("\r\n");

        foreach (var item in result.Items)
        {
            var fields = new[]
            {
                EscapeCsvField(item.Id.ToString("D")),
                EscapeCsvField(FormatScopeKind(item.ScopeKind)),
                EscapeCsvField(item.TenantId ?? string.Empty),
                EscapeCsvField(item.AppId ?? string.Empty),
                EscapeCsvField(item.StreamId ?? string.Empty),
                EscapeCsvField(item.MaskedRecipient),
                EscapeCsvField(item.Reason),
                EscapeCsvField(item.Source),
                EscapeCsvField(item.CreatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture))
            };

            builder.Append(string.Join(",", fields)).Append("\r\n");
        }

        return builder.ToString();
    }

    /// <summary>
    /// Masks a recipient email address so local-part PII is never exposed in search or export
    /// outputs.
    /// </summary>
    public static string MaskRecipient(string recipient)
    {
        if (string.IsNullOrWhiteSpace(recipient))
        {
            throw new ArgumentException("A recipient address is required for masking.", nameof(recipient));
        }

        var trimmed = recipient.Trim();
        var atIndex = trimmed.LastIndexOf('@');
        if (atIndex <= 0 || atIndex == trimmed.Length - 1)
        {
            throw new ArgumentException("A recipient address must contain a local part and domain.", nameof(recipient));
        }

        var local = trimmed[..atIndex];
        var domain = trimmed[(atIndex + 1)..];

        var maskedLocal = local.Length switch
        {
            1 => "*",
            2 => $"{local[0]}*",
            _ => $"{local[0]}{new string('*', Math.Min(local.Length - 2, 5))}{local[^1]}"
        };

        return $"{maskedLocal}@{domain}";
    }

    /// <summary>
    /// Escapes a CSV field according to RFC 4180 and neutralizes spreadsheet formula-injection
    /// prefixes (<c>=</c>, <c>+</c>, <c>-</c>, <c>@</c>, tab, carriage return).
    /// </summary>
    public static string EscapeCsvField(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var sanitized = value.Replace("\0", string.Empty, StringComparison.Ordinal);
        if (sanitized.Length == 0)
        {
            return string.Empty;
        }

        var first = sanitized[0];
        var trimmedStart = sanitized.TrimStart();
        var startsWithFormula =
            first is '=' or '+' or '-' or '@' or '\t' or '\r' ||
            (trimmedStart.Length > 0 && trimmedStart[0] is '=' or '+' or '-' or '@');

        if (startsWithFormula)
        {
            sanitized = "'" + sanitized;
        }

        var needsQuotes =
            sanitized.Contains(',', StringComparison.Ordinal) ||
            sanitized.Contains('"', StringComparison.Ordinal) ||
            sanitized.Contains('\n', StringComparison.Ordinal) ||
            sanitized.Contains('\r', StringComparison.Ordinal) ||
            sanitized.StartsWith(' ') ||
            sanitized.EndsWith(' ');

        if (!needsQuotes)
        {
            return sanitized;
        }

        return $"\"{sanitized.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }

    /// <summary>
    /// Reports whether a suppression record is eligible for override. Confirmed complaints are
    /// never overridable.
    /// </summary>
    public static bool CanOverride(SuppressionRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return record.Reason != SuppressionReason.Complaint
            && record.ScopeKind != SuppressionScopeKind.Global;
    }

    /// <summary>
    /// Evaluates whether <paramref name="callerScope"/> may override <paramref name="record"/>.
    /// Denies cross-scope records, global holds, and all confirmed complaints.
    /// </summary>
    public static SuppressionOverrideDecision EvaluateOverride(Scope callerScope, SuppressionRecord record)
    {
        if (callerScope == default)
        {
            throw new ArgumentException("An override evaluation requires a non-default tenancy scope.", nameof(callerScope));
        }

        ArgumentNullException.ThrowIfNull(record);

        if (!record.AppliesTo(callerScope))
        {
            return new SuppressionOverrideDecision(
                false,
                OutOfScopeCode,
                "The suppression record does not belong to this credential scope.");
        }

        if (record.Reason == SuppressionReason.Complaint)
        {
            return new SuppressionOverrideDecision(
                false,
                ComplaintOverrideForbiddenCode,
                "Confirmed complaint suppressions cannot be overridden.");
        }

        if (record.ScopeKind == SuppressionScopeKind.Global)
        {
            return new SuppressionOverrideDecision(
                false,
                GlobalOverrideForbiddenCode,
                "Global suppression holds cannot be overridden by a tenant-scoped credential.");
        }

        return new SuppressionOverrideDecision(
            true,
            OverrideAllowedCode,
            "The suppression record is eligible for override.");
    }

    private static bool Matches(
        Scope callerScope,
        SuppressionSearchFilter filter,
        string? normalizedQuery,
        SuppressionRecord record)
    {
        if (!record.AppliesTo(callerScope))
        {
            return false;
        }

        if (!filter.IncludeGlobal && record.ScopeKind == SuppressionScopeKind.Global)
        {
            return false;
        }

        if (filter.Reason is { } reason && record.Reason != reason)
        {
            return false;
        }

        if (filter.ScopeKind is { } scopeKind && record.ScopeKind != scopeKind)
        {
            return false;
        }

        if (filter.CreatedAfter is { } after && record.CreatedAt < after)
        {
            return false;
        }

        if (filter.CreatedBefore is { } before && record.CreatedAt > before)
        {
            return false;
        }

        if (normalizedQuery is not null)
        {
            var masked = MaskRecipient(record.Recipient);
            var matchesRaw = record.Recipient.Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase);
            var matchesMasked = masked.Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase);
            if (!matchesRaw && !matchesMasked)
            {
                return false;
            }
        }

        return true;
    }

    private static SuppressionSearchItem ToSearchItem(SuppressionRecord record) => new(
        record.Id,
        record.ScopeKind,
        record.TenantId,
        record.AppId,
        record.StreamId,
        MaskRecipient(record.Recipient),
        FormatReason(record.Reason),
        FormatSource(record),
        record.CreatedAt,
        CanOverride(record));

    private static string DescribeScope(Scope scope) =>
        $"{scope.Tenant.Value}/{scope.App.Value}/{scope.Stream.Value}";

    private static string FormatScopeKind(SuppressionScopeKind scopeKind) => scopeKind switch
    {
        SuppressionScopeKind.Global => "global",
        SuppressionScopeKind.Tenant => "tenant",
        SuppressionScopeKind.App => "app",
        SuppressionScopeKind.Stream => "stream",
        _ => throw new ArgumentException($"Unknown suppression scope '{scopeKind}'.", nameof(scopeKind))
    };

    private static string FormatReason(SuppressionReason reason) => reason switch
    {
        SuppressionReason.InvalidRecipient => "invalid_recipient",
        SuppressionReason.Complaint => "complaint",
        _ => throw new ArgumentException($"Unknown suppression reason '{reason}'.", nameof(reason))
    };

    private static string FormatSource(SuppressionRecord record) =>
        record.SourceNamespace is null
            ? "programmatic"
            : $"{record.SourceNamespace}/{record.SourceEventId}";
}
