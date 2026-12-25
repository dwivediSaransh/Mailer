using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Mailer.Contracts;

namespace Mailer.Infrastructure.Observability;

/// <summary>
/// The redacted projection of one dispatch attempt. It carries trace identity, queue age, attempt
/// number and the outcome decision only: it has no field for a body, subject, recipient address,
/// sender address or OTP value, so no such content can enter telemetry through this type.
/// </summary>
public sealed record RedactedTelemetryRecord(
    string TraceId,
    string MessageId,
    string TenantLabel,
    string RouteVersionId,
    double QueueAgeSeconds,
    int AttemptNumber,
    DeliveryEventType Outcome,
    bool IsUnknownOutcome,
    bool IsSuppressed);

/// <summary>
/// Builds the telemetry fields this lane may emit and bounds the tenant label they carry.
///
/// Rules, all derived from the delivery contract:
/// <list type="number">
/// <item>Queue age is never negative: a clock skew or an out-of-order timestamp cannot produce a
/// negative age, and an unknown attempt is represented by attempt 0 with <see cref="DeliveryEventType.Unknown"/>.</item>
/// <item>Tenant labels are bounded to 32 characters of a conservative identifier alphabet and are
/// additionally allowlisted by the caller when it has the tenant set; anything else collapses to
/// <see cref="UnboundedTenantFallback"/>, so an address-shaped or oversized value is never forwarded.</item>
/// <item>Identity fields are bounded to a safe identifier alphabet and length, rejecting whitespace,
/// control characters, punctuation that could carry an address or body fragment.</item>
/// <item>The property projection has a fixed key set by construction and contains no content fields.</item>
/// </list>
/// This class builds records; wiring them to a sink (OpenTelemetry, CloudWatch) is outside this story.
/// </summary>
public static partial class MailerTelemetry
{
    /// <summary>Longest tenant label forwarded verbatim.</summary>
    public const int MaxTenantLabelLength = 32;

    /// <summary>Replacement for every tenant label that cannot be bounded.</summary>
    public const string UnboundedTenantFallback = "tenant_other";

    /// <summary>Longest identity field (trace, message or route version) accepted, in characters.</summary>
    private const int MaxIdentityLength = 128;

    // 32 mirrors MaxTenantLabelLength; '@' is intentionally absent so an address-shaped label
    // cannot survive the bound.
    [GeneratedRegex("^[A-Za-z0-9._-]{1,32}$")]
    private static partial Regex BoundedTenantLabelPattern();

    [GeneratedRegex("^[A-Za-z0-9._:-]{1,128}$")]
    private static partial Regex BoundedIdentityPattern();

    /// <summary>
    /// Returns a tenant label that is safe to attach to telemetry: bounded in length and character
    /// set, and allowlisted when the caller supplies the tenant set. Returns
    /// <see cref="UnboundedTenantFallback"/> for null, blank, oversized, address-shaped or
    /// non-allowlisted input.
    /// </summary>
    /// <param name="tenantId">The tenant identifier from the dispatch context, possibly null.</param>
    /// <param name="allowedTenantLabels">Optional allowlist of tenant labels known to this deployment.</param>
    public static string BoundTenantLabel(
        string? tenantId,
        IReadOnlySet<string>? allowedTenantLabels = null)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            return UnboundedTenantFallback;
        }

        string candidate = tenantId.Trim();

        if (candidate.Length > MaxTenantLabelLength || !BoundedTenantLabelPattern().IsMatch(candidate))
        {
            return UnboundedTenantFallback;
        }

        if (allowedTenantLabels is not null && !allowedTenantLabels.Contains(candidate))
        {
            return UnboundedTenantFallback;
        }

        return candidate;
    }

    /// <summary>
    /// Creates one redacted telemetry record. The queue age is measured from enqueue to observation
    /// and clamped at zero; the attempt number is preserved as supplied (0 for an unknown attempt)
    /// and the outcome decides <see cref="RedactedTelemetryRecord.IsUnknownOutcome"/>.
    /// </summary>
    /// <param name="traceId">The trace id of the dispatch, required and bounded.</param>
    /// <param name="messageId">The logical message id, required and bounded.</param>
    /// <param name="tenantId">The tenant identifier, bounded by <see cref="BoundTenantLabel"/>.</param>
    /// <param name="routeVersionId">The immutable route version id, required and bounded.</param>
    /// <param name="enqueuedAt">When the dispatch became due in the outbox.</param>
    /// <param name="observedAt">When the telemetry is observed.</param>
    /// <param name="attemptNumber">The attempt number, non-negative; 0 when the attempt is unknown.</param>
    /// <param name="outcome">The delivery fact for this attempt.</param>
    /// <param name="isSuppressed">The suppression decision for this attempt; telemetry never computes it.</param>
    /// <param name="allowedTenantLabels">Optional allowlist applied to the tenant label.</param>
    /// <returns>The redacted record.</returns>
    /// <exception cref="ArgumentException">An identity field is blank, too long or contains unsafe characters.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="attemptNumber"/> is negative.</exception>
    public static RedactedTelemetryRecord CreateRecord(
        string traceId,
        string messageId,
        string? tenantId,
        string routeVersionId,
        DateTimeOffset enqueuedAt,
        DateTimeOffset observedAt,
        int attemptNumber,
        DeliveryEventType outcome,
        bool isSuppressed,
        IReadOnlySet<string>? allowedTenantLabels = null)
    {
        RequireBoundedIdentifier(traceId, nameof(traceId));
        RequireBoundedIdentifier(messageId, nameof(messageId));
        RequireBoundedIdentifier(routeVersionId, nameof(routeVersionId));

        if (attemptNumber < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(attemptNumber),
                "AttemptNumber cannot be negative.");
        }

        double queueAgeSeconds = Math.Max(0, (observedAt - enqueuedAt).TotalSeconds);

        return new RedactedTelemetryRecord(
            TraceId: traceId,
            MessageId: messageId,
            TenantLabel: BoundTenantLabel(tenantId, allowedTenantLabels),
            RouteVersionId: routeVersionId,
            QueueAgeSeconds: queueAgeSeconds,
            AttemptNumber: attemptNumber,
            Outcome: outcome,
            IsUnknownOutcome: outcome == DeliveryEventType.Unknown,
            IsSuppressed: isSuppressed);
    }

    /// <summary>
    /// Projects a record to telemetry attributes. The key set is fixed by construction, so the
    /// projection cannot carry a body, subject, recipient address, sender address or OTP value:
    /// the record type has no such field and the dictionary is built from an explicit allowlist.
    /// </summary>
    /// <param name="record">The record to project.</param>
    /// <returns>The redacted attributes keyed by otel-style attribute name.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="record"/> is null.</exception>
    public static IReadOnlyDictionary<string, object?> ToRedactedProperties(
        RedactedTelemetryRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["trace_id"] = record.TraceId,
            ["message_id"] = record.MessageId,
            ["tenant_label"] = record.TenantLabel,
            ["route_version_id"] = record.RouteVersionId,
            ["queue_age_seconds"] = record.QueueAgeSeconds,
            ["attempt_number"] = record.AttemptNumber,
            ["outcome"] = record.Outcome.ToString(),
            ["is_unknown_outcome"] = record.IsUnknownOutcome,
            ["is_suppressed"] = record.IsSuppressed,
        };
    }

    private static void RequireBoundedIdentifier(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            value.Length > MaxIdentityLength ||
            !BoundedIdentityPattern().IsMatch(value))
        {
            throw new ArgumentException(
                $"Identity fields must be 1-{MaxIdentityLength} characters of [A-Za-z0-9._:-].",
                paramName);
        }
    }
}