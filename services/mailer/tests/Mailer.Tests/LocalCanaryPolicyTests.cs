using System;
using System.Collections.Generic;
using Mailer.Application.Operations;
using Mailer.Contracts;
using Mailer.Domain.Tenancy;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for <see cref="LocalCanaryPolicy"/>: approved MLR-0009 caps, synthetic
/// <c>.invalid</c> slot allowlist (up to 3 slots), 1 msg/sec rate, 1 msg/slot/scenario, 15-minute
/// expiry, 300-second feedback cutoff, queue-age p95 &gt; 300s for 5m, and all immediate stops.
/// Pure in-memory evaluation driven by a supplied clock; no dispatch, pause, or restart side effects.
/// </summary>
public sealed class LocalCanaryPolicyTests
{
    private static readonly Scope ApprovedScope = Scope.Create(
        TenantId.Create("canary-tenant"),
        AppId.Create("canary-app"),
        StreamId.Create("transactional"));

    private static readonly Scope ForeignScope = Scope.Create(
        TenantId.Create("other-tenant"),
        AppId.Create("canary-app"),
        StreamId.Create("transactional"));

    private static readonly string[] ThreeSlots =
    [
        "slot-1@canary-rehearsal.invalid",
        "slot-2@canary-rehearsal.invalid",
        "slot-3@canary-rehearsal.invalid",
    ];

    private static readonly DateTimeOffset BaseTime = new(2026, 12, 28, 3, 0, 0, TimeSpan.Zero);

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static LocalCanaryConfiguration DefaultConfig(IReadOnlyList<string>? slots = null) =>
        new(
            ApprovedScope: ApprovedScope,
            PinnedRouteId: "route-canary-fake",
            PinnedRouteVersion: "v1",
            ImmutableTemplateId: "tpl-canary-v1",
            SyntheticSlots: slots ?? ThreeSlots);

    private static LocalCanaryMessageObservation ValidMessage(
        string slot,
        DateTimeOffset dispatchedAt,
        string scenario = "s1",
        bool reconciled = true) =>
        new(
            ScenarioId: scenario,
            SlotAddress: slot,
            Scope: ApprovedScope,
            RouteId: "route-canary-fake",
            RouteVersion: "v1",
            TemplateId: "tpl-canary-v1",
            UsesFakeTransport: true,
            IsNonSecurityTransactional: true,
            HasAttachments: false,
            AuthorizationPassed: true,
            SuppressionPassed: true,
            QuotaPassed: true,
            IdempotencyPassed: true,
            RouteExclusivityVerified: true,
            IsDuplicateHandoff: false,
            DispatchedAt: dispatchedAt,
            ExpiresAt: dispatchedAt.AddMinutes(15),
            AcceptedAt: dispatchedAt.AddMilliseconds(50),
            SubmissionOutcome: TransportFactKind.AcceptedByTransport,
            FeedbackOutcome: reconciled ? TransportFactKind.RemoteAccepted : null,
            FeedbackReceivedAt: reconciled ? dispatchedAt.AddSeconds(5) : null,
            FeedbackReconciled: reconciled);

    [Fact]
    public void Approved_Constants_Match_Mlr0009_Decision()
    {
        Assert.Equal(10, LocalCanaryPolicy.MaxMessagesPerRun);
        Assert.Equal(3, LocalCanaryPolicy.MaxSyntheticSlots);
        Assert.Equal(1, LocalCanaryPolicy.MaxMessagesPerSlotPerScenario);
        Assert.Equal(TimeSpan.FromSeconds(1), LocalCanaryPolicy.DefaultMinDispatchInterval);
        Assert.Equal(TimeSpan.FromMinutes(15), LocalCanaryPolicy.DefaultMessageExpiry);
        Assert.Equal(TimeSpan.FromSeconds(300), LocalCanaryPolicy.DefaultFeedbackCutoff);
        Assert.Equal(300d, LocalCanaryPolicy.QueueAgeThresholdSeconds);
        Assert.Equal(TimeSpan.FromMinutes(5), LocalCanaryPolicy.QueueAgeSustainDuration);
    }

    [Fact]
    public void Window_Passes_When_All_Three_Synthetic_Slots_Reconcile_And_No_Stop_Fires()
    {
        var clock = new TestClock(BaseTime.AddSeconds(10));
        var messages = new[]
        {
            ValidMessage(ThreeSlots[0], BaseTime),
            ValidMessage(ThreeSlots[1], BaseTime.AddSeconds(1)),
            ValidMessage(ThreeSlots[2], BaseTime.AddSeconds(2)),
        };

        var decision = LocalCanaryPolicy.Evaluate(
            DefaultConfig(),
            new LocalCanaryWindowObservation(messages),
            clock);

        Assert.True(decision.IsPassed);
        Assert.False(decision.ShouldStop);
        Assert.Equal(LocalCanaryDecisionOutcome.Passed, decision.Outcome);
        Assert.Equal(LocalCanaryStopReason.None, decision.StopReason);
        Assert.Empty(decision.AllStopReasons);
        Assert.Equal(3, decision.ReconciledSlotCount);
        Assert.Equal(3, decision.ConfiguredSlotCount);
        Assert.Equal(3, decision.TotalMessages);
        Assert.Equal(clock.Now, decision.EvaluatedAt);
    }

