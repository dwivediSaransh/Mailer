using System;
using System.Globalization;
using System.Linq;
using Mailer.Application.Status;
using Mailer.Domain.Messages;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused tests for the stable attempt identifier and per-recipient projection. Local fixture
/// evidence only; no live provider, SES or real recipient is used.
/// </summary>
public sealed class RecipientStatusTests
{
    private static readonly Guid MessageId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid RecipientId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly DateTimeOffset CreatedAt = DateTimeOffset.Parse(
        "2026-12-20T12:00:00.0000000Z",
        null,
        DateTimeStyles.RoundtripKind);

    private static SendAttempt Attempt(
        Guid id,
        Guid recipientId,
        int attemptNumber,
        SendAttemptStatus status,
        DateTimeOffset createdAt,
        DateTimeOffset? updatedAt = null)
    {
        return SendAttempt.Restore(
            id,
            MessageId,
            recipientId,
            attemptNumber,
            status,
            createdAt,
            updatedAt ?? createdAt);
    }

    [Fact]
    public void Attempt_Id_Is_Stable_Across_Transitions_And_Restore()
    {
        var attemptId = Guid.NewGuid();
        var leasedAt = CreatedAt.AddMinutes(1);
        var acceptedAt = leasedAt.AddMinutes(1);

        var queued = SendAttempt.Create(
            attemptId,
            MessageId,
            RecipientId,
            1,
            SendAttemptStatus.Queued,
            CreatedAt);
        var leased = queued.Transition(SendAttemptStatus.Leased, leasedAt);
        var accepted = leased.Transition(SendAttemptStatus.AcceptedByTransport, acceptedAt);

        Assert.Equal(attemptId, queued.Id);
        Assert.Equal(attemptId, leased.Id);
        Assert.Equal(attemptId, accepted.Id);
        Assert.Equal(1, accepted.AttemptNumber);
        Assert.Equal(SendAttemptStatus.AcceptedByTransport, accepted.Status);
        Assert.Equal(CreatedAt, accepted.CreatedAt);
        Assert.Equal(acceptedAt, accepted.UpdatedAt);

        var restored = SendAttempt.Restore(
            accepted.Id,
            accepted.MessageId,
            accepted.RecipientId,
            accepted.AttemptNumber,
            accepted.Status,
            accepted.CreatedAt,
            accepted.UpdatedAt);

        Assert.Equal(attemptId, restored.Id);
        Assert.Equal(accepted.MessageId, restored.MessageId);
        Assert.Equal(accepted.RecipientId, restored.RecipientId);
        Assert.Equal(accepted.AttemptNumber, restored.AttemptNumber);
        Assert.Equal(accepted.Status, restored.Status);
        Assert.Equal(accepted.CreatedAt, restored.CreatedAt);
        Assert.Equal(accepted.UpdatedAt, restored.UpdatedAt);
    }

