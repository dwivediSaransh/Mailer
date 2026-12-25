using System;
using System.Threading.Tasks;
using Mailer.Domain.Dispatch;
using Mailer.Persistence.PostgreSql;
using Mailer.Tests.Fixtures;
using Npgsql;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for the durable dead-letter table and store (migration 009): a dead letter is
/// persisted content-free and read back exactly; the same message attempt is idempotent and a
/// conflicting record is rejected without rewriting; a resolution is only accepted for an unknown
/// outcome and is idempotent; a replay authorization records the scoped actor and reason inside the
/// window, repeats with the same actor and reason as a no-op, and is blocked for an expired window,
/// a permanent or policy-blocked outcome, an unmatched attempt and an unresolved unknown outcome.
/// Runs on the pre-provisioned shared PostgreSQL test container; no live mail and no transport.
/// </summary>
public sealed class DeadLetterStoreTests : IClassFixture<IntakeMigrationFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset CreatedAt = new(2026, 12, 20, 8, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset AuthorizedAt = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Expiry = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    private const string Reason = "preacceptance timeout before handoff";

    private readonly IntakeMigrationFixture _fixture;

    public DeadLetterStoreTests(IntakeMigrationFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await _fixture.ResetAsync();
        if (await _fixture.ScalarAsync<long>("SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name = 'mailer_dead_letters'") == 0)
        {
            await _fixture.ExecuteAsync(_fixture.ReadMigration("009_dlq.sql"));
        }

        await _fixture.ExecuteAsync("TRUNCATE mailer_dead_letters;");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Insert_Then_Read_Back_The_Safe_DeadLetter()
    {
        var store = NewStore();
        var record = Record(DeadLetterReasonCode.TransientPreacceptanceFailure, expiry: Expiry);

        var write = await store.InsertAsync(record);

        Assert.Equal(DeadLetterWriteStatus.Recorded, write.Status);
        Assert.Null(write.Reason);
        Assert.Equal(record, write.Record!.Record);
        Assert.Equal(record, (await store.GetAsync(record.DeadLetterId))!.Record);
        Assert.Equal(record, (await store.GetByAttemptAsync(record.MessageId, record.AttemptId))!.Record);
        Assert.Equal(1, await CountAsync());
    }

    [Fact]
    public async Task Duplicate_With_Same_Content_Is_Idempotent_And_Does_Not_Rewrite()
    {
        var store = NewStore();
        var record = Record(DeadLetterReasonCode.TransientPreacceptanceFailure, expiry: Expiry);
        await store.InsertAsync(record);

        var duplicate = await store.InsertAsync(record);

        Assert.Equal(DeadLetterWriteStatus.AlreadyRecorded, duplicate.Status);
        Assert.Null(duplicate.Reason);
        Assert.Equal(record, duplicate.Record!.Record);
        Assert.Equal(1, await CountAsync());
    }

    [Fact]
    public async Task Duplicate_With_Different_Content_Is_Rejected_And_Keeps_The_Original()
    {
        var store = NewStore();
        var record = Record(DeadLetterReasonCode.TransientPreacceptanceFailure, expiry: Expiry);
        await store.InsertAsync(record);

        var conflicting = record with { Reason = "a different reason" };
        var rejected = await store.InsertAsync(conflicting);

        Assert.Equal(DeadLetterWriteStatus.Rejected, rejected.Status);
        Assert.NotNull(rejected.Reason);
        Assert.Equal(record, (await store.GetAsync(record.DeadLetterId))!.Record);
        Assert.Equal(1, await CountAsync());
    }

    [Fact]
    public async Task Resolution_Is_Accepted_Only_For_Unknown_Outcome_And_Is_Idempotent()
    {
        var store = NewStore();
        var record = Record(DeadLetterReasonCode.UnknownOutcome, createdAt: CreatedAt, expiry: null);
        await store.InsertAsync(record);

        var resolved = await store.ResolveAsync(
            record.DeadLetterId,
            "resolved: attempt reached the provider and accepted",
            CreatedAt.AddHours(1));

        Assert.Equal(DeadLetterResolutionStatus.Resolved, resolved.Status);
        Assert.NotNull(resolved.Record);
        Assert.Equal("resolved: attempt reached the provider and accepted", resolved.Record!.Record.Resolution);

        var again = await store.ResolveAsync(
            record.DeadLetterId,
            "resolved: attempt reached the provider and accepted",
            CreatedAt.AddHours(2));

        Assert.Equal(DeadLetterResolutionStatus.AlreadyResolved, again.Status);
        Assert.Equal(1, await CountAsync());
    }

    [Fact]
    public async Task Resolution_Is_Rejected_For_A_Non_Unknown_Outcome()
    {
        var store = NewStore();
        var record = Record(DeadLetterReasonCode.PermanentNonAcceptance, expiry: Expiry);
        await store.InsertAsync(record);

        var rejected = await store.ResolveAsync(
            record.DeadLetterId,
            "resolved too late",
            CreatedAt.AddHours(1));

        Assert.Equal(DeadLetterResolutionStatus.Rejected, rejected.Status);
        Assert.Null((await store.GetAsync(record.DeadLetterId))!.Record.Resolution);
    }

    [Fact]
    public async Task Replay_Authorization_Records_The_Actor_And_Reason_Inside_The_Window()
    {
        var store = NewStore();
        var record = Record(DeadLetterReasonCode.TransientPreacceptanceFailure, expiry: Expiry);
        await store.InsertAsync(record);

        var result = await store.RequestReplayAsync(
            new DeadLetterStore.ReplayAuthorizationRequest(true, "ops:ticket-7", "handoff never started"),
            record.DeadLetterId,
            AuthorizedAt);

        Assert.Equal(DeadLetterReplayRequestStatus.Recorded, result.Status);
        Assert.NotNull(result.Record);
        Assert.Equal("ops:ticket-7", result.Record!.ReplayRequestedBy);
        Assert.Equal(AuthorizedAt, result.Record.ReplayRequestedAt);
        Assert.Equal("handoff never started", result.Record.ReplayReason);
        Assert.Equal(Expiry, result.Record!.Record.ReplayExpiresAt);
        Assert.Equal(1, await CountAsync());
    }

    [Fact]
    public async Task Replay_Authorization_With_Same_Actor_And_Reason_Is_A_NoOp()
    {
        var store = NewStore();
        var record = Record(DeadLetterReasonCode.TransientPreacceptanceFailure, expiry: Expiry);
        await store.InsertAsync(record);
        var request = new DeadLetterStore.ReplayAuthorizationRequest(true, "ops:ticket-7", "handoff never started");
        await store.RequestReplayAsync(request, record.DeadLetterId, AuthorizedAt);

        var again = await store.RequestReplayAsync(request, record.DeadLetterId, AuthorizedAt);

        Assert.Equal(DeadLetterReplayRequestStatus.AlreadyRequested, again.Status);
        var row = await store.GetAsync(record.DeadLetterId);
        Assert.Equal(AuthorizedAt, row!.ReplayRequestedAt);
        Assert.Equal(1, await CountAsync());
    }

    [Fact]
    public async Task Replay_Authorization_Blocks_When_The_Window_Has_Expired_And_Writes_Nothing()
    {
        var store = NewStore();
        var record = Record(DeadLetterReasonCode.TransientPreacceptanceFailure, expiry: new(2026, 12, 20, 9, 0, 0, TimeSpan.Zero));
        await store.InsertAsync(record);

        var blocked = await store.RequestReplayAsync(
            new DeadLetterStore.ReplayAuthorizationRequest(true, "ops:ticket-7", "handoff never started"),
            record.DeadLetterId,
            new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));

        Assert.Equal(DeadLetterReplayRequestStatus.Blocked, blocked.Status);
        Assert.NotNull(blocked.Reason);
        var row = await store.GetAsync(record.DeadLetterId);
        Assert.Null(row!.ReplayRequestedBy);
        Assert.Null(row.ReplayRequestedAt);
    }

    [Fact]
    public async Task Replay_Authorization_Blocks_For_Permanent_Policy_And_Unmatched_Outcomes()
    {
        var store = NewStore();
        foreach (var reasonCode in new[]
                 {
                     DeadLetterReasonCode.PermanentNonAcceptance,
                     DeadLetterReasonCode.PolicyBlocked,
                     DeadLetterReasonCode.UnmatchedAttempt,
                 })
        {
            var record = Record(reasonCode, expiry: Expiry);
            await store.InsertAsync(record);

            var blocked = await store.RequestReplayAsync(
                new DeadLetterStore.ReplayAuthorizationRequest(true, "ops:ticket-7", "handoff never started"),
                record.DeadLetterId,
                AuthorizedAt);

            Assert.Equal(DeadLetterReplayRequestStatus.Blocked, blocked.Status);
            Assert.NotNull(blocked.Reason);
            Assert.Null((await store.GetAsync(record.DeadLetterId))!.ReplayRequestedBy);
        }
    }

    [Fact]
    public async Task Replay_Authorization_Blocks_An_Unresolved_Unknown_Outcome_Even_After_Resolution()
    {
        var store = NewStore();
        var record = Record(DeadLetterReasonCode.UnknownOutcome, expiry: Expiry);
        await store.InsertAsync(record);

        Assert.Equal(
            DeadLetterReplayRequestStatus.Blocked,
            (await store.RequestReplayAsync(
                new DeadLetterStore.ReplayAuthorizationRequest(true, "ops:ticket-7", "handoff never started"),
                record.DeadLetterId,
                AuthorizedAt)).Status);

        await store.ResolveAsync(record.DeadLetterId, "resolved by operator", AuthorizedAt.AddMinutes(5));

        Assert.Equal(
            DeadLetterReplayRequestStatus.Blocked,
            (await store.RequestReplayAsync(
                new DeadLetterStore.ReplayAuthorizationRequest(true, "ops:ticket-7", "handoff never started"),
                record.DeadLetterId,
                AuthorizedAt.AddMinutes(10))).Status);

        Assert.Null((await store.GetAsync(record.DeadLetterId))!.ReplayRequestedBy);
    }

    [Fact]
    public async Task Replay_Authorization_Blocks_When_Resend_Is_Not_Authorized_And_Rejects_A_Different_Actor()
    {
        var store = NewStore();
        var record = Record(DeadLetterReasonCode.TransientPreacceptanceFailure, expiry: Expiry);
        await store.InsertAsync(record);

        Assert.Equal(
            DeadLetterReplayRequestStatus.Blocked,
            (await store.RequestReplayAsync(
                new DeadLetterStore.ReplayAuthorizationRequest(false, "ops:ticket-7", "handoff never started"),
                record.DeadLetterId,
                AuthorizedAt)).Status);

        Assert.Equal(
            DeadLetterReplayRequestStatus.Recorded,
            (await store.RequestReplayAsync(
                new DeadLetterStore.ReplayAuthorizationRequest(true, "ops:ticket-7", "handoff never started"),
                record.DeadLetterId,
                AuthorizedAt)).Status);

        var conflict = await store.RequestReplayAsync(
            new DeadLetterStore.ReplayAuthorizationRequest(true, "ops:ticket-8", "handoff never started"),
            record.DeadLetterId,
            AuthorizedAt);

        Assert.Equal(DeadLetterReplayRequestStatus.Rejected, conflict.Status);
        var row = await store.GetAsync(record.DeadLetterId);
        Assert.Equal("ops:ticket-7", row!.ReplayRequestedBy);
        Assert.Equal("handoff never started", row.ReplayReason);
    }

    [Fact]
    public async Task Database_Rejects_An_Unknown_Reason_Code_And_A_Blank_Resolution()
    {
        var id = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var attemptId = Guid.NewGuid();

        await Assert.ThrowsAsync<PostgresException>(async () => await _fixture.ExecuteAsync($"""
            INSERT INTO mailer_dead_letters
                (id, message_id, attempt_id, attempt_number, reason_code, reason, created_at)
            VALUES ('{id}', '{messageId}', '{attemptId}', 1, 'NotAReason', 'reason', now());
            """));

        await Assert.ThrowsAsync<PostgresException>(async () => await _fixture.ExecuteAsync($"""
            INSERT INTO mailer_dead_letters
                (id, message_id, attempt_id, attempt_number, reason_code, reason, resolution, created_at)
            VALUES ('{Guid.NewGuid()}', '{Guid.NewGuid()}', '{Guid.NewGuid()}', 1, 'PolicyBlocked', 'reason', '   ', now());
            """));

        Assert.Equal(0, await _fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_dead_letters"));
    }

    private DeadLetterStore NewStore() => new(_fixture.CreateContext());

    private static DeadLetterRecord Record(
        DeadLetterReasonCode reasonCode,
        string? resolution = null,
        DateTimeOffset createdAt = default,
        DateTimeOffset? expiry = null)
    {
        var created = createdAt == default ? CreatedAt : createdAt;
        return DeadLetterRecord.Create(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            1,
            reasonCode,
            Reason,
            resolution,
            created,
            expiry);
    }

    private async Task<long> CountAsync() =>
        await _fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_dead_letters");
}