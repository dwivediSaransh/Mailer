using System;
using System.Collections.Generic;
using System.Linq;
using Mailer.Application.Feedback;
using Mailer.Contracts;
using Mailer.Domain.Messages;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for MLR-0084: append-only event ledger idempotence and the per-recipient status
/// projection. The facts are local fixtures built from the delivery contract; no transport, database
/// or live provider is involved. The suite pins replay idempotence, quarantine lane separation,
/// order-insensitive projection, terminal acceptance, retained remote feedback and the rule that a
/// remote acceptance or a quarantined row never fabricates a submission fact or inbox delivery.
/// </summary>
public sealed class StatusProjectorTests
{
    private static readonly DateTimeOffset FixedTime = DateTimeOffset.Parse(
        "2026-12-20T00:00:00Z",
        null,
        System.Globalization.DateTimeStyles.RoundtripKind);

    private const string TenantId = "tenant_fixture";
    private const string MessageId = "message_fixture";

    [Fact]
    public void Append_Is_Idempotent_On_Source_Identity_And_Keeps_One_Row()
    {
        EventLedger ledger = new();
        DeliveryEvent first = Submission("rcp_a", "atm_a1", DeliveryEventType.AcceptedByTransport, FixedTime, "srv_001");

        EventAppendResult appended = ledger.Append(first);
        EventAppendResult replay = ledger.Append(first with { EventId = "evt_different" });

        Assert.True(appended.Appended);
        Assert.True(replay.Duplicate);
        Assert.NotNull(replay.Reason);
        Assert.Equal(1, ledger.Count);
        Assert.Equal(1, ledger.AppliedCount);
        Assert.Equal(0, ledger.QuarantinedCount);
        Assert.Same(first, ledger.Snapshot()[0]);
        Assert.Equal(new[] { "srv_001" }, ledger.Snapshot().Select(event_ => event_.SourceEventId));
    }

    [Fact]
    public void Quarantined_Evidence_Dedupes_In_Its_Own_Lane_And_Can_Coexist_With_A_Fact()
    {
        EventLedger ledger = new();
        DeliveryEvent applied = Submission("rcp_a", "atm_a1", DeliveryEventType.AcceptedByTransport, FixedTime, "src_001");
        DeliveryEvent quarantined = MakeEvent(
            "rcp_a",
            null,
            DeliveryEventType.Bounce,
            FixedTime.AddMinutes(1),
            "src_002",
            quarantined: true,
            quarantineReason: DeliveryQuarantineReasons.UnmatchedCorrelation);

        Assert.True(ledger.Append(applied).Appended);
                Assert.True(ledger.Append(quarantined).Appended);
                Assert.Equal(1, ledger.QuarantinedCount);

                // The same quarantined row replayed with a new ledger event id is still a duplicate:
                // quarantine dedupe is on source identity in the quarantine lane.
                EventAppendResult duplicateQuarantine = ledger.Append(quarantined with { EventId = "evt_other" });
                Assert.True(duplicateQuarantine.Duplicate);
                Assert.Equal(1, ledger.QuarantinedCount);

        // A quarantined row for a source identity that has an applied fact lives in its own lane,
        // so the retained evidence is never dropped and never compared with the fact.
        DeliveryEvent quarantinedSameSource = quarantined with
        {
            EventId = "evt_quarantined_same_source",
            SourceEventId = "src_001",
            OccurredAt = FixedTime.AddMinutes(3),
            ObservedAt = FixedTime.AddMinutes(3).AddSeconds(2)
        };
        EventAppendResult crossLane = ledger.Append(quarantinedSameSource);
        Assert.True(crossLane.Appended);
        Assert.Equal(2, ledger.QuarantinedCount);
        Assert.Equal(1, ledger.AppliedCount);
        Assert.Equal(3, ledger.Count);
    }

