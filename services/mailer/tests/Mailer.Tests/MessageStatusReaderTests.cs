using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Status;
using Mailer.Domain.Messages;
using Mailer.Domain.Security;
using Mailer.Domain.Tenancy;
using Mailer.Persistence.PostgreSql;
using Mailer.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for the scoped read status repository. Each test submits a real message
/// through the atomic intake store, changes only the persisted dispatch state, and reads it back
/// through the persistence primitive and the application contract: tenant/app scoping, foreign
/// and missing ids, the latest dispatch per recipient (including retries), the unknown state, the
/// recipient bound and the absence of addresses or diagnostics. Runs on a disposable PostgreSQL
/// instance with the versioned 001+002+003 schema; no live mail, SES or real recipient.
/// </summary>
public sealed class MessageStatusReaderTests : IClassFixture<IntakeMigrationFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset CreatedAt = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset KeyExpiresAt = CreatedAt.AddHours(24);
    private static readonly DateTimeOffset ExpiresAt = CreatedAt.AddHours(1);

    private static readonly TenantId Tenant = TenantId.Create("acme");
    private static readonly AppId App = AppId.Create("billing");
    private static readonly Scope Scope = Scope.Create(Tenant, App, StreamId.Create("transactional"));

    private readonly IntakeMigrationFixture _fixture;

    public MessageStatusReaderTests(IntakeMigrationFixture fixture) => _fixture = fixture;

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Read_Maps_Latest_Dispatch_Per_Recipient_To_Typed_Status_In_Sequence_Order()
    {
        await using var context = _fixture.CreateContext();
        var message = CreateMessage("alice@invalid.test", "bob@invalid.test", "carol@invalid.test");
        var messageId = await SubmitAsync(new IntakeStore(context), message, "key-status-0047");

        await SetDispatchStateAsync(messageId, message.Recipients[0].Id, OutboxState.Sent);
        await SetDispatchStateAsync(messageId, message.Recipients[1].Id, OutboxState.InProgress);
        await SetDispatchStateAsync(messageId, message.Recipients[2].Id, OutboxState.Failed);

        var status = await ReadContractAsync(context, messageId);

        Assert.NotNull(status);
        var typed = status!;
        Assert.Equal(messageId, typed.MessageId);
        Assert.Equal(
            message.Recipients.Select(recipient => recipient.Id),
            typed.Recipients.Select(recipient => recipient.RecipientId));

        Assert.Equal(SendAttemptStatus.AcceptedByTransport, typed.Recipients[0].Status);
        Assert.Equal("accepted_by_transport", typed.Recipients[0].WireStatus);
        Assert.Equal(await DispatchIdAsync(messageId, message.Recipients[0].Id), typed.Recipients[0].LastAttemptId);
        Assert.Equal(CreatedAt, typed.Recipients[0].UpdatedAt);

        Assert.Equal(SendAttemptStatus.Leased, typed.Recipients[1].Status);
        Assert.Equal("leased", typed.Recipients[1].WireStatus);
        Assert.Equal(await DispatchIdAsync(messageId, message.Recipients[1].Id), typed.Recipients[1].LastAttemptId);

        Assert.Equal(SendAttemptStatus.NotAcceptedTransient, typed.Recipients[2].Status);
        Assert.Equal("not_accepted_transient", typed.Recipients[2].WireStatus);
        Assert.Equal(await DispatchIdAsync(messageId, message.Recipients[2].Id), typed.Recipients[2].LastAttemptId);

        Assert.All(typed.Recipients, recipient =>
        {
            Assert.Equal(messageId, recipient.MessageId);
            Assert.NotEqual(Guid.Empty, recipient.RecipientId);
        });

        var json = JsonSerializer.Serialize(typed);
        foreach (var address in new[] { "alice@invalid.test", "bob@invalid.test", "carol@invalid.test" })
        {
            Assert.DoesNotContain(address, json, StringComparison.OrdinalIgnoreCase);
        }

        Assert.DoesNotContain("SELECT", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("exception", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Read_Returns_Not_Found_For_A_Foreign_Scope_Or_Missing_Message()
    {
        await using var context = _fixture.CreateContext();
        var message = CreateMessage("alice@invalid.test", "bob@invalid.test");
        var messageId = await SubmitAsync(new IntakeStore(context), message, "key-status-foreign");

        var globex = Scope.Create(
            TenantId.Create("globex"),
            AppId.Create("billing"),
            StreamId.Create("transactional"));
        var reader = new ContractAdapter(new MessageStatusReader(context));

        Assert.Null(await reader.ReadAsync(MessageStatusQuery.Create(messageId, globex.Tenant, globex.App)));
        Assert.Null(await reader.ReadAsync(MessageStatusQuery.Create(Guid.NewGuid(), Tenant, App)));
        Assert.Null(await reader.ReadAsync(MessageStatusQuery.Create(messageId, Tenant, AppId.Create("other"))));
    }

    [Fact]
    public async Task Read_Uses_The_Latest_Dispatch_When_A_Recipient_Is_Retried()
    {
        await using var context = _fixture.CreateContext();
        var message = CreateMessage("alice@invalid.test", "bob@invalid.test");
        var messageId = await SubmitAsync(new IntakeStore(context), message, "key-status-retry");

        var alice = message.Recipients[0];
        var bob = message.Recipients[1];

        await SetDispatchStateAsync(messageId, alice.Id, OutboxState.Failed);
        var retryId = await AddDispatchAsync(messageId, alice.Id, OutboxState.Pending, CreatedAt.AddMinutes(5));

        var status = await ReadContractAsync(context, messageId);

        Assert.NotNull(status);
        var aliceStatus = status!.Recipients.Single(recipient => recipient.RecipientId == alice.Id);
        Assert.Equal(SendAttemptStatus.Queued, aliceStatus.Status);
        Assert.Equal("queued", aliceStatus.WireStatus);
        Assert.Equal(retryId, aliceStatus.LastAttemptId);
        Assert.Equal(CreatedAt.AddMinutes(5), aliceStatus.UpdatedAt);

        var bobStatus = status.Recipients.Single(recipient => recipient.RecipientId == bob.Id);
        Assert.Equal(SendAttemptStatus.Queued, bobStatus.Status);
        Assert.Equal(await DispatchIdAsync(messageId, bob.Id), bobStatus.LastAttemptId);
    }

    [Fact]
    public async Task Read_Keeps_Unknown_Distinct_From_Accepted_By_Transport()
    {
        await using var context = _fixture.CreateContext();
        var message = CreateMessage("alice@invalid.test", "bob@invalid.test");
        var messageId = await SubmitAsync(new IntakeStore(context), message, "key-status-unknown");

        await SetDispatchStateAsync(messageId, message.Recipients[0].Id, OutboxState.Sent);
        await SetDispatchStateAsync(messageId, message.Recipients[1].Id, OutboxState.Unknown);

        var status = await ReadContractAsync(context, messageId);

        Assert.NotNull(status);
        var accepted = status!.Recipients.Single(recipient => recipient.RecipientId == message.Recipients[0].Id);
        var ambiguous = status.Recipients.Single(recipient => recipient.RecipientId == message.Recipients[1].Id);

        Assert.Equal(SendAttemptStatus.AcceptedByTransport, accepted.Status);
        Assert.True(accepted.IsAcceptedByTransport);
        Assert.False(accepted.IsUnknown);
        Assert.NotEqual("delivered", accepted.WireStatus);
        Assert.NotEqual("inbox", accepted.WireStatus);

        Assert.Equal(SendAttemptStatus.Unknown, ambiguous.Status);
        Assert.Equal("unknown", ambiguous.WireStatus);
        Assert.False(ambiguous.IsAcceptedByTransport);
        Assert.True(ambiguous.IsUnknown);
    }

    [Fact]
    public async Task Read_Rejects_Default_Ids_And_A_Null_Query()
    {
        await using var context = _fixture.CreateContext();
        var reader = new ContractAdapter(new MessageStatusReader(context));

        await Assert.ThrowsAsync<ArgumentException>(
            () => reader.ReadAsync(new MessageStatusQuery(Guid.Empty, Tenant, App)));
        await Assert.ThrowsAsync<ArgumentException>(
            () => reader.ReadAsync(new MessageStatusQuery(Guid.NewGuid(), default, App)));
        await Assert.ThrowsAsync<ArgumentException>(
            () => reader.ReadAsync(new MessageStatusQuery(Guid.NewGuid(), Tenant, default)));
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => reader.ReadAsync(null!));
    }

    [Fact]
    public async Task Read_Fails_Closed_When_Stored_Recipients_Exceed_The_Domain_Cap()
    {
        await using var context = _fixture.CreateContext();
        var messageId = Guid.NewGuid();
        var messageRow = new MessageRow
        {
            Id = messageId,
            TenantId = Tenant,
            AppId = App,
            StreamId = StreamId.Create("transactional"),
            TemplateId = "welcome",
            TemplateVersion = 1,
            ContentHash = new string('a', Message.ContentHashLength),
            VariablesJson = "{}",
            ExpiresAt = ExpiresAt,
            CreatedAt = CreatedAt
        };

        var recipientRows = Enumerable.Range(0, MessageStatusReader.BoundedRecipientCount + 1)
            .Select(index => new RecipientRow
            {
                Id = Guid.NewGuid(),
                MessageId = messageId,
                Sequence = index,
                Address = $"recipient{index}@invalid.test",
                CreatedAt = CreatedAt
            })
            .ToArray();

        var outboxRows = recipientRows.Select(recipient => new OutboxRow
        {
            Id = Guid.NewGuid(),
            MessageId = messageId,
            RecipientId = recipient.Id,
            Sequence = recipient.Sequence,
            AvailableAt = CreatedAt,
            CreatedAt = CreatedAt,
            State = OutboxState.Pending
        }).ToArray();

        await _fixture.SaveAsync(
            new object[] { messageRow }.Concat(recipientRows).Concat(outboxRows).ToArray());

        var reader = new ContractAdapter(new MessageStatusReader(context));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => reader.ReadAsync(MessageStatusQuery.Create(messageId, Tenant, App)));
    }

    private async Task<Guid> SubmitAsync(IntakeStore store, Message message, string key)
    {
        var result = await store.SubmitAsync(message, key, KeyExpiresAt, CreatedAt);
        Assert.True(result.IsNew);
        Assert.Equal(message.Id, result.MessageId);
        return result.MessageId;
    }

    private async Task SetDispatchStateAsync(Guid messageId, Guid recipientId, OutboxState state)
    {
        await _fixture.ExecuteAsync(
            $"UPDATE mailer_outbox SET state = {(int)state} " +
            $"WHERE message_id = '{messageId}' AND recipient_id = '{recipientId}'");
    }

    private async Task<Guid> AddDispatchAsync(Guid messageId,
        Guid recipientId,
        OutboxState state,
        DateTimeOffset createdAt)
    {
        var id = Guid.NewGuid();
        await _fixture.ExecuteAsync(
            $"INSERT INTO mailer_outbox " +
            $"(id, message_id, recipient_id, sequence, available_at, created_at, state) " +
            $"VALUES ('{id}', '{messageId}', '{recipientId}', 0, '{createdAt:O}', '{createdAt:O}', {(int)state})");
        return id;
    }

    private async Task<Guid> DispatchIdAsync(Guid messageId, Guid recipientId) =>
        await _fixture.ScalarAsync<Guid>(
            $"SELECT id FROM mailer_outbox " +
            $"WHERE message_id = '{messageId}' AND recipient_id = '{recipientId}' " +
            "ORDER BY created_at DESC, id DESC LIMIT 1");

    private Message CreateMessage(params string[] addresses)
    {
        var sender = SenderIdentity.Create(Scope, SenderVerificationStatus.Verified, "dkim");
        var recipients = addresses
            .Select((address, index) => Recipient.Create(address, index, CreatedAt))
            .ToArray();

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

    private async Task<MessageStatus?> ReadContractAsync(MailerDbContext context, Guid messageId) =>
        await new ContractAdapter(new MessageStatusReader(context))
            .ReadAsync(MessageStatusQuery.Create(messageId, Tenant, App));

    /// <summary>
    /// Adapts the application-facing status contract to the persistence primitive. The persistence
    /// project intentionally does not reference the application project, so the thin adapter is the
    /// composition point that lets the tests exercise the real contract against real reads.
    /// </summary>
    private sealed class ContractAdapter : IMessageStatusReader
    {
        private readonly MessageStatusReader _reader;

        public ContractAdapter(MessageStatusReader reader) => _reader = reader;

        public async Task<MessageStatus?> ReadAsync(
            MessageStatusQuery query,
            CancellationToken cancellationToken = default)
        {
            if (query is null)
            {
                throw new ArgumentNullException(nameof(query));
            }

            var result = await _reader
                .ReadAsync(query.MessageId, query.Tenant, query.App, cancellationToken)
                .ConfigureAwait(false);

            return result is null
                ? null
                : new MessageStatus(result.MessageId, result.Recipients.Select(ToStatus).ToList());
        }

        private static RecipientStatus ToStatus(MessageStatusRow row) => new()
        {
            MessageId = row.MessageId,
            RecipientId = row.RecipientId,
            Status = row.Status,
            LastAttemptId = row.LastAttemptId,
            UpdatedAt = row.UpdatedAt
        };
    }
}