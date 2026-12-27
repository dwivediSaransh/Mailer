using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Mailer.Application.Dispatch;
using Mailer.Domain.Dispatch;
using Mailer.Domain.Messages;
using Mailer.Domain.Security;
using Mailer.Domain.Tenancy;
using Mailer.Persistence.PostgreSql;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage of the restore reconciliation guard at the domain and reconciliation
/// boundaries. A restored dispatch keeps its archived state through rehydration and is never
/// re-queued to pending; a restored Unknown attempt stays pinned (no replay, no blind resend)
/// until an explicit resolution and review, and only a proven preacceptance transient
/// non-acceptance authorizes a replay. The atomic claim path is covered by the separate
/// persistence class, which needs the disposable PostgreSQL container. No live mail.
/// </summary>
public sealed class RestoreReconciliationTests
{
    private static readonly DateTimeOffset CreatedAt = new(2026, 12, 26, 3, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset ExpiresAt = CreatedAt.AddHours(1);

    [Fact]
    public void Restored_Outbox_Rows_Keep_Their_Archived_State_And_Are_Never_ReQueued()
    {
        foreach (var state in new[]
        {
            OutboxState.InProgress,
            OutboxState.Sent,
            OutboxState.Failed,
            OutboxState.Unknown,
        })
        {
            var restored = OutboxItem.Restore(
                Guid.NewGuid(),
                Guid.NewGuid(),
                Guid.NewGuid(),
                0,
                CreatedAt,
                CreatedAt.AddMinutes(-10),
                state);

            Assert.Equal(state, restored.State);
            Assert.NotEqual(OutboxState.Pending, restored.State);
        }

        // Only a pending row can be claimed, and only once it is due; restoring must not
        // convert any archived row into that state.
        var pending = OutboxItem.Restore(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            0,
            CreatedAt,
            CreatedAt.AddMinutes(-10),
            OutboxState.Pending);

        Assert.Equal(OutboxState.Pending, pending.State);
    }

    [Fact]
    public void Restored_Unknown_Attempt_Remains_Pinned_Until_Resolution_And_Review()
    {
        var request = new ReplayRequest(true, "ops@example.invalid", "Replay the restored attempt");

        // Still unknown: no resolution, so no replay and no blind resend.
        var unresolved = DeadLetterRecord.Create(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            1,
            DeadLetterReasonCode.UnknownOutcome,
            "Outcome is still unknown.",
            null,
            CreatedAt,
            CreatedAt.AddHours(1));

        var blocked = ReplayPolicy.Decide(unresolved, request, CreatedAt.AddMinutes(1));
        Assert.False(blocked.IsReplay);
        Assert.Contains("resolution", blocked.Reason, StringComparison.OrdinalIgnoreCase);

        // A recorded resolution still waits for the explicit review before any replay.
        var resolved = DeadLetterRecord.Create(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            1,
            DeadLetterReasonCode.UnknownOutcome,
            "Outcome is still unknown.",
            "Operator review: the attempt never reached the transport.",
            CreatedAt,
            CreatedAt.AddHours(1));

        var awaitingReview = ReplayPolicy.Decide(resolved, request, CreatedAt.AddMinutes(1));
        Assert.False(awaitingReview.IsReplay);
        Assert.Contains("review", awaitingReview.Reason, StringComparison.OrdinalIgnoreCase);

        // The only reconciliation that authorizes dispatch is a proven preacceptance
        // transient non-acceptance inside its window.
        var transient = DeadLetterRecord.Create(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            1,
            DeadLetterReasonCode.TransientPreacceptanceFailure,
            "Preacceptance transient non-acceptance.",
            null,
            CreatedAt,
            CreatedAt.AddHours(1));

        Assert.True(ReplayPolicy.Decide(transient, request, CreatedAt.AddMinutes(1)).IsReplay);
    }
}

/// <summary>
/// Persistence coverage of the same guard against the real atomic claim
/// (<see cref="OutboxStore.ClaimAsync"/> selects pending, due rows only). After a restore the
/// in-flight, accepted and Unknown dispatches remain in their archived states and are never
/// claimed, so no dispatch happens until reconciliation decides the ambiguity; a restore whose
/// archive contains only those rows creates no dispatch even though the restore itself
/// completed and its evidence is recorded separately by MLR-0129. Runs on the disposable
/// PostgreSQL container; no live mail, SES or real recipient.
/// </summary>
public sealed class RestoreClaimPersistenceTests : IClassFixture<IntakeMigrationFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset CreatedAt = new(2026, 12, 26, 3, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset KeyExpiresAt = CreatedAt.AddHours(2);
    private static readonly DateTimeOffset ExpiresAt = CreatedAt.AddHours(1);
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);
    private static readonly string Tenant = "acme";

    private static readonly Scope Scope = Scope.Create(
        TenantId.Create(Tenant),
        AppId.Create("billing"),
        StreamId.Create("transactional"));

    private readonly IntakeMigrationFixture _fixture;

