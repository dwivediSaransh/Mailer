using System;
using Mailer.Application.Security;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for the abuse escalation audit: a paused source is alerted with its audit
/// reason, a human release is authorized only with an operator and an audit reason against a clean
/// current observation, and a missing identity or reason, a pre-alert release, an indeterminate
/// observation and an exhausted threshold are all refused and recorded without releasing anything.
/// Pure in-memory coverage; no database, transport or live mail.
/// </summary>
public sealed class AbuseEscalationTests
{
    private static readonly DateTimeOffset WindowStart = new(2026, 12, 22, 0, 0, 0, TimeSpan.Zero);

    private static readonly DateTimeOffset WindowEnd = WindowStart.AddHours(1);

    private static readonly DateTimeOffset AlertRaisedAt = WindowStart;

    private static readonly DateTimeOffset ReleaseAt = WindowStart.AddHours(2);

    private static readonly AbuseSignalPolicy Policy = AbuseSignalPolicy.From(
        new AbuseSourceThreshold("feedback.local", 0.05, 50, 100),
        new AbuseSourceThreshold("transactional", 0.20, 50, 100));

    [Fact]
    public void Human_Release_Is_Authorized_With_Operator_And_Audit_Reason_Only_On_A_Clean_Observation()
    {
        var escalation = new AbuseEscalation(TimeProvider.System);

        var paused = AbuseSignalPolicy.Evaluate(Input("feedback.local", 200, 15), Policy);
        var alert = escalation.RecordAlert(paused, AlertRaisedAt);

        var clean = AbuseSignalPolicy.Evaluate(Input("feedback.local", 200, 0), Policy);
        var decision = escalation.AuthorizeRecovery(
            Request("feedback.local", "ops@example.invalid", "Manual review confirmed the complaints were fixture noise; releasing for the current window.", ReleaseAt),
            clean);

        Assert.True(decision.IsAuthorized);
        Assert.False(decision.IsRefused);
        Assert.False(decision.HasDenial);
        Assert.Equal(AbuseRecoveryDenial.None, decision.Denial);
        Assert.Equal("feedback.local", decision.Source);
        Assert.Equal("ops@example.invalid", decision.Operator);
        Assert.Contains("Manual review confirmed", decision.AuditReason, StringComparison.Ordinal);
        Assert.Contains("abuse_recovery_authorized", decision.AuditRecord, StringComparison.Ordinal);
        Assert.Contains("ops@example.invalid", decision.AuditRecord, StringComparison.Ordinal);
        Assert.Contains("threshold_outcome=Allowed", decision.AuditRecord, StringComparison.Ordinal);
        Assert.Contains("window=", decision.AuditRecord, StringComparison.Ordinal);

        Assert.Equal(2, escalation.Audit.Count);
        Assert.Equal(AbuseEscalationEntryKind.Alert, escalation.Audit[0].Kind);
        Assert.Equal(AbuseEscalationEntryKind.RecoveryAuthorized, escalation.Audit[1].Kind);
        Assert.Equal(alert.AuditReason, escalation.Audit[0].AuditReason);
        Assert.Contains("abuse_escalation_alert", escalation.Audit[0].AuditRecord, StringComparison.Ordinal);
        Assert.Contains("complaint_rate=0.075>=0.05", escalation.Audit[0].AuditRecord, StringComparison.Ordinal);
    }

    [Fact]
    public void Missing_Audit_Reason_Refuses_The_Release_And_Is_Audited()
    {
        var escalation = new AbuseEscalation(TimeProvider.System);
        escalation.RecordAlert(AbuseSignalPolicy.Evaluate(Input("feedback.local", 200, 15), Policy), AlertRaisedAt);

        var clean = AbuseSignalPolicy.Evaluate(Input("feedback.local", 200, 0), Policy);
        var decision = escalation.AuthorizeRecovery(
            Request("feedback.local", "ops@example.invalid", "   ", ReleaseAt),
            clean);

        Assert.True(decision.IsRefused);
        Assert.False(decision.IsAuthorized);
        Assert.Equal(AbuseRecoveryDenial.MissingAuditReason, decision.Denial);
        Assert.Contains("abuse_recovery_refused", decision.AuditRecord, StringComparison.Ordinal);
        Assert.Contains("audit_reason=missing", decision.AuditRecord, StringComparison.Ordinal);
        Assert.Contains("an audit reason is required", decision.AuditRecord, StringComparison.Ordinal);
        Assert.Contains("threshold_outcome=Allowed", decision.AuditRecord, StringComparison.Ordinal);
        Assert.Single(escalation.Audit, entry => entry.Kind == AbuseEscalationEntryKind.RecoveryRefused);
        Assert.DoesNotContain(escalation.Audit, entry => entry.Kind == AbuseEscalationEntryKind.RecoveryAuthorized);
    }

