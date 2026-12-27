using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Mailer.Application.Security;

/// <summary>
/// Outcome of a human-requested release of an abuse pause. Refusal is a recorded decision, not an
/// exception, so a caller that handles exceptions cannot accidentally fail open and release a
/// still-breaching source.
/// </summary>
public enum AbuseRecoveryAuthorization
{
    /// <summary>Nothing was authorized; the source stays under its current pause or inconclusive observation.</summary>
    Refused = 0,

    /// <summary>The release was authorized for the source named in the request and the audit entry was recorded.</summary>
    Authorized = 1,
}

/// <summary>
/// Why a manual release was refused. Every refusal names the exact gate that failed so the audit
/// line is self-explanatory and an operator can see which condition still protects the source.
/// </summary>
public enum AbuseRecoveryDenial
{
    /// <summary>No refusal; the default member and the only value paired with <see cref="AbuseRecoveryAuthorization.Authorized"/>.</summary>
    None = 0,

    /// <summary>No alert has been recorded for the source, so there is nothing to release.</summary>
    NoRecordedAlert = 1,

    /// <summary>The requested release time predates the alert it would release.</summary>
    ReleaseBeforeAlert = 2,

    /// <summary>The request carries no operator or system identity.</summary>
    MissingOperator = 3,

    /// <summary>The request carries no audit reason, or the reason exceeds the audited length.</summary>
    MissingAuditReason = 4,

    /// <summary>The source still meets a threshold, so the threshold is exhausted and the pause stays.</summary>
    ThresholdExhausted = 5,

    /// <summary>The current observation is incomplete, so no clean bill of health exists to release against.</summary>
    ObservationInconclusive = 6,
}

/// <summary>
/// A human-requested release of an abuse pause. It names the source, the acting operator and the
/// audit reason that justifies the release, and the time it takes effect. The reason is mandatory:
/// a release without an audit reason is refused and recorded, never applied.
/// </summary>
public sealed record AbuseRecoveryRequest(
    string Source,
    string Operator,
    string AuditReason,
    DateTimeOffset AuthorizedAt);

/// <summary>
/// Result of one manual release request. <see cref="Threshold"/> is the current evaluation that
/// was checked, so a refused decision always shows why the source is still protected and an
/// authorized decision shows the clean observation that justified the release.
/// </summary>
public sealed record AbuseRecoveryDecision(
    AbuseRecoveryAuthorization Authorization,
    AbuseRecoveryDenial Denial,
    string Source,
    string Operator,
    string AuditReason,
    AbuseSignalDecision Threshold,
    string AuditRecord)
{
    /// <summary>True when a human release was authorized and recorded.</summary>
    public bool IsAuthorized => Authorization == AbuseRecoveryAuthorization.Authorized;

    /// <summary>True when the release was refused and the source must remain protected.</summary>
    public bool IsRefused => !IsAuthorized;

    /// <summary>True when a named gate refused the request; false only for an authorized release.</summary>
    public bool HasDenial => Denial != AbuseRecoveryDenial.None;
}

/// <summary>
/// One recorded abuse alert for a paused source. The alert quotes the decision's audit reason
/// verbatim so the escalation and the policy cannot drift apart.
/// </summary>
public sealed record AbuseEscalationAlert(
    string Source,
    string WindowDescription,
    int SendCount,
    int ComplaintCount,
    double ComplaintRate,
    IReadOnlyList<string> BreachReasons,
    string AuditReason,
    DateTimeOffset RaisedAt);

/// <summary>
/// The kind of an append-only escalation audit entry. Alerts are written when a source is paused;
/// releases are written only when authorized, and every refused attempt is written too.
/// </summary>
public enum AbuseEscalationEntryKind
{
    /// <summary>A paused source was recorded for escalation and human review.</summary>
    Alert = 0,

    /// <summary>A human release was authorized for a source with a clean current observation.</summary>
    RecoveryAuthorized = 1,

    /// <summary>A release was refused; the source remains protected and the denial is recorded.</summary>
    RecoveryRefused = 2,
}

/// <summary>
/// One append-only escalation audit entry. Operator and audit reason are the evidence a human can
/// quote; the audit record is the canonical single line for the entry.
/// </summary>
public sealed record AbuseEscalationEntry(
    AbuseEscalationEntryKind Kind,
    string Source,
    string Operator,
    string AuditReason,
    DateTimeOffset At,
    string Detail,
    string AuditRecord);

/// <summary>
/// Records abuse alerts and the manual release audit for a paused source. This component owns the
/// audit trail only: it does not pause or un-pause anything, and it never overrides a live
/// threshold decision. A release is authorized only when the current evaluation is clean and an
/// alert for that source exists; a still-exhausted threshold, an indeterminate observation or a
/// missing operator/audit reason is refused and recorded. The audit is in memory and lost with the
/// process, so it is the evidence for this runtime, not a durable history.
/// </summary>
public sealed class AbuseEscalation
{
    public const int MaxOperatorLength = 255;
    public const int MaxAuditReasonLength = 512;

