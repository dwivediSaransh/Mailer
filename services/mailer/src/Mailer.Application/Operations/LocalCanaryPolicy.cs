using System;
using System.Collections.Generic;
using System.Linq;
using Mailer.Contracts;
using Mailer.Domain.Tenancy;

namespace Mailer.Application.Operations;

/// <summary>
/// High-level outcome of evaluating a local canary rehearsal window against the approved
/// MLR-0009 safety rules.
/// </summary>
public enum LocalCanaryDecisionOutcome
{
    /// <summary>No stop condition has fired, but one or more configured synthetic slots have not yet reconciled.</summary>
    Pending = 0,

    /// <summary>Every configured synthetic slot reconciled cleanly and no stop condition fired.</summary>
    Passed = 1,

    /// <summary>An immediate stop condition, cap violation, or invalid safety configuration fired.</summary>
    Stopped = 2,
}

/// <summary>
/// Specific reason a local canary rehearsal window was stopped, matching MLR-0009.
/// </summary>
public enum LocalCanaryStopReason
{
    None = 0,
    InvalidConfiguration = 1,
    WrongRecipientOrScope = 2,
    WrongRouteOrTemplate = 3,
    UnauthorizedOrDuplicateHandoff = 4,
    SuppressedRecipientHandoff = 5,
    ScopeLeak = 6,
    UnexpectedBounceOrComplaint = 7,
    UnknownOutcome = 8,
    NewFeedbackDlqEntry = 9,
    UnverifiedExclusiveDispatch = 10,
    MissingExpectedFeedback = 11,
    Sev1OrSev2ThresholdReached = 12,
    MessageCapExceeded = 13,
    DispatchRateExceeded = 14,
    MessageExpiryExceeded = 15,
}

/// <summary>
/// Approved configuration for a local canary rehearsal window.
/// Enforces the MLR-0009 boundaries: one synthetic non-security transactional route on one test
/// tenant/stream, pinned route version, immutable template, fake transport, and up to three
/// synthetic <c>.invalid</c> slots.
/// </summary>
public sealed record LocalCanaryConfiguration(
    Scope ApprovedScope,
    string PinnedRouteId,
    string PinnedRouteVersion,
    string ImmutableTemplateId,
    IReadOnlyList<string> SyntheticSlots,
    bool UsesFakeTransport = true,
    bool IsNonSecurityTransactional = true,
    bool HasAttachments = false,
    int MaxMessages = LocalCanaryPolicy.MaxMessagesPerRun,
    TimeSpan? MinDispatchInterval = null,
    TimeSpan? MessageExpiry = null,
    TimeSpan? FeedbackCutoff = null);

/// <summary>
/// Synthetic observation of one canary message within the rehearsal window.
/// </summary>
public sealed record LocalCanaryMessageObservation(
    string ScenarioId,
    string SlotAddress,
    Scope Scope,
    string RouteId,
    string RouteVersion,
    string TemplateId,
    bool UsesFakeTransport,
    bool IsNonSecurityTransactional,
    bool HasAttachments,
    bool AuthorizationPassed,
    bool SuppressionPassed,
    bool QuotaPassed,
    bool IdempotencyPassed,
    bool RouteExclusivityVerified,
    bool IsDuplicateHandoff,
    DateTimeOffset DispatchedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? AcceptedAt = null,
    TransportFactKind? SubmissionOutcome = null,
    TransportFactKind? FeedbackOutcome = null,
    DateTimeOffset? FeedbackReceivedAt = null,
    bool FeedbackReconciled = false);

/// <summary>
/// Synthetic window-level observations (feedback DLQ, queue-age p95, Sev-1/Sev-2 thresholds, and
/// individual message observations) evaluated by <see cref="LocalCanaryPolicy"/>.
/// </summary>
public sealed record LocalCanaryWindowObservation(
    IReadOnlyList<LocalCanaryMessageObservation> Messages,
    int NewFeedbackDlqCount = 0,
    double? QueueAgeP95Seconds = null,
    TimeSpan? QueueAgeAboveThresholdDuration = null,
    bool Sev1OrSev2ThresholdReached = false,
    bool ScopeLeakDetected = false);

/// <summary>
/// Pure, side-effect-free decision returned to fixture callers without dispatching, pausing, or
/// restarting anything.
/// </summary>
public sealed record LocalCanaryDecision(
    LocalCanaryDecisionOutcome Outcome,
    LocalCanaryStopReason StopReason,
    IReadOnlyList<LocalCanaryStopReason> AllStopReasons,
    int TotalMessages,
    int ReconciledSlotCount,
    int ConfiguredSlotCount,
    DateTimeOffset EvaluatedAt,
    string Summary)
{
    public bool ShouldStop => Outcome == LocalCanaryDecisionOutcome.Stopped;
    public bool IsPassed => Outcome == LocalCanaryDecisionOutcome.Passed;
    public bool IsPending => Outcome == LocalCanaryDecisionOutcome.Pending;
}