    [Fact]
    public void Missing_Operator_Refuses_The_Release_And_Is_Audited()
    {
        var escalation = new AbuseEscalation(TimeProvider.System);
        escalation.RecordAlert(AbuseSignalPolicy.Evaluate(Input("feedback.local", 200, 15), Policy), AlertRaisedAt);

        var clean = AbuseSignalPolicy.Evaluate(Input("feedback.local", 200, 0), Policy);
        var decision = escalation.AuthorizeRecovery(
            Request("feedback.local", string.Empty, "Operator identity is mandatory for any release.", ReleaseAt),
            clean);

        Assert.True(decision.IsRefused);
        Assert.Equal(AbuseRecoveryDenial.MissingOperator, decision.Denial);
        Assert.Contains("operator=missing", decision.AuditRecord, StringComparison.Ordinal);
        Assert.Contains("abuse_recovery_refused", decision.AuditRecord, StringComparison.Ordinal);
        Assert.DoesNotContain(escalation.Audit, entry => entry.Kind == AbuseEscalationEntryKind.RecoveryAuthorized);
    }

    [Fact]
    public void Exhausted_Threshold_Stays_Paused_Even_With_A_Valid_Manual_Release_And_Is_Repeatedly_Refused()
    {
        var escalation = new AbuseEscalation(TimeProvider.System);
        escalation.RecordAlert(AbuseSignalPolicy.Evaluate(Input("feedback.local", 200, 15), Policy), AlertRaisedAt);

        var exhausted = AbuseSignalPolicy.Evaluate(Input("feedback.local", 200, 60), Policy);
        Assert.True(exhausted.IsPaused);
        Assert.Equal(2, exhausted.BreachReasons.Count);

        var request = Request("feedback.local", "ops@example.invalid", "Manual override requested by the on-call engineer.", ReleaseAt);

        var first = escalation.AuthorizeRecovery(request, exhausted);
        Assert.True(first.IsRefused);
        Assert.Equal(AbuseRecoveryDenial.ThresholdExhausted, first.Denial);
        Assert.True(first.Threshold.IsPaused);
        Assert.Contains("abuse_recovery_refused", first.AuditRecord, StringComparison.Ordinal);
        Assert.Contains("threshold is exhausted and the pause remains", first.AuditRecord, StringComparison.Ordinal);
        Assert.Contains("complaint_count=60>=50", first.AuditRecord, StringComparison.Ordinal);

        // Repeating the human request cannot wear down an exhausted threshold: the pause remains
        // and every attempt is recorded as a refusal.
        var second = escalation.AuthorizeRecovery(request, exhausted);
        Assert.True(second.IsRefused);
        Assert.Equal(AbuseRecoveryDenial.ThresholdExhausted, second.Denial);
        Assert.Equal(exhausted.AuditReason, AbuseSignalPolicy.Evaluate(Input("feedback.local", 200, 60), Policy).AuditReason);
        var refusalEntries = escalation.Audit.Where(entry => entry.Kind == AbuseEscalationEntryKind.RecoveryRefused).ToList();
        Assert.True(refusalEntries.Count == 2, $"expected two refusals, found {refusalEntries.Count}");
        Assert.DoesNotContain(escalation.Audit, entry => entry.Kind == AbuseEscalationEntryKind.RecoveryAuthorized);
    }

    [Fact]
    public void Indeterminate_Current_Observation_Never_Authorizes_A_Release()
    {
        var escalation = new AbuseEscalation(TimeProvider.System);
        escalation.RecordAlert(AbuseSignalPolicy.Evaluate(Input("feedback.local", 200, 15), Policy), AlertRaisedAt);

        var partial = AbuseSignalPolicy.Evaluate(Input("feedback.local", 200, null), Policy);
        Assert.True(partial.IsIndeterminate);
        Assert.False(partial.IsPaused);

        var decision = escalation.AuthorizeRecovery(
            Request("feedback.local", "ops@example.invalid", "Release requested against an incomplete observation.", ReleaseAt),
            partial);

        Assert.True(decision.IsRefused);
        Assert.Equal(AbuseRecoveryDenial.ObservationInconclusive, decision.Denial);
        Assert.Contains("no clean bill of health exists", decision.AuditRecord, StringComparison.Ordinal);
        Assert.DoesNotContain(escalation.Audit, entry => entry.Kind == AbuseEscalationEntryKind.RecoveryAuthorized);
    }