    [Fact]
    public void Rejects_Malformed_Events_Without_Appending()
    {
        EventLedger ledger = new();
        DeliveryEvent accepted = Submission("rcp_a", "atm_a1", DeliveryEventType.AcceptedByTransport, FixedTime, "srv_001");
        Assert.True(ledger.Append(accepted).Appended);

        // A remote fact must not claim server-observed provenance.
        DeliveryEvent mislabeledRemote = MakeEvent(
            "rcp_a",
            "atm_a1",
            DeliveryEventType.Bounce,
            FixedTime.AddMinutes(1),
            "srv_002",
            provenance: DeliveryProvenanceClass.ServerObserved);
        EventAppendResult rejected = ledger.Append(mislabeledRemote);

        Assert.True(rejected.Rejected);
        Assert.Equal(1, ledger.Count);
        Assert.Contains("provenance", rejected.Reason, StringComparison.OrdinalIgnoreCase);

        // A quarantined row without a reason is unusable.
        DeliveryEvent quarantinedWithoutReason = MakeEvent(
            "rcp_a",
            null,
            DeliveryEventType.Bounce,
            FixedTime.AddMinutes(2),
            "srv_003",
            quarantined: true,
            quarantineReason: null);
        Assert.True(ledger.Append(quarantinedWithoutReason).Rejected);
        Assert.Equal(1, ledger.Count);
    }

    [Fact]
    public void Projects_Latest_Submission_Outcome_Per_Recipient_Ordered_By_Recipient_Id()
    {
        EventLedger ledger = new();
        Assert.True(ledger.Append(Submission("rcp_b", "atm_b1", DeliveryEventType.NotAcceptedPermanent, FixedTime.AddMinutes(3), "srv_b1")).Appended);
        Assert.True(ledger.Append(Submission("rcp_a", "atm_a1", DeliveryEventType.NotAcceptedTransient, FixedTime.AddMinutes(1), "srv_a1")).Appended);
        Assert.True(ledger.Append(Submission("rcp_a", "atm_a2", DeliveryEventType.NotAcceptedPermanent, FixedTime.AddMinutes(2), "srv_a2")).Appended);

        MessageProjection projection = StatusProjector.Project(ledger);

        Assert.Equal(MessageId, projection.MessageId);
        Assert.Equal(3, projection.EventCount);
        Assert.Equal(0, projection.QuarantinedCount);
        Assert.Equal(
            new[] { "rcp_a", "rcp_b" },
            projection.Recipients.Select(recipient => recipient.RecipientId).ToArray());

        RecipientProjection a = Assert.Single(projection.Recipients, recipient => recipient.RecipientId == "rcp_a");
        Assert.Equal(SendAttemptStatus.NotAcceptedPermanent, a.Status);
        Assert.Equal("atm_a2", a.LastAttemptId);
        Assert.True(a.HasSubmission);
        Assert.Equal(FixedTime.AddMinutes(2), a.UpdatedAt);
        Assert.Empty(a.RemoteFacts);

        RecipientProjection b = Assert.Single(projection.Recipients, recipient => recipient.RecipientId == "rcp_b");
        Assert.Equal(SendAttemptStatus.NotAcceptedPermanent, b.Status);
        Assert.Equal("atm_b1", b.LastAttemptId);
        Assert.Equal(FixedTime.AddMinutes(3), b.UpdatedAt);
        Assert.False(b.HasRemoteAcceptance);
        Assert.False(b.HasComplaint);
        Assert.False(b.HasBounce);
        Assert.False(b.HasQuarantine);
    }

    [Fact]
    public void Late_Out_Of_Order_Fact_Does_Not_Regress_An_Accepted_Recipient()
    {
        EventLedger ledger = new();
        Assert.True(ledger.Append(Submission("rcp_a", "atm_a2", DeliveryEventType.AcceptedByTransport, FixedTime.AddMinutes(5), "srv_late_accept")).Appended);

        // A later-arriving fact with an earlier fact time: a permanent failure that predates the
        // acceptance. The acceptance is terminal and must not be regressed by it.
        Assert.True(ledger.Append(Submission("rcp_a", "atm_a1", DeliveryEventType.NotAcceptedPermanent, FixedTime, "srv_early_failure")).Appended);

        RecipientProjection recipient = Assert.Single(StatusProjector.Project(ledger).Recipients);

        Assert.Equal(SendAttemptStatus.AcceptedByTransport, recipient.Status);
        Assert.Equal("atm_a2", recipient.LastAttemptId);
        Assert.Equal(FixedTime.AddMinutes(5), recipient.UpdatedAt);
    }

