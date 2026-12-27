using System;
using Mailer.Application.Dispatch;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused unit tests for <see cref="SecurityMailPolicy"/>: OTP short TTL, no-tracking, priority
/// constraints, expiry before admission, non-recallability of accepted handoffs, and preservation of
/// the incumbent transactional default.
/// </summary>
public sealed class SecurityMailPolicyTests
{
    private static readonly DateTimeOffset CreatedAt = new(2026, 12, 27, 10, 0, 0, TimeSpan.Zero);

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public void Otp_ValidShortTtlHighPriorityNoTrackingBeforeExpiry_IsAllowed()
    {
        var clock = new FixedTimeProvider(CreatedAt.AddMinutes(1));
        var request = new SecurityMailAdmissionRequest(
            MailClass: SecurityMailClass.Otp,
            CreatedAt: CreatedAt,
            ExpiresAt: CreatedAt.AddMinutes(5),
            Priority: MailPriority.High,
            OpenTrackingEnabled: false,
            ClickTrackingEnabled: false);

        var decision = SecurityMailPolicy.EvaluateBeforeAdmission(request, clock);

        Assert.True(decision.IsAllowed);
        Assert.False(decision.IsDenied);
        Assert.Equal(SecurityMailDenial.None, decision.Denial);
        Assert.Equal(CreatedAt.AddMinutes(5), decision.EffectiveExpiresAt);
        Assert.Equal(MailPriority.High, decision.EffectivePriority);
        Assert.False(decision.OpenTrackingAllowed);
        Assert.False(decision.ClickTrackingAllowed);
    }

    [Fact]
    public void Otp_ExpiredAtOrAfterDeadlineBeforeAdmission_IsDenied()
    {
        var expiresAt = CreatedAt.AddMinutes(5);
        var request = new SecurityMailAdmissionRequest(
            MailClass: SecurityMailClass.Otp,
            CreatedAt: CreatedAt,
            ExpiresAt: expiresAt,
            Priority: MailPriority.High,
            OpenTrackingEnabled: false,
            ClickTrackingEnabled: false);

        var atBoundary = SecurityMailPolicy.EvaluateBeforeAdmission(request, new FixedTimeProvider(expiresAt));
        var afterBoundary = SecurityMailPolicy.EvaluateBeforeAdmission(request, new FixedTimeProvider(expiresAt.AddSeconds(1)));

        Assert.False(atBoundary.IsAllowed);
        Assert.Equal(SecurityMailDenial.ExpiredBeforeAdmission, atBoundary.Denial);
        Assert.Null(atBoundary.EffectiveExpiresAt);

        Assert.False(afterBoundary.IsAllowed);
        Assert.Equal(SecurityMailDenial.ExpiredBeforeAdmission, afterBoundary.Denial);
    }

