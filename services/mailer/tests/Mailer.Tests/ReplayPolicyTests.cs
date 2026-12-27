using System;
using Mailer.Application.Dispatch;
using Mailer.Domain.Dispatch;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for the safe dead-letter record and replay policy. Replay is definite only
/// with an explicit resend authorization, a recorded authorization and a reason, a proven
/// preacceptance transient non-acceptance (or a resolved unknown that still waits for review),
/// and a request time inside the recorded expiry. Permanent, policy-blocked and unmatched
/// outcomes, missing expiry, expired windows and requests before creation are blocked with a
/// non-empty reason. The record itself is validated at creation and carries no recipient, content
/// or provider fields. Pure decisions with an injected clock; no database or transport.
/// </summary>
public sealed class ReplayPolicyTests
{
    private static readonly DateTimeOffset CreatedAt = new(2026, 12, 21, 9, 0, 0, TimeSpan.Zero);

    private static readonly DateTimeOffset ExpiresAt = CreatedAt.AddHours(2);

    private static DeadLetterRecord DeadLetter(
        DeadLetterReasonCode code = DeadLetterReasonCode.TransientPreacceptanceFailure,
        string? resolution = null,
        string? reason = null,
        bool withExpiry = true,
        DateTimeOffset? expiresAt = null) =>
        DeadLetterRecord.Create(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            1,
            code,
            reason ?? (code == DeadLetterReasonCode.UnknownOutcome
                ? "Outcome is still unknown."
                : "Preacceptance transient non-acceptance."),
            resolution,
            CreatedAt,
            withExpiry ? expiresAt ?? ExpiresAt : null);

    private static ReplayRequest Request(
        bool authorized = true,
        string? authorization = "ops@example.invalid",
        string? reason = "Replay the failed attempt") =>
        new(authorized, authorization ?? string.Empty, reason ?? string.Empty);

    [Fact]
    public void Replay_DefiniteTransient_Under_Expiry_IsReplayable()
    {
        var decision = ReplayPolicy.Decide(DeadLetter(), Request(), CreatedAt.AddMinutes(1));

        Assert.True(decision.IsReplay);
        Assert.Equal(ReplayDecisionKind.Replay, decision.Kind);
        Assert.Equal(ExpiresAt, decision.ReplayExpiresAt);
        Assert.False(string.IsNullOrWhiteSpace(decision.Reason));
    }

    [Fact]
    public void Replay_At_The_Expiry_Boundary_IsBlocked()
    {
        var decision = ReplayPolicy.Decide(DeadLetter(), Request(), ExpiresAt);

        Assert.False(decision.IsReplay);
        Assert.Contains("expired", decision.Reason);
    }

    [Fact]
    public void Replay_After_Expiry_IsBlocked()
    {
        var decision = ReplayPolicy.Decide(DeadLetter(), Request(), ExpiresAt.AddSeconds(1));

        Assert.False(decision.IsReplay);
        Assert.Contains("expired", decision.Reason);
    }

    [Fact]
    public void Replay_Without_Expiry_IsBlocked()
    {
        var decision = ReplayPolicy.Decide(
            DeadLetter(withExpiry: false),
            Request(),
            CreatedAt.AddMinutes(1));

        Assert.False(decision.IsReplay);
        Assert.Contains("expiry", decision.Reason);
        Assert.False(string.IsNullOrWhiteSpace(decision.Reason));
    }

    [Fact]
    public void Replay_Without_Resend_Authorization_IsBlocked()
    {
        var decision = ReplayPolicy.Decide(DeadLetter(), Request(authorized: false), CreatedAt.AddMinutes(1));

        Assert.False(decision.IsReplay);
        Assert.Contains("not authorized", decision.Reason);
    }

    [Fact]
    public void Replay_Without_Authorization_Record_IsBlocked()
    {
        var decision = ReplayPolicy.Decide(DeadLetter(), Request(authorization: null), CreatedAt.AddMinutes(1));

        Assert.False(decision.IsReplay);
        Assert.Contains("authorization is required", decision.Reason);
    }

    [Fact]
    public void Replay_Without_Reason_IsBlocked()
    {
        var decision = ReplayPolicy.Decide(DeadLetter(), Request(reason: null), CreatedAt.AddMinutes(1));

        Assert.False(decision.IsReplay);
        Assert.Contains("non-empty reason", decision.Reason);
    }

    [Fact]
    public void Replay_Permanent_NonAcceptance_IsBlocked()
    {
        var decision = ReplayPolicy.Decide(
            DeadLetter(DeadLetterReasonCode.PermanentNonAcceptance),
            Request(),
            CreatedAt.AddMinutes(1));

        Assert.False(decision.IsReplay);
        Assert.Contains("Permanent non-acceptance", decision.Reason);
    }

    [Fact]
    public void Replay_PolicyBlocked_IsBlocked()
    {
        var decision = ReplayPolicy.Decide(
            DeadLetter(DeadLetterReasonCode.PolicyBlocked),
            Request(),
            CreatedAt.AddMinutes(1));

        Assert.False(decision.IsReplay);
        Assert.Contains("Policy blocked", decision.Reason);
    }

    [Fact]
    public void Replay_UnmatchedAttempt_IsBlocked()
    {
        var decision = ReplayPolicy.Decide(
            DeadLetter(DeadLetterReasonCode.UnmatchedAttempt),
            Request(),
            CreatedAt.AddMinutes(1));

        Assert.False(decision.IsReplay);
        Assert.Contains("escalate", decision.Reason);
    }