    [Fact]
    public void Attempt_Transitions_Only_From_NonTerminal_States()
    {
        var accepted = Attempt(
            Guid.NewGuid(),
            RecipientId,
            1,
            SendAttemptStatus.AcceptedByTransport,
            CreatedAt);

        Assert.Throws<ArgumentException>(() =>
        {
            accepted.Transition(SendAttemptStatus.Unknown, CreatedAt.AddMinutes(1));
        });
        Assert.Throws<ArgumentException>(() =>
        {
            accepted.Transition(SendAttemptStatus.AcceptedByTransport, CreatedAt.AddMinutes(1));
        });
        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            accepted.Transition((SendAttemptStatus)999, CreatedAt.AddMinutes(1));
        });

        var queued = Attempt(
            Guid.NewGuid(),
            RecipientId,
            1,
            SendAttemptStatus.Queued,
            CreatedAt);
        var leased = queued.Transition(SendAttemptStatus.Leased, CreatedAt.AddMinutes(1));

        Assert.Equal(SendAttemptStatus.Leased, leased.Status);
        Assert.Equal(queued.Id, leased.Id);
        Assert.Throws<ArgumentException>(() =>
        {
            queued.Transition(SendAttemptStatus.Leased, CreatedAt.AddMinutes(-1));
        });
    }

    [Fact]
    public void Attempt_Creation_Restore_Rejects_Default_Ids_Attempt_Numbers_And_Unknown_Statuses()
    {
        Assert.Throws<ArgumentException>(() =>
        {
            SendAttempt.Create(Guid.Empty, MessageId, RecipientId, 1, SendAttemptStatus.Queued, CreatedAt);
        });
        Assert.Throws<ArgumentException>(() =>
        {
            SendAttempt.Create(Guid.NewGuid(), Guid.Empty, RecipientId, 1, SendAttemptStatus.Queued, CreatedAt);
        });
        Assert.Throws<ArgumentException>(() =>
        {
            SendAttempt.Create(Guid.NewGuid(), MessageId, Guid.Empty, 1, SendAttemptStatus.Queued, CreatedAt);
        });
        Assert.Throws<ArgumentException>(() =>
        {
            SendAttempt.Create(Guid.NewGuid(), MessageId, RecipientId, 0, SendAttemptStatus.Queued, CreatedAt);
        });
        Assert.Throws<ArgumentException>(() =>
        {
            SendAttempt.Create(Guid.NewGuid(), MessageId, RecipientId, 1, SendAttemptStatus.Queued, default(DateTimeOffset));
        });
        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            SendAttempt.Create(Guid.NewGuid(), MessageId, RecipientId, 1, (SendAttemptStatus)999, CreatedAt);
        });
    }

    [Fact]
    public void Projection_Maps_Accepted_By_Transport_To_Accepted_By_Transport_And_Never_Delivery()
    {
        var attempt = Attempt(
            Guid.NewGuid(),
            RecipientId,
            1,
            SendAttemptStatus.AcceptedByTransport,
            CreatedAt,
            CreatedAt.AddMinutes(1));

        var projected = RecipientStatus.Project(new[] { attempt }).Single();

        Assert.Equal(MessageId, projected.MessageId);
        Assert.Equal(RecipientId, projected.RecipientId);
        Assert.Equal(SendAttemptStatus.AcceptedByTransport, projected.Status);
        Assert.Equal("accepted_by_transport", projected.WireStatus);
        Assert.Equal(attempt.Id, projected.LastAttemptId);
        Assert.Equal(CreatedAt.AddMinutes(1), projected.UpdatedAt);
        Assert.True(projected.IsAcceptedByTransport);
        Assert.False(projected.IsUnknown);

        Assert.NotEqual("delivered", projected.WireStatus);
        Assert.NotEqual("inbox", projected.WireStatus);
    }

    [Fact]
    public void Projection_Keeps_Unknown_Distinct_When_A_Later_Attempt_Is_Unknown()
    {
        var accepted = Attempt(
            Guid.NewGuid(),
            RecipientId,
            1,
            SendAttemptStatus.AcceptedByTransport,
            CreatedAt);
        var ambiguous = Attempt(
            Guid.NewGuid(),
            RecipientId,
            2,
            SendAttemptStatus.Unknown,
            CreatedAt.AddMinutes(1),
            CreatedAt.AddMinutes(2));

        var projected = RecipientStatus.Project(new[] { accepted, ambiguous }).Single();

        Assert.Equal(SendAttemptStatus.Unknown, projected.Status);
        Assert.Equal("unknown", projected.WireStatus);
        Assert.Equal(ambiguous.Id, projected.LastAttemptId);
        Assert.False(projected.IsAcceptedByTransport);
        Assert.True(projected.IsUnknown);
    }

    [Fact]
    public void Projection_Maps_Each_Proven_NonAcceptance_To_Its_Contract_Status()
    {
        var transient = Attempt(
            Guid.NewGuid(),
            Guid.NewGuid(),
            1,
            SendAttemptStatus.NotAcceptedTransient,
            CreatedAt);
        var permanent = Attempt(
            Guid.NewGuid(),
            Guid.NewGuid(),
            1,
            SendAttemptStatus.NotAcceptedPermanent,
            CreatedAt);
        var blocked = Attempt(
            Guid.NewGuid(),
            Guid.NewGuid(),
            1,
            SendAttemptStatus.PolicyBlocked,
            CreatedAt);

        var projected = RecipientStatus.Project(new[] { transient, permanent, blocked });

        Assert.Equal(3, projected.Count);
        Assert.All(projected, status => Assert.False(status.IsAcceptedByTransport));
        Assert.Equal(
            new[] { transient.RecipientId, permanent.RecipientId, blocked.RecipientId }
                .OrderBy(id => id)
                .ToArray(),
            projected.Select(status => status.RecipientId).ToArray());
        Assert.Equal(
            "not_accepted_transient",
            projected.Single(status => status.RecipientId == transient.RecipientId).WireStatus);
        Assert.Equal(
            "not_accepted_permanent",
            projected.Single(status => status.RecipientId == permanent.RecipientId).WireStatus);
        Assert.Equal(
            "policy_blocked",
            projected.Single(status => status.RecipientId == blocked.RecipientId).WireStatus);
        Assert.Equal(
            transient.Id,
            projected.Single(status => status.RecipientId == transient.RecipientId).LastAttemptId);
        Assert.Equal(
            permanent.Id,
            projected.Single(status => status.RecipientId == permanent.RecipientId).LastAttemptId);
        Assert.Equal(
            blocked.Id,
            projected.Single(status => status.RecipientId == blocked.RecipientId).LastAttemptId);
    }

    [Fact]
    public void Projection_Reports_Latest_Attempt_Per_Recipient_In_Deterministic_Order()
    {
        var recipientA = Guid.NewGuid();
        var recipientB = Guid.NewGuid();
        var earlierFailure = Attempt(
            Guid.NewGuid(),
            recipientA,
            1,
            SendAttemptStatus.NotAcceptedTransient,
            CreatedAt);
        var laterAcceptance = Attempt(
            Guid.NewGuid(),
            recipientA,
            2,
            SendAttemptStatus.AcceptedByTransport,
            CreatedAt.AddMinutes(2));
        var leased = Attempt(
            Guid.NewGuid(),
            recipientB,
            1,
            SendAttemptStatus.Leased,
            CreatedAt);

        var projected = RecipientStatus.Project(new[] { leased, laterAcceptance, earlierFailure });

        Assert.Equal(2, projected.Count);
                Assert.Equal(
                    new[] { recipientA, recipientB }.OrderBy(id => id).ToArray(),
                    projected.Select(status => status.RecipientId).ToArray());
        var projectedA = Assert.Single(projected, status => status.RecipientId == recipientA);
        var projectedB = Assert.Single(projected, status => status.RecipientId == recipientB);
        Assert.Equal(SendAttemptStatus.AcceptedByTransport, projectedA.Status);
        Assert.Equal(laterAcceptance.Id, projectedA.LastAttemptId);
        Assert.Equal(CreatedAt.AddMinutes(2), projectedA.UpdatedAt);
        Assert.Equal(SendAttemptStatus.Leased, projectedB.Status);
        Assert.Equal(leased.Id, projectedB.LastAttemptId);
    }

    [Fact]
    public void Projection_Rejects_Empty_Input_Mixed_Messages_And_Duplicate_Attempt_Numbers()
    {
        Assert.Throws<ArgumentException>(() =>
        {
            RecipientStatus.Project(Array.Empty<SendAttempt>());
        });

        var foreign = SendAttempt.Restore(
            Guid.NewGuid(),
            Guid.NewGuid(),
            RecipientId,
            1,
            SendAttemptStatus.Queued,
            CreatedAt,
            CreatedAt);
        Assert.Throws<ArgumentException>(() =>
        {
            RecipientStatus.Project(new[]
            {
                Attempt(Guid.NewGuid(), RecipientId, 1, SendAttemptStatus.Queued, CreatedAt),
                foreign
            });
        });

        var duplicateA = Attempt(
            Guid.NewGuid(),
            RecipientId,
            1,
            SendAttemptStatus.Queued,
            CreatedAt);
        var duplicateB = Attempt(
            Guid.NewGuid(),
            RecipientId,
            1,
            SendAttemptStatus.Leased,
            CreatedAt.AddMinutes(1));
        Assert.Throws<ArgumentException>(() =>
        {
            RecipientStatus.Project(new[] { duplicateA, duplicateB });
        });
    }
}