    [Fact]
    public void Release_Without_A_Recorded_Alert_Is_Refused()
    {
        var escalation = new AbuseEscalation(TimeProvider.System);
        var clean = AbuseSignalPolicy.Evaluate(Input("feedback.local", 200, 0), Policy);

        var decision = escalation.AuthorizeRecovery(
            Request("feedback.local", "ops@example.invalid", "There was no alert because the source was never paused.", ReleaseAt),
            clean);

        Assert.True(decision.IsRefused);
        Assert.Equal(AbuseRecoveryDenial.NoRecordedAlert, decision.Denial);
        Assert.Contains("there is nothing to release", decision.AuditRecord, StringComparison.Ordinal);
        var refusal = Assert.Single(escalation.Audit);
        Assert.Equal(AbuseEscalationEntryKind.RecoveryRefused, refusal.Kind);
        Assert.DoesNotContain(escalation.Audit, entry => entry.Kind == AbuseEscalationEntryKind.Alert);
    }

    [Fact]
    public void Release_Before_The_Alert_Is_Refused()
    {
        var escalation = new AbuseEscalation(TimeProvider.System);
        escalation.RecordAlert(AbuseSignalPolicy.Evaluate(Input("feedback.local", 200, 15), Policy), AlertRaisedAt);

        var clean = AbuseSignalPolicy.Evaluate(Input("feedback.local", 200, 0), Policy);
        var decision = escalation.AuthorizeRecovery(
            Request("feedback.local", "ops@example.invalid", "Backdated release attempt.", AlertRaisedAt.AddMinutes(-5)),
            clean);

        Assert.True(decision.IsRefused);
        Assert.Equal(AbuseRecoveryDenial.ReleaseBeforeAlert, decision.Denial);
        Assert.Contains("predates the earliest recorded alert", decision.AuditRecord, StringComparison.Ordinal);
    }

    [Fact]
    public void Release_For_A_Different_Source_Than_The_Decision_Is_Rejected_Before_Mutation()
    {
        var escalation = new AbuseEscalation(TimeProvider.System);
        var paused = AbuseSignalPolicy.Evaluate(Input("feedback.local", 200, 15), Policy);
        escalation.RecordAlert(paused, AlertRaisedAt);

        var transactional = AbuseSignalPolicy.Evaluate(Input("transactional", 200, 0), Policy);

        Assert.Throws<ArgumentException>(() => escalation.AuthorizeRecovery(
            Request("transactional", "ops@example.invalid", "Wrong source release attempt.", ReleaseAt),
            paused));

        var only = Assert.Single(escalation.Audit);
        Assert.Equal(AbuseEscalationEntryKind.Alert, only.Kind);
    }

    [Fact]
    public void Alert_Requires_A_Paused_Decision_And_Records_Nothing_Otherwise()
    {
        var escalation = new AbuseEscalation(TimeProvider.System);

        Assert.Throws<InvalidOperationException>(() => escalation.RecordAlert(AbuseSignalPolicy.Evaluate(Input("feedback.local", 200, 0), Policy)));
        Assert.Throws<InvalidOperationException>(() => escalation.RecordAlert(AbuseSignalPolicy.Evaluate(Input("feedback.local", 200, null), Policy)));
        Assert.Throws<InvalidOperationException>(() => escalation.RecordAlert(AbuseSignalPolicy.Evaluate(Input("newsletter.example", 10_000, 500), Policy)));

        Assert.Empty(escalation.Audit);
    }

    private static AbuseRecoveryRequest Request(
        string source,
        string? operatorName,
        string? auditReason,
        DateTimeOffset at) =>
        new(source, operatorName ?? string.Empty, auditReason ?? string.Empty, at);

    private static AbuseSignalInput Input(
        string source,
        int? sends,
        int? complaints) =>
        new(source, sends, complaints, WindowStart, WindowEnd);
}