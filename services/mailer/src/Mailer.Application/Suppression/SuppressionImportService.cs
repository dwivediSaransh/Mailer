using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Domain.Suppression;
using Mailer.Domain.Tenancy;

namespace Mailer.Application.Suppression;

/// <summary>
/// Async persistence seam for validated suppression CSV import and audited deletion without
/// coupling <c>Mailer.Application</c> to a specific database driver.
/// </summary>
public interface ISuppressionImportStore
{
    Task<IReadOnlyList<SuppressionRecord>> ListAsync(
        Scope scope,
        CancellationToken cancellationToken = default);

    Task<SuppressionRecord?> FindByIdAsync(
        Guid id,
        Scope scope,
        CancellationToken cancellationToken = default);

    Task AddRangeAsync(
        IReadOnlyList<SuppressionRecord> records,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteAsync(
        Guid id,
        Scope scope,
        SuppressionDeletionAudit audit,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Single row validation or scope error captured during CSV suppression import.
/// Never exposes raw recipient PII; includes a masked recipient when parseable.
/// </summary>
public sealed record SuppressionImportRowError(
    int RowNumber,
    string Code,
    string Message,
    string? MaskedRecipient);

/// <summary>
/// Summary of a validated async suppression CSV import.
/// </summary>
public sealed record SuppressionImportResult(
    string Scope,
    string ImportHash,
    int TotalRows,
    int InsertedCount,
    int DeduplicatedCount,
    int ErrorCount,
    IReadOnlyList<SuppressionRecord> InsertedRecords,
    IReadOnlyList<SuppressionImportRowError> Errors);

/// <summary>
/// Authenticated actor and documented reason required to delete a non-complaint suppression.
/// </summary>
public sealed record SuppressionDeletionRequest(
    string ActorId,
    IReadOnlyCollection<string> ActorRoles,
    string Reason);

/// <summary>
/// Immutable audit record for an authorized suppression deletion.
/// </summary>
public sealed record SuppressionDeletionAudit(
    Guid SuppressionId,
    Scope Scope,
    string ActorId,
    string Reason,
    DateTimeOffset DeletedAt);

/// <summary>
/// Outcome of an audited suppression deletion request.
/// </summary>
public sealed record SuppressionDeletionResult(
    bool Allowed,
    bool Deleted,
    string Code,
    string Detail,
    SuppressionDeletionAudit? Audit);

/// <summary>
/// Validated async suppression CSV import and audited deletion service.
/// Enforces row-level validation, scope + recipient hash deduplication,
/// authorized actor + documented reason for deletion, and non-overridable
/// global and complaint suppression retention.
/// </summary>
public sealed class SuppressionImportService
{
    public const string DefaultSourceNamespace = "suppression_import";
    public const int MinDeletionReasonLength = 5;
    public const int MaxDeletionReasonLength = 500;

    public const string UnauthorizedActorCode = "unauthorized_actor";
    public const string MissingDeletionReasonCode = "missing_deletion_reason";
    public const string NotFoundOrOutOfScopeCode = "not_found_or_out_of_scope";
    public const string ComplaintDeletionForbiddenCode = "complaint_deletion_forbidden";
    public const string GlobalDeletionForbiddenCode = "global_deletion_forbidden";
    public const string DeletedCode = "deleted";

    private static readonly HashSet<string> AuthorizedDeletionRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "suppression_admin",
        "compliance_admin",
        "operator"
    };

    private readonly ISuppressionImportStore _store;
    private readonly TimeProvider _timeProvider;

    public SuppressionImportService(
        ISuppressionImportStore store,
        TimeProvider? timeProvider = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Validates and imports a CSV payload into <paramref name="callerScope"/> asynchronously.
    /// Invalid rows are recorded in <see cref="SuppressionImportResult.Errors"/> without
    /// aborting valid rows, and duplicate rows (within the batch or already persisted in the
    /// same scope) are deduplicated by scope and recipient hash.
    /// </summary>
    public async Task<SuppressionImportResult> ImportCsvAsync(
        Scope callerScope,
        string csvContent,
        CancellationToken cancellationToken = default)
    {
        if (callerScope == default)
        {
            throw new ArgumentException("A suppression import requires a non-default tenancy scope.", nameof(callerScope));
        }

        if (string.IsNullOrWhiteSpace(csvContent))
        {
            throw new ArgumentException("CSV content is required for suppression import.", nameof(csvContent));
        }

        var rows = ParseCsvRows(csvContent);
        if (rows.Count == 0)
        {
            throw new ArgumentException("CSV content must include a header row.", nameof(csvContent));
        }

        var headerMap = ParseHeader(rows[0].Fields);
        var importHash = ComputeSha256Hex($"{DescribeScope(callerScope)}|{csvContent.Trim()}");

        var existingRecords = await _store.ListAsync(callerScope, cancellationToken).ConfigureAwait(false);
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var existing in existingRecords)
        {
            if (existing is null || !existing.AppliesTo(callerScope))
            {
                continue;
            }

            seenKeys.Add(ComputeDedupeHash(
                existing.ScopeKind,
                existing.TenantId,
                existing.AppId,
                existing.StreamId,
                existing.Recipient));
        }

        var now = _timeProvider.GetUtcNow();
        var toInsert = new List<SuppressionRecord>();
        var errors = new List<SuppressionImportRowError>();
        var deduplicatedCount = 0;
        var totalDataRows = 0;

        for (var i = 1; i < rows.Count; i++)
        {
            var row = rows[i];
            totalDataRows++;

            if (row.Fields.Count != headerMap.ColumnCount)
            {
                errors.Add(new SuppressionImportRowError(
                    row.LineNumber,
                    "invalid_column_count",
                    $"Expected {headerMap.ColumnCount} columns but found {row.Fields.Count}.",
                    null));
                continue;
            }

            var rawRecipient = GetField(row.Fields, headerMap.RecipientIndex);
            var maskedRecipient = TryMaskSafe(rawRecipient);

            var rawReason = GetField(row.Fields, headerMap.ReasonIndex);
            if (!SuppressionRecord.TryParseReason(rawReason.Trim().ToLowerInvariant(), out var reason))
            {
                errors.Add(new SuppressionImportRowError(
                    row.LineNumber,
                    "invalid_reason",
                    "Reason must be 'invalid_recipient' or 'complaint'. Transient reasons are not allowed.",
                    maskedRecipient));
                continue;
            }

            if (!TryResolveRowScope(
                callerScope,
                row.Fields,
                headerMap,
                out var scopeKind,
                out var tenantId,
                out var appId,
                out var streamId,
                out var scopeErrorCode,
                out var scopeErrorMessage))
            {
                errors.Add(new SuppressionImportRowError(
                    row.LineNumber,
                    scopeErrorCode!,
                    scopeErrorMessage!,
                    maskedRecipient));
                continue;
            }

            if (!TryResolveSource(
                row.Fields,
                headerMap,
                importHash,
                row.LineNumber,
                out var sourceNamespace,
                out var sourceEventId,
                out var sourceErrorMessage))
            {
                errors.Add(new SuppressionImportRowError(
                    row.LineNumber,
                    "invalid_source",
                    sourceErrorMessage!,
                    maskedRecipient));
                continue;
            }

            SuppressionRecord record;
            try
            {
                record = BuildRecord(
                    callerScope,
                    scopeKind,
                    rawRecipient,
                    reason,
                    sourceNamespace,
                    sourceEventId,
                    now);
            }
            catch (ArgumentException ex)
            {
                errors.Add(new SuppressionImportRowError(
                    row.LineNumber,
                    "invalid_recipient",
                    ex.Message,
                    maskedRecipient));
                continue;
            }

            var dedupeKey = ComputeDedupeHash(scopeKind, tenantId, appId, streamId, record.Recipient);
            if (!seenKeys.Add(dedupeKey))
            {
                deduplicatedCount++;
                continue;
            }

            toInsert.Add(record);
        }

        if (toInsert.Count > 0)
        {
            await _store.AddRangeAsync(toInsert, cancellationToken).ConfigureAwait(false);
        }

        return new SuppressionImportResult(
            DescribeScope(callerScope),
            importHash,
            totalDataRows,
            toInsert.Count,
            deduplicatedCount,
            errors.Count,
            toInsert,
            errors);
    }

    /// <summary>
    /// Deletes a non-complaint, non-global suppression record within <paramref name="callerScope"/>
    /// only when the actor is authorized and supplies a documented reason.
    /// Confirmed complaints and global holds are never deleted.
    /// </summary>
    public async Task<SuppressionDeletionResult> DeleteAsync(
        Scope callerScope,
        Guid suppressionId,
        SuppressionDeletionRequest request,
        CancellationToken cancellationToken = default)
    {
        if (callerScope == default)
        {
            throw new ArgumentException("A suppression deletion requires a non-default tenancy scope.", nameof(callerScope));
        }

        ArgumentNullException.ThrowIfNull(request);

        if (!IsAuthorizedActor(request))
        {
            return new SuppressionDeletionResult(
                false,
                false,
                UnauthorizedActorCode,
                "An authorized actor identifier and role are required to delete a suppression record.",
                null);
        }

        var trimmedReason = request.Reason?.Trim() ?? string.Empty;
        if (trimmedReason.Length < MinDeletionReasonLength || trimmedReason.Length > MaxDeletionReasonLength)
        {
            return new SuppressionDeletionResult(
                false,
                false,
                MissingDeletionReasonCode,
                $"A documented deletion reason between {MinDeletionReasonLength} and {MaxDeletionReasonLength} characters is required.",
                null);
        }

        if (suppressionId == Guid.Empty)
        {
            return new SuppressionDeletionResult(
                false,
                false,
                NotFoundOrOutOfScopeCode,
                "The suppression record does not exist or is not visible to this scope.",
                null);
        }

        var record = await _store.FindByIdAsync(suppressionId, callerScope, cancellationToken).ConfigureAwait(false);
        if (record is null || !record.AppliesTo(callerScope))
        {
            return new SuppressionDeletionResult(
                false,
                false,
                NotFoundOrOutOfScopeCode,
                "The suppression record does not exist or is not visible to this scope.",
                null);
        }

        if (record.Reason == SuppressionReason.Complaint)
        {
            return new SuppressionDeletionResult(
                false,
                false,
                ComplaintDeletionForbiddenCode,
                "Confirmed complaint suppressions cannot be deleted or overridden.",
                null);
        }

        if (record.ScopeKind == SuppressionScopeKind.Global)
        {
            return new SuppressionDeletionResult(
                false,
                false,
                GlobalDeletionForbiddenCode,
                "Global suppression holds cannot be deleted by a tenant-scoped actor.",
                null);
        }

        var audit = new SuppressionDeletionAudit(
            suppressionId,
            callerScope,
            request.ActorId.Trim(),
            trimmedReason,
            _timeProvider.GetUtcNow());

        var deleted = await _store.DeleteAsync(suppressionId, callerScope, audit, cancellationToken).ConfigureAwait(false);
        if (!deleted)
        {
            return new SuppressionDeletionResult(
                false,
                false,
                NotFoundOrOutOfScopeCode,
                "The suppression record could not be deleted because it no longer exists in this scope.",
                null);
        }

        return new SuppressionDeletionResult(
            true,
            true,
            DeletedCode,
            "The suppression record was deleted with an audit trail.",
            audit);
    }

    public static string ComputeDedupeHash(
        SuppressionScopeKind scopeKind,
        string? tenantId,
        string? appId,
        string? streamId,
        string recipient)
    {
        var normalizedRecipient = recipient.Trim().ToLowerInvariant();
        var canonical = $"{scopeKind}|{tenantId ?? string.Empty}|{appId ?? string.Empty}|{streamId ?? string.Empty}|{normalizedRecipient}";
        return ComputeSha256Hex(canonical);
    }

    private static bool IsAuthorizedActor(SuppressionDeletionRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ActorId) || request.ActorRoles is null)
        {
            return false;
        }

        return request.ActorRoles.Any(role =>
            !string.IsNullOrWhiteSpace(role) && AuthorizedDeletionRoles.Contains(role.Trim()));
    }