    [Fact]
    public void Replay_Unresolved_Unknown_IsBlocked_And_Requires_Resolution()
    {
        var decision = ReplayPolicy.Decide(
            DeadLetter(DeadLetterReasonCode.UnknownOutcome),
            Request(),
            CreatedAt.AddMinutes(1));

        Assert.False(decision.IsReplay);
        Assert.Contains("resolution is required", decision.Reason);
    }

    [Fact]
    public void Replay_Resolved_Unknown_Still_Requires_Review()
    {
        var decision = ReplayPolicy.Decide(
            DeadLetter(
                DeadLetterReasonCode.UnknownOutcome,
                resolution: "Reconciled: no handoff observed; not accepted."),
            Request(),
            CreatedAt.AddMinutes(1));

        Assert.False(decision.IsReplay);
        Assert.Contains("requires review", decision.Reason);
    }

    [Fact]
    public void Replay_Before_Creation_IsBlocked()
    {
        var decision = ReplayPolicy.Decide(DeadLetter(), Request(), CreatedAt.AddMinutes(-1));

        Assert.False(decision.IsReplay);
        Assert.Contains("precedes", decision.Reason);
    }

    [Fact]
    public void Every_Blocked_Decision_Carries_A_NonEmpty_Reason()
    {
        var cases = new (DeadLetterRecord Record, ReplayRequest Request, DateTimeOffset Now)[]
        {
            (DeadLetter(), Request(authorized: false), CreatedAt.AddMinutes(1)),
            (DeadLetter(), Request(authorization: null), CreatedAt.AddMinutes(1)),
            (DeadLetter(), Request(reason: null), CreatedAt.AddMinutes(1)),
            (DeadLetter(withExpiry: false), Request(), CreatedAt.AddMinutes(1)),
            (DeadLetter(withExpiry: false), Request(), ExpiresAt),
            (DeadLetter(DeadLetterReasonCode.PermanentNonAcceptance), Request(), CreatedAt.AddMinutes(1)),
            (DeadLetter(DeadLetterReasonCode.PolicyBlocked), Request(), CreatedAt.AddMinutes(1)),
            (DeadLetter(DeadLetterReasonCode.UnmatchedAttempt), Request(), CreatedAt.AddMinutes(1)),
            (DeadLetter(DeadLetterReasonCode.UnknownOutcome), Request(), CreatedAt.AddMinutes(1)),
            (DeadLetter(DeadLetterReasonCode.UnknownOutcome, "resolved"), Request(), CreatedAt.AddMinutes(1)),
            (DeadLetter(), Request(), CreatedAt.AddMinutes(-1)),
        };

        foreach (var (record, request, now) in cases)
        {
            var decision = ReplayPolicy.Decide(record, request, now);
            Assert.False(decision.IsReplay);
            Assert.False(string.IsNullOrWhiteSpace(decision.Reason));
        }
    }

    [Fact]
    public void DeadLetter_Create_Rejects_Missing_Reason()
    {
        Assert.Throws<ArgumentException>(() => DeadLetterRecord.Create(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            1,
            DeadLetterReasonCode.TransientPreacceptanceFailure,
            "   ",
            null,
            CreatedAt,
            ExpiresAt));
    }

    [Fact]
    public void DeadLetter_Create_Rejects_Oversized_Reason()
    {
        Assert.Throws<ArgumentException>(() => DeadLetterRecord.Create(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            1,
            DeadLetterReasonCode.TransientPreacceptanceFailure,
            new string('x', DeadLetterRecord.MaxReasonLength + 1),
            null,
            CreatedAt,
            ExpiresAt));
    }

    [Fact]
    public void DeadLetter_Create_Rejects_Missing_Ids_And_Bad_Attempt_Number()
    {
        Assert.Throws<ArgumentException>(() => DeadLetterRecord.Create(
            Guid.Empty,
            Guid.NewGuid(),
            Guid.NewGuid(),
            1,
            DeadLetterReasonCode.TransientPreacceptanceFailure,
            "reason",
            null,
            CreatedAt,
            ExpiresAt));

        Assert.Throws<ArgumentException>(() => DeadLetterRecord.Create(
            Guid.NewGuid(),
            Guid.Empty,
            Guid.NewGuid(),
            1,
            DeadLetterReasonCode.TransientPreacceptanceFailure,
            "reason",
            null,
            CreatedAt,
            ExpiresAt));

        Assert.Throws<ArgumentException>(() => DeadLetterRecord.Create(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            0,
            DeadLetterReasonCode.TransientPreacceptanceFailure,
            "reason",
            null,
            CreatedAt,
            ExpiresAt));
    }

    [Fact]
    public void DeadLetter_Create_Rejects_Blank_Resolution_And_Backwards_Expiry()
    {
        Assert.Throws<ArgumentException>(() => DeadLetterRecord.Create(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            1,
            DeadLetterReasonCode.UnknownOutcome,
            "reason",
            "   ",
            CreatedAt,
            ExpiresAt));

        Assert.Throws<ArgumentException>(() => DeadLetterRecord.Create(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            1,
            DeadLetterReasonCode.TransientPreacceptanceFailure,
            "reason",
            null,
            CreatedAt,
            CreatedAt));
    }

    [Fact]
    public void DeadLetter_Record_Keeps_Only_Safe_Fields_And_Reports_Resolution_Needed()
    {
        var unknown = DeadLetter(
            DeadLetterReasonCode.UnknownOutcome,
            resolution: "Reconciled by review.");

        Assert.True(unknown.RequiresResolution);
        Assert.False(unknown.IsRetryableReason);
        Assert.Equal("Reconciled by review.", unknown.Resolution);

        var retryable = DeadLetter();
        Assert.False(retryable.RequiresResolution);
        Assert.True(retryable.IsRetryableReason);
        Assert.Null(retryable.Resolution);
    }
}