    [Fact]
    public void Otp_MissingOrExcessiveTtl_IsDenied()
    {
        var clock = new FixedTimeProvider(CreatedAt);
        var missingTtl = new SecurityMailAdmissionRequest(
            MailClass: SecurityMailClass.Otp,
            CreatedAt: CreatedAt,
            ExpiresAt: null,
            Priority: MailPriority.High,
            OpenTrackingEnabled: false,
            ClickTrackingEnabled: false);

        var excessiveTtl = new SecurityMailAdmissionRequest(
            MailClass: SecurityMailClass.Otp,
            CreatedAt: CreatedAt,
            ExpiresAt: CreatedAt.AddMinutes(16),
            Priority: MailPriority.High,
            OpenTrackingEnabled: false,
            ClickTrackingEnabled: false);

        var missingDecision = SecurityMailPolicy.EvaluateBeforeAdmission(missingTtl, clock);
        var excessiveDecision = SecurityMailPolicy.EvaluateBeforeAdmission(excessiveTtl, clock);

        Assert.False(missingDecision.IsAllowed);
        Assert.Equal(SecurityMailDenial.TtlRequired, missingDecision.Denial);

        Assert.False(excessiveDecision.IsAllowed);
        Assert.Equal(SecurityMailDenial.TtlExceedsLimit, excessiveDecision.Denial);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Otp_WithTrackingEnabled_IsDenied(bool openTracking, bool clickTracking)
    {
        var clock = new FixedTimeProvider(CreatedAt);
        var request = new SecurityMailAdmissionRequest(
            MailClass: SecurityMailClass.Otp,
            CreatedAt: CreatedAt,
            ExpiresAt: CreatedAt.AddMinutes(5),
            Priority: MailPriority.High,
            OpenTrackingEnabled: openTracking,
            ClickTrackingEnabled: clickTracking);

        var decision = SecurityMailPolicy.EvaluateBeforeAdmission(request, clock);

        Assert.False(decision.IsAllowed);
        Assert.Equal(SecurityMailDenial.TrackingNotAllowed, decision.Denial);
        Assert.False(decision.OpenTrackingAllowed);
        Assert.False(decision.ClickTrackingAllowed);
    }

    [Theory]
    [InlineData(MailPriority.Bulk)]
    [InlineData(MailPriority.Normal)]
    public void Otp_WithPriorityBelowHigh_IsDenied(MailPriority priority)
    {
        var clock = new FixedTimeProvider(CreatedAt);
        var request = new SecurityMailAdmissionRequest(
            MailClass: SecurityMailClass.Otp,
            CreatedAt: CreatedAt,
            ExpiresAt: CreatedAt.AddMinutes(5),
            Priority: priority,
            OpenTrackingEnabled: false,
            ClickTrackingEnabled: false);

        var decision = SecurityMailPolicy.EvaluateBeforeAdmission(request, clock);

        Assert.False(decision.IsAllowed);
        Assert.Equal(SecurityMailDenial.PriorityTooLow, decision.Denial);
    }

    [Fact]
    public void IncumbentDefault_PreservesStandardTtlNormalPriorityAndTracking()
    {
        var clock = new FixedTimeProvider(CreatedAt.AddHours(1));
        var request = new SecurityMailAdmissionRequest(
            MailClass: SecurityMailClass.IncumbentDefault,
            CreatedAt: CreatedAt,
            ExpiresAt: null,
            Priority: MailPriority.Normal,
            OpenTrackingEnabled: true,
            ClickTrackingEnabled: true);

        var decision = SecurityMailPolicy.EvaluateBeforeAdmission(request, clock);

        Assert.True(decision.IsAllowed);
        Assert.Equal(SecurityMailClass.IncumbentDefault, decision.MailClass);
        Assert.Equal(CreatedAt.AddHours(24), decision.EffectiveExpiresAt);
        Assert.Equal(MailPriority.Normal, decision.EffectivePriority);
        Assert.True(decision.OpenTrackingAllowed);
        Assert.True(decision.ClickTrackingAllowed);
    }

    [Fact]
    public void Recall_AcceptedOrTerminalCannotBeRecalled_PendingAdmissionCan()
    {
        var pending = SecurityMailPolicy.EvaluateRecall(SecurityMailRecallStatus.PendingAdmission);
        var accepted = SecurityMailPolicy.EvaluateRecall(SecurityMailRecallStatus.AcceptedByTransport);
        var terminal = SecurityMailPolicy.EvaluateRecall(SecurityMailRecallStatus.AlreadyTerminal);

        Assert.True(pending.CanRecall);
        Assert.Equal(SecurityMailDenial.None, pending.Denial);

        Assert.False(accepted.CanRecall);
        Assert.Equal(SecurityMailDenial.AcceptedCannotBeRecalled, accepted.Denial);

        Assert.False(terminal.CanRecall);
        Assert.Equal(SecurityMailDenial.AcceptedCannotBeRecalled, terminal.Denial);
    }
}