    private static SuppressionRecord BuildRecord(
        Scope callerScope,
        SuppressionScopeKind scopeKind,
        string recipient,
        SuppressionReason reason,
        string sourceNamespace,
        string sourceEventId,
        DateTimeOffset createdAt) => scopeKind switch
    {
        SuppressionScopeKind.Tenant => SuppressionRecord.CreateTenant(
            callerScope.Tenant,
            recipient,
            reason,
            sourceNamespace,
            sourceEventId,
            createdAt),
        SuppressionScopeKind.App => SuppressionRecord.CreateApp(
            callerScope.Tenant,
            callerScope.App,
            recipient,
            reason,
            sourceNamespace,
            sourceEventId,
            createdAt),
        SuppressionScopeKind.Stream => SuppressionRecord.Create(
            callerScope,
            recipient,
            reason,
            sourceNamespace,
            sourceEventId,
            createdAt),
        _ => throw new ArgumentException($"Unsupported import scope kind '{scopeKind}'.", nameof(scopeKind))
    };

    private static bool TryResolveRowScope(
        Scope callerScope,
        IReadOnlyList<string> fields,
        CsvHeaderMap headerMap,
        out SuppressionScopeKind scopeKind,
        out string? tenantId,
        out string? appId,
        out string? streamId,
        out string? errorCode,
        out string? errorMessage)
    {
        scopeKind = SuppressionScopeKind.Stream;
        tenantId = callerScope.Tenant.Value;
        appId = callerScope.App.Value;
        streamId = callerScope.Stream.Value;
        errorCode = null;
        errorMessage = null;

        var rawScopeKind = headerMap.ScopeKindIndex >= 0
            ? GetField(fields, headerMap.ScopeKindIndex).Trim().ToLowerInvariant()
            : string.Empty;

        if (!string.IsNullOrEmpty(rawScopeKind))
        {
            switch (rawScopeKind)
            {
                case "global":
                    errorCode = "global_scope_forbidden";
                    errorMessage = "Global suppression holds cannot be created via tenant-scoped CSV import.";
                    return false;
                case "tenant":
                    scopeKind = SuppressionScopeKind.Tenant;
                    appId = null;
                    streamId = null;
                    break;
                case "app":
                    scopeKind = SuppressionScopeKind.App;
                    streamId = null;
                    break;
                case "stream":
                    scopeKind = SuppressionScopeKind.Stream;
                    break;
                default:
                    errorCode = "invalid_scope_kind";
                    errorMessage = $"Unknown scope_kind '{rawScopeKind}'. Expected tenant, app, or stream.";
                    return false;
            }
        }

        var rowTenant = headerMap.TenantIdIndex >= 0 ? GetField(fields, headerMap.TenantIdIndex).Trim() : string.Empty;
        var rowApp = headerMap.AppIdIndex >= 0 ? GetField(fields, headerMap.AppIdIndex).Trim() : string.Empty;
        var rowStream = headerMap.StreamIdIndex >= 0 ? GetField(fields, headerMap.StreamIdIndex).Trim() : string.Empty;

        if (!string.IsNullOrEmpty(rowTenant) && !string.Equals(rowTenant, callerScope.Tenant.Value, StringComparison.Ordinal))
        {
            errorCode = "forbidden_scope";
            errorMessage = "Row tenant_id does not match the caller scope.";
            return false;
        }

        if (!string.IsNullOrEmpty(rowApp))
        {
            if (scopeKind == SuppressionScopeKind.Tenant || !string.Equals(rowApp, callerScope.App.Value, StringComparison.Ordinal))
            {
                errorCode = "forbidden_scope";
                errorMessage = "Row app_id does not match the caller scope.";
                return false;
            }
        }

        if (!string.IsNullOrEmpty(rowStream))
        {
            if (scopeKind != SuppressionScopeKind.Stream || !string.Equals(rowStream, callerScope.Stream.Value, StringComparison.Ordinal))
            {
                errorCode = "forbidden_scope";
                errorMessage = "Row stream_id does not match the caller scope.";
                return false;
            }
        }

        return true;
    }

