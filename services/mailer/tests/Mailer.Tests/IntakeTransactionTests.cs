using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Mailer.Application.Intake;
using Mailer.Domain.Messages;
using Mailer.Domain.Security;
using Mailer.Domain.Tenancy;
using Mailer.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for the atomic intake transaction: one commit carries the message, every
/// recipient, one pending dispatch per recipient and the scoped idempotency record; a replay
/// returns the original id; a payload mismatch is a conflict and never overwrites; concurrent
/// submissions arbitrate on the scoped unique key; an injected failure after the outbox inserts
/// rolls the whole transaction back with no acknowledged partial intake; and an expired key is
/// replayable as a new intake while the old message is retained. Runs on a disposable PostgreSQL
/// instance with the versioned 001+002+003 schema; no live mail.
/// </summary>
public sealed class IntakeTransactionTests : IClassFixture<IntakeMigrationFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset KeyRetention = Now.AddHours(24);

    private readonly IntakeMigrationFixture _fixture;

    public IntakeTransactionTests(IntakeMigrationFixture fixture) => _fixture = fixture;

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Submit_Commits_Message_Recipients_Outbox_And_Idempotency_Together()
    {
        var message = CreateMessage("welcome", 1, "alice@invalid.test", "bob@invalid.test");

        var result = await SubmitAsync(Command(message, "key-0045"));

        Assert.True(result.IsNew);
        Assert.Equal(message.Id, result.MessageId);
        Assert.Equal(message.ContentHash, result.ContentHash);

        Assert.Equal(1, await CountAsync("mailer_messages"));
        Assert.Equal(2, await CountAsync("mailer_recipients"));
        Assert.Equal(2, await CountAsync("mailer_outbox"));
        Assert.Equal(1, await CountAsync("mailer_idempotency"));
        Assert.Equal(0, await CountAsync("mailer_outbox WHERE state <> 0"));
        Assert.Equal(
            message.Id,
            await _fixture.ScalarAsync<Guid>(
                "SELECT message_id FROM mailer_idempotency WHERE idempotency_key = 'key-0045'"));
        Assert.Equal(
            message.ContentHash,
            await _fixture.ScalarAsync<string>(
                "SELECT content_hash FROM mailer_idempotency WHERE idempotency_key = 'key-0045'"));
        Assert.Equal(
            KeyRetention.ToUnixTimeSeconds(),
            await _fixture.ScalarAsync<long>(
                "SELECT extract(epoch FROM expires_at)::bigint FROM mailer_idempotency WHERE idempotency_key = 'key-0045'"));
    }

    [Fact]
    public async Task Retry_Same_Key_And_Same_Content_Returns_The_Same_Message_And_Adds_No_Rows()
    {
        var message = CreateMessage("welcome", 1, "alice@invalid.test", "bob@invalid.test");

        var first = await SubmitAsync(Command(message, "key-retry"));
        var second = await SubmitAsync(Command(message, "key-retry"));

        Assert.True(first.IsNew);
        Assert.True(second.IsDuplicate);
        Assert.Equal(first.MessageId, second.MessageId);
        Assert.Equal(message.ContentHash, second.ContentHash);
        Assert.Equal(1, await CountAsync("mailer_messages"));
        Assert.Equal(2, await CountAsync("mailer_recipients"));
        Assert.Equal(2, await CountAsync("mailer_outbox"));
        Assert.Equal(1, await CountAsync("mailer_idempotency"));
    }

    [Fact]
    public async Task Same_Key_With_Different_Content_Returns_Conflict_And_Does_Not_Overwrite()
    {
        var first = CreateMessage("welcome", 1, "alice@invalid.test", "bob@invalid.test");
        var conflicting = CreateMessage("welcome", 2, "alice@invalid.test", "bob@invalid.test");
        Assert.NotEqual(first.ContentHash, conflicting.ContentHash);

        var accepted = await SubmitAsync(Command(first, "key-mismatch"));
        var conflict = await SubmitAsync(Command(conflicting, "key-mismatch"));

        Assert.True(accepted.IsNew);
        Assert.True(conflict.IsConflict);
        Assert.Equal(first.ContentHash, conflict.ContentHash);
        Assert.Equal(first.Id, conflict.MessageId);
        Assert.Equal(1, await CountAsync("mailer_messages"));
        Assert.Equal(2, await CountAsync("mailer_recipients"));
        Assert.Equal(2, await CountAsync("mailer_outbox"));
        Assert.Equal(1, await CountAsync("mailer_idempotency"));
        Assert.Equal(
            first.Id,
            await _fixture.ScalarAsync<Guid>(
                "SELECT message_id FROM mailer_idempotency WHERE idempotency_key = 'key-mismatch'"));
        Assert.Equal(
            0,
            await CountAsync($"mailer_messages WHERE id = '{conflicting.Id}'"));
    }

    [Fact]
    public async Task Concurrent_Same_Key_And_Same_Content_Yields_One_Message_And_Same_Id()
    {
        var first = CreateMessage("welcome", 1, "alice@invalid.test", "bob@invalid.test");
        var second = CreateMessage("welcome", 1, "alice@invalid.test", "bob@invalid.test");
        Assert.Equal(first.ContentHash, second.ContentHash);
        Assert.NotEqual(first.Id, second.Id);

        await using var firstContext = _fixture.CreateContext();
        await using var secondContext = _fixture.CreateContext();

        var results = await Task.WhenAll(
                    SubmitAsync(firstContext, Command(first, "key-race")),
                    SubmitAsync(secondContext, Command(second, "key-race")));

        var accepted = Assert.Single(results, result => result.IsNew);
        var duplicate = Assert.Single(results, result => result.IsDuplicate);
        Assert.Equal(accepted.MessageId, duplicate.MessageId);
        Assert.Equal(first.ContentHash, duplicate.ContentHash);

        Assert.Equal(1, await CountAsync("mailer_messages"));
        Assert.Equal(2, await CountAsync("mailer_recipients"));
        Assert.Equal(2, await CountAsync("mailer_outbox"));
        Assert.Equal(1, await CountAsync("mailer_idempotency"));
    }

    [Fact]
    public async Task Concurrent_Same_Key_Different_Content_Leaves_One_Winner_And_One_Conflict_With_No_Partial_Rows()
    {
        var first = CreateMessage("welcome", 1, "alice@invalid.test", "bob@invalid.test");
        var second = CreateMessage("welcome", 2, "alice@invalid.test", "bob@invalid.test");
        Assert.NotEqual(first.ContentHash, second.ContentHash);

        await using var firstContext = _fixture.CreateContext();
        await using var secondContext = _fixture.CreateContext();

        var results = await Task.WhenAll(
                    SubmitAsync(firstContext, Command(first, "key-race-mismatch")),
                    SubmitAsync(secondContext, Command(second, "key-race-mismatch")));

        // The database, not the call order, decides which content wins.
        var accepted = Assert.Single(results, result => result.IsNew);
        var conflict = Assert.Single(results, result => result.IsConflict);
        Assert.Equal(accepted.MessageId, conflict.MessageId);
        Assert.Equal(accepted.ContentHash, conflict.ContentHash);
        Assert.Contains(accepted.ContentHash, new[] { first.ContentHash, second.ContentHash });

        var loserInput = accepted.MessageId == first.Id ? second : first;

        // Exactly one message and one key, carrying the winner's content; the loser never became
        // visible and no orphan dispatch or recipient rows exist for it.
        Assert.Equal(1, await CountAsync("mailer_messages"));
        Assert.Equal(2, await CountAsync("mailer_recipients"));
        Assert.Equal(2, await CountAsync("mailer_outbox"));
        Assert.Equal(1, await CountAsync("mailer_idempotency"));
        Assert.Equal(
            accepted.MessageId,
            await _fixture.ScalarAsync<Guid>(
                "SELECT message_id FROM mailer_idempotency WHERE idempotency_key = 'key-race-mismatch'"));
        Assert.Equal(
            0,
            await CountAsync($"mailer_messages WHERE id = '{loserInput.Id}'"));
        Assert.Equal(
            0,
            await CountAsync($"mailer_recipients WHERE message_id = '{loserInput.Id}'"));
        Assert.Equal(
            0,
            await CountAsync($"mailer_outbox WHERE message_id = '{loserInput.Id}'"));
    }

    [Fact]
    public async Task Injected_Failure_After_Outbox_Inserts_Rolls_Back_Message_Recipients_And_Dispatch()
    {
        var message = CreateMessage("welcome", 1, "alice@invalid.test", "bob@invalid.test");

        // The trigger fires on the last write (the idempotency key) after the message, recipients
        // and dispatches were already queued in the transaction, simulating a crash/failure before
        // commit. The exception propagates and the transaction must undo every prior insert.
        await using var context = _fixture.CreateContext();
        await context.Database.ExecuteSqlRawAsync("""
            CREATE OR REPLACE FUNCTION mailer_test_fail_key() RETURNS trigger
            LANGUAGE plpgsql AS $$
            BEGIN
              RAISE EXCEPTION 'injected idempotency failure' USING ERRCODE = '23505';
            END;
            $$;
            CREATE TRIGGER mailer_test_fail_key_trg BEFORE INSERT ON mailer_idempotency
            FOR EACH ROW EXECUTE FUNCTION mailer_test_fail_key();
            """);

        try
        {
            await Assert.ThrowsAsync<DbUpdateException>(
                            async () => await SubmitAsync(context, Command(message, "key-rollback")));

            Assert.Equal(0, await CountAsync("mailer_messages"));
            Assert.Equal(0, await CountAsync("mailer_recipients"));
            Assert.Equal(0, await CountAsync("mailer_outbox"));
            Assert.Equal(0, await CountAsync("mailer_idempotency"));
        }
        finally
        {
            await _fixture.ExecuteAsync("DROP TRIGGER IF EXISTS mailer_test_fail_key_trg ON mailer_idempotency");
            await _fixture.ExecuteAsync("DROP FUNCTION IF EXISTS mailer_test_fail_key()");
        }
    }

    [Fact]
    public async Task Expired_Key_Is_Replayable_As_A_New_Intake_And_Old_Message_Remains()
    {
        var first = CreateMessage("welcome", 1, "alice@invalid.test", "bob@invalid.test");
        var firstResult = await SubmitAsync(
            IntakeCommand.Create(first, "key-expiry", Now.AddMinutes(5), Now));
        Assert.True(firstResult.IsNew);

        var later = Now.AddMinutes(6);
        var replay = CreateMessage("welcome", 1, "alice@invalid.test", "bob@invalid.test");
        Assert.Equal(first.ContentHash, replay.ContentHash);

        var secondResult = await SubmitAsync(
            IntakeCommand.Create(replay, "key-expiry", later.AddHours(1), later));

        Assert.True(secondResult.IsNew);
        Assert.NotEqual(first.Id, secondResult.MessageId);
        Assert.Equal(replay.ContentHash, secondResult.ContentHash);
        Assert.Equal(2, await CountAsync("mailer_messages"));
        Assert.Equal(1, await CountAsync("mailer_idempotency"));
        Assert.Equal(
            secondResult.MessageId,
            await _fixture.ScalarAsync<Guid>(
                "SELECT message_id FROM mailer_idempotency WHERE idempotency_key = 'key-expiry'"));
        Assert.Equal(
            1,
            await CountAsync($"mailer_messages WHERE id = '{first.Id}'"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" key")]
    [InlineData("key ")]
    [InlineData("bad key")]
    [InlineData("bad\nkey")]
    [InlineData("bad\u0000key")]
    public void Command_Rejects_Malformed_Idempotency_Keys(string key)
    {
        var message = CreateMessage("welcome", 1, "alice@invalid.test");

        Assert.Throws<ArgumentException>(() => IntakeCommand.Create(message, key, KeyRetention, Now));
    }

    [Fact]
    public void Command_Rejects_Expired_Key_Window_Or_Expired_Message()
    {
        var message = CreateMessage("welcome", 1, "alice@invalid.test");

        Assert.Throws<ArgumentException>(() => IntakeCommand.Create(message, "key", Now, Now));
        Assert.Throws<ArgumentException>(() => IntakeCommand.Create(message, "key", Now.AddMinutes(-1), Now));

        var expired = Message.Create(
            Scope.Create(TenantId.Create("acme"), AppId.Create("billing"), StreamId.Create("transactional")),
            SenderIdentity.Create(
                Scope.Create(TenantId.Create("acme"), AppId.Create("billing"), StreamId.Create("transactional")),
                SenderVerificationStatus.Verified,
                "dkim"),
            "welcome",
            1,
            null,
            new[] { Recipient.Create("alice@invalid.test", 0, Now.AddMinutes(-1)) },
            Now,
            Now.AddMinutes(-1));

        Assert.Throws<ArgumentException>(() => IntakeCommand.Create(expired, "key", KeyRetention, Now));
    }

    private IntakeCommand Command(Message message, string key) =>
        IntakeCommand.Create(message, key, KeyRetention, Now);

    private async Task<IntakeResult> SubmitAsync(IntakeCommand command)
    {
        await using var context = _fixture.CreateContext();
        return await SubmitAsync(context, command);
    }

    private async Task<IntakeResult> SubmitAsync(MailerDbContext context, IntakeCommand command)
    {
        var store = new ContractAdapter(new IntakeStore(context));
        return await store.SubmitAsync(command);
    }

    /// <summary>
    /// Adapts the application-facing intake contract to the persistence primitive. The persistence
    /// project intentionally does not reference the application project, so the thin adapter is the
    /// composition point that lets the tests exercise the real contract against real atomic writes.
    /// </summary>
    private sealed class ContractAdapter : IIntakeStore
    {
        private readonly IntakeStore _store;

        public ContractAdapter(IntakeStore store) => _store = store;

        public async Task<IntakeResult> SubmitAsync(IntakeCommand command, CancellationToken cancellationToken = default)
        {
            var result = await _store.SubmitAsync(
                command.Message,
                command.IdempotencyKey,
                command.KeyExpiresAt,
                command.Now,
                cancellationToken);

            return new IntakeResult(
                result.MessageId,
                result.ContentHash,
                result.ObservedAt,
                result.Decision switch
                {
                    IntakeStoreDecision.Accepted => IntakeDecision.Accepted,
                    IntakeStoreDecision.Duplicate => IntakeDecision.Duplicate,
                    _ => IntakeDecision.Conflict
                });
        }
    }

    private async Task<long> CountAsync(string where) =>
        await _fixture.ScalarAsync<long>($"SELECT count(*) FROM {where}");

    private static Message CreateMessage(
        string templateId,
        int templateVersion,
        params string[] addresses)
    {
        var scope = Scope.Create(TenantId.Create("acme"), AppId.Create("billing"), StreamId.Create("transactional"));
        var sender = SenderIdentity.Create(scope, SenderVerificationStatus.Verified, "dkim");
        var recipients = addresses
            .Select((address, index) => Recipient.Create(address, index, Now))
            .ToArray();

        return Message.Create(
            scope,
            sender,
            templateId,
            templateVersion,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["template"] = templateId },
            recipients,
            Now.AddHours(1),
            Now);
    }
}