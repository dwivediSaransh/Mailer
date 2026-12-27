using System;
using System.Collections.Generic;
using Mailer.Application.Privacy;
using Mailer.Domain.Messages;
using Mailer.Domain.Tenancy;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused pure policy tests for MLR-0255: explicit caller-supplied TTL, supplied clock,
/// before/at/after cutoff boundaries, hold and in-flight fail-closed behavior, insufficient
/// timestamp evidence, invalid/missing policy, and preservation of minimal suppression and audit
/// facts. Synthetic data only; no database, transport, or host wiring.
/// </summary>
public sealed class RetentionPolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan ExplicitTtl = TimeSpan.FromDays(7);

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private static Scope TestScope() => Scope.Create(
        TenantId.Create("tenant_local_fixture"),
        AppId.Create("app_local_fixture"),
        StreamId.Create("stream_local_fixture"));

    private static RetentionContentCandidate CreateCandidate(
        DateTimeOffset? renderedAt,
        DateTimeOffset? terminalAt = null,
        OutboxState? dispatchState = OutboxState.Sent,
        RetentionArtifactKind artifactKind = RetentionArtifactKind.RenderedContent,
        bool isHeld = false,
        string? holdReason = null) =>
        new(
            MessageId: Guid.NewGuid(),
            Scope: TestScope(),
            ArtifactKind: artifactKind,
            DispatchState: dispatchState,
            RenderedAt: renderedAt,
            TerminalAt: terminalAt,
            IsHeld: isHeld,
            HoldReason: holdReason);

    [Fact]
    public void Before_Cutoff_Is_Retained_And_Not_Eligible()
    {
        var clock = new FixedTimeProvider(Now);
        var policy = new RetentionPolicyInput(ExplicitTtl);
        var oneTickBeforeCutoff = Now.Subtract(ExplicitTtl).AddTicks(1);
        var candidate = CreateCandidate(renderedAt: oneTickBeforeCutoff);

        RetentionDecision decision = RetentionPolicy.Evaluate(candidate, policy, clock);

        Assert.False(decision.IsEligible);
        Assert.False(decision.ExpireRenderedContent);
        Assert.Equal(RetentionEligibilityOutcome.Retained, decision.Outcome);
        Assert.Equal(RetentionBlockReason.NotYetExpired, decision.Reason);
        Assert.True(decision.PreserveMinimalSuppressionFacts);
        Assert.True(decision.PreserveAuditFacts);
        Assert.Equal(Now, decision.EvaluatedAt);
        Assert.Equal(oneTickBeforeCutoff, decision.AnchorTimestamp);
        Assert.Equal(Now - ExplicitTtl, decision.CutoffTimestamp);
    }

    [Fact]
    public void Exactly_At_Cutoff_Is_Eligible_For_Expiry_And_Preserves_Facts()
    {
        var clock = new FixedTimeProvider(Now);
        var policy = new RetentionPolicyInput(ExplicitTtl);
        var exactlyAtCutoff = Now.Subtract(ExplicitTtl);
        var candidate = CreateCandidate(renderedAt: exactlyAtCutoff.AddHours(-1), terminalAt: exactlyAtCutoff);

        RetentionDecision decision = RetentionPolicy.Evaluate(candidate, policy, clock);

        Assert.True(decision.IsEligible);
        Assert.True(decision.ExpireRenderedContent);
        Assert.Equal(RetentionEligibilityOutcome.EligibleForExpiry, decision.Outcome);
        Assert.Equal(RetentionBlockReason.None, decision.Reason);
        Assert.True(decision.PreserveMinimalSuppressionFacts);
        Assert.True(decision.PreserveAuditFacts);
        Assert.Equal(exactlyAtCutoff, decision.AnchorTimestamp);
        Assert.Equal(exactlyAtCutoff, decision.CutoffTimestamp);
    }

    [Fact]
    public void After_Cutoff_Is_Eligible_For_Expiry_For_Settled_Failed_Or_Sent_Record()
    {
        var clock = new FixedTimeProvider(Now);
        var policy = new RetentionPolicyInput(ExplicitTtl);
        var pastCutoff = Now.Subtract(ExplicitTtl).AddMinutes(-5);
        var candidate = CreateCandidate(renderedAt: pastCutoff, dispatchState: OutboxState.Failed);

        RetentionDecision decision = RetentionPolicy.Evaluate(candidate, policy, clock);

        Assert.True(decision.IsEligible);
        Assert.True(decision.ExpireRenderedContent);
        Assert.Equal(RetentionEligibilityOutcome.EligibleForExpiry, decision.Outcome);
        Assert.Equal(RetentionBlockReason.None, decision.Reason);
        Assert.True(decision.PreserveMinimalSuppressionFacts);
        Assert.True(decision.PreserveAuditFacts);
    }

    [Fact]
    public void Missing_Or_Null_Policy_Fails_Closed()
    {
        var clock = new FixedTimeProvider(Now);
        var pastCutoff = Now.Subtract(ExplicitTtl).AddHours(-1);
        var candidate = CreateCandidate(renderedAt: pastCutoff);

        RetentionDecision nullPolicy = RetentionPolicy.Evaluate(candidate, null, clock);
        RetentionDecision missingTtl = RetentionPolicy.Evaluate(candidate, new RetentionPolicyInput(null), clock);

        Assert.All(new[] { nullPolicy, missingTtl }, decision =>
        {
            Assert.False(decision.IsEligible);
            Assert.False(decision.ExpireRenderedContent);
            Assert.Equal(RetentionEligibilityOutcome.Blocked, decision.Outcome);
            Assert.Equal(RetentionBlockReason.MissingPolicy, decision.Reason);
            Assert.True(decision.PreserveMinimalSuppressionFacts);
            Assert.True(decision.PreserveAuditFacts);
        });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-3600)]
    public void Invalid_Ttl_Policy_Fails_Closed(int ttlSeconds)
    {
        var clock = new FixedTimeProvider(Now);
        var pastCutoff = Now.Subtract(ExplicitTtl).AddHours(-1);
        var candidate = CreateCandidate(renderedAt: pastCutoff);
        var policy = new RetentionPolicyInput(TimeSpan.FromSeconds(ttlSeconds));

        RetentionDecision decision = RetentionPolicy.Evaluate(candidate, policy, clock);

        Assert.False(decision.IsEligible);
        Assert.False(decision.ExpireRenderedContent);
        Assert.Equal(RetentionEligibilityOutcome.Blocked, decision.Outcome);
        Assert.Equal(RetentionBlockReason.InvalidPolicy, decision.Reason);
        Assert.True(decision.PreserveMinimalSuppressionFacts);
        Assert.True(decision.PreserveAuditFacts);
    }

    [Fact]
    public void MaxValue_Ttl_Policy_Fails_Closed()
    {
        var clock = new FixedTimeProvider(Now);
        var pastCutoff = Now.Subtract(ExplicitTtl).AddHours(-1);
        var candidate = CreateCandidate(renderedAt: pastCutoff);
        var policy = new RetentionPolicyInput(TimeSpan.MaxValue);

        RetentionDecision decision = RetentionPolicy.Evaluate(candidate, policy, clock);

        Assert.False(decision.IsEligible);
        Assert.False(decision.ExpireRenderedContent);
        Assert.Equal(RetentionEligibilityOutcome.Blocked, decision.Outcome);
        Assert.Equal(RetentionBlockReason.InvalidPolicy, decision.Reason);
    }

    [Fact]
    public void Held_Record_Fails_Closed_Even_When_Past_Cutoff()
    {
        var clock = new FixedTimeProvider(Now);
        var policy = new RetentionPolicyInput(ExplicitTtl);
        var pastCutoff = Now.Subtract(ExplicitTtl).AddDays(-30);

        RetentionDecision flagHold = RetentionPolicy.Evaluate(
            CreateCandidate(renderedAt: pastCutoff, isHeld: true),
            policy,
            clock);
        RetentionDecision reasonHold = RetentionPolicy.Evaluate(
            CreateCandidate(renderedAt: pastCutoff, isHeld: false, holdReason: "legal-hold-case-42"),
            policy,
            clock);

        Assert.All(new[] { flagHold, reasonHold }, decision =>
        {
            Assert.False(decision.IsEligible);
            Assert.False(decision.ExpireRenderedContent);
            Assert.Equal(RetentionEligibilityOutcome.Blocked, decision.Outcome);
            Assert.Equal(RetentionBlockReason.HeldRecord, decision.Reason);
            Assert.True(decision.PreserveMinimalSuppressionFacts);
            Assert.True(decision.PreserveAuditFacts);
        });
    }

    [Theory]
    [InlineData(OutboxState.Pending)]
    [InlineData(OutboxState.InProgress)]
    [InlineData(OutboxState.Unknown)]
    [InlineData(null)]
    public void InFlight_Or_Unsettled_Record_Fails_Closed(OutboxState? state)
    {
        var clock = new FixedTimeProvider(Now);
        var policy = new RetentionPolicyInput(ExplicitTtl);
        var pastCutoff = Now.Subtract(ExplicitTtl).AddDays(-3);
        var candidate = CreateCandidate(renderedAt: pastCutoff, dispatchState: state);

        RetentionDecision decision = RetentionPolicy.Evaluate(candidate, policy, clock);

        Assert.False(decision.IsEligible);
        Assert.False(decision.ExpireRenderedContent);
        Assert.Equal(RetentionEligibilityOutcome.Blocked, decision.Outcome);
        Assert.Equal(RetentionBlockReason.InFlightOrUnsettled, decision.Reason);
        Assert.True(decision.PreserveMinimalSuppressionFacts);
        Assert.True(decision.PreserveAuditFacts);
    }

    [Fact]
    public void Insufficient_Or_Contradictory_Timestamp_Evidence_Fails_Closed()
    {
        var clock = new FixedTimeProvider(Now);
        var policy = new RetentionPolicyInput(ExplicitTtl);
        var pastCutoff = Now.Subtract(ExplicitTtl).AddDays(-2);

        var cases = new[]
        {
            CreateCandidate(renderedAt: null),
            CreateCandidate(renderedAt: default(DateTimeOffset)),
            CreateCandidate(renderedAt: Now.AddMinutes(1)),
            CreateCandidate(renderedAt: pastCutoff, terminalAt: default(DateTimeOffset)),
            CreateCandidate(renderedAt: pastCutoff, terminalAt: pastCutoff.AddMinutes(-1)),
            CreateCandidate(renderedAt: pastCutoff, terminalAt: Now.AddMinutes(1))
        };

        Assert.All(cases, candidate =>
        {
            RetentionDecision decision = RetentionPolicy.Evaluate(candidate, policy, clock);
            Assert.False(decision.IsEligible);
            Assert.False(decision.ExpireRenderedContent);
            Assert.Equal(RetentionEligibilityOutcome.Blocked, decision.Outcome);
            Assert.Equal(RetentionBlockReason.InsufficientTimestampEvidence, decision.Reason);
            Assert.True(decision.PreserveMinimalSuppressionFacts);
            Assert.True(decision.PreserveAuditFacts);
        });
    }

    [Fact]
    public void Suppression_And_Audit_Facts_Are_Preserved_And_Never_Eligible_For_Expiry()
    {
        var clock = new FixedTimeProvider(Now);
        var policy = new RetentionPolicyInput(ExplicitTtl);
        var pastCutoff = Now.Subtract(ExplicitTtl).AddDays(-60);

        RetentionDecision suppression = RetentionPolicy.Evaluate(
            CreateCandidate(renderedAt: pastCutoff, artifactKind: RetentionArtifactKind.SuppressionFact),
            policy,
            clock);
        RetentionDecision audit = RetentionPolicy.Evaluate(
            CreateCandidate(renderedAt: pastCutoff, artifactKind: RetentionArtifactKind.AuditFact),
            policy,
            clock);
        RetentionDecision eventFact = RetentionPolicy.Evaluate(
            CreateCandidate(renderedAt: pastCutoff, artifactKind: RetentionArtifactKind.EventFact),
            policy,
            clock);
        RetentionDecision dedupeFact = RetentionPolicy.Evaluate(
            CreateCandidate(renderedAt: pastCutoff, artifactKind: RetentionArtifactKind.DedupeFact),
            policy,
            clock);

        Assert.False(suppression.IsEligible);
        Assert.False(suppression.ExpireRenderedContent);
        Assert.Equal(RetentionBlockReason.PreservedSuppressionFact, suppression.Reason);
        Assert.True(suppression.PreserveMinimalSuppressionFacts);
        Assert.True(suppression.PreserveEventFacts);
        Assert.True(suppression.PreserveDedupeFacts);
        Assert.True(suppression.PreserveAuditFacts);

        Assert.False(audit.IsEligible);
        Assert.False(audit.ExpireRenderedContent);
        Assert.Equal(RetentionBlockReason.PreservedAuditFact, audit.Reason);
        Assert.True(audit.PreserveMinimalSuppressionFacts);
        Assert.True(audit.PreserveEventFacts);
        Assert.True(audit.PreserveDedupeFacts);
        Assert.True(audit.PreserveAuditFacts);

        Assert.False(eventFact.IsEligible);
        Assert.False(eventFact.ExpireRenderedContent);
        Assert.Equal(RetentionBlockReason.PreservedEventFact, eventFact.Reason);
        Assert.True(eventFact.PreserveEventFacts);

        Assert.False(dedupeFact.IsEligible);
        Assert.False(dedupeFact.ExpireRenderedContent);
        Assert.Equal(RetentionBlockReason.PreservedDedupeFact, dedupeFact.Reason);
        Assert.True(dedupeFact.PreserveDedupeFacts);
    }

    [Fact]
    public void Multi_Recipient_Uses_Last_Settled_Terminal_Timestamp_Under_Seven_Day_Fixture_Policy()
    {
        var clock = new FixedTimeProvider(Now);
        var policy = new RetentionPolicyInput(ExplicitTtl);
        var renderedAt = Now.AddDays(-10);
        var firstSettled = Now.AddDays(-9);
        var lastSettledBeforeCutoff = Now.Subtract(ExplicitTtl).AddMinutes(1);
        var lastSettledAtCutoff = Now.Subtract(ExplicitTtl);

        var retainedCandidate = new RetentionContentCandidate(
            MessageId: Guid.NewGuid(),
            Scope: TestScope(),
            ArtifactKind: RetentionArtifactKind.RenderedContent,
            DispatchState: OutboxState.Sent,
            RenderedAt: renderedAt,
            TerminalAt: null,
            IsHeld: false,
            Recipients: new[]
            {
                new RetentionRecipientSettlement(Guid.NewGuid(), OutboxState.Sent, firstSettled),
                new RetentionRecipientSettlement(Guid.NewGuid(), OutboxState.Failed, lastSettledBeforeCutoff)
            });

        var eligibleCandidate = retainedCandidate with
        {
            Recipients = new[]
            {
                new RetentionRecipientSettlement(Guid.NewGuid(), OutboxState.Sent, firstSettled),
                new RetentionRecipientSettlement(Guid.NewGuid(), OutboxState.Failed, lastSettledAtCutoff)
            }
        };

        RetentionDecision retained = RetentionPolicy.Evaluate(retainedCandidate, policy, clock);
        RetentionDecision eligible = RetentionPolicy.Evaluate(eligibleCandidate, policy, clock);

        Assert.False(retained.IsEligible);
        Assert.Equal(RetentionEligibilityOutcome.Retained, retained.Outcome);
        Assert.Equal(RetentionBlockReason.NotYetExpired, retained.Reason);
        Assert.Equal(lastSettledBeforeCutoff, retained.AnchorTimestamp);

        Assert.True(eligible.IsEligible);
        Assert.True(eligible.ExpireRenderedContent);
        Assert.Equal(RetentionEligibilityOutcome.EligibleForExpiry, eligible.Outcome);
        Assert.Equal(lastSettledAtCutoff, eligible.AnchorTimestamp);
        Assert.True(eligible.PreserveMinimalSuppressionFacts);
        Assert.True(eligible.PreserveEventFacts);
        Assert.True(eligible.PreserveDedupeFacts);
        Assert.True(eligible.PreserveAuditFacts);
    }

    [Fact]
    public void Active_Lease_Or_Retryable_Or_Unsettled_Recipient_Fails_Closed()
    {
        var clock = new FixedTimeProvider(Now);
        var policy = new RetentionPolicyInput(ExplicitTtl);
        var renderedAt = Now.AddDays(-10);
        var settledAt = Now.AddDays(-8);

        var activeCandidateLease = new RetentionContentCandidate(
            MessageId: Guid.NewGuid(),
            Scope: TestScope(),
            ArtifactKind: RetentionArtifactKind.RenderedContent,
            DispatchState: OutboxState.Sent,
            RenderedAt: renderedAt,
            TerminalAt: settledAt,
            IsHeld: false,
            HasActiveLease: true);

        var activeRecipientLease = new RetentionContentCandidate(
            MessageId: Guid.NewGuid(),
            Scope: TestScope(),
            ArtifactKind: RetentionArtifactKind.RenderedContent,
            DispatchState: OutboxState.Sent,
            RenderedAt: renderedAt,
            TerminalAt: null,
            IsHeld: false,
            Recipients: new[]
            {
                new RetentionRecipientSettlement(Guid.NewGuid(), OutboxState.Sent, settledAt),
                new RetentionRecipientSettlement(Guid.NewGuid(), OutboxState.Sent, settledAt, HasActiveLease: true)
            });

        var retryableRecipient = activeRecipientLease with
        {
            Recipients = new[]
            {
                new RetentionRecipientSettlement(Guid.NewGuid(), OutboxState.Sent, settledAt),
                new RetentionRecipientSettlement(Guid.NewGuid(), OutboxState.Failed, settledAt, IsRetryable: true)
            }
        };

        var unsettledRecipient = activeRecipientLease with
        {
            Recipients = new[]
            {
                new RetentionRecipientSettlement(Guid.NewGuid(), OutboxState.Sent, settledAt),
                new RetentionRecipientSettlement(Guid.NewGuid(), OutboxState.Unknown, settledAt)
            }
        };

        var emptyRecipients = activeRecipientLease with { Recipients = Array.Empty<RetentionRecipientSettlement>() };

        Assert.Equal(RetentionBlockReason.ActiveLease, RetentionPolicy.Evaluate(activeCandidateLease, policy, clock).Reason);
        Assert.Equal(RetentionBlockReason.ActiveLease, RetentionPolicy.Evaluate(activeRecipientLease, policy, clock).Reason);
        Assert.Equal(RetentionBlockReason.InFlightOrUnsettled, RetentionPolicy.Evaluate(retryableRecipient, policy, clock).Reason);
        Assert.Equal(RetentionBlockReason.InFlightOrUnsettled, RetentionPolicy.Evaluate(unsettledRecipient, policy, clock).Reason);
        Assert.Equal(RetentionBlockReason.InFlightOrUnsettled, RetentionPolicy.Evaluate(emptyRecipients, policy, clock).Reason);
    }

    [Fact]
    public void Non_Utc_Or_Missing_Recipient_Terminal_Timestamps_Fail_Closed()
    {
        var nonUtcOffset = TimeSpan.FromHours(5.5);
        var utcClock = new FixedTimeProvider(Now);
        var nonUtcClock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 27, 17, 30, 0, nonUtcOffset));
        var policy = new RetentionPolicyInput(ExplicitTtl);
        var pastCutoff = Now.AddDays(-9);

        RetentionDecision nonUtcClockDecision = RetentionPolicy.Evaluate(
            CreateCandidate(renderedAt: pastCutoff),
            policy,
            nonUtcClock);
        RetentionDecision nonUtcRenderedDecision = RetentionPolicy.Evaluate(
            CreateCandidate(renderedAt: new DateTimeOffset(2026, 12, 18, 12, 0, 0, nonUtcOffset)),
            policy,
            utcClock);
        RetentionDecision missingRecipientTerminalDecision = RetentionPolicy.Evaluate(
            new RetentionContentCandidate(
                MessageId: Guid.NewGuid(),
                Scope: TestScope(),
                ArtifactKind: RetentionArtifactKind.RenderedContent,
                DispatchState: OutboxState.Sent,
                RenderedAt: pastCutoff,
                TerminalAt: null,
                IsHeld: false,
                Recipients: new[]
                {
                    new RetentionRecipientSettlement(Guid.NewGuid(), OutboxState.Sent, TerminalAt: null)
                }),
            policy,
            utcClock);

        Assert.All(
            new[] { nonUtcClockDecision, nonUtcRenderedDecision, missingRecipientTerminalDecision },
            decision =>
            {
                Assert.False(decision.IsEligible);
                Assert.Equal(RetentionEligibilityOutcome.Blocked, decision.Outcome);
                Assert.Equal(RetentionBlockReason.InsufficientTimestampEvidence, decision.Reason);
            });
    }

    [Fact]
    public void SelectEligible_Evaluates_Batch_And_Preserves_Order()
    {
        var clock = new FixedTimeProvider(Now);
        var policy = new RetentionPolicyInput(ExplicitTtl);
        var eligible = CreateCandidate(renderedAt: Now.Subtract(ExplicitTtl).AddHours(-1));
        var retained = CreateCandidate(renderedAt: Now.Subtract(ExplicitTtl).AddHours(1));
        var held = CreateCandidate(renderedAt: Now.Subtract(ExplicitTtl).AddDays(-5), isHeld: true);

        IReadOnlyList<RetentionDecision> decisions = RetentionPolicy.SelectEligible(
            new[] { eligible, retained, held },
            policy,
            clock);

        Assert.Equal(3, decisions.Count);
        Assert.True(decisions[0].IsEligible);
        Assert.False(decisions[1].IsEligible);
        Assert.Equal(RetentionBlockReason.NotYetExpired, decisions[1].Reason);
        Assert.False(decisions[2].IsEligible);
        Assert.Equal(RetentionBlockReason.HeldRecord, decisions[2].Reason);
    }
}
