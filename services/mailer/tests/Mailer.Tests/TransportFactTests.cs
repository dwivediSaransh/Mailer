using System;
using System.Text.Json;
using Mailer.Contracts;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused contract tests for normalized transport facts: trusted instance/attempt correlation,
/// dedupe, separate occurrence/observation time, quarantine handling and redacted diagnostics.
/// Local fixture evidence only; no live provider, SES or real recipient is used.
/// </summary>
public sealed class TransportFactTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly DateTimeOffset OccurredAt = DateTimeOffset.Parse(
        "2026-12-19T16:00:00Z",
        null,
        System.Globalization.DateTimeStyles.RoundtripKind);

    private static readonly DateTimeOffset ObservedAt = DateTimeOffset.Parse(
        "2026-12-19T16:00:03Z",
        null,
        System.Globalization.DateTimeStyles.RoundtripKind);

    [Fact]
    public void Accepted_submission_fact_carries_trusted_correlation_and_separate_times()
    {
        DeliveryEvent deliveryEvent = AcceptedSubmissionEvent();
        TransportFact fact = TransportFactFactory.Create(deliveryEvent, "ses-instance-1");

        Assert.Equal(TransportFactKind.AcceptedByTransport, fact.Kind);
        Assert.Equal("tenant_vision", fact.TenantId);
        Assert.Equal("msg_01J8Z3K4Q5R6S7T8V9W0X1Y2", fact.MessageId);
        Assert.Equal("rcp_01J8Z3K4Q5R6S7T8V9W0X1Y2", fact.RecipientId);
        Assert.Equal("atm_01J8Z3K4Q5R6S7T8V9W0X1Y2", fact.AttemptId);
        Assert.Equal("route_v1", fact.RouteVersionId);
        Assert.Equal("ses-instance-1", fact.TransportInstanceId);
        Assert.Equal("server:local-worker", fact.SourceNamespace);
        Assert.Equal("srv_001", fact.SourceEventId);
        Assert.Equal(OccurredAt, fact.OccurredAt);
        Assert.Equal(ObservedAt, fact.ObservedAt);
        Assert.NotEqual(OccurredAt, fact.ObservedAt);
        Assert.False(fact.Quarantined);
        Assert.Null(fact.QuarantineReason);
        Assert.Null(fact.RedactedDiagnostic);
        Assert.True(TransportFactInvariants.IsAppliedFact(fact));

        Assert.Equal(64, fact.FactId.Length);
        Assert.Matches("^[0-9a-f]{64}$", fact.FactId);
        Assert.Equal(
            TransportFactId.Create(KeyOf(fact)),
            fact.FactId);

        string json = JsonSerializer.Serialize(fact, JsonOptions);
        TransportFact roundTripped = JsonSerializer.Deserialize<TransportFact>(json, JsonOptions)!;

        Assert.Equal(fact, roundTripped);
        Assert.Equal(fact.FactId, roundTripped.FactId);
        Assert.Equal(OccurredAt, roundTripped.OccurredAt);
        Assert.Equal(ObservedAt, roundTripped.ObservedAt);
    }

    [Fact]
    public void Diagnostics_are_redacted_bounded_and_never_reveal_secret_material()
    {
        const string raw =
            "SES rejected: Bearer AQdSESrawtokenvalue123 password=hunter2 api_key=sk_live_abc123 token=xyz987";

        string? redacted = TransportFactDiagnostics.Redact(raw);

        Assert.NotNull(redacted);
        Assert.DoesNotContain("AQdSESrawtokenvalue123", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("sk_live_abc123", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("xyz987", redacted, StringComparison.Ordinal);
        Assert.Contains("[redacted]", redacted, StringComparison.Ordinal);
        Assert.Contains("password=[redacted]", redacted, StringComparison.Ordinal);
        foreach (char character in redacted)
        {
            Assert.False(char.IsControl(character));
        }

        Assert.Null(TransportFactDiagnostics.Redact(null));
        Assert.Null(TransportFactDiagnostics.Redact("   "));

        string bounded = TransportFactDiagnostics.Redact(new string('x', 2000))!;
        Assert.Equal(TransportFactDiagnostics.MaxDiagnosticLength, bounded.Length);
        Assert.EndsWith(" [truncated]", bounded, StringComparison.Ordinal);

        string withControl = TransportFactDiagnostics.Redact("bad\u001b\u0000text")!;
        foreach (char character in withControl)
        {
            Assert.False(char.IsControl(character));
        }
    }

    [Fact]
    public void Quarantined_unmatched_fact_has_no_attempt_correlation_and_is_evidence_only()
    {
        DeliveryEvent quarantined = QuarantinedBounceEvent();
        TransportFact fact = TransportFactFactory.Create(quarantined, "provider-feedback-instance-1");

        Assert.Equal(TransportFactKind.Bounce, fact.Kind);
        Assert.True(fact.Quarantined);
        Assert.Equal(DeliveryQuarantineReasons.UnmatchedCorrelation, fact.QuarantineReason);
        Assert.Null(fact.AttemptId);
        Assert.False(TransportFactInvariants.IsAppliedFact(fact));

        var deduplicator = new TransportFactDeduplicator();
        Assert.True(deduplicator.TryAdd(fact));
        Assert.False(deduplicator.TryAdd(TransportFactFactory.Create(
            quarantined with { EventId = "evt_quarantine_002" },
            "provider-feedback-instance-1")));
        Assert.Equal(1, deduplicator.Count);

        string json = JsonSerializer.Serialize(fact, JsonOptions);
        TransportFact roundTripped = JsonSerializer.Deserialize<TransportFact>(json, JsonOptions)!;
        Assert.Equal(fact, roundTripped);
        Assert.Null(roundTripped.AttemptId);
    }

    [Fact]
    public void Dedupe_uses_trusted_correlation_and_source_identity()
    {
        DeliveryEvent baseEvent = AcceptedSubmissionEvent();
        var deduplicator = new TransportFactDeduplicator();

        TransportFact first = TransportFactFactory.Create(baseEvent, "ses-instance-1");
        Assert.True(deduplicator.TryAdd(first));

        Assert.False(deduplicator.TryAdd(TransportFactFactory.Create(baseEvent, "ses-instance-1")));
        Assert.False(deduplicator.TryAdd(TransportFactFactory.Create(
            baseEvent with { EventId = "evt_other" },
            "ses-instance-1")));
        Assert.Equal(1, deduplicator.Count);

        Assert.True(deduplicator.TryAdd(TransportFactFactory.Create(
            baseEvent with { AttemptId = "atm_002" },
            "ses-instance-1")));
        Assert.True(deduplicator.TryAdd(TransportFactFactory.Create(
            baseEvent with { SourceNamespace = "server:other-worker" },
            "ses-instance-1")));
        Assert.True(deduplicator.TryAdd(TransportFactFactory.Create(
            baseEvent with { TenantId = "tenant_other" },
            "ses-instance-1")));
        Assert.True(deduplicator.TryAdd(TransportFactFactory.Create(
            baseEvent with { RouteVersionId = "route_v2" },
            "ses-instance-1")));
        Assert.Equal(5, deduplicator.Count);

        Assert.Throws<ArgumentException>(() => deduplicator.TryAdd(first with { FactId = new string('b', 64) }));
    }

    [Fact]
    public void Queue_lifecycle_events_are_not_transport_facts()
    {
        DeliveryEvent queued = AcceptedSubmissionEvent() with
        {
            Type = DeliveryEventType.Queued,
            AttemptId = null
        };
        DeliveryEvent leased = AcceptedSubmissionEvent() with
        {
            Type = DeliveryEventType.Leased,
            AttemptId = null
        };

        Assert.Null(TransportFactKinds.FromEvent(DeliveryEventType.Queued));
        Assert.Null(TransportFactKinds.FromEvent(DeliveryEventType.Leased));

        Assert.Throws<ArgumentException>(() => TransportFactFactory.Create(queued, "ses-instance-1"));
        Assert.Throws<ArgumentException>(() => TransportFactFactory.Create(leased, "ses-instance-1"));
    }

    [Fact]
    public void Remote_kinds_require_remote_provenance_and_submission_kinds_require_local_observation()
    {
        TransportFact remote = TransportFactFactory.Create(RemoteAcceptedEvent(), "provider-instance-1");
        Assert.Equal(TransportFactKind.RemoteAccepted, remote.Kind);
        Assert.Equal("atm_01J8Z3K4Q5R6S7T8V9W0X1Y2", remote.AttemptId);
        Assert.True(TransportFactInvariants.IsAppliedFact(remote));

        DeliveryEvent localClaim = AcceptedSubmissionEvent() with
        {
            ProvenanceClass = DeliveryProvenanceClass.TransportRemote
        };
        Assert.Throws<ArgumentException>(() => TransportFactFactory.Create(localClaim, "ses-instance-1"));
    }

    [Fact]
    public void Malformed_events_and_inconsistent_facts_are_rejected()
    {
        DeliveryEvent earlierObservation = AcceptedSubmissionEvent() with { ObservedAt = OccurredAt.AddMinutes(-1) };
        Assert.Throws<ArgumentException>(() => TransportFactFactory.Create(earlierObservation, "ses-instance-1"));

        DeliveryEvent quarantinedWithoutReason = AcceptedSubmissionEvent() with
        {
            Quarantined = true,
            QuarantineReason = null
        };
        Assert.Throws<ArgumentException>(() => TransportFactFactory.Create(quarantinedWithoutReason, "ses-instance-1"));

        DeliveryEvent submissionWithoutAttempt = AcceptedSubmissionEvent() with { AttemptId = null };
        Assert.Throws<ArgumentException>(() => TransportFactFactory.Create(submissionWithoutAttempt, "ses-instance-1"));

        DeliveryEvent withoutTransportInstance = AcceptedSubmissionEvent();
        Assert.Throws<ArgumentException>(
            () => TransportFactFactory.Create(withoutTransportInstance, "  "));

        TransportFact fact = TransportFactFactory.Create(AcceptedSubmissionEvent(), "ses-instance-1");
        Assert.Throws<ArgumentException>(() => TransportFactInvariants.Validate(fact with { FactId = new string('c', 64) }));
        Assert.Throws<ArgumentException>(() => TransportFactInvariants.Validate(fact with { ObservedAt = OccurredAt.AddDays(-1) }));
        Assert.Throws<ArgumentException>(() => TransportFactInvariants.Validate(fact with { Quarantined = true, QuarantineReason = null }));
        Assert.Throws<ArgumentException>(() => TransportFactInvariants.Validate(fact with { AttemptId = null }));
    }

    [Fact]
    public void Fact_id_is_deterministic_and_diagnostic_is_not_part_of_correlation()
    {
        DeliveryEvent deliveryEvent = AcceptedSubmissionEvent();
        string first = TransportFactFactory.Create(deliveryEvent, "ses-instance-1").FactId;
        string second = TransportFactFactory.Create(deliveryEvent, "ses-instance-1").FactId;
        string differentDiagnostic = TransportFactFactory.Create(
            deliveryEvent,
            "ses-instance-1",
            "raw diagnostic with password=hunter2").FactId;
        string differentSourceEvent = TransportFactFactory.Create(
            deliveryEvent with { SourceEventId = "srv_002" },
            "ses-instance-1").FactId;

        Assert.Equal(first, second);
        Assert.Equal(first, differentDiagnostic);
        Assert.NotEqual(first, differentSourceEvent);
        Assert.Equal(64, differentSourceEvent.Length);
    }

    private static TransportFactKey KeyOf(TransportFact fact) => new(
        fact.TenantId,
        fact.MessageId,
        fact.RecipientId,
        fact.AttemptId,
        fact.RouteVersionId,
        fact.SourceNamespace,
        fact.SourceEventId);

    private static DeliveryEvent AcceptedSubmissionEvent() => new()
    {
        EventId = "evt_01J8Z3K4Q5R6S7T8V9W0X1Y2",
        TenantId = "tenant_vision",
        MessageId = "msg_01J8Z3K4Q5R6S7T8V9W0X1Y2",
        RecipientId = "rcp_01J8Z3K4Q5R6S7T8V9W0X1Y2",
        AttemptId = "atm_01J8Z3K4Q5R6S7T8V9W0X1Y2",
        RouteVersionId = "route_v1",
        Type = DeliveryEventType.AcceptedByTransport,
        OccurredAt = OccurredAt,
        ObservedAt = ObservedAt,
        ProvenanceClass = DeliveryProvenanceClass.ServerObserved,
        SourceNamespace = "server:local-worker",
        SourceEventId = "srv_001",
        Quarantined = false,
        QuarantineReason = null,
        RawEventRef = null
    };

    private static DeliveryEvent RemoteAcceptedEvent() => new()
    {
        EventId = "evt_01J8Z3K4Q5R6S7T8V9W0X1Y3",
        TenantId = "tenant_vision",
        MessageId = "msg_01J8Z3K4Q5R6S7T8V9W0X1Y2",
        RecipientId = "rcp_01J8Z3K4Q5R6S7T8V9W0X1Y2",
        AttemptId = "atm_01J8Z3K4Q5R6S7T8V9W0X1Y2",
        RouteVersionId = "route_v1",
        Type = DeliveryEventType.RemoteAccepted,
        OccurredAt = OccurredAt.AddMinutes(1),
        ObservedAt = OccurredAt.AddMinutes(1).AddSeconds(2),
        ProvenanceClass = DeliveryProvenanceClass.TransportRemote,
        SourceNamespace = "provider:transport-instance-1",
        SourceEventId = "provider-event-001",
        Quarantined = false,
        QuarantineReason = null,
        RawEventRef = null
    };

    private static DeliveryEvent QuarantinedBounceEvent() => new()
    {
        EventId = "evt_quarantine_001",
        TenantId = "tenant_vision",
        MessageId = "msg_01J8Z3K4Q5R6S7T8V9W0X1Y2",
        RecipientId = "rcp_01J8Z3K4Q5R6S7T8V9W0X1Y2",
        AttemptId = "atm_01J8Z3K4Q5R6S7T8V9W0X1Y2",
        RouteVersionId = "route_v1",
        Type = DeliveryEventType.Bounce,
        OccurredAt = OccurredAt.AddMinutes(10),
        ObservedAt = OccurredAt.AddMinutes(10).AddSeconds(5),
        ProvenanceClass = DeliveryProvenanceClass.TransportRemote,
        SourceNamespace = "provider:feedback-instance",
        SourceEventId = "fb_001",
        Quarantined = true,
        QuarantineReason = DeliveryQuarantineReasons.UnmatchedCorrelation,
        RawEventRef = "raw://quarantine/fb_001"
    };
}