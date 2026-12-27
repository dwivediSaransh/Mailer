using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using Mailer.Domain.Tenancy;
using Mailer.Domain.Usage;

namespace Mailer.Application.Usage;

/// <summary>
/// Explicit metric/unit basis used when comparing local usage aggregates against a synthetic
/// provider billing fixture. Prevents silently equating accepted events, all events, or distinct
/// recipients with provider billed units.
/// </summary>
public enum UsageMetricBasis
{
    Unknown = 0,
    AcceptedEvents = 1,
    DistinctAcceptedRecipients = 2,
    RejectedEvents = 3,
    SuppressedEvents = 4,
    TotalEvents = 5,
    DistinctRecipients = 6
}

/// <summary>
/// Explicit caller-asserted coverage for a local usage summary or synthetic billing fixture.
/// Only <see cref="Complete"/> permits reconciliation; partial, missing, mixed, or unknown
/// coverage yields an unreconciled result rather than a false zero or pass.
/// </summary>
public enum UsageReconciliationCoverage
{
    Unknown = 0,
    Complete = 1,
    Partial = 2,
    Missing = 3,
    Mixed = 4
}

/// <summary>
/// Outcome status of a local synthetic billed-unit reconciliation evaluation.
/// </summary>
public enum UsageReconciliationStatus
{
    ReconciledWithinThreshold = 0,
    DiscrepancyThresholdExceeded = 1,
    InvalidInput = 2,
    Unreconciled = 3
}

/// <summary>
/// Typed reason code for invalid or unreconciled reconciliation evaluations.
/// </summary>
public enum UsageReconciliationFailureCode
{
    None = 0,
    InvalidScope = 1,
    InvalidWindow = 2,
    InvalidMetricBasis = 3,
    InvalidThreshold = 4,
    InvalidInputStructure = 5,
    InputSizeExceeded = 6,
    InvalidUnitValue = 7,
    NumericOverflow = 8,
    ScopeMismatch = 9,
    WindowMismatch = 10,
    MetricBasisMismatch = 11,
    CoverageIncompleteOrMissing = 12,
    AttributionMismatch = 13,
    CategoryInvariantViolation = 14
}

/// <summary>
/// Caller-supplied local usage observation wrapping <see cref="UsageSummary"/> with explicit
/// UTC day window, coverage, and local attribution metadata. This is a local fixture contract,
/// not a server or provider attestation.
/// </summary>
public sealed record LocalUsageObservation(
    UsageSummary Summary,
    DateTimeOffset WindowStartUtc,
    DateTimeOffset WindowEndUtc,
    UsageReconciliationCoverage Coverage,
    string Attribution);

/// <summary>
/// One bounded synthetic provider billing line item for a UTC day window.
/// </summary>
public sealed record SyntheticBillingLine(
    string CategoryLabel,
    decimal BilledUnits);

/// <summary>
/// Bounded inline synthetic provider billing fixture for local reconciliation only.
/// </summary>
public sealed record SyntheticBillingFixture(
    bool IsSyntheticFixture,
    Scope Scope,
    DateTimeOffset DayStartUtc,
    DateTimeOffset NextDayStartUtc,
    UsageMetricBasis MetricBasis,
    UsageReconciliationCoverage Coverage,
    string Attribution,
    IReadOnlyList<SyntheticBillingLine> Lines);

/// <summary>
/// Input request for <see cref="UsageReconciler.Reconcile"/>.
/// </summary>
public sealed record UsageReconciliationRequest(
    Scope Scope,
    DateTimeOffset DayStartUtc,
    DateTimeOffset NextDayStartUtc,
    UsageMetricBasis MetricBasis,
    long DiscrepancyThreshold,
    LocalUsageObservation LocalObservation,
    SyntheticBillingFixture SyntheticFixture);