/// <summary>
/// Pure evaluator for the approved MLR-0009 local canary safety rules, driven by a supplied
/// <see cref="TimeProvider"/> clock and synthetic observations.
/// </summary>
public static class LocalCanaryPolicy
{
    public const int MaxMessagesPerRun = 10;
    public const int MaxSyntheticSlots = 3;
    public const int MaxMessagesPerSlotPerScenario = 1;
    public static readonly TimeSpan DefaultMinDispatchInterval = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan DefaultMessageExpiry = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan DefaultFeedbackCutoff = TimeSpan.FromSeconds(300);
    public const double QueueAgeThresholdSeconds = 300d;
    public static readonly TimeSpan QueueAgeSustainDuration = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Evaluates the local canary window at <paramref name="clock"/>.<c>GetUtcNow()</c>.
    /// Performs no I/O and never dispatches, pauses, or restarts any route or worker.
    /// </summary>
    public static LocalCanaryDecision Evaluate(
        LocalCanaryConfiguration configuration,
        LocalCanaryWindowObservation observation,
        TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(observation);
        ArgumentNullException.ThrowIfNull(clock);

        var now = clock.GetUtcNow();
        var reasons = new List<LocalCanaryStopReason>();

        var configuredSlots = NormalizeSlots(configuration.SyntheticSlots);
        var minInterval = configuration.MinDispatchInterval ?? DefaultMinDispatchInterval;
        var messageExpiry = configuration.MessageExpiry ?? DefaultMessageExpiry;
        var feedbackCutoff = configuration.FeedbackCutoff ?? DefaultFeedbackCutoff;

        if (!IsConfigurationValid(configuration, configuredSlots, minInterval, messageExpiry, feedbackCutoff))
        {
            AddReason(reasons, LocalCanaryStopReason.InvalidConfiguration);
        }

        if (observation.ScopeLeakDetected)
        {
            AddReason(reasons, LocalCanaryStopReason.ScopeLeak);
        }

        if (observation.NewFeedbackDlqCount > 0)
        {
            AddReason(reasons, LocalCanaryStopReason.NewFeedbackDlqEntry);
        }

        if (observation.Sev1OrSev2ThresholdReached
            || (observation.QueueAgeP95Seconds is > QueueAgeThresholdSeconds
                && observation.QueueAgeAboveThresholdDuration is TimeSpan sustain
                && sustain >= QueueAgeSustainDuration))
        {
            AddReason(reasons, LocalCanaryStopReason.Sev1OrSev2ThresholdReached);
        }

        var messages = observation.Messages ?? Array.Empty<LocalCanaryMessageObservation>();
        var effectiveMaxMessages = Math.Min(configuration.MaxMessages, MaxMessagesPerRun);
        if (messages.Count > effectiveMaxMessages)
        {
            AddReason(reasons, LocalCanaryStopReason.MessageCapExceeded);
        }

        var allowlist = new HashSet<string>(configuredSlots, StringComparer.OrdinalIgnoreCase);
        var slotScenarioCounts = new Dictionary<(string Slot, string Scenario), int>();
        var reconciledSlots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        DateTimeOffset? previousDispatch = null;

        foreach (var message in messages.OrderBy(m => m.DispatchedAt))
        {
            if (message is null)
            {
                AddReason(reasons, LocalCanaryStopReason.InvalidConfiguration);
                continue;
            }

            var slot = (message.SlotAddress ?? string.Empty).Trim();
            var scenario = (message.ScenarioId ?? string.Empty).Trim();

            if (!IsSyntheticInvalidAddress(slot)
                || !allowlist.Contains(slot)
                || !message.Scope.Equals(configuration.ApprovedScope))
            {
                AddReason(reasons, LocalCanaryStopReason.WrongRecipientOrScope);
            }

            if (!string.Equals(message.RouteId, configuration.PinnedRouteId, StringComparison.Ordinal)
                || !string.Equals(message.RouteVersion, configuration.PinnedRouteVersion, StringComparison.Ordinal)
                || !string.Equals(message.TemplateId, configuration.ImmutableTemplateId, StringComparison.Ordinal))
            {
                AddReason(reasons, LocalCanaryStopReason.WrongRouteOrTemplate);
            }

            if (!message.UsesFakeTransport
                || !message.IsNonSecurityTransactional
                || message.HasAttachments)
            {
                AddReason(reasons, LocalCanaryStopReason.ScopeLeak);
            }

            if (!message.SuppressionPassed)
            {
                AddReason(reasons, LocalCanaryStopReason.SuppressedRecipientHandoff);
            }

            if (!message.AuthorizationPassed
                || !message.QuotaPassed
                || !message.IdempotencyPassed
                || message.IsDuplicateHandoff)
            {
                AddReason(reasons, LocalCanaryStopReason.UnauthorizedOrDuplicateHandoff);
            }

            if (slot.Length > 0 && scenario.Length > 0)
            {
                var key = (slot.ToLowerInvariant(), scenario.ToLowerInvariant());
                slotScenarioCounts.TryGetValue(key, out var count);
                count++;
                slotScenarioCounts[key] = count;
                if (count > MaxMessagesPerSlotPerScenario)
                {
                    AddReason(reasons, LocalCanaryStopReason.UnauthorizedOrDuplicateHandoff);
                }
            }
            else
            {
                AddReason(reasons, LocalCanaryStopReason.UnauthorizedOrDuplicateHandoff);
            }

            if (!message.RouteExclusivityVerified)
            {
                AddReason(reasons, LocalCanaryStopReason.UnverifiedExclusiveDispatch);
            }

            if (previousDispatch is DateTimeOffset prev
                && (message.DispatchedAt - prev) < minInterval)
            {
                AddReason(reasons, LocalCanaryStopReason.DispatchRateExceeded);
            }
            previousDispatch = message.DispatchedAt;

            var ttl = message.ExpiresAt - message.DispatchedAt;
            if (ttl <= TimeSpan.Zero || ttl > messageExpiry)
            {
                AddReason(reasons, LocalCanaryStopReason.MessageExpiryExceeded);
            }

            if (message.SubmissionOutcome == TransportFactKind.Unknown
                || message.FeedbackOutcome == TransportFactKind.Unknown)
            {
                AddReason(reasons, LocalCanaryStopReason.UnknownOutcome);
            }

            if (message.FeedbackOutcome is TransportFactKind.Bounce or TransportFactKind.Complaint
                || message.SubmissionOutcome == TransportFactKind.NotAcceptedPermanent)
            {
                AddReason(reasons, LocalCanaryStopReason.UnexpectedBounceOrComplaint);
            }

            if (message.AcceptedAt is DateTimeOffset acceptedAt
                && !message.FeedbackReconciled
                && (now - acceptedAt) >= feedbackCutoff)
            {
                AddReason(reasons, LocalCanaryStopReason.MissingExpectedFeedback);
            }

            if (message.FeedbackReconciled && allowlist.Contains(slot))
            {
                reconciledSlots.Add(slot);
            }
        }

        LocalCanaryDecisionOutcome outcome;
        var primaryReason = reasons.Count > 0 ? reasons[0] : LocalCanaryStopReason.None;

        if (reasons.Count > 0)
        {
            outcome = LocalCanaryDecisionOutcome.Stopped;
        }
        else if (configuredSlots.Count > 0 && reconciledSlots.Count == configuredSlots.Count)
        {
            outcome = LocalCanaryDecisionOutcome.Passed;
        }
        else
        {
            outcome = LocalCanaryDecisionOutcome.Pending;
        }

        var summary = $"canary_decision outcome={outcome} stop_reason={primaryReason} " +
                      $"messages={messages.Count}/{effectiveMaxMessages} " +
                      $"reconciled_slots={reconciledSlots.Count}/{configuredSlots.Count}";

        return new LocalCanaryDecision(
            Outcome: outcome,
            StopReason: primaryReason,
            AllStopReasons: reasons,
            TotalMessages: messages.Count,
            ReconciledSlotCount: reconciledSlots.Count,
            ConfiguredSlotCount: configuredSlots.Count,
            EvaluatedAt: now,
            Summary: summary);
    }

