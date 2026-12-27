using System;
using System.Collections.Generic;
using Mailer.Domain.Messages;
using Mailer.Domain.Tenancy;

namespace Mailer.Application.Privacy;

/// <summary>
/// Kind of persisted artifact being evaluated by <see cref="RetentionPolicy"/>.
/// Only <see cref="RenderedContent"/> may ever become eligible for expiry; suppression and audit
/// facts are always preserved.
/// </summary>
public enum RetentionArtifactKind
{
    RenderedContent = 0,
    SuppressionFact = 1,
    AuditFact = 2,
    EventFact = 3,
    DedupeFact = 4
}

/// <summary>
/// High-level outcome of a pure rendered-content retention evaluation.
/// </summary>
public enum RetentionEligibilityOutcome
{
    /// <summary>The rendered content is past the explicit TTL cutoff and eligible for expiry.</summary>
    EligibleForExpiry = 0,

    /// <summary>The rendered content is still within the explicit TTL window.</summary>
    Retained = 1,

    /// <summary>Fail-closed refusal: missing/invalid policy, hold, in-flight, preserved fact, or insufficient timestamps.</summary>
    Blocked = 2
}

/// <summary>
/// Specific reason code explaining why a candidate was eligible, retained, or blocked.
/// </summary>
public enum RetentionBlockReason
{
    None = 0,
    NotYetExpired = 1,
    MissingPolicy = 2,
    InvalidPolicy = 3,
    HeldRecord = 4,
    InFlightOrUnsettled = 5,
    InsufficientTimestampEvidence = 6,
    PreservedSuppressionFact = 7,
    PreservedAuditFact = 8,
    InvalidArtifactKind = 9,
    PreservedEventFact = 10,
    PreservedDedupeFact = 11,
    ActiveLease = 12
}

/// <summary>
/// Explicit caller-supplied retention policy input. Deliberately has no default production TTL;
/// callers must provide a positive, finite <see cref="RenderedContentTtl"/>.
/// </summary>
public sealed record RetentionPolicyInput(TimeSpan? RenderedContentTtl);

/// <summary>
/// Immutable per-recipient settlement evidence for multi-recipient rendered-content retention evaluation.
/// Every recipient must be in a settled terminal state with a trustworthy UTC <see cref="TerminalAt"/>
/// timestamp, no active lease, and no retryable state.
/// </summary>
public sealed record RetentionRecipientSettlement(
    Guid RecipientId,
    OutboxState? DispatchState,
    DateTimeOffset? TerminalAt,
    bool HasActiveLease = false,
    bool IsRetryable = false);

/// <summary>
/// Immutable candidate record for pure rendered-content retention evaluation.
/// </summary>
public sealed record RetentionContentCandidate(
    Guid MessageId,
    Scope Scope,
    RetentionArtifactKind ArtifactKind,
    OutboxState? DispatchState,
    DateTimeOffset? RenderedAt,
    DateTimeOffset? TerminalAt,
    bool IsHeld,
    string? HoldReason = null,
    bool HasActiveLease = false,
    bool IsRetryable = false,
    IReadOnlyList<RetentionRecipientSettlement>? Recipients = null);

/// <summary>
/// Pure, side-effect-free retention eligibility decision.
/// Minimal suppression, event, dedupe, and audit facts are always marked for preservation.
/// </summary>
public sealed record RetentionDecision(
    Guid MessageId,
    Scope Scope,
    RetentionEligibilityOutcome Outcome,
    RetentionBlockReason Reason,
    bool IsEligible,
    bool ExpireRenderedContent,
    bool PreserveMinimalSuppressionFacts,
    bool PreserveAuditFacts,
    DateTimeOffset EvaluatedAt,
    DateTimeOffset? AnchorTimestamp,
    DateTimeOffset? CutoffTimestamp,
    string AuditReason,
    bool PreserveEventFacts = true,
    bool PreserveDedupeFacts = true);