/// <summary>
/// Deterministic typed result of reconciling local usage against a synthetic provider fixture.
/// Structural record equality holds over all fields. Carries discrepancy and threshold-exceeded
/// signals only without mutating billing, quotas, or emitting external alerts.
/// </summary>
public sealed record UsageReconciliationResult(
    UsageReconciliationStatus Status,
    UsageReconciliationFailureCode FailureCode,
    Scope? Scope,
    DateTimeOffset? DayStartUtc,
    DateTimeOffset? NextDayStartUtc,
    UsageMetricBasis MetricBasis,
    long? LocalUnits,
    long? ProviderBilledUnits,
    long? SignedDiscrepancy,
    long? AbsoluteDiscrepancy,
    long? DiscrepancyThreshold,
    string Detail)
{
    public bool IsReconciled =>
        Status is UsageReconciliationStatus.ReconciledWithinThreshold
            or UsageReconciliationStatus.DiscrepancyThresholdExceeded;

    public bool ThresholdExceeded =>
        Status == UsageReconciliationStatus.DiscrepancyThresholdExceeded;

    public bool AlertTriggered => ThresholdExceeded;
}

/// <summary>
/// Pure Application reconciliation primitive comparing caller-scoped local <see cref="UsageSummary"/>
/// metrics against bounded inline synthetic provider billed-unit fixtures over an explicit full
/// UTC <c>[dayStart, nextDayStart)</c> window.
/// </summary>
public static class UsageReconciler
{
    public const int MaxFixtureJsonBytes = 32 * 1024;
    public const int MaxFixtureLines = 256;
    public const int MaxLabelLength = 128;