    private readonly TimeProvider _clock;
    private readonly List<AbuseEscalationAlert> _alerts = new();
    private readonly List<AbuseEscalationEntry> _audit = new();
    private readonly object _gate = new();

    /// <summary>
    /// Creates the escalation recorder. The clock is injected so default timestamps and audit
    /// ordering are deterministic under test.
    /// </summary>
    /// <param name="clock">The injected clock used when a timestamp is not supplied.</param>
    /// <exception cref="ArgumentNullException">The clock is null.</exception>
    public AbuseEscalation(TimeProvider clock)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    /// <summary>The append-only audit entries in chronological order, including refusals.</summary>
    public IReadOnlyList<AbuseEscalationEntry> Audit
    {
        get
        {
            lock (_gate)
            {
                return _audit.ToList().AsReadOnly();
            }
        }
    }

    /// <summary>
    /// Records an alert for a paused source. A decision that is allowed or indeterminate is refused
    /// as an alert rather than inferred, because alerting on missing data or on a clean source would
    /// corrupt the audit trail.
    /// </summary>
    /// <exception cref="ArgumentNullException">The decision is null.</exception>
    /// <exception cref="InvalidOperationException">The decision is not paused.</exception>
    public AbuseEscalationAlert RecordAlert(AbuseSignalDecision decision, DateTimeOffset? raisedAt = null)
    {
        if (decision is null)
        {
            throw new ArgumentNullException(nameof(decision));
        }

        if (!decision.IsPaused)
        {
            throw new InvalidOperationException(
                $"An abuse alert requires a paused source; the evaluation is '{decision.Outcome}' and must not be recorded as an alert.");
        }

        var sends = decision.SendCount ?? throw new InvalidOperationException("A paused decision must carry a send count.");
        var complaints = decision.ComplaintCount ?? throw new InvalidOperationException("A paused decision must carry a complaint count.");
        var rate = decision.ComplaintRate ?? throw new InvalidOperationException("A paused decision must carry a complaint rate.");

        var alert = new AbuseEscalationAlert(
            decision.Source,
            decision.WindowDescription,
            sends,
            complaints,
            rate,
            decision.BreachReasons.ToArray(),
            decision.AuditReason,
            raisedAt ?? _clock.GetUtcNow());

        var entry = new AbuseEscalationEntry(
            AbuseEscalationEntryKind.Alert,
            alert.Source,
            string.Empty,
            alert.AuditReason,
            alert.RaisedAt,
            $"paused source recorded for escalation with {alert.BreachReasons.Count} breach reason(s)",
            BuildAlertRecord(alert));

        lock (_gate)
        {
            _alerts.Add(alert);
            _audit.Add(entry);
        }

        return alert;
    }

    /// <summary>
    /// Evaluates and records a human release request. The request must name the same source as the
    /// current threshold decision, must carry an operator and an audit reason, and must be
    /// authorized only when the current evaluation is clean. A paused (exhausted) or indeterminate
    /// current decision is refused and recorded; the refusal never releases the source.
    /// </summary>
    /// <exception cref="ArgumentNullException">The request or decision is null.</exception>
    /// <exception cref="ArgumentException">The request targets a different source than the decision.</exception>
    public AbuseRecoveryDecision AuthorizeRecovery(
        AbuseRecoveryRequest request,
        AbuseSignalDecision current)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        if (current is null)
        {
            throw new ArgumentNullException(nameof(current));
        }

        if (string.IsNullOrWhiteSpace(request.Source))
        {
            throw new ArgumentException("A release request requires the source it targets.", nameof(request));
        }

        if (!string.Equals(request.Source, current.Source, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"The release request targets '{request.Source}' but the threshold decision is for '{current.Source}'; a release cannot name a different source.",
                nameof(request));
        }

        var at = request.AuthorizedAt == default ? _clock.GetUtcNow() : request.AuthorizedAt;
        var operatorText = request.Operator ?? string.Empty;
        var reasonText = request.AuditReason ?? string.Empty;