/// <summary>
/// Pure retention selection policy for expiring rendered content using an explicit caller-supplied
/// TTL and a supplied <see cref="TimeProvider"/> clock.
/// Fails closed on missing or invalid policy, held or in-flight/unsettled records, insufficient
/// timestamp evidence, and preserved suppression or audit facts.
/// Performs no database deletes, host wiring, or default production TTL selection.
/// </summary>
public static class RetentionPolicy
{
    /// <summary>
    /// Evaluates whether a single candidate is eligible for rendered-content expiry at the supplied
    /// clock's current UTC time under the explicit <paramref name="policy"/>.
    /// </summary>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="candidate"/> or <paramref name="clock"/> is null.</exception>
    public static RetentionDecision Evaluate(
        RetentionContentCandidate candidate,
        RetentionPolicyInput? policy,
        TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(clock);

        DateTimeOffset now = clock.GetUtcNow();
        if (now == default || now.Offset != TimeSpan.Zero)
        {
            return Block(
                candidate,
                RetentionBlockReason.InsufficientTimestampEvidence,
                now,
                anchorTimestamp: null,
                cutoffTimestamp: null,
                "retention_blocked reason=invalid_clock_timestamp: supplied clock must return a non-default UTC timestamp.");
        }

        if (policy is null || policy.RenderedContentTtl is null)
        {
            return Block(
                candidate,
                RetentionBlockReason.MissingPolicy,
                now,
                anchorTimestamp: null,
                cutoffTimestamp: null,
                "retention_blocked reason=missing_policy: explicit caller-supplied rendered-content TTL is required.");
        }

        TimeSpan ttl = policy.RenderedContentTtl.Value;
        if (ttl <= TimeSpan.Zero || ttl == TimeSpan.MaxValue || (now - DateTimeOffset.MinValue) < ttl)
        {
            return Block(
                candidate,
                RetentionBlockReason.InvalidPolicy,
                now,
                anchorTimestamp: null,
                cutoffTimestamp: null,
                $"retention_blocked reason=invalid_policy ttl={ttl}: rendered-content TTL must be strictly positive and finite.");
        }

        DateTimeOffset cutoff = now - ttl;

        if (!Enum.IsDefined(candidate.ArtifactKind))
        {
            return Block(
                candidate,
                RetentionBlockReason.InvalidArtifactKind,
                now,
                anchorTimestamp: null,
                cutoffTimestamp: cutoff,
                $"retention_blocked reason=invalid_artifact_kind kind={candidate.ArtifactKind}: unrecognized artifact kind.");
        }

        if (candidate.ArtifactKind == RetentionArtifactKind.SuppressionFact)
        {
            return Block(
                candidate,
                RetentionBlockReason.PreservedSuppressionFact,
                now,
                anchorTimestamp: null,
                cutoffTimestamp: cutoff,
                "retention_blocked reason=preserved_suppression_fact: minimal suppression facts are preserved and never expired.");
        }

        if (candidate.ArtifactKind == RetentionArtifactKind.AuditFact)
        {
            return Block(
                candidate,
                RetentionBlockReason.PreservedAuditFact,
                now,
                anchorTimestamp: null,
                cutoffTimestamp: cutoff,
                "retention_blocked reason=preserved_audit_fact: minimal audit facts are preserved and never expired.");
        }

        if (candidate.ArtifactKind == RetentionArtifactKind.EventFact)
        {
            return Block(
                candidate,
                RetentionBlockReason.PreservedEventFact,
                now,
                anchorTimestamp: null,
                cutoffTimestamp: cutoff,
                "retention_blocked reason=preserved_event_fact: minimal message and delivery event facts are preserved and never expired.");
        }

        if (candidate.ArtifactKind == RetentionArtifactKind.DedupeFact)
        {
            return Block(
                candidate,
                RetentionBlockReason.PreservedDedupeFact,
                now,
                anchorTimestamp: null,
                cutoffTimestamp: cutoff,
                "retention_blocked reason=preserved_dedupe_fact: idempotency, replay, and dedupe facts are preserved and never expired.");
        }

        if (candidate.IsHeld || !string.IsNullOrWhiteSpace(candidate.HoldReason))
        {
            return Block(
                candidate,
                RetentionBlockReason.HeldRecord,
                now,
                anchorTimestamp: null,
                cutoffTimestamp: cutoff,
                $"retention_blocked reason=held_record message_id={candidate.MessageId}: record is under an active hold.");
        }

        if (candidate.HasActiveLease)
        {
            return Block(
                candidate,
                RetentionBlockReason.ActiveLease,
                now,
                anchorTimestamp: null,
                cutoffTimestamp: cutoff,
                $"retention_blocked reason=active_lease message_id={candidate.MessageId}: record has an active dispatch lease.");
        }

        if (candidate.IsRetryable)
        {
            return Block(
                candidate,
                RetentionBlockReason.InFlightOrUnsettled,
                now,
                anchorTimestamp: null,
                cutoffTimestamp: cutoff,
                $"retention_blocked reason=retryable_attempt message_id={candidate.MessageId}: retryable records remain ineligible.");
        }

        if (!IsSettledTerminalState(candidate.DispatchState))
        {
            return Block(
                candidate,
                RetentionBlockReason.InFlightOrUnsettled,
                now,
                anchorTimestamp: null,
                cutoffTimestamp: cutoff,
                $"retention_blocked reason=in_flight_or_unsettled state={candidate.DispatchState?.ToString() ?? "missing"}: only settled terminal records are eligible.");
        }

        if (candidate.RenderedAt is not DateTimeOffset renderedAt || renderedAt == default || renderedAt.Offset != TimeSpan.Zero)
        {
            return Block(
                candidate,
                RetentionBlockReason.InsufficientTimestampEvidence,
                now,
                anchorTimestamp: null,
                cutoffTimestamp: cutoff,
                "retention_blocked reason=invalid_rendered_at: trustworthy UTC rendered timestamp is required.");
        }

        if (renderedAt > now)
        {
            return Block(
                candidate,
                RetentionBlockReason.InsufficientTimestampEvidence,
                now,
                anchorTimestamp: renderedAt,
                cutoffTimestamp: cutoff,
                $"retention_blocked reason=future_rendered_at rendered_at={renderedAt:O} now={now:O}: rendered timestamp cannot be in the future.");
        }

        DateTimeOffset anchor = renderedAt;
        if (candidate.TerminalAt is DateTimeOffset terminalAt)
        {
            RetentionDecision? blocked = ValidateTerminalTimestamp(
                terminalAt, renderedAt, now, candidate, cutoff, "terminal_at");
            if (blocked is not null)
            {
                return blocked;
            }

            if (terminalAt > anchor)
            {
                anchor = terminalAt;
            }
        }

        if (candidate.Recipients is not null)
        {
            if (candidate.Recipients.Count == 0)
            {
                return Block(
                    candidate,
                    RetentionBlockReason.InFlightOrUnsettled,
                    now,
                    anchorTimestamp: null,
                    cutoffTimestamp: cutoff,
                    $"retention_blocked reason=missing_recipient_settlement message_id={candidate.MessageId}: settled status is required for every recipient.");
            }

            foreach (RetentionRecipientSettlement? recipient in candidate.Recipients)
            {
                if (recipient is null)
                {
                    return Block(
                        candidate,
                        RetentionBlockReason.InFlightOrUnsettled,
                        now,
                        anchorTimestamp: null,
                        cutoffTimestamp: cutoff,
                        $"retention_blocked reason=null_recipient_settlement message_id={candidate.MessageId}: recipient settlement evidence cannot be null.");
                }

                if (recipient.RecipientId == Guid.Empty)
                {
                    return Block(
                        candidate,
                        RetentionBlockReason.InsufficientTimestampEvidence,
                        now,
                        anchorTimestamp: null,
                        cutoffTimestamp: cutoff,
                        $"retention_blocked reason=missing_recipient_id message_id={candidate.MessageId}: recipient identifier is required.");
                }

                if (recipient.HasActiveLease)
                {
                    return Block(
                        candidate,
                        RetentionBlockReason.ActiveLease,
                        now,
                        anchorTimestamp: null,
                        cutoffTimestamp: cutoff,
                        $"retention_blocked reason=active_recipient_lease message_id={candidate.MessageId} recipient_id={recipient.RecipientId}: recipient has an active lease.");
                }

                if (recipient.IsRetryable)
                {
                    return Block(
                        candidate,
                        RetentionBlockReason.InFlightOrUnsettled,
                        now,
                        anchorTimestamp: null,
                        cutoffTimestamp: cutoff,
                        $"retention_blocked reason=retryable_recipient message_id={candidate.MessageId} recipient_id={recipient.RecipientId}: retryable recipient keeps payload ineligible.");
                }

                if (!IsSettledTerminalState(recipient.DispatchState))
                {
                    return Block(
                        candidate,
                        RetentionBlockReason.InFlightOrUnsettled,
                        now,
                        anchorTimestamp: null,
                        cutoffTimestamp: cutoff,
                        $"retention_blocked reason=unsettled_recipient message_id={candidate.MessageId} recipient_id={recipient.RecipientId} state={recipient.DispatchState?.ToString() ?? "missing"}: every recipient must be settled.");
                }

                if (recipient.TerminalAt is not DateTimeOffset recipientTerminalAt)
                {
                    return Block(
                        candidate,
                        RetentionBlockReason.InsufficientTimestampEvidence,
                        now,
                        anchorTimestamp: null,
                        cutoffTimestamp: cutoff,
                        $"retention_blocked reason=missing_recipient_terminal_at message_id={candidate.MessageId} recipient_id={recipient.RecipientId}: settled terminal timestamp is required for every recipient.");
                }

                RetentionDecision? blocked = ValidateTerminalTimestamp(
                    recipientTerminalAt, renderedAt, now, candidate, cutoff, $"recipient_terminal_at({recipient.RecipientId})");
                if (blocked is not null)
                {
                    return blocked;
                }

                if (recipientTerminalAt > anchor)
                {
                    anchor = recipientTerminalAt;
                }
            }
        }

        if (anchor <= cutoff)
        {
            return new RetentionDecision(
                MessageId: candidate.MessageId,
                Scope: candidate.Scope,
                Outcome: RetentionEligibilityOutcome.EligibleForExpiry,
                Reason: RetentionBlockReason.None,
                IsEligible: true,
                ExpireRenderedContent: true,
                PreserveMinimalSuppressionFacts: true,
                PreserveAuditFacts: true,
                EvaluatedAt: now,
                AnchorTimestamp: anchor,
                CutoffTimestamp: cutoff,
                AuditReason: $"retention_eligible message_id={candidate.MessageId} anchor={anchor:O} cutoff={cutoff:O} ttl={ttl}: rendered content reached explicit TTL cutoff; suppression, event, dedupe, and audit facts preserved.",
                PreserveEventFacts: true,
                PreserveDedupeFacts: true);
        }

        return new RetentionDecision(
            MessageId: candidate.MessageId,
            Scope: candidate.Scope,
            Outcome: RetentionEligibilityOutcome.Retained,
            Reason: RetentionBlockReason.NotYetExpired,
            IsEligible: false,
            ExpireRenderedContent: false,
            PreserveMinimalSuppressionFacts: true,
            PreserveAuditFacts: true,
            EvaluatedAt: now,
            AnchorTimestamp: anchor,
            CutoffTimestamp: cutoff,
            AuditReason: $"retention_retained message_id={candidate.MessageId} anchor={anchor:O} cutoff={cutoff:O} ttl={ttl}: rendered content is still within explicit TTL window.",
            PreserveEventFacts: true,
            PreserveDedupeFacts: true);
    }