    /// <summary>
    /// Reconciles a caller-scoped local usage observation against a bounded synthetic billing
    /// fixture. Never assumes accepted events, all events, or distinct recipients equal real
    /// provider billed units, and never returns a false zero or pass on missing/mixed attribution
    /// or coverage.
    /// </summary>
    public static UsageReconciliationResult Reconcile(UsageReconciliationRequest? request)
    {
        if (request is null)
        {
            return Invalid(
                UsageReconciliationFailureCode.InvalidInputStructure,
                null,
                null,
                null,
                UsageMetricBasis.Unknown,
                null,
                "Reconciliation request must not be null.");
        }

        if (!TryValidateScope(request.Scope))
        {
            return Invalid(
                UsageReconciliationFailureCode.InvalidScope,
                null,
                request.DayStartUtc,
                request.NextDayStartUtc,
                request.MetricBasis,
                request.DiscrepancyThreshold,
                "Request requires a valid non-default tenancy scope.");
        }

        if (!IsValidUtcDayWindow(request.DayStartUtc, request.NextDayStartUtc))
        {
            return Invalid(
                UsageReconciliationFailureCode.InvalidWindow,
                request.Scope,
                request.DayStartUtc,
                request.NextDayStartUtc,
                request.MetricBasis,
                request.DiscrepancyThreshold,
                "Request requires a full UTC [dayStart, nextDayStart) 24-hour midnight-to-midnight window.");
        }

        if (!IsDefinedMetricBasis(request.MetricBasis))
        {
            return Invalid(
                UsageReconciliationFailureCode.InvalidMetricBasis,
                request.Scope,
                request.DayStartUtc,
                request.NextDayStartUtc,
                request.MetricBasis,
                request.DiscrepancyThreshold,
                $"Metric basis '{request.MetricBasis}' is unknown or unsupported.");
        }

        if (request.DiscrepancyThreshold < 0)
        {
            return Invalid(
                UsageReconciliationFailureCode.InvalidThreshold,
                request.Scope,
                request.DayStartUtc,
                request.NextDayStartUtc,
                request.MetricBasis,
                request.DiscrepancyThreshold,
                "Discrepancy threshold must be nonnegative.");
        }

        if (request.LocalObservation is null || request.LocalObservation.Summary is null || request.SyntheticFixture is null)
        {
            return Invalid(
                UsageReconciliationFailureCode.InvalidInputStructure,
                request.Scope,
                request.DayStartUtc,
                request.NextDayStartUtc,
                request.MetricBasis,
                request.DiscrepancyThreshold,
                "Local observation, usage summary, and synthetic fixture are all required.");
        }

        var local = request.LocalObservation;
        var fixture = request.SyntheticFixture;

        if (!fixture.IsSyntheticFixture)
        {
            return Invalid(
                UsageReconciliationFailureCode.InvalidInputStructure,
                request.Scope,
                request.DayStartUtc,
                request.NextDayStartUtc,
                request.MetricBasis,
                request.DiscrepancyThreshold,
                "Fixture must be explicitly marked as a local synthetic fixture.");
        }

        if (!TryValidateScope(local.Summary.Scope) || !TryValidateScope(fixture.Scope))
        {
            return Invalid(
                UsageReconciliationFailureCode.InvalidScope,
                request.Scope,
                request.DayStartUtc,
                request.NextDayStartUtc,
                request.MetricBasis,
                request.DiscrepancyThreshold,
                "Local summary and synthetic fixture both require valid non-default tenancy scopes.");
        }

        if (local.Summary.Scope != request.Scope || fixture.Scope != request.Scope)
        {
            return Unreconciled(
                UsageReconciliationFailureCode.ScopeMismatch,
                request.Scope,
                request.DayStartUtc,
                request.NextDayStartUtc,
                request.MetricBasis,
                request.DiscrepancyThreshold,
                "Scope mismatch between request, local usage summary, and synthetic fixture.");
        }

        if (!IsValidUtcDayWindow(local.WindowStartUtc, local.WindowEndUtc)
            || !IsValidUtcDayWindow(fixture.DayStartUtc, fixture.NextDayStartUtc))
        {
            return Invalid(
                UsageReconciliationFailureCode.InvalidWindow,
                request.Scope,
                request.DayStartUtc,
                request.NextDayStartUtc,
                request.MetricBasis,
                request.DiscrepancyThreshold,
                "Local observation and synthetic fixture must each specify a valid UTC [dayStart, nextDayStart) window.");
        }

        if (local.WindowStartUtc != request.DayStartUtc
            || local.WindowEndUtc != request.NextDayStartUtc
            || fixture.DayStartUtc != request.DayStartUtc
            || fixture.NextDayStartUtc != request.NextDayStartUtc)
        {
            return Unreconciled(
                UsageReconciliationFailureCode.WindowMismatch,
                request.Scope,
                request.DayStartUtc,
                request.NextDayStartUtc,
                request.MetricBasis,
                request.DiscrepancyThreshold,
                "UTC day window mismatch between request, local usage observation, and synthetic fixture.");
        }

        if (!IsDefinedMetricBasis(fixture.MetricBasis))
        {
            return Invalid(
                UsageReconciliationFailureCode.InvalidMetricBasis,
                request.Scope,
                request.DayStartUtc,
                request.NextDayStartUtc,
                request.MetricBasis,
                request.DiscrepancyThreshold,
                $"Fixture metric basis '{fixture.MetricBasis}' is unknown or unsupported.");
        }

        if (fixture.MetricBasis != request.MetricBasis)
        {
            return Unreconciled(
                UsageReconciliationFailureCode.MetricBasisMismatch,
                request.Scope,
                request.DayStartUtc,
                request.NextDayStartUtc,
                request.MetricBasis,
                request.DiscrepancyThreshold,
                $"Metric basis mismatch: request specified '{request.MetricBasis}', fixture provided '{fixture.MetricBasis}'.");
        }

        if (!IsCompleteCoverage(local.Coverage) || !IsCompleteCoverage(fixture.Coverage))
        {
            return Unreconciled(
                UsageReconciliationFailureCode.CoverageIncompleteOrMissing,
                request.Scope,
                request.DayStartUtc,
                request.NextDayStartUtc,
                request.MetricBasis,
                request.DiscrepancyThreshold,
                $"Both local and fixture coverage must be Complete; found local='{local.Coverage}', fixture='{fixture.Coverage}'.");
        }

        if (!TryNormalizeAttribution(local.Attribution, out var localAttribution)
            || !TryNormalizeAttribution(fixture.Attribution, out var fixtureAttribution)
            || !string.Equals(localAttribution, fixtureAttribution, StringComparison.Ordinal))
        {
            return Unreconciled(
                UsageReconciliationFailureCode.AttributionMismatch,
                request.Scope,
                request.DayStartUtc,
                request.NextDayStartUtc,
                request.MetricBasis,
                request.DiscrepancyThreshold,
                "Attribution is missing, malformed, mixed, or mismatched between local observation and synthetic fixture.");
        }

        if (!ValidateSummaryInvariants(local.Summary, out var summaryError))
        {
            return Invalid(
                UsageReconciliationFailureCode.CategoryInvariantViolation,
                request.Scope,
                request.DayStartUtc,
                request.NextDayStartUtc,
                request.MetricBasis,
                request.DiscrepancyThreshold,
                summaryError);
        }

        if (!TrySumFixtureLines(fixture.Lines, out var providerBilledUnits, out var lineFailureCode, out var lineError))
        {
            return Invalid(
                lineFailureCode,
                request.Scope,
                request.DayStartUtc,
                request.NextDayStartUtc,
                request.MetricBasis,
                request.DiscrepancyThreshold,
                lineError);
        }

        long localUnits = ExtractMetricUnits(local.Summary, request.MetricBasis);
        long signedDiscrepancy = providerBilledUnits - localUnits;
        long absoluteDiscrepancy = Math.Abs(signedDiscrepancy);
        bool exceeded = absoluteDiscrepancy > request.DiscrepancyThreshold;

        return new UsageReconciliationResult(
            exceeded
                ? UsageReconciliationStatus.DiscrepancyThresholdExceeded
                : UsageReconciliationStatus.ReconciledWithinThreshold,
            UsageReconciliationFailureCode.None,
            request.Scope,
            request.DayStartUtc,
            request.NextDayStartUtc,
            request.MetricBasis,
            localUnits,
            providerBilledUnits,
            signedDiscrepancy,
            absoluteDiscrepancy,
            request.DiscrepancyThreshold,
            exceeded
                ? $"Discrepancy {absoluteDiscrepancy} exceeds threshold {request.DiscrepancyThreshold}."
                : $"Discrepancy {absoluteDiscrepancy} is within threshold {request.DiscrepancyThreshold}.");
    }