        var refusal = (AbuseRecoveryDenial denial, string detail) =>
        {
            var record = $"abuse_recovery_refused source={request.Source} " +
                         $"operator={(operatorText.Trim().Length == 0 ? "missing" : SingleLine(operatorText.Trim()))} " +
                         $"audit_reason={(reasonText.Trim().Length == 0 ? "missing" : SingleLine(reasonText.Trim()))} " +
                         $"denial={denial} detail=\"{detail}\" {ThresholdSummary(current)}";

            var entry = new AbuseEscalationEntry(
                AbuseEscalationEntryKind.RecoveryRefused,
                request.Source,
                operatorText.Trim(),
                reasonText.Trim(),
                at,
                detail,
                record);

            lock (_gate)
            {
                _audit.Add(entry);
            }

            return new AbuseRecoveryDecision(
                AbuseRecoveryAuthorization.Refused,
                denial,
                request.Source,
                operatorText.Trim(),
                reasonText.Trim(),
                current,
                record);
        };

        List<AbuseEscalationAlert> sourceAlerts;
        lock (_gate)
        {
            sourceAlerts = _alerts.Where(alert => string.Equals(alert.Source, request.Source, StringComparison.Ordinal)).ToList();
        }

        if (sourceAlerts.Count == 0)
        {
            return refusal(AbuseRecoveryDenial.NoRecordedAlert, "no alert has been recorded for this source, so there is nothing to release");
        }

        if (at < sourceAlerts.Min(alert => alert.RaisedAt))
        {
            return refusal(
                AbuseRecoveryDenial.ReleaseBeforeAlert,
                "the requested release time predates the earliest recorded alert for this source");
        }

        if (operatorText.Trim().Length == 0)
        {
            return refusal(AbuseRecoveryDenial.MissingOperator, "an operator or system identity is required to authorize a release");
        }

        if (operatorText.Trim().Length > MaxOperatorLength)
        {
            return refusal(
                AbuseRecoveryDenial.MissingOperator,
                $"the operator must not exceed {MaxOperatorLength} characters");
        }

        if (reasonText.Trim().Length == 0)
        {
            return refusal(AbuseRecoveryDenial.MissingAuditReason, "an audit reason is required to authorize a release");
        }

        if (reasonText.Trim().Length > MaxAuditReasonLength)
        {
            return refusal(
                AbuseRecoveryDenial.MissingAuditReason,
                $"the audit reason must not exceed {MaxAuditReasonLength} characters");
        }

        if (current.IsPaused)
        {
            return refusal(
                AbuseRecoveryDenial.ThresholdExhausted,
                "the source still meets a threshold, so the threshold is exhausted and the pause remains");
        }

        if (current.IsIndeterminate)
        {
            return refusal(
                AbuseRecoveryDenial.ObservationInconclusive,
                "the current observation is incomplete, so no clean bill of health exists to release against");
        }

        var record = $"abuse_recovery_authorized source={request.Source} " +
                     $"operator={SingleLine(operatorText.Trim())} " +
                     $"audit_reason={SingleLine(reasonText.Trim())} " +
                     $"threshold=allowed sends={current.SendCount} complaints={current.ComplaintCount} " +
                     $"rate={FormatRate(current.ComplaintRate)} at={at:O} {ThresholdSummary(current)}";

        var entry = new AbuseEscalationEntry(
            AbuseEscalationEntryKind.RecoveryAuthorized,
            request.Source,
            operatorText.Trim(),
            reasonText.Trim(),
            at,
            "a clean current observation justified a manual release",
            record);

        lock (_gate)
        {
            _audit.Add(entry);
        }

        return new AbuseRecoveryDecision(
            AbuseRecoveryAuthorization.Authorized,
            AbuseRecoveryDenial.None,
            request.Source,
            operatorText.Trim(),
            reasonText.Trim(),
            current,
            record);
    }

    private static string BuildAlertRecord(AbuseEscalationAlert alert) =>
        $"abuse_escalation_alert source={alert.Source} window={alert.WindowDescription} " +
        $"sends={alert.SendCount} complaints={alert.ComplaintCount} rate={FormatRate(alert.ComplaintRate)} " +
        $"breaches=\"{string.Join("; ", alert.BreachReasons)}\" audit=\"{alert.AuditReason}\" at={alert.RaisedAt:O}";

    private static string ThresholdSummary(AbuseSignalDecision decision) =>
        $"threshold_outcome={decision.Outcome} source={decision.Source} window={decision.WindowDescription} " +
        $"sends={FormatCount(decision.SendCount)} complaints={FormatCount(decision.ComplaintCount)} " +
        $"rate={FormatRate(decision.ComplaintRate)} " +
        $"breaches=\"{string.Join("; ", decision.BreachReasons)}\"";

    private static string FormatCount(int? count) =>
        count?.ToString(CultureInfo.InvariantCulture) ?? "missing";

    private static string FormatRate(double? rate) =>
        rate is null ? "undefined" : rate.Value.ToString("0.###", CultureInfo.InvariantCulture);

    private static string SingleLine(string value) =>
        value.Replace("\r", " ").Replace("\n", " ").Replace("\t", " ");
}