    private static bool IsSettledTerminalState(OutboxState? dispatchState) =>
        dispatchState is OutboxState state
        && Enum.IsDefined(state)
        && state is OutboxState.Sent or OutboxState.Failed;

    private static RetentionDecision? ValidateTerminalTimestamp(
        DateTimeOffset terminalAt,
        DateTimeOffset renderedAt,
        DateTimeOffset now,
        RetentionContentCandidate candidate,
        DateTimeOffset cutoff,
        string label)
    {
        if (terminalAt == default || terminalAt.Offset != TimeSpan.Zero)
        {
            return Block(
                candidate,
                RetentionBlockReason.InsufficientTimestampEvidence,
                now,
                anchorTimestamp: null,
                cutoffTimestamp: cutoff,
                $"retention_blocked reason=invalid_{label}: trustworthy UTC terminal timestamp is required.");
        }

        if (terminalAt < renderedAt)
        {
            return Block(
                candidate,
                RetentionBlockReason.InsufficientTimestampEvidence,
                now,
                anchorTimestamp: terminalAt,
                cutoffTimestamp: cutoff,
                $"retention_blocked reason=contradictory_timestamps field={label} rendered_at={renderedAt:O} terminal_at={terminalAt:O}: terminal timestamp precedes render timestamp.");
        }

        if (terminalAt > now)
        {
            return Block(
                candidate,
                RetentionBlockReason.InsufficientTimestampEvidence,
                now,
                anchorTimestamp: terminalAt,
                cutoffTimestamp: cutoff,
                $"retention_blocked reason=future_terminal_at field={label} terminal_at={terminalAt:O} now={now:O}: terminal timestamp cannot be in the future.");
        }

        return null;
    }