    private static bool TryResolveSource(
        IReadOnlyList<string> fields,
        CsvHeaderMap headerMap,
        string importHash,
        int lineNumber,
        out string sourceNamespace,
        out string sourceEventId,
        out string? errorMessage)
    {
        var rawNs = headerMap.SourceNamespaceIndex >= 0 ? GetField(fields, headerMap.SourceNamespaceIndex).Trim() : string.Empty;
        var rawEventId = headerMap.SourceEventIdIndex >= 0 ? GetField(fields, headerMap.SourceEventIdIndex).Trim() : string.Empty;

        if (string.IsNullOrEmpty(rawNs) && string.IsNullOrEmpty(rawEventId))
        {
            sourceNamespace = DefaultSourceNamespace;
            sourceEventId = $"{importHash[..16]}-row-{lineNumber}";
            errorMessage = null;
            return true;
        }

        if (string.IsNullOrEmpty(rawNs) || string.IsNullOrEmpty(rawEventId))
        {
            sourceNamespace = string.Empty;
            sourceEventId = string.Empty;
            errorMessage = "Both source_namespace and source_event_id must be provided together.";
            return false;
        }

        if (rawNs.Length > 100 || rawEventId.Length > 200)
        {
            sourceNamespace = string.Empty;
            sourceEventId = string.Empty;
            errorMessage = "Source identifiers exceed allowed length limits.";
            return false;
        }

        sourceNamespace = rawNs;
        sourceEventId = rawEventId;
        errorMessage = null;
        return true;
    }