    private static List<string> NormalizeSlots(IReadOnlyList<string>? slots)
    {
        if (slots is null)
        {
            return [];
        }

        var result = new List<string>(slots.Count);
        foreach (var slot in slots)
        {
            result.Add((slot ?? string.Empty).Trim());
        }

        return result;
    }

    private static bool IsConfigurationValid(
        LocalCanaryConfiguration config,
        List<string> slots,
        TimeSpan minInterval,
        TimeSpan messageExpiry,
        TimeSpan feedbackCutoff)
    {
        if (string.IsNullOrWhiteSpace(config.PinnedRouteId)
            || string.IsNullOrWhiteSpace(config.PinnedRouteVersion)
            || string.IsNullOrWhiteSpace(config.ImmutableTemplateId))
        {
            return false;
        }

        if (!config.UsesFakeTransport || !config.IsNonSecurityTransactional || config.HasAttachments)
        {
            return false;
        }

        if (config.MaxMessages <= 0 || config.MaxMessages > MaxMessagesPerRun)
        {
            return false;
        }

        if (minInterval < DefaultMinDispatchInterval)
        {
            return false;
        }

        if (messageExpiry <= TimeSpan.Zero || messageExpiry > DefaultMessageExpiry)
        {
            return false;
        }

        if (feedbackCutoff <= TimeSpan.Zero || feedbackCutoff > DefaultFeedbackCutoff)
        {
            return false;
        }

        if (slots.Count == 0 || slots.Count > MaxSyntheticSlots)
        {
            return false;
        }

        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var slot in slots)
        {
            if (!IsSyntheticInvalidAddress(slot) || !unique.Add(slot))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsSyntheticInvalidAddress(string address)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return false;
        }

        var atIndex = address.IndexOf('@');
        if (atIndex <= 0 || atIndex != address.LastIndexOf('@') || atIndex == address.Length - 1)
        {
            return false;
        }

        return address.EndsWith(".invalid", StringComparison.OrdinalIgnoreCase);
    }

    private static void AddReason(List<LocalCanaryStopReason> reasons, LocalCanaryStopReason reason)
    {
        if (!reasons.Contains(reason))
        {
            reasons.Add(reason);
        }
    }
}