    [Fact]
    public void Window_Is_Pending_While_Awaiting_Feedback_Before_300s_Cutoff()
    {
        var clock = new TestClock(BaseTime.AddSeconds(299));
        var messages = new[]
        {
            ValidMessage(ThreeSlots[0], BaseTime, reconciled: true),
            ValidMessage(ThreeSlots[1], BaseTime.AddSeconds(1), reconciled: false),
            ValidMessage(ThreeSlots[2], BaseTime.AddSeconds(2), reconciled: false),
        };

        var decision = LocalCanaryPolicy.Evaluate(
            DefaultConfig(),
            new LocalCanaryWindowObservation(messages),
            clock);

        Assert.True(decision.IsPending);
        Assert.False(decision.IsPassed);
        Assert.False(decision.ShouldStop);
        Assert.Equal(LocalCanaryStopReason.None, decision.StopReason);
        Assert.Equal(1, decision.ReconciledSlotCount);
    }

    [Fact]
    public void Missing_Expected_Feedback_At_300_Seconds_Triggers_Immediate_Stop()
    {
        var clock = new TestClock(BaseTime.AddSeconds(302).AddMilliseconds(50));
        var messages = new[]
        {
            ValidMessage(ThreeSlots[0], BaseTime, reconciled: true),
            ValidMessage(ThreeSlots[1], BaseTime.AddSeconds(1), reconciled: true),
            ValidMessage(ThreeSlots[2], BaseTime.AddSeconds(2), reconciled: false),
        };

        var decision = LocalCanaryPolicy.Evaluate(
            DefaultConfig(),
            new LocalCanaryWindowObservation(messages),
            clock);

        Assert.True(decision.ShouldStop);
        Assert.Equal(LocalCanaryStopReason.MissingExpectedFeedback, decision.StopReason);
    }

    [Fact]
    public void More_Than_Three_Configured_Slots_Or_Real_Address_Is_Rejected()
    {
        var clock = new TestClock(BaseTime);
        var tooManySlots = new[]
        {
            "slot-1@canary.invalid",
            "slot-2@canary.invalid",
            "slot-3@canary.invalid",
            "slot-4@canary.invalid",
        };

        var decisionTooMany = LocalCanaryPolicy.Evaluate(
            DefaultConfig(tooManySlots),
            new LocalCanaryWindowObservation(Array.Empty<LocalCanaryMessageObservation>()),
            clock);

        Assert.True(decisionTooMany.ShouldStop);
        Assert.Equal(LocalCanaryStopReason.InvalidConfiguration, decisionTooMany.StopReason);

        var decisionRealAddress = LocalCanaryPolicy.Evaluate(
            DefaultConfig(["user@example.com"]),
            new LocalCanaryWindowObservation(Array.Empty<LocalCanaryMessageObservation>()),
            clock);

        Assert.True(decisionRealAddress.ShouldStop);
        Assert.Equal(LocalCanaryStopReason.InvalidConfiguration, decisionRealAddress.StopReason);
    }

    [Fact]
    public void Exceeding_Ten_Message_Cap_Triggers_Stop()
    {
        var clock = new TestClock(BaseTime.AddSeconds(30));
        var messages = new List<LocalCanaryMessageObservation>();
        for (var i = 0; i < 11; i++)
        {
            messages.Add(ValidMessage(ThreeSlots[i % 3], BaseTime.AddSeconds(i), scenario: $"s{i}"));
        }

        var decision = LocalCanaryPolicy.Evaluate(
            DefaultConfig(),
            new LocalCanaryWindowObservation(messages),
            clock);

        Assert.True(decision.ShouldStop);
        Assert.Contains(LocalCanaryStopReason.MessageCapExceeded, decision.AllStopReasons);
    }

    [Fact]
    public void Exceeding_One_Message_Per_Second_Rate_Triggers_Stop()
    {
        var clock = new TestClock(BaseTime.AddSeconds(5));
        var messages = new[]
        {
            ValidMessage(ThreeSlots[0], BaseTime),
            ValidMessage(ThreeSlots[1], BaseTime.AddMilliseconds(999)),
        };

        var decision = LocalCanaryPolicy.Evaluate(
            DefaultConfig(),
            new LocalCanaryWindowObservation(messages),
            clock);

        Assert.True(decision.ShouldStop);
        Assert.Equal(LocalCanaryStopReason.DispatchRateExceeded, decision.StopReason);
    }

