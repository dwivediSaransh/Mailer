using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Mailer.Domain.Messages;
using Mailer.Domain.Tenancy;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for the message, recipient, outbox and idempotency entities: opaque ids, immutable
/// content hashes, scoped idempotency keys, expiry and dispatch scheduling, and the absence of any
/// transport receipt or provider value from business identities. Synthetic .invalid addresses only.
/// </summary>
public sealed class IntakeEntityTests
{
    private static readonly DateTimeOffset CreatedAt = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);

    private static readonly DateTimeOffset ExpiresAt = CreatedAt.AddHours(1);

    private static Scope CreateScope() => Scope.Create(
        TenantId.Create("acme"),
        AppId.Create("billing"),
        StreamId.Create("transactional"));

    private static SenderIdentity CreateSender() => SenderIdentity.Create(
        CreateScope(),
        SenderVerificationStatus.Verified,
        "dns.dkim");

    private static Recipient CreateRecipient(string address, int sequence) =>
        Recipient.Create(address, sequence, CreatedAt);

    private static Message CreateMessage(
        IEnumerable<Recipient> recipients,
        IReadOnlyDictionary<string, string>? variables = null) =>
        Message.Create(
            CreateScope(),
            CreateSender(),
            "welcome",
            1,
            variables,
            recipients,
            ExpiresAt,
            CreatedAt);

    private static Message CreateMessage(params string[] addresses) =>
        CreateMessage(addresses.Select((address, index) => CreateRecipient(address, index)).ToList());

    [Fact]
    public void Message_Create_AssignsFreshOpaqueIdAndCanonicalRecipientOrder()
    {
        var message = CreateMessage("b@example.invalid", "a@example.invalid");

        Assert.NotEqual(Guid.Empty, message.Id);
        Assert.Equal(new[] { "b@example.invalid", "a@example.invalid" },
            message.Recipients.Select(recipient => recipient.Address).ToArray());
        Assert.Equal(new[] { 0, 1 }, message.Recipients.Select(recipient => recipient.Sequence).ToArray());
        Assert.Equal(64, message.ContentHash.Length);
        Assert.Equal(message.ContentHash, message.ContentHash.ToLowerInvariant());
        Assert.Equal(ExpiresAt, message.ExpiresAt);
        Assert.False(message.IsExpiredAt(CreatedAt.AddMinutes(1)));
        Assert.True(message.IsExpiredAt(ExpiresAt));
    }

    [Fact]
    public void Message_ContentHash_IsDeterministicForIdenticalContentAndExcludesGeneratedIds()
    {
        var first = CreateMessage("a@example.invalid", "b@example.invalid");
        var second = CreateMessage("a@example.invalid", "b@example.invalid");

        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(first.ContentHash, second.ContentHash);
        Assert.Equal(
            Message.ComputeContentHash(
                first.Scope,
                first.Sender,
                first.TemplateId,
                first.TemplateVersion,
                first.Variables,
                first.Recipients),
            first.ContentHash);
    }

    [Fact]
    public void Message_ContentHash_ChangesWhenContentChanges()
    {
        var baseMessage = CreateMessage("a@example.invalid");

        var changedVariable = CreateMessage(
            new[] { CreateRecipient("a@example.invalid", 0) },
            new Dictionary<string, string> { ["name"] = "Grace" });
        var changedVersion = Message.Create(
            CreateScope(),
            CreateSender(),
            "welcome",
            2,
            null,
            new[] { CreateRecipient("a@example.invalid", 0) },
            ExpiresAt,
            CreatedAt);
        var changedRecipient = CreateMessage("a@example.invalid", "b@example.invalid");
        var changedScope = Message.Create(
            Scope.Create(
                TenantId.Create("acme"),
                AppId.Create("billing"),
                StreamId.Create("marketing")),
            CreateSenderWithStream("marketing"),
            "welcome",
            1,
            null,
            new[] { CreateRecipient("a@example.invalid", 0) },
            ExpiresAt,
            CreatedAt);

        Assert.NotEqual(baseMessage.ContentHash, changedVariable.ContentHash);
        Assert.NotEqual(baseMessage.ContentHash, changedVersion.ContentHash);
        Assert.NotEqual(baseMessage.ContentHash, changedRecipient.ContentHash);
        Assert.NotEqual(baseMessage.ContentHash, changedScope.ContentHash);
    }

    private static SenderIdentity CreateSenderWithStream(string stream) =>
        SenderIdentity.Create(
            Scope.Create(TenantId.Create("acme"), AppId.Create("billing"), StreamId.Create(stream)),
            SenderVerificationStatus.Verified,
            "dns.dkim");

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Message_RejectsNonContiguousRecipientSequences(int firstSequence)
    {
        Recipient[] recipients =
        [
            CreateRecipient("a@example.invalid", firstSequence),
            CreateRecipient("b@example.invalid", firstSequence + 1)
        ];

        var exception = Assert.Throws<ArgumentException>(
            () => CreateMessage(recipients.ToList()));

        Assert.Contains("contiguous", exception.Message);
    }

    [Fact]
    public void Message_RejectsEmptyRecipientList()
    {
        Assert.Throws<ArgumentException>(() => CreateMessage(Array.Empty<Recipient>()));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" welcome")]
    [InlineData("welcome ")]
    [InlineData("bad id")]
    [InlineData("bad@id")]
    public void Message_RejectsMalformedTemplateId(string templateId)
    {
        var exception = Assert.Throws<ArgumentException>(() => Message.Create(
            CreateScope(),
            CreateSender(),
            templateId,
            1,
            null,
            new[] { CreateRecipient("a@example.invalid", 0) },
            ExpiresAt,
            CreatedAt));

        Assert.Contains("TemplateId", exception.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Message_RejectsNonPositiveTemplateVersion(int templateVersion)
    {
        Assert.Throws<ArgumentException>(() => Message.Create(
            CreateScope(),
            CreateSender(),
            "welcome",
            templateVersion,
            null,
            new[] { CreateRecipient("a@example.invalid", 0) },
            ExpiresAt,
            CreatedAt));
    }

    [Theory]
    [InlineData(true)]  // expiry equals creation
    [InlineData(false)] // expiry precedes creation
    public void Message_RejectsNonFutureExpiry(bool swap)
    {
        var expiresAt = swap ? CreatedAt : CreatedAt.AddMinutes(-1);

        Assert.Throws<ArgumentException>(() => Message.Create(
            CreateScope(),
            CreateSender(),
            "welcome",
            1,
            null,
            new[] { CreateRecipient("a@example.invalid", 0) },
            expiresAt,
            CreatedAt));
    }

    [Fact]
    public void Message_RejectsDefaultTimestampsAndEmptyScope()
    {
        Assert.Throws<ArgumentException>(() => Message.Create(
            CreateScope(),
            CreateSender(),
            "welcome",
            1,
            null,
            new[] { CreateRecipient("a@example.invalid", 0) },
            default,
            CreatedAt));

        Assert.Throws<ArgumentException>(() => Message.Create(
            CreateScope(),
            CreateSender(),
            "welcome",
            1,
            null,
            new[] { CreateRecipient("a@example.invalid", 0) },
            ExpiresAt,
            default));

        Assert.Throws<ArgumentException>(() => Message.Create(
            default,
            CreateSender(),
            "welcome",
            1,
            null,
            new[] { CreateRecipient("a@example.invalid", 0) },
            ExpiresAt,
            CreatedAt));
    }

    [Fact]
    public void Message_RejectsSenderFromAnotherScope()
    {
        var foreignSender = CreateSenderWithStream("marketing");

        Assert.Throws<ArgumentException>(() => Message.Create(
            CreateScope(),
            foreignSender,
            "welcome",
            1,
            null,
            new[] { CreateRecipient("a@example.invalid", 0) },
            ExpiresAt,
            CreatedAt));
    }

    [Fact]
    public void Entities_ExposeImmutableGetOnlyPropertiesAndNoReceiptOrProviderValues()
    {
        Type[] types = [typeof(Message), typeof(Recipient), typeof(OutboxItem), typeof(IdempotencyRecord)];

        foreach (Type type in types)
        {
            Assert.NotEmpty(type.GetProperties(BindingFlags.Public | BindingFlags.Instance));

            foreach (PropertyInfo property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                Assert.False(property.CanWrite, $"{type.Name}.{property.Name} must be immutable.");
                Assert.DoesNotContain("receipt", property.Name, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("provider", property.Name, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("transport", property.Name, StringComparison.OrdinalIgnoreCase);
            }

            if (type != typeof(IdempotencyRecord))
            {
                PropertyInfo id = type.GetProperty("Id")!;
                Assert.Equal(typeof(Guid), id.PropertyType);
            }
        }
    }

    [Fact]
    public void Recipient_Create_AcceptsSyntheticAddressAndRestore_KeepsExplicitId()
    {
        Guid id = Guid.NewGuid();
        Recipient created = Recipient.Create("dev@example.invalid", 0, CreatedAt);
        Recipient restored = Recipient.Restore(id, "dev@example.invalid", 3, CreatedAt);

        Assert.NotEqual(Guid.Empty, created.Id);
        Assert.Equal(id, restored.Id);
        Assert.Equal("dev@example.invalid", restored.Address);
        Assert.Equal(3, restored.Sequence);
        Assert.Equal(CreatedAt, restored.CreatedAt);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" dev@example.invalid")]
    [InlineData("dev@example.invalid ")]
    [InlineData("dev boy@example.invalid")]
    [InlineData("dev@example.invalid\r\nBcc: attacker@evil.test")]
    [InlineData("dev@example.invalid\u0000Bcc")]
    public void Recipient_RejectsWhitespaceControlOrEmptyAddress(string address)
    {
        Assert.Throws<ArgumentException>(() => Recipient.Create(address, 0, CreatedAt));
    }

    [Fact]
    public void Recipient_RejectsOverlongAddress()
    {
        string overlong = new string('a', 255) + "@example.invalid";

        Assert.Throws<ArgumentException>(() => Recipient.Create(overlong, 0, CreatedAt));
    }

    [Fact]
    public void Recipient_RejectsNegativeSequenceAndDefaultTimestampsOrId()
    {
        Assert.Throws<ArgumentException>(() => Recipient.Create("dev@example.invalid", -1, CreatedAt));
        Assert.Throws<ArgumentException>(() => Recipient.Create("dev@example.invalid", 0, default));
        Assert.Throws<ArgumentException>(
            () => Recipient.Restore(Guid.Empty, "dev@example.invalid", 0, CreatedAt));
    }

    [Fact]
    public void OutboxItem_Create_IsPendingAndDueOnlyWhenAvailableAndPending()
    {
        Guid id = Guid.NewGuid();
        Guid messageId = Guid.NewGuid();
        Guid recipientId = Guid.NewGuid();
        var later = CreatedAt.AddMinutes(5);

        OutboxItem pending = OutboxItem.Create(id, messageId, recipientId, 0, later, CreatedAt);

        Assert.Equal(OutboxState.Pending, pending.State);
        Assert.Equal(later, pending.AvailableAt);
        Assert.False(pending.IsDueAt(CreatedAt.AddMinutes(4)));
        Assert.True(pending.IsDueAt(later));
        Assert.False(pending.Transition(OutboxState.InProgress).IsDueAt(later));
    }

    [Fact]
    public void OutboxItem_Transition_AllowsDocumentedPathsAndRejectsIllegalOnes()
    {
        OutboxItem pending = OutboxItem.Create(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 0, CreatedAt.AddMinutes(1), CreatedAt);

        OutboxItem inProgress = pending.Transition(OutboxState.InProgress);
        Assert.Equal(pending.Id, inProgress.Id);
        Assert.Equal(pending.AvailableAt, inProgress.AvailableAt);
        Assert.Equal(OutboxState.InProgress, inProgress.State);

        OutboxItem sent = inProgress.Transition(OutboxState.Sent);
        Assert.Equal(OutboxState.Sent, sent.State);
        Assert.Throws<ArgumentException>(() => sent.Transition(OutboxState.Pending));
        Assert.Throws<ArgumentException>(() => sent.Transition(OutboxState.Sent));

        OutboxItem failed = pending.Transition(OutboxState.Failed);
        Assert.Equal(OutboxState.Pending, failed.Transition(OutboxState.Pending).State);

        OutboxItem unknown = pending.Transition(OutboxState.Unknown);
        Assert.Throws<ArgumentException>(() => unknown.Transition(OutboxState.Pending));
        Assert.ThrowsAny<ArgumentException>(() => pending.Transition((OutboxState)999));
    }

    [Fact]
    public void OutboxItem_Restore_RejectsDefaultsAndUnknownState()
    {
        Assert.Throws<ArgumentException>(() => OutboxItem.Restore(
            Guid.Empty, Guid.NewGuid(), Guid.NewGuid(), 0, CreatedAt, CreatedAt, OutboxState.Pending));
        Assert.Throws<ArgumentException>(() => OutboxItem.Restore(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 0, CreatedAt, default, OutboxState.Pending));
        Assert.Throws<ArgumentException>(() => OutboxItem.Restore(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 0, CreatedAt.AddMinutes(-1), CreatedAt, OutboxState.Pending));
        Assert.ThrowsAny<ArgumentException>(() => OutboxItem.Restore(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 0, CreatedAt, CreatedAt, (OutboxState)999));
    }

    [Fact]
    public void IdempotencyRecord_Create_IsScopedAndBindsMessageContent()
    {
        var message = CreateMessage("a@example.invalid");
        var otherScope = Scope.Create(
            TenantId.Create("acme"),
            AppId.Create("billing"),
            StreamId.Create("marketing"));

        IdempotencyRecord record = IdempotencyRecord.Create(
            CreateScope(),
            "request-1",
            message,
            ExpiresAt,
            CreatedAt);

        Assert.Equal(CreateScope(), record.Scope);
        Assert.Equal(message.Id, record.MessageId);
        Assert.Equal(message.ContentHash, record.ContentHash);
        Assert.True(record.IsActiveAt(CreatedAt.AddMinutes(30)));
        Assert.False(record.IsActiveAt(ExpiresAt));
        Assert.True(record.Matches(message.Id, message.ContentHash));
        Assert.False(record.Matches(Guid.NewGuid(), message.ContentHash));

        var scopedElsewhere = IdempotencyRecord.Create(
            otherScope,
            "request-1",
            Message.Create(
                otherScope,
                CreateSenderWithStream("marketing"),
                "welcome",
                1,
                null,
                new[] { CreateRecipient("a@example.invalid", 0) },
                ExpiresAt,
                CreatedAt),
            ExpiresAt,
            CreatedAt);

        Assert.NotEqual(record.Scope, scopedElsewhere.Scope);
        Assert.Equal("request-1", scopedElsewhere.IdempotencyKey);
    }

    [Fact]
    public void IdempotencyRecord_RejectsMismatchedScopeAndMalformedBindings()
    {
        var message = CreateMessage("a@example.invalid");

        Assert.Throws<ArgumentException>(() => IdempotencyRecord.Create(
            Scope.Create(
                TenantId.Create("acme"),
                AppId.Create("billing"),
                StreamId.Create("marketing")),
            "request-1",
            message,
            ExpiresAt,
            CreatedAt));

        Assert.Throws<ArgumentException>(() => IdempotencyRecord.Create(
            CreateScope(),
            " request-1",
            message.Id,
            message.ContentHash,
            ExpiresAt,
            CreatedAt));

        Assert.Throws<ArgumentException>(() => IdempotencyRecord.Create(
            CreateScope(),
            "request-1",
            Guid.Empty,
            message.ContentHash,
            ExpiresAt,
            CreatedAt));

        Assert.Throws<ArgumentException>(() => IdempotencyRecord.Create(
            CreateScope(),
            "request-1",
            message.Id,
            "not-a-hash",
            ExpiresAt,
            CreatedAt));

        Assert.Throws<ArgumentException>(() => IdempotencyRecord.Create(
            CreateScope(),
            "request-1",
            message.Id,
            message.ContentHash,
            CreatedAt,
            CreatedAt));
    }
}