    /// <summary>
    /// Parses a bounded inline JSON synthetic billing fixture and reconciles it against the
    /// supplied request metadata and local observation.
    /// </summary>
    public static UsageReconciliationResult ReconcileInlineJsonFixture(
        Scope scope,
        DateTimeOffset dayStartUtc,
        DateTimeOffset nextDayStartUtc,
        UsageMetricBasis metricBasis,
        long discrepancyThreshold,
        LocalUsageObservation? localObservation,
        string? inlineFixtureJson)
    {
        if (inlineFixtureJson is not null && Encoding.UTF8.GetByteCount(inlineFixtureJson) > MaxFixtureJsonBytes)
        {
            return Invalid(
                UsageReconciliationFailureCode.InputSizeExceeded,
                TryValidateScope(scope) ? scope : null,
                dayStartUtc,
                nextDayStartUtc,
                metricBasis,
                discrepancyThreshold,
                $"Inline synthetic fixture JSON exceeds maximum size of {MaxFixtureJsonBytes} bytes.");
        }

        if (string.IsNullOrWhiteSpace(inlineFixtureJson))
        {
            return Invalid(
                UsageReconciliationFailureCode.InvalidInputStructure,
                TryValidateScope(scope) ? scope : null,
                dayStartUtc,
                nextDayStartUtc,
                metricBasis,
                discrepancyThreshold,
                "Inline synthetic fixture JSON must not be empty.");
        }

        if (!TryParseSyntheticFixtureJson(inlineFixtureJson, out var fixture, out var parseCode, out var parseError))
        {
            return Invalid(
                parseCode,
                TryValidateScope(scope) ? scope : null,
                dayStartUtc,
                nextDayStartUtc,
                metricBasis,
                discrepancyThreshold,
                parseError);
        }

        if (localObservation is null || localObservation.Summary is null)
        {
            return Invalid(
                UsageReconciliationFailureCode.InvalidInputStructure,
                TryValidateScope(scope) ? scope : null,
                dayStartUtc,
                nextDayStartUtc,
                metricBasis,
                discrepancyThreshold,
                "Local observation and usage summary are required.");
        }

        return Reconcile(new UsageReconciliationRequest(
            scope,
            dayStartUtc,
            nextDayStartUtc,
            metricBasis,
            discrepancyThreshold,
            localObservation,
            fixture!));
    }