    [Fact]
    public void Latest_Fact_Time_Wins_When_A_Failure_Comes_Before_Acceptance()
    {
        EventLedger ledger = new();
        Assert.True(ledger.Append(Submission("rcp_a", "atm_a1", DeliveryEventType.NotAcceptedTransient, FixedTime, "srv_first")).Appended);
        Assert.True(ledger.Append(Submission("rcp_a", "atm_a2", DeliveryEventType.AcceptedByTransport, FixedTime.AddMinutes(1), "srv_second")).Appended);

        RecipientProjection recipient = Assert.Single(StatusProjector.Project(ledger).Recipients);

        Assert.Equal(SendAttemptStatus.AcceptedByTransport, recipient.Status);
        Assert.Equal("atm_a2", recipient.LastAttemptId);
        Assert.Equal(FixedTime.AddMinutes(1), recipient.UpdatedAt);
    }

    [Fact]
    public void Remote_Acceptance_Alone_Does_Not_Fabricate_A_Submission_Outcome()
    {
        EventLedger ledger = new();
        Assert.True(ledger.Append(Remote("rcp_x", "atm_x1", DeliveryEventType.RemoteAccepted, FixedTime, "remote_001")).Appended);

        RecipientProjection recipient = Assert.Single(StatusProjector.Project(ledger).Recipients);

        Assert.Null(recipient.Status);
        Assert.False(recipient.HasSubmission);
        Assert.Null(recipient.LastAttemptId);
        Assert.True(recipient.HasRemoteAcceptance);
        Assert.False(recipient.HasComplaint);
        Assert.False(recipient.HasBounce);
        Assert.Equal(FixedTime, recipient.UpdatedAt);
        Assert.Equal(new[] { "remote_001" }, recipient.RemoteFacts.Select(fact => fact.SourceEventId).ToArray());
    }

    [Fact]
    public void Remote_Acceptance_Does_Not_Change_A_Submission_Status_And_Complaints_Are_Retained()
    {
        EventLedger ledger = new();
        Assert.True(ledger.Append(Submission("rcp_a", "atm_a1", DeliveryEventType.AcceptedByTransport, FixedTime, "srv_accept")).Appended);
        Assert.True(ledger.Append(Remote("rcp_a", "atm_a1", DeliveryEventType.RemoteAccepted, FixedTime.AddMinutes(1), "remote_accept")).Appended);
        Assert.True(ledger.Append(Remote("rcp_a", "atm_a1", DeliveryEventType.Complaint, FixedTime.AddMinutes(2), "remote_complaint")).Appended);

        RecipientProjection recipient = Assert.Single(StatusProjector.Project(ledger).Recipients);

        // The submission outcome stays: remote acceptance is transport acceptance, not inbox
        // delivery, and a complaint is retained without erasing or downgrading the local fact.
        Assert.Equal(SendAttemptStatus.AcceptedByTransport, recipient.Status);
        Assert.Equal("atm_a1", recipient.LastAttemptId);
        Assert.Equal(FixedTime, recipient.UpdatedAt);
        Assert.True(recipient.HasRemoteAcceptance);
        Assert.True(recipient.HasComplaint);
        Assert.False(recipient.HasBounce);
        Assert.Equal(
            new[] { "remote_accept", "remote_complaint" },
            recipient.RemoteFacts.Select(fact => fact.SourceEventId).ToArray());
        Assert.All(recipient.RemoteFacts, fact =>
        {
            Assert.Equal(DeliveryProvenanceClass.TransportRemote, fact.ProvenanceClass);
            Assert.False(fact.Quarantined);
        });
    }