    /// <summary>
    /// Evaluates a sequence of candidates without side effects and returns one decision per
    /// non-null candidate in input order.
    /// </summary>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="candidates"/> or <paramref name="clock"/> is null.</exception>
    public static IReadOnlyList<RetentionDecision> SelectEligible(
        IEnumerable<RetentionContentCandidate> candidates,
        RetentionPolicyInput? policy,
        TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(clock);

        var decisions = new List<RetentionDecision>();
        foreach (RetentionContentCandidate candidate in candidates)
        {
            if (candidate is null)
            {
                throw new ArgumentException("Retention candidate collection must not contain null entries.", nameof(candidates));
            }

            decisions.Add(Evaluate(candidate, policy, clock));
        }

        return decisions;
    }

    private static RetentionDecision Block(
        RetentionContentCandidate candidate,
        RetentionBlockReason reason,
        DateTimeOffset evaluatedAt,
        DateTimeOffset? anchorTimestamp,
        DateTimeOffset? cutoffTimestamp,
        string auditReason) =>
        new(
            MessageId: candidate.MessageId,
            Scope: candidate.Scope,
            Outcome: RetentionEligibilityOutcome.Blocked,
            Reason: reason,
            IsEligible: false,
            ExpireRenderedContent: false,
            PreserveMinimalSuppressionFacts: true,
            PreserveAuditFacts: true,
            EvaluatedAt: evaluatedAt,
            AnchorTimestamp: anchorTimestamp,
            CutoffTimestamp: cutoffTimestamp,
            AuditReason: auditReason,
            PreserveEventFacts: true,
            PreserveDedupeFacts: true);
}