    private static string? TryMaskSafe(string rawRecipient)
    {
        try
        {
            return SuppressionQuery.MaskRecipient(rawRecipient);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static string GetField(IReadOnlyList<string> fields, int index) =>
        index >= 0 && index < fields.Count ? fields[index] : string.Empty;

    private static CsvHeaderMap ParseHeader(IReadOnlyList<string> headerFields)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < headerFields.Count; i++)
        {
            var name = headerFields[i].Trim();
            if (string.IsNullOrEmpty(name))
            {
                throw new ArgumentException("CSV header contains an empty column name.");
            }

            if (!map.TryAdd(name, i))
            {
                throw new ArgumentException($"CSV header contains duplicate column '{name}'.");
            }
        }

        if (!map.TryGetValue("recipient", out var recipientIndex) ||
            !map.TryGetValue("reason", out var reasonIndex))
        {
            throw new ArgumentException("CSV header must include 'recipient' and 'reason' columns.");
        }

        return new CsvHeaderMap(
            headerFields.Count,
            recipientIndex,
            reasonIndex,
            map.GetValueOrDefault("scope_kind", -1),
            map.GetValueOrDefault("tenant_id", -1),
            map.GetValueOrDefault("app_id", -1),
            map.GetValueOrDefault("stream_id", -1),
            map.GetValueOrDefault("source_namespace", -1),
            map.GetValueOrDefault("source_event_id", -1));
    }

    private static List<CsvRow> ParseCsvRows(string csvContent)
    {
        var rows = new List<CsvRow>();
        var currentFields = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;
        var lineNumber = 1;
        var rowStartLine = 1;

        for (var i = 0; i < csvContent.Length; i++)
        {
            var ch = csvContent[i];

            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < csvContent.Length && csvContent[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    if (ch == '\n')
                    {
                        lineNumber++;
                    }

                    field.Append(ch);
                }

                continue;
            }

            if (ch == '"')
            {
                if (field.Length == 0)
                {
                    inQuotes = true;
                }
                else
                {
                    field.Append(ch);
                }
            }
            else if (ch == ',')
            {
                currentFields.Add(field.ToString());
                field.Clear();
            }
            else if (ch == '\r' || ch == '\n')
            {
                if (ch == '\r' && i + 1 < csvContent.Length && csvContent[i + 1] == '\n')
                {
                    i++;
                }

                currentFields.Add(field.ToString());
                field.Clear();

                if (!IsBlankRow(currentFields))
                {
                    rows.Add(new CsvRow(rowStartLine, currentFields));
                }

                currentFields = new List<string>();
                lineNumber++;
                rowStartLine = lineNumber;
            }
            else
            {
                field.Append(ch);
            }
        }

        if (inQuotes)
        {
            throw new ArgumentException("CSV content contains an unterminated quoted field.");
        }

        if (field.Length > 0 || currentFields.Count > 0)
        {
            currentFields.Add(field.ToString());
            if (!IsBlankRow(currentFields))
            {
                rows.Add(new CsvRow(rowStartLine, currentFields));
            }
        }

        return rows;
    }

    private static bool IsBlankRow(IReadOnlyList<string> fields) =>
        fields.Count == 1 && string.IsNullOrWhiteSpace(fields[0]);

    private static string DescribeScope(Scope scope) =>
        $"{scope.Tenant.Value}/{scope.App.Value}/{scope.Stream.Value}";

    private static string ComputeSha256Hex(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexStringLower(bytes);
    }

    private sealed record CsvRow(int LineNumber, IReadOnlyList<string> Fields);

    private sealed record CsvHeaderMap(
        int ColumnCount,
        int RecipientIndex,
        int ReasonIndex,
        int ScopeKindIndex,
        int TenantIdIndex,
        int AppIdIndex,
        int StreamIdIndex,
        int SourceNamespaceIndex,
        int SourceEventIdIndex);
}