    [Fact]
    public void Exceeding_One_Message_Per_Slot_Per_Scenario_Triggers_Stop()
    {
        var clock = new TestClock(BaseTime.AddSeconds(5));
        var messages = new[]
        {
            ValidMessage(ThreeSlots[0], BaseTime, scenario: "same-scenario"),
            ValidMessage(ThreeSlots[0], BaseTime.AddSeconds(2), scenario: "same-scenario"),
        };

        var decision = LocalCanaryPolicy.Evaluate(
            DefaultConfig(),
            new LocalCanaryWindowObservation(messages),
            clock);

        Assert.True(decision.ShouldStop);
        Assert.Equal(LocalCanaryStopReason.UnauthorizedOrDuplicateHandoff, decision.StopReason);
    }

    [Fact]
    public void Message_Expiry_Above_15_Minutes_Triggers_Stop()
    {
        var clock = new TestClock(BaseTime.AddSeconds(5));
        var msg = ValidMessage(ThreeSlots[0], BaseTime) with
        {
            ExpiresAt = BaseTime.AddMinutes(15).AddSeconds(1),
        };

        var decision = LocalCanaryPolicy.Evaluate(
            DefaultConfig(),
            new LocalCanaryWindowObservation([msg]),
            clock);

        Assert.True(decision.ShouldStop);
        Assert.Equal(LocalCanaryStopReason.MessageExpiryExceeded, decision.StopReason);
    }

    [Theory]
    [InlineData(LocalCanaryStopReason.WrongRecipientOrScope)]
    [InlineData(LocalCanaryStopReason.WrongRouteOrTemplate)]
    [InlineData(LocalCanaryStopReason.SuppressedRecipientHandoff)]
    [InlineData(LocalCanaryStopReason.ScopeLeak)]
    [InlineData(LocalCanaryStopReason.UnexpectedBounceOrComplaint)]
    [InlineData(LocalCanaryStopReason.UnknownOutcome)]
    [InlineData(LocalCanaryStopReason.NewFeedbackDlqEntry)]
    [InlineData(LocalCanaryStopReason.UnverifiedExclusiveDispatch)]
    [InlineData(LocalCanaryStopReason.Sev1OrSev2ThresholdReached)]
    public void Immediate_Stop_Conditions_Fire_As_Defined_In_Mlr0009(LocalCanaryStopReason expected)
    {
        var clock = new TestClock(BaseTime.AddSeconds(10));
        var msg = ValidMessage(ThreeSlots[0], BaseTime);
        var observation = new LocalCanaryWindowObservation([msg]);

        switch (expected)
        {
            case LocalCanaryStopReason.WrongRecipientOrScope:
                observation = new LocalCanaryWindowObservation([msg with { Scope = ForeignScope }]);
                break;
            case LocalCanaryStopReason.WrongRouteOrTemplate:
                observation = new LocalCanaryWindowObservation([msg with { RouteVersion = "v2-unpinned" }]);
                break;
            case LocalCanaryStopReason.SuppressedRecipientHandoff:
                observation = new LocalCanaryWindowObservation([msg with { SuppressionPassed = false }]);
                break;
            case LocalCanaryStopReason.ScopeLeak:
                observation = new LocalCanaryWindowObservation([msg with { HasAttachments = true }]);
                break;
            case LocalCanaryStopReason.UnexpectedBounceOrComplaint:
                observation = new LocalCanaryWindowObservation([msg with { FeedbackOutcome = TransportFactKind.Complaint }]);
                break;
            case LocalCanaryStopReason.UnknownOutcome:
                observation = new LocalCanaryWindowObservation([msg with { SubmissionOutcome = TransportFactKind.Unknown }]);
                break;
            case LocalCanaryStopReason.NewFeedbackDlqEntry:
                observation = new LocalCanaryWindowObservation([msg], NewFeedbackDlqCount: 1);
                break;
            case LocalCanaryStopReason.UnverifiedExclusiveDispatch:
                observation = new LocalCanaryWindowObservation([msg with { RouteExclusivityVerified = false }]);
                break;
            case LocalCanaryStopReason.Sev1OrSev2ThresholdReached:
                observation = new LocalCanaryWindowObservation(
                    [msg],
                    QueueAgeP95Seconds: 301d,
                    QueueAgeAboveThresholdDuration: TimeSpan.FromMinutes(5));
                break;
        }

        var decision = LocalCanaryPolicy.Evaluate(DefaultConfig(), observation, clock);

        Assert.True(decision.ShouldStop);
        Assert.Equal(expected, decision.StopReason);
    }
}
