using System;
using Mailer.Application.Intake;
using Mailer.Domain.Usage;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for the local intake policy: recipient, request-body and composed-message
/// caps with their exact boundaries, the default and maximum expiry windows, quota denial with
/// its Retry-After hint, duplicate reservations consuming nothing, and the rejection of a
/// reservation that does not cover every new recipient. All cases are pure policy decisions; no
/// database or transport is involved.
/// </summary>
public sealed class QuotaPolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 0, 0, 0, TimeSpan.Zero);

    private static QuotaReservationResult Granted(int units, int used, int limit) =>
        new(Guid.NewGuid(), "reservation-key", units, used, limit, QuotaReservationDecision.Granted);

    private static QuotaReservationResult Duplicate(int units, int used, int limit) =>
        new(Guid.NewGuid(), "reservation-key", units, used, limit, QuotaReservationDecision.Duplicate);

    private static QuotaReservationResult Denied(int used, int limit) =>
        new(Guid.Empty, "reservation-key", 0, used, limit, QuotaReservationDecision.Denied);

    [Fact]
    public void Evaluate_Within_Limits_With_Granted_Quota_Accepts_And_Uses_Default_Expiry()
    {
        var decision = QuotaPolicy.Evaluate(
            IntakeLimits.Default,
            recipientCount: 1,
            bodyBytes: 1024,
            composedMessageBytes: 2048,
            now: Now,
            requestedExpiry: null,
            quota: Granted(1, 1, 1000));

        Assert.True(decision.IsAccepted);
        Assert.Equal(IntakePolicyDecisionKind.Accepted, decision.Kind);
        Assert.Equal(202, decision.StatusCode);
        Assert.Null(decision.ProblemType);
        Assert.Equal(0, decision.RetryAfterSeconds);
        Assert.Equal(Now.Add(IntakeLimits.DefaultExpiryWindow), decision.ResolvedExpiry);
    }

    [Fact]
    public void Evaluate_Exact_Caps_Are_Accepted()
    {
        var limits = IntakeLimits.Default;

        var decision = QuotaPolicy.Evaluate(
            limits,
            recipientCount: limits.MaxRecipients,
            bodyBytes: limits.MaxBodyBytes,
            composedMessageBytes: limits.MaxComposedMessageBytes,
            now: Now,
            requestedExpiry: Now.AddMinutes(5),
            quota: Granted(limits.MaxRecipients, limits.MaxRecipients, 1000));

        Assert.True(decision.IsAccepted);
        Assert.Equal(202, decision.StatusCode);
        Assert.Equal(Now.AddMinutes(5), decision.ResolvedExpiry);
    }

    [Fact]
    public void Evaluate_Recipient_Cap_Exceeded_Is_Rejected_With_400()
    {
        var limits = new IntakeLimits(maxRecipients: 3);

        var decision = QuotaPolicy.Evaluate(
            limits,
            recipientCount: 4,
            bodyBytes: 10,
            composedMessageBytes: 10,
            now: Now,
            requestedExpiry: Now.AddMinutes(5),
            quota: Granted(4, 4, 1000));

        Assert.False(decision.IsAccepted);
        Assert.Equal(400, decision.StatusCode);
        Assert.Equal(IntakePolicyDecisionKind.RecipientLimitExceeded, decision.Kind);
        Assert.Equal(QuotaPolicy.RecipientLimitExceededProblemType, decision.ProblemType);
        Assert.Null(decision.ResolvedExpiry);
    }

    [Fact]
    public void Evaluate_Empty_Recipients_Is_Rejected_With_400()
    {
        var decision = QuotaPolicy.Evaluate(
            IntakeLimits.Default,
            recipientCount: 0,
            bodyBytes: 10,
            composedMessageBytes: 10,
            now: Now,
            requestedExpiry: Now.AddMinutes(5),
            quota: Granted(0, 0, 1000));

        Assert.False(decision.IsAccepted);
        Assert.Equal(400, decision.StatusCode);
        Assert.Equal(IntakePolicyDecisionKind.InvalidRequest, decision.Kind);
        Assert.Equal(QuotaPolicy.InvalidRequestProblemType, decision.ProblemType);
        Assert.Null(decision.ResolvedExpiry);
    }

    [Fact]
    public void Evaluate_Request_Body_Cap_Exceeded_Is_413()
    {
        var limits = new IntakeLimits(maxBodyBytes: 1024);

        var decision = QuotaPolicy.Evaluate(
            limits,
            recipientCount: 1,
            bodyBytes: 1025,
            composedMessageBytes: 10,
            now: Now,
            requestedExpiry: Now.AddMinutes(5),
            quota: Granted(1, 1, 1000));

        Assert.False(decision.IsAccepted);
        Assert.Equal(413, decision.StatusCode);
        Assert.Equal(IntakePolicyDecisionKind.PayloadTooLarge, decision.Kind);
        Assert.Equal(QuotaPolicy.PayloadTooLargeProblemType, decision.ProblemType);
        Assert.Null(decision.ResolvedExpiry);
    }

    [Fact]
    public void Evaluate_Composed_Message_Cap_Exceeded_Is_413()
    {
        var limits = new IntakeLimits(maxComposedMessageBytes: 2048);

        var decision = QuotaPolicy.Evaluate(
            limits,
            recipientCount: 1,
            bodyBytes: 10,
            composedMessageBytes: 2049,
            now: Now,
            requestedExpiry: Now.AddMinutes(5),
            quota: Granted(1, 1, 1000));

        Assert.False(decision.IsAccepted);
        Assert.Equal(413, decision.StatusCode);
        Assert.Equal(IntakePolicyDecisionKind.ComposedMessageTooLarge, decision.Kind);
        Assert.Equal(QuotaPolicy.ComposedMessageTooLargeProblemType, decision.ProblemType);
        Assert.Null(decision.ResolvedExpiry);
    }

    [Fact]
    public void Evaluate_Past_Expiry_Is_Rejected_With_400()
    {
        var expired = Now.AddMinutes(-1);

        var decision = QuotaPolicy.Evaluate(
            IntakeLimits.Default,
            recipientCount: 1,
            bodyBytes: 10,
            composedMessageBytes: 10,
            now: Now,
            requestedExpiry: expired,
            quota: Granted(1, 1, 1000));

        Assert.False(decision.IsAccepted);
        Assert.Equal(400, decision.StatusCode);
        Assert.Equal(IntakePolicyDecisionKind.Expired, decision.Kind);
        Assert.Equal(QuotaPolicy.ExpiredProblemType, decision.ProblemType);
        Assert.Null(decision.ResolvedExpiry);
    }

    [Fact]
    public void Evaluate_Expiry_Beyond_Maximum_Window_Is_Rejected_With_400()
    {
        var tooLate = Now.Add(IntakeLimits.MaxExpiryWindow + TimeSpan.FromSeconds(1));

        var decision = QuotaPolicy.Evaluate(
            IntakeLimits.Default,
            recipientCount: 1,
            bodyBytes: 10,
            composedMessageBytes: 10,
            now: Now,
            requestedExpiry: tooLate,
            quota: Granted(1, 1, 1000));

        Assert.False(decision.IsAccepted);
        Assert.Equal(400, decision.StatusCode);
        Assert.Equal(IntakePolicyDecisionKind.ExpiryTooLong, decision.Kind);
        Assert.Equal(QuotaPolicy.ExpiryTooLongProblemType, decision.ProblemType);
        Assert.Null(decision.ResolvedExpiry);
    }

    [Fact]
    public void Evaluate_Expiry_At_Maximum_Window_Is_Accepted()
    {
        var decision = QuotaPolicy.Evaluate(
            IntakeLimits.Default,
            recipientCount: 1,
            bodyBytes: 10,
            composedMessageBytes: 10,
            now: Now,
            requestedExpiry: Now.Add(IntakeLimits.MaxExpiryWindow),
            quota: Granted(1, 1, 1000));

        Assert.True(decision.IsAccepted);
        Assert.Equal(Now.Add(IntakeLimits.MaxExpiryWindow), decision.ResolvedExpiry);
    }

    [Fact]
    public void Evaluate_Quota_Denied_Is_429_With_Retry_After_And_No_Intake()
    {
        var decision = QuotaPolicy.Evaluate(
            IntakeLimits.Default,
            recipientCount: 1,
            bodyBytes: 10,
            composedMessageBytes: 10,
            now: Now,
            requestedExpiry: Now.AddMinutes(5),
            quota: Denied(used: 1000, limit: 1000));

        Assert.False(decision.IsAccepted);
        Assert.NotEqual(202, decision.StatusCode);
        Assert.Equal(429, decision.StatusCode);
        Assert.Equal(IntakePolicyDecisionKind.QuotaExceeded, decision.Kind);
        Assert.Equal(QuotaPolicy.RateLimitedProblemType, decision.ProblemType);
        Assert.Equal(IntakeLimits.DefaultQuotaRetryAfterSeconds, decision.RetryAfterSeconds);
        Assert.Null(decision.ResolvedExpiry);
    }

    [Fact]
    public void Evaluate_Custom_Quota_Retry_After_Is_Reported()
    {
        var limits = new IntakeLimits(quotaRetryAfterSeconds: 7);

        var decision = QuotaPolicy.Evaluate(
            limits,
            recipientCount: 1,
            bodyBytes: 10,
            composedMessageBytes: 10,
            now: Now,
            requestedExpiry: Now.AddMinutes(5),
            quota: Denied(used: 999, limit: 1000));

        Assert.False(decision.IsAccepted);
        Assert.Equal(429, decision.StatusCode);
        Assert.Equal(7, decision.RetryAfterSeconds);
    }

    [Fact]
    public void Evaluate_Duplicate_Reservation_Is_Accepted_Without_New_Charge()
    {
        var decision = QuotaPolicy.Evaluate(
            IntakeLimits.Default,
            recipientCount: 2,
            bodyBytes: 10,
            composedMessageBytes: 10,
            now: Now,
            requestedExpiry: Now.AddMinutes(5),
            quota: Duplicate(units: 2, used: 2, limit: 1000));

        Assert.True(decision.IsAccepted);
        Assert.Equal(202, decision.StatusCode);
        Assert.Equal(Now.AddMinutes(5), decision.ResolvedExpiry);
    }

    [Fact]
    public void Evaluate_Granted_Reservation_Must_Cover_Every_New_Recipient()
    {
        var decision = QuotaPolicy.Evaluate(
            IntakeLimits.Default,
            recipientCount: 3,
            bodyBytes: 10,
            composedMessageBytes: 10,
            now: Now,
            requestedExpiry: Now.AddMinutes(5),
            quota: Granted(units: 2, used: 2, limit: 1000));

        Assert.False(decision.IsAccepted);
        Assert.Equal(500, decision.StatusCode);
        Assert.Equal(IntakePolicyDecisionKind.QuotaReservationMismatch, decision.Kind);
        Assert.Equal(QuotaPolicy.QuotaReservationMismatchProblemType, decision.ProblemType);
        Assert.Null(decision.ResolvedExpiry);
    }
}