    [Fact]
    public void Quarantined_Events_Are_Evidence_Only_And_Never_Facts()
    {
        EventLedger ledger = new();
        Assert.True(ledger.Append(Submission("rcp_ok", "atm_ok1", DeliveryEventType.AcceptedByTransport, FixedTime, "srv_ok")).Appended);
        Assert.True(ledger.Append(MakeEvent(
                    "rcp_bad",
                    null,
                    DeliveryEventType.Bounce,
                    FixedTime.AddMinutes(1),
                    "quarantine_001",
                    quarantined: true,
                    quarantineReason: DeliveryQuarantineReasons.UnmatchedCorrelation)).Appended);

        MessageProjection projection = StatusProjector.Project(ledger);

        Assert.Equal(1, projection.QuarantinedCount);
        RecipientProjection bad = Assert.Single(projection.Recipients, recipient => recipient.RecipientId == "rcp_bad");
        Assert.Null(bad.Status);
        Assert.False(bad.HasSubmission);
        Assert.Empty(bad.RemoteFacts);
        Assert.True(bad.HasQuarantine);
        Assert.Equal(1, bad.QuarantinedCount);
        Assert.Equal(new[] { DeliveryQuarantineReasons.UnmatchedCorrelation }, bad.QuarantineReasons);

        Assert.False(projection.Recipients.Single(recipient => recipient.RecipientId == "rcp_ok").HasQuarantine);
    }

    [Fact]
    public void Queued_And_Leased_Events_Do_Not_Determine_A_Status()
    {
        EventLedger ledger = new();
        Assert.True(ledger.Append(Submission("rcp_a", "atm_a1", DeliveryEventType.Queued, FixedTime, "srv_queued")).Appended);
        Assert.True(ledger.Append(Submission("rcp_a", "atm_a1", DeliveryEventType.Leased, FixedTime.AddMinutes(1), "srv_leased")).Appended);

        RecipientProjection recipient = Assert.Single(StatusProjector.Project(ledger).Recipients);

        Assert.Null(recipient.Status);
        Assert.False(recipient.HasSubmission);
        Assert.Null(recipient.LastAttemptId);
        Assert.Equal(FixedTime.AddMinutes(1), recipient.UpdatedAt);
        Assert.Empty(recipient.RemoteFacts);
    }

    [Fact]
    public void Projection_Is_Order_Insensitive_For_Equal_Fact_Sets()
    {
        List<DeliveryEvent> facts = new()
        {
            Submission("rcp_a", "atm_a1", DeliveryEventType.NotAcceptedTransient, FixedTime, "srv_t1"),
            Submission("rcp_a", "atm_a2", DeliveryEventType.AcceptedByTransport, FixedTime.AddMinutes(1), "srv_t2"),
            Remote("rcp_b", "atm_b1", DeliveryEventType.Bounce, FixedTime.AddMinutes(2), "remote_b1"),
            MakeEvent(
                "rcp_b",
                null,
                DeliveryEventType.Complaint,
                FixedTime.AddMinutes(3),
                "quarantine_b1",
                quarantined: true,
                quarantineReason: DeliveryQuarantineReasons.UnmatchedCorrelation)
        };

        EventLedger forward = new(facts);
        EventLedger reversed = new(facts.AsEnumerable().Reverse());

        Assert.Equal(Describe(StatusProjector.Project(forward)), Describe(StatusProjector.Project(reversed)));
        Assert.Equal(forward.Count, reversed.Count);
    }

    [Fact]
    public void Projection_Of_A_Replayed_Ledger_Is_Equal()
    {
        List<DeliveryEvent> facts = new()
        {
            Submission("rcp_a", "atm_a1", DeliveryEventType.NotAcceptedTransient, FixedTime, "srv_t1"),
            Submission("rcp_a", "atm_a2", DeliveryEventType.AcceptedByTransport, FixedTime.AddMinutes(1), "srv_t2"),
            Remote("rcp_b", "atm_b1", DeliveryEventType.RemoteAccepted, FixedTime.AddMinutes(2), "remote_b1")
        };

        EventLedger once = new(facts);
        EventLedger replayed = new(facts);
        foreach (DeliveryEvent deliveryEvent in facts)
        {
            Assert.True(replayed.Append(deliveryEvent with { EventId = "evt_replay" }).Duplicate);
        }

        Assert.Equal(once.Count, replayed.Count);
        Assert.Equal(once.AppliedCount, replayed.AppliedCount);
        Assert.Equal(Describe(StatusProjector.Project(once)), Describe(StatusProjector.Project(replayed)));
    }