    public RestoreClaimPersistenceTests(IntakeMigrationFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await _fixture.ResetAsync();
        await _fixture.ExecuteAsync(_fixture.ReadMigration("007_outbox_claim_fence.sql"));
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Restored_InProgress_Sent_And_Unknown_Dispatches_Are_Never_Claimed()
    {
        var (messageId, recipients) = await SubmitAsync(4);

        // The restored archive carries these three dispatches in their post-handoff states.
        var inFlight = recipients[0];
        var accepted = recipients[1];
        var unknown = recipients[2];
        var pending = recipients[3];

        await SetStateAsync(messageId, inFlight, OutboxState.InProgress);
        await SetStateAsync(messageId, accepted, OutboxState.Sent);
        await SetStateAsync(messageId, unknown, OutboxState.Unknown);

        var store = new OutboxStore(_fixture.CreateContext());

        var first = await store.ClaimAsync(Tenant, "worker-restore-1", Lease, CreatedAt);
        Assert.Equal(OutboxClaimStatus.Claimed, first.Status);
        Assert.NotNull(first.Claim);
        Assert.Equal(await DispatchIdAsync(messageId, pending), first.Claim!.DispatchId);

        // The pinned rows are never returned, even after repeated leases and time advances.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var next = await store.ClaimAsync(
                Tenant,
                $"worker-restore-{attempt + 2}",
                Lease,
                CreatedAt.AddMinutes(attempt + 1));

            Assert.Equal(OutboxClaimStatus.NotAvailable, next.Status);
            Assert.Null(next.Claim);
        }

        // The archived states survive: pinning, not re-queueing.
        Assert.Equal(OutboxState.InProgress, await StateAsync(messageId, inFlight));
        Assert.Equal(OutboxState.Sent, await StateAsync(messageId, accepted));
        Assert.Equal(OutboxState.Unknown, await StateAsync(messageId, unknown));
        Assert.Equal(OutboxState.InProgress, await StateAsync(messageId, pending));
    }

    [Fact]
    public async Task Completed_Restore_Of_Only_Pinned_Rows_Does_Not_Create_Dispatch()
    {
        var (messageId, recipients) = await SubmitAsync(3);

        // The restore reconciles the archive table set and records its evidence (MLR-0129),
        // but the restored rows themselves are all in post-handoff states.
        await SetStateAsync(messageId, recipients[0], OutboxState.InProgress);
        await SetStateAsync(messageId, recipients[1], OutboxState.Sent);
        await SetStateAsync(messageId, recipients[2], OutboxState.Unknown);

        var store = new OutboxStore(_fixture.CreateContext());
        var result = await store.ClaimAsync(Tenant, "worker-restore-1", Lease, CreatedAt);

        Assert.Equal(OutboxClaimStatus.NotAvailable, result.Status);
        Assert.Null(result.Claim);
        Assert.Contains("No pending", result.Reason, StringComparison.Ordinal);
    }

    private static Message CreateMessage(int recipientCount)
    {
        var sender = SenderIdentity.Create(Scope, SenderVerificationStatus.Verified, "dkim");
        var recipients = new Recipient[recipientCount];

        for (var index = 0; index < recipientCount; index++)
        {
            recipients[index] = Recipient.Create($"recipient{index}@invalid.test", index, CreatedAt);
        }

        return Message.Create(
            Scope,
            sender,
            "welcome",
            1,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["template"] = "welcome" },
            recipients,
            ExpiresAt,
            CreatedAt);
    }

    private async Task<(Guid MessageId, Guid[] Recipients)> SubmitAsync(int recipientCount)
    {
        var message = CreateMessage(recipientCount);
        var result = await new IntakeStore(_fixture.CreateContext()).SubmitAsync(
            message,
            $"mlr-0130-{Guid.NewGuid():N}",
            KeyExpiresAt,
            CreatedAt);

        Assert.True(result.IsNew);

        var recipients = new Guid[recipientCount];

        for (var index = 0; index < recipientCount; index++)
        {
            recipients[index] = message.Recipients[index].Id;
        }

        return (result.MessageId, recipients);
    }

    private async Task SetStateAsync(Guid messageId, Guid recipientId, OutboxState state)
    {
        await _fixture.ExecuteAsync(
            $"UPDATE mailer_outbox SET state = {(int)state} " +
            $"WHERE message_id = '{messageId}' AND recipient_id = '{recipientId}'");
    }

    private async Task<OutboxState> StateAsync(Guid messageId, Guid recipientId) =>
        (OutboxState)await _fixture.ScalarAsync<int>(
            $"SELECT state FROM mailer_outbox " +
            $"WHERE message_id = '{messageId}' AND recipient_id = '{recipientId}'");

    private async Task<Guid> DispatchIdAsync(Guid messageId, Guid recipientId) =>
        await _fixture.ScalarAsync<Guid>(
            $"SELECT id FROM mailer_outbox " +
            $"WHERE message_id = '{messageId}' AND recipient_id = '{recipientId}'");
}