    private static bool TryParseSyntheticFixtureJson(
        string json,
        out SyntheticBillingFixture? fixture,
        out UsageReconciliationFailureCode failureCode,
        out string error)
    {
        fixture = null;
        failureCode = UsageReconciliationFailureCode.InvalidInputStructure;
        error = string.Empty;

        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 16
            });

            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "Synthetic fixture JSON root must be an object.";
                return false;
            }

            if (!TryGetBoolean(root, "isSyntheticFixture", out var isSynthetic) || !isSynthetic)
            {
                error = "Synthetic fixture JSON must set isSyntheticFixture=true.";
                return false;
            }

            if (!TryGetString(root, "tenant", out var tenantRaw)
                || !TryGetString(root, "app", out var appRaw)
                || !TryGetString(root, "stream", out var streamRaw))
            {
                failureCode = UsageReconciliationFailureCode.InvalidScope;
                error = "Synthetic fixture JSON requires tenant, app, and stream strings.";
                return false;
            }

            Scope parsedScope;
            try
            {
                parsedScope = Scope.Create(
                    TenantId.Create(tenantRaw),
                    AppId.Create(appRaw),
                    StreamId.Create(streamRaw));
            }
            catch (ArgumentException ex)
            {
                failureCode = UsageReconciliationFailureCode.InvalidScope;
                error = ex.Message;
                return false;
            }

            if (!TryGetDateTimeOffset(root, "dayStartUtc", out var dayStartUtc)
                || !TryGetDateTimeOffset(root, "nextDayStartUtc", out var nextDayStartUtc))
            {
                failureCode = UsageReconciliationFailureCode.InvalidWindow;
                error = "Synthetic fixture JSON requires ISO-8601 dayStartUtc and nextDayStartUtc timestamps.";
                return false;
            }

            if (!TryGetString(root, "metricBasis", out var metricBasisRaw)
                || !Enum.TryParse<UsageMetricBasis>(metricBasisRaw, ignoreCase: false, out var metricBasis))
            {
                failureCode = UsageReconciliationFailureCode.InvalidMetricBasis;
                error = "Synthetic fixture JSON requires a valid metricBasis.";
                return false;
            }

            if (!TryGetString(root, "coverage", out var coverageRaw)
                || !Enum.TryParse<UsageReconciliationCoverage>(coverageRaw, ignoreCase: false, out var coverage))
            {
                failureCode = UsageReconciliationFailureCode.CoverageIncompleteOrMissing;
                error = "Synthetic fixture JSON requires a valid coverage value.";
                return false;
            }

            if (!TryGetString(root, "attribution", out var attribution))
            {
                failureCode = UsageReconciliationFailureCode.AttributionMismatch;
                error = "Synthetic fixture JSON requires a non-empty attribution string.";
                return false;
            }

            if (!root.TryGetProperty("lines", out var linesElement) || linesElement.ValueKind != JsonValueKind.Array)
            {
                error = "Synthetic fixture JSON requires a lines array.";
                return false;
            }

            if (linesElement.GetArrayLength() > MaxFixtureLines)
            {
                failureCode = UsageReconciliationFailureCode.InputSizeExceeded;
                error = $"Synthetic fixture lines exceed maximum count of {MaxFixtureLines}.";
                return false;
            }

            var lines = new List<SyntheticBillingLine>(linesElement.GetArrayLength());
            foreach (var item in linesElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    error = "Each synthetic fixture line must be a JSON object.";
                    return false;
                }

                if (!TryGetString(item, "categoryLabel", out var categoryLabel))
                {
                    error = "Each synthetic fixture line requires a categoryLabel string.";
                    return false;
                }

                if (!item.TryGetProperty("billedUnits", out var unitsElement) || unitsElement.ValueKind != JsonValueKind.Number)
                {
                    failureCode = UsageReconciliationFailureCode.InvalidUnitValue;
                    error = "Each synthetic fixture line requires a numeric billedUnits value.";
                    return false;
                }

                if (!unitsElement.TryGetDecimal(out var units))
                {
                    failureCode = UsageReconciliationFailureCode.NumericOverflow;
                    error = "Synthetic fixture billedUnits value overflows decimal representation.";
                    return false;
                }

                lines.Add(new SyntheticBillingLine(categoryLabel, units));
            }

            fixture = new SyntheticBillingFixture(
                isSynthetic,
                parsedScope,
                dayStartUtc,
                nextDayStartUtc,
                metricBasis,
                coverage,
                attribution,
                lines);

            failureCode = UsageReconciliationFailureCode.None;
            return true;
        }
        catch (JsonException ex)
        {
            failureCode = UsageReconciliationFailureCode.InvalidInputStructure;
            error = $"Malformed synthetic fixture JSON: {ex.Message}";
            return false;
        }
    }

    private static bool TryValidateScope(Scope scope)
    {
        if (scope == default)
        {
            return false;
        }

        try
        {
            Scope.Create(scope.Tenant, scope.App, scope.Stream);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool IsValidUtcDayWindow(DateTimeOffset start, DateTimeOffset end) =>
        start != default
        && end != default
        && start.Offset == TimeSpan.Zero
        && end.Offset == TimeSpan.Zero
        && start.TimeOfDay == TimeSpan.Zero
        && end.TimeOfDay == TimeSpan.Zero
        && end > start
        && end - start == TimeSpan.FromDays(1);

    private static bool IsDefinedMetricBasis(UsageMetricBasis basis) =>
        basis != UsageMetricBasis.Unknown && Enum.IsDefined(basis);

    private static bool IsCompleteCoverage(UsageReconciliationCoverage coverage) =>
        coverage == UsageReconciliationCoverage.Complete;

    private static bool TryNormalizeAttribution(string? attribution, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(attribution))
        {
            return false;
        }

        var trimmed = attribution.Trim();
        if (trimmed.Length > MaxLabelLength)
        {
            return false;
        }

        if (string.Equals(trimmed, "unknown", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "mixed", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        normalized = trimmed;
        return true;
    }

    private static bool ValidateSummaryInvariants(UsageSummary summary, out string error)
    {
        if (summary.AcceptedEvents < 0
            || summary.RejectedEvents < 0
            || summary.SuppressedEvents < 0
            || summary.TotalEvents < 0
            || summary.DistinctAcceptedRecipients < 0
            || summary.DistinctRejectedRecipients < 0
            || summary.DistinctSuppressedRecipients < 0
            || summary.DistinctRecipients < 0)
        {
            error = "Usage summary counts must be nonnegative.";
            return false;
        }

        try
        {
            var categorySum = checked(summary.AcceptedEvents + summary.RejectedEvents + summary.SuppressedEvents);
            if (categorySum != summary.TotalEvents)
            {
                error = "Usage summary TotalEvents must equal AcceptedEvents + RejectedEvents + SuppressedEvents.";
                return false;
            }
        }
        catch (OverflowException)
        {
            error = "Usage summary event counts overflow Int64.";
            return false;
        }

        if (summary.DistinctAcceptedRecipients > summary.AcceptedEvents
            || summary.DistinctRejectedRecipients > summary.RejectedEvents
            || summary.DistinctSuppressedRecipients > summary.SuppressedEvents
            || summary.DistinctRecipients > summary.TotalEvents)
        {
            error = "Distinct recipient counts cannot exceed corresponding event counts.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private static bool TrySumFixtureLines(
        IReadOnlyList<SyntheticBillingLine>? lines,
        out long totalUnits,
        out UsageReconciliationFailureCode failureCode,
        out string error)
    {
        totalUnits = 0;
        failureCode = UsageReconciliationFailureCode.None;
        error = string.Empty;

        if (lines is null)
        {
            failureCode = UsageReconciliationFailureCode.InvalidInputStructure;
            error = "Synthetic fixture lines must not be null.";
            return false;
        }

        if (lines.Count > MaxFixtureLines)
        {
            failureCode = UsageReconciliationFailureCode.InputSizeExceeded;
            error = $"Synthetic fixture lines exceed maximum count of {MaxFixtureLines}.";
            return false;
        }

        long sum = 0;
        foreach (var line in lines)
        {
            if (line is null
                || string.IsNullOrWhiteSpace(line.CategoryLabel)
                || line.CategoryLabel.Trim().Length > MaxLabelLength)
            {
                failureCode = UsageReconciliationFailureCode.InvalidInputStructure;
                error = "Each synthetic fixture line requires a bounded non-empty category label.";
                return false;
            }

            if (line.BilledUnits < 0m || decimal.Truncate(line.BilledUnits) != line.BilledUnits)
            {
                failureCode = UsageReconciliationFailureCode.InvalidUnitValue;
                error = "Synthetic fixture billed units must be nonnegative whole numbers.";
                return false;
            }

            if (line.BilledUnits > long.MaxValue)
            {
                failureCode = UsageReconciliationFailureCode.NumericOverflow;
                error = "Synthetic fixture line billed units exceed Int64 range.";
                return false;
            }

            var lineUnits = (long)line.BilledUnits;
            try
            {
                sum = checked(sum + lineUnits);
            }
            catch (OverflowException)
            {
                failureCode = UsageReconciliationFailureCode.NumericOverflow;
                error = "Total synthetic fixture billed units overflow Int64.";
                return false;
            }
        }

        totalUnits = sum;
        return true;
    }

    private static long ExtractMetricUnits(UsageSummary summary, UsageMetricBasis basis) => basis switch
    {
        UsageMetricBasis.AcceptedEvents => summary.AcceptedEvents,
        UsageMetricBasis.DistinctAcceptedRecipients => summary.DistinctAcceptedRecipients,
        UsageMetricBasis.RejectedEvents => summary.RejectedEvents,
        UsageMetricBasis.SuppressedEvents => summary.SuppressedEvents,
        UsageMetricBasis.TotalEvents => summary.TotalEvents,
        UsageMetricBasis.DistinctRecipients => summary.DistinctRecipients,
        _ => throw new ArgumentOutOfRangeException(nameof(basis), basis, "Unsupported metric basis.")
    };

    private static bool TryGetBoolean(JsonElement element, string name, out bool value)
    {
        value = false;
        if (!element.TryGetProperty(name, out var prop)
            || (prop.ValueKind != JsonValueKind.True && prop.ValueKind != JsonValueKind.False))
        {
            return false;
        }

        value = prop.GetBoolean();
        return true;
    }

    private static bool TryGetString(JsonElement element, string name, out string value)
    {
        value = string.Empty;
        if (!element.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var raw = prop.GetString();
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > MaxLabelLength)
        {
            return false;
        }

        value = raw;
        return true;
    }

    private static bool TryGetDateTimeOffset(JsonElement element, string name, out DateTimeOffset value)
    {
        value = default;
        if (!element.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var raw = prop.GetString();
        return !string.IsNullOrWhiteSpace(raw)
            && DateTimeOffset.TryParse(raw, null, System.Globalization.DateTimeStyles.RoundtripKind, out value);
    }

    private static UsageReconciliationResult Invalid(
        UsageReconciliationFailureCode failureCode,
        Scope? scope,
        DateTimeOffset? dayStartUtc,
        DateTimeOffset? nextDayStartUtc,
        UsageMetricBasis metricBasis,
        long? threshold,
        string detail) =>
        new(
            UsageReconciliationStatus.InvalidInput,
            failureCode,
            scope,
            dayStartUtc,
            nextDayStartUtc,
            metricBasis,
            null,
            null,
            null,
            null,
            threshold,
            detail);

    private static UsageReconciliationResult Unreconciled(
        UsageReconciliationFailureCode failureCode,
        Scope scope,
        DateTimeOffset dayStartUtc,
        DateTimeOffset nextDayStartUtc,
        UsageMetricBasis metricBasis,
        long threshold,
        string detail) =>
        new(
            UsageReconciliationStatus.Unreconciled,
            failureCode,
            scope,
            dayStartUtc,
            nextDayStartUtc,
            metricBasis,
            null,
            null,
            null,
            null,
            threshold,
            detail);
}