    [Fact]
    public void Rejects_Empty_And_Mixed_Message_Collections()
    {
        Assert.Throws<ArgumentException>(() => StatusProjector.Project(Array.Empty<DeliveryEvent>()));
        Assert.Throws<ArgumentException>(() => StatusProjector.Project(new EventLedger()));

        DeliveryEvent first = Submission("rcp_a", "atm_a1", DeliveryEventType.AcceptedByTransport, FixedTime, "srv_1");
        DeliveryEvent otherMessage = first with { MessageId = "message_other" };

        Assert.Throws<ArgumentException>(() => StatusProjector.Project(new[] { first, otherMessage }));
        Assert.Throws<ArgumentNullException>(() => StatusProjector.Project((IReadOnlyCollection<DeliveryEvent>?)null!));
    }

    private static string Describe(MessageProjection projection) =>
        $"{projection.MessageId}|{projection.EventCount}|{projection.QuarantinedCount}::" +
        string.Join(
            " || ",
            projection.Recipients.Select(recipient => string.Join(
                ";",
                $"status={recipient.Status?.ToString() ?? "none"}",
                $"last={recipient.LastAttemptId ?? "none"}",
                $"updated={recipient.UpdatedAt:O}",
                $"submission={recipient.HasSubmission}",
                $"remote={string.Join(",", recipient.RemoteFacts.Select(fact => fact.SourceEventId))}",
                $"accept={recipient.HasRemoteAcceptance}",
                $"complaint={recipient.HasComplaint}",
                $"bounce={recipient.HasBounce}",
                $"quarantined={recipient.QuarantinedCount}",
                $"reasons={string.Join(",", recipient.QuarantineReasons)}")));

    private static DeliveryEvent Submission(
        string recipientId,
        string attemptId,
        DeliveryEventType type,
        DateTimeOffset occurredAt,
        string sourceEventId) =>
        MakeEvent(
            recipientId,
            attemptId,
            type,
            occurredAt,
            sourceEventId,
            sourceNamespace: "server:local-worker");

    private static DeliveryEvent Remote(
        string recipientId,
        string attemptId,
        DeliveryEventType type,
        DateTimeOffset occurredAt,
        string sourceEventId) =>
        MakeEvent(
            recipientId,
            attemptId,
            type,
            occurredAt,
            sourceEventId,
            sourceNamespace: "provider:transport-instance-1");

    private static DeliveryEvent MakeEvent(
        string recipientId,
        string? attemptId,
        DeliveryEventType type,
        DateTimeOffset occurredAt,
        string sourceEventId,
        string sourceNamespace = "server:local-worker",
        bool quarantined = false,
        string? quarantineReason = null,
        DeliveryProvenanceClass? provenance = null)
    {
        DeliveryProvenanceClass effectiveProvenance = provenance
            ?? (IsRemoteFact(type) ? DeliveryProvenanceClass.TransportRemote : DeliveryProvenanceClass.ServerObserved);

        return new DeliveryEvent
        {
            EventId = "evt_" + sourceEventId,
            TenantId = TenantId,
            MessageId = MessageId,
            RecipientId = recipientId,
            AttemptId = quarantined ? null : attemptId,
            RouteVersionId = "route_v1",
            Type = type,
            OccurredAt = occurredAt,
            ObservedAt = occurredAt.AddSeconds(2),
            ProvenanceClass = effectiveProvenance,
            SourceNamespace = sourceNamespace,
            SourceEventId = sourceEventId,
            Quarantined = quarantined,
            QuarantineReason = quarantined ? quarantineReason : null,
            RawEventRef = quarantined ? "raw://fixture/" + sourceEventId : null
        };
    }

    private static bool IsRemoteFact(DeliveryEventType type) =>
        type is DeliveryEventType.RemoteAccepted
            or DeliveryEventType.Delay
            or DeliveryEventType.Bounce
            or DeliveryEventType.Complaint;
}