using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Mailer.Domain.Messages;
using Mailer.Domain.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace Mailer.Persistence.PostgreSql;

/// <summary>
/// Persistence rows for the intake tables. The domain records are immutable with private
/// constructors, so the rows carry the same facts and the mapping converts in both directions:
/// <see cref="MessageRow.ToMessage"/> rehydrates through <see cref="Message.Restore"/>, which
/// recomputes the content hash and rejects a row whose variables, recipients or digest no longer
/// match. No transport receipt, provider value or dispatch id is stored in these rows.
/// </summary>
public sealed class MessageRow
{
    public Guid Id { get; set; }

    public TenantId TenantId { get; set; }

    public AppId AppId { get; set; }

    public StreamId StreamId { get; set; }

    public string TemplateId { get; set; } = string.Empty;

    public int TemplateVersion { get; set; }

    public string ContentHash { get; set; } = string.Empty;

    public string VariablesJson { get; set; } = "{}";

    public DateTimeOffset ExpiresAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public List<RecipientRow> Recipients { get; set; } = new();

    public StreamRecord Stream { get; set; } = null!;

    /// <summary>
    /// Builds the immutable domain message from this row and its persisted recipients. The stored
    /// variables are deserialised and the content hash is recomputed by the domain, so a row that
    /// has drifted from its digest fails here instead of being accepted as the same message.
    /// </summary>
    public Message ToMessage(SenderIdentity sender, IReadOnlyList<RecipientRow> recipients)
    {
        var scope = Scope.Create(TenantId, AppId, StreamId);
        var variables = MessageVariables.Parse(VariablesJson);

        return Message.Restore(
            Id,
            scope,
            sender,
            TemplateId,
            TemplateVersion,
            variables,
            recipients.Select(recipient => recipient.ToRecipient()).ToList(),
            ContentHash,
            ExpiresAt,
            CreatedAt);
    }
}

/// <summary>
/// Persistence row for one recipient of a message. The address is stored exactly as the domain
/// normalized it (trimmed, no whitespace or control characters) and the sequence is the canonical
/// position inside the message. The recipient id is opaque and carries no receipt value.
/// </summary>
public sealed class RecipientRow
{
    public Guid Id { get; set; }

    public Guid MessageId { get; set; }

    public int Sequence { get; set; }

    public string Address { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; }

    public MessageRow Message { get; set; } = null!;

    /// <summary>Returns the domain recipient with the persisted id, address and sequence.</summary>
    public Recipient ToRecipient() => Recipient.Restore(Id, Address, Sequence, CreatedAt);
}

/// <summary>
/// Persistence row for one queued dispatch of a message to one recipient. Identity is opaque; the
/// row only says which message/recipient pair must run, in what order, from when and in which
/// lifecycle state. <see cref="OutboxState.Unknown"/> is stored like any other state, while the
/// worker contract keeps it quarantined and never blindly requeued.
/// </summary>
public sealed class OutboxRow
{
    public Guid Id { get; set; }

    public Guid MessageId { get; set; }

    public Guid RecipientId { get; set; }

    public int Sequence { get; set; }

    public DateTimeOffset AvailableAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public OutboxState State { get; set; }

    public MessageRow Message { get; set; } = null!;

    public RecipientRow Recipient { get; set; } = null!;
}

/// <summary>
/// Persistence row binding a caller key to one message inside one tenancy scope. The scope is
/// stored explicitly so uniqueness is per tenant/app/stream, and the content hash pins the payload
/// so a retry with different content cannot silently reuse the first message.
/// </summary>
public sealed class IdempotencyRow
{
    public Guid Id { get; set; }

    public TenantId TenantId { get; set; }

    public AppId AppId { get; set; }

    public StreamId StreamId { get; set; }

    public string IdempotencyKey { get; set; } = string.Empty;

    public Guid MessageId { get; set; }

    public string ContentHash { get; set; } = string.Empty;

    public DateTimeOffset ExpiresAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public StreamRecord Stream { get; set; } = null!;

    public MessageRow Message { get; set; } = null!;

    /// <summary>Returns the domain idempotency record bound to the persisted message.</summary>
    public IdempotencyRecord ToRecord(Message message)
    {
        var scope = Scope.Create(TenantId, AppId, StreamId);
        return IdempotencyRecord.Create(scope, IdempotencyKey, message, ExpiresAt, CreatedAt);
    }
}

/// <summary>
/// Deterministic JSON codec for the message variable snapshot. Keys are ordered ordinally so the
/// stored text is stable for a given snapshot; values are stored verbatim and only the domain
/// re-computes the digest on restore.
/// </summary>
internal static class MessageVariables
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = false };

    public static string Serialize(IReadOnlyDictionary<string, string> variables)
    {
        if (variables.Count == 0)
        {
            return "{}";
        }

        var ordered = variables
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

        return JsonSerializer.Serialize(ordered, Options);
    }

    public static IReadOnlyDictionary<string, string> Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("The persisted message variables must be a JSON object.");
        }

        var variables = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.String)
            {
                throw new InvalidOperationException(
                    $"The persisted variable '{property.Name}' must be a string.");
            }

            variables[property.Name] = property.Value.GetString() ?? string.Empty;
        }

        return variables;
    }
}

/// <summary>
/// Maps the intake persistence rows to PostgreSql tables and back to the domain messages. Composite
/// scope foreign keys keep every message and idempotency row inside a stream that exists in the same
/// tenant/app, the idempotency unique index is (tenant, app, stream, key), the outbox composite
/// foreign key ties a dispatch to a recipient of the same message, and the outbox claim index is
/// partial so the queue only scans pending rows. Nothing here relies on runtime conventions, so the
/// generated schema equals the versioned SQL below for the compared keys, foreign keys and indexes.
/// </summary>
public static class MessageMapping
{
    public const string MessagesTable = "mailer_messages";

    public const string RecipientsTable = "mailer_recipients";

    public const string OutboxTable = "mailer_outbox";

    public const string IdempotencyTable = "mailer_idempotency";

    public const string MessagesScopeIndex = "ix_mailer_messages_scope";

    public const string OutboxClaimIndex = "ix_mailer_outbox_claim";

    public const string RecipientsMessageSequenceUnique = "ux_mailer_recipients_message_sequence";

    public const string RecipientsMessageRecipientUnique = "ux_mailer_recipients_message_recipient";

    public const string IdempotencyScopeKeyUnique = "ux_mailer_idempotency_scope_key";

    public const string IdempotencyMessageIndex = "ix_mailer_idempotency_message";

    /// <summary>
    /// Maps a domain message and its recipients to their persistence rows, serialising the variable
    /// snapshot deterministically. The caller adds the row (and any outbox/key rows) to the context.
    /// </summary>
    public static MessageRow CreateRow(Message message, IEnumerable<Recipient>? recipients = null)
    {
        if (message is null)
        {
            throw new ArgumentNullException(nameof(message));
        }

        var selected = recipients is null ? message.Recipients : recipients.ToList();
        var row = new MessageRow
        {
            Id = message.Id,
            TenantId = message.Scope.Tenant,
            AppId = message.Scope.App,
            StreamId = message.Scope.Stream,
            TemplateId = message.TemplateId,
            TemplateVersion = message.TemplateVersion,
            ContentHash = message.ContentHash,
            VariablesJson = MessageVariables.Serialize(message.Variables),
            ExpiresAt = message.ExpiresAt,
            CreatedAt = message.CreatedAt
        };

        foreach (var recipient in selected)
        {
            row.Recipients.Add(CreateRow(recipient, message.Id));
        }

        return row;
    }

    /// <summary>Maps one domain recipient to its persistence row.</summary>
    public static RecipientRow CreateRow(Recipient recipient, Guid messageId)
    {
        if (recipient is null)
        {
            throw new ArgumentNullException(nameof(recipient));
        }

        return new RecipientRow
        {
            Id = recipient.Id,
            MessageId = messageId,
            Sequence = recipient.Sequence,
            Address = recipient.Address,
            CreatedAt = recipient.CreatedAt
        };
    }

    /// <summary>Maps a domain outbox item to its persistence row.</summary>
    public static OutboxRow CreateRow(OutboxItem item)
    {
        if (item is null)
        {
            throw new ArgumentNullException(nameof(item));
        }

        return new OutboxRow
        {
            Id = item.Id,
            MessageId = item.MessageId,
            RecipientId = item.RecipientId,
            Sequence = item.Sequence,
            AvailableAt = item.AvailableAt,
            CreatedAt = item.CreatedAt,
            State = item.State
        };
    }

    /// <summary>Maps a domain idempotency record to its persistence row with a fresh opaque row id.</summary>
    public static IdempotencyRow CreateRow(IdempotencyRecord record)
    {
        if (record is null)
        {
            throw new ArgumentNullException(nameof(record));
        }

        return new IdempotencyRow
        {
            Id = Guid.NewGuid(),
            TenantId = record.Scope.Tenant,
            AppId = record.Scope.App,
            StreamId = record.Scope.Stream,
            IdempotencyKey = record.IdempotencyKey,
            MessageId = record.MessageId,
            ContentHash = record.ContentHash,
            ExpiresAt = record.ExpiresAt,
            CreatedAt = record.CreatedAt
        };
    }

    /// <summary>
    /// Applies the intake model to the supplied builder.
    /// </summary>
    public static ModelBuilder Apply(ModelBuilder builder)
    {
        builder.Entity<MessageRow>(entity =>
        {
            entity.ToTable(MessagesTable);
            entity.HasKey(row => row.Id).HasName("pk_mailer_messages");
            entity.Property(row => row.Id).HasColumnName("id").HasColumnType("uuid");
            entity.Property(row => row.TenantId)
                .HasColumnName("tenant_id")
                .HasColumnType("text")
                .HasMaxLength(TenantId.MaxLength)
                .HasConversion(value => value.Value, value => TenantId.Create(value));
            entity.Property(row => row.AppId)
                .HasColumnName("app_id")
                .HasColumnType("text")
                .HasMaxLength(TenantId.MaxLength)
                .HasConversion(value => value.Value, value => AppId.Create(value));
            entity.Property(row => row.StreamId)
                .HasColumnName("stream_id")
                .HasColumnType("text")
                .HasMaxLength(TenantId.MaxLength)
                .HasConversion(value => value.Value, value => StreamId.Create(value));
            entity.Property(row => row.TemplateId)
                .HasColumnName("template_id")
                .HasColumnType("text")
                .HasMaxLength(Message.MaxTemplateIdLength)
                .IsRequired();
            entity.Property(row => row.TemplateVersion)
                .HasColumnName("template_version")
                .HasColumnType("integer");
            entity.Property(row => row.ContentHash)
                .HasColumnName("content_hash")
                .HasColumnType("text")
                .HasMaxLength(Message.ContentHashLength)
                .IsRequired();
            entity.Property(row => row.VariablesJson)
                .HasColumnName("variables")
                .HasColumnType("text")
                .IsRequired();
            entity.Property(row => row.ExpiresAt)
                .HasColumnName("expires_at")
                .HasColumnType("timestamptz");
            entity.Property(row => row.CreatedAt)
                .HasColumnName("created_at")
                .HasColumnType("timestamptz");

            // Composite scope foreign key: a message can only live in a stream that exists in the
            // same tenant and application, and deleting the stream removes its messages.
            entity.HasOne(row => row.Stream)
                .WithMany()
                .HasForeignKey(row => new { row.TenantId, row.AppId, row.StreamId })
                .HasPrincipalKey(row => new { row.TenantId, row.AppId, row.StreamId })
                .HasConstraintName("fk_mailer_messages_stream")
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasMany(row => row.Recipients)
                .WithOne(recipient => recipient.Message)
                .HasForeignKey(recipient => recipient.MessageId)
                .HasConstraintName("fk_mailer_recipients_message")
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(row => new { row.TenantId, row.AppId, row.StreamId })
                .HasDatabaseName(MessagesScopeIndex);
        });

        builder.Entity<RecipientRow>(entity =>
        {
            entity.ToTable(RecipientsTable);
            entity.HasKey(row => row.Id).HasName("pk_mailer_recipients");
            entity.Property(row => row.Id).HasColumnName("id").HasColumnType("uuid");
            entity.Property(row => row.MessageId).HasColumnName("message_id").HasColumnType("uuid");
            entity.Property(row => row.Sequence)
                .HasColumnName("sequence")
                .HasColumnType("integer");
            entity.Property(row => row.Address)
                .HasColumnName("address")
                .HasColumnType("text")
                .HasMaxLength(Recipient.MaxAddressLength)
                .IsRequired();
            entity.Property(row => row.CreatedAt)
                .HasColumnName("created_at")
                .HasColumnType("timestamptz");

            // A dispatch can only reference a recipient that belongs to the same message. The
            // unique pair is the foreign-key target and is stored as a constraint in the SQL.
            entity.HasAlternateKey(row => new { row.MessageId, row.Id })
                .HasName(RecipientsMessageRecipientUnique);

            entity.HasIndex(row => new { row.MessageId, row.Sequence })
                .IsUnique()
                .HasDatabaseName(RecipientsMessageSequenceUnique);
        });

        builder.Entity<OutboxRow>(entity =>
        {
            entity.ToTable(OutboxTable);
            entity.HasKey(row => row.Id).HasName("pk_mailer_outbox");
            entity.Property(row => row.Id).HasColumnName("id").HasColumnType("uuid");
            entity.Property(row => row.MessageId).HasColumnName("message_id").HasColumnType("uuid");
            entity.Property(row => row.RecipientId).HasColumnName("recipient_id").HasColumnType("uuid");
            entity.Property(row => row.Sequence)
                .HasColumnName("sequence")
                .HasColumnType("integer");
            entity.Property(row => row.AvailableAt)
                .HasColumnName("available_at")
                .HasColumnType("timestamptz");
            entity.Property(row => row.CreatedAt)
                .HasColumnName("created_at")
                .HasColumnType("timestamptz");
            entity.Property(row => row.State)
                .HasColumnName("state")
                .HasColumnType("integer")
                .HasConversion<int>();

            // Composite recipient foreign key: the recipient must belong to the same message.
            entity.HasOne(row => row.Recipient)
                .WithMany()
                .HasForeignKey(row => new { row.MessageId, row.RecipientId })
                .HasPrincipalKey(recipient => new { recipient.MessageId, recipient.Id })
                .HasConstraintName("fk_mailer_outbox_recipient")
                .OnDelete(DeleteBehavior.Cascade);

            // Foreign-key support index for the composite recipient reference.
            entity.HasIndex(row => new { row.MessageId, row.RecipientId })
                .HasDatabaseName("ix_mailer_outbox_recipient");

            entity.HasOne(row => row.Message)
                .WithMany()
                .HasForeignKey(row => row.MessageId)
                .HasConstraintName("fk_mailer_outbox_message")
                .OnDelete(DeleteBehavior.Cascade);

            // Partial claim index: the worker only scans pending, due dispatches.
            entity.HasIndex(row => new { row.State, row.AvailableAt })
                .HasDatabaseName(OutboxClaimIndex)
                .HasFilter("\"state\" = 0");
        });

        builder.Entity<IdempotencyRow>(entity =>
        {
            entity.ToTable(IdempotencyTable);
            entity.HasKey(row => row.Id).HasName("pk_mailer_idempotency");
            entity.Property(row => row.Id).HasColumnName("id").HasColumnType("uuid");
            entity.Property(row => row.TenantId)
                .HasColumnName("tenant_id")
                .HasColumnType("text")
                .HasMaxLength(TenantId.MaxLength)
                .HasConversion(value => value.Value, value => TenantId.Create(value));
            entity.Property(row => row.AppId)
                .HasColumnName("app_id")
                .HasColumnType("text")
                .HasMaxLength(TenantId.MaxLength)
                .HasConversion(value => value.Value, value => AppId.Create(value));
            entity.Property(row => row.StreamId)
                .HasColumnName("stream_id")
                .HasColumnType("text")
                .HasMaxLength(TenantId.MaxLength)
                .HasConversion(value => value.Value, value => StreamId.Create(value));
            entity.Property(row => row.IdempotencyKey)
                .HasColumnName("idempotency_key")
                .HasColumnType("text")
                .HasMaxLength(IdempotencyRecord.MaxKeyLength)
                .IsRequired();
            entity.Property(row => row.MessageId).HasColumnName("message_id").HasColumnType("uuid");
            entity.Property(row => row.ContentHash)
                .HasColumnName("content_hash")
                .HasColumnType("text")
                .HasMaxLength(IdempotencyRecord.ContentHashLength)
                .IsRequired();
            entity.Property(row => row.ExpiresAt)
                .HasColumnName("expires_at")
                .HasColumnType("timestamptz");
            entity.Property(row => row.CreatedAt)
                .HasColumnName("created_at")
                .HasColumnType("timestamptz");

            // Composite scope foreign key: the key can only resolve a stream that exists in the
            // same tenant and application, and deleting the stream removes its keys.
            entity.HasOne(row => row.Stream)
                .WithMany()
                .HasForeignKey(row => new { row.TenantId, row.AppId, row.StreamId })
                .HasPrincipalKey(row => new { row.TenantId, row.AppId, row.StreamId })
                .HasConstraintName("fk_mailer_idempotency_stream")
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(row => row.Message)
                .WithMany()
                .HasForeignKey(row => row.MessageId)
                .HasConstraintName("fk_mailer_idempotency_message")
                .OnDelete(DeleteBehavior.Cascade);

            // One key resolves to one message per scope; the hash pins the payload.
            entity.HasIndex(row => new { row.TenantId, row.AppId, row.StreamId, row.IdempotencyKey })
                .IsUnique()
                .HasDatabaseName(IdempotencyScopeKeyUnique);

            entity.HasIndex(row => row.MessageId)
                .HasDatabaseName(IdempotencyMessageIndex);
        });

        return builder;
    }
}

/// <summary>
/// Versioned schema for the intake tables. Version 002 (credentials) must already be applied; this
/// version adds message, recipient, outbox and idempotency rows that reference the tenant's stream
/// scope with composite foreign keys. The create script builds exactly the model in
/// <see cref="MessageMapping"/>, which the focused migration tests apply and compare.
/// </summary>
public static class IntakeSchemaVersions
{
    /// <summary>The newest applied schema version.</summary>
    public const string Current = "003";

    /// <summary>Version 003: message, recipient, outbox and idempotency rows with composite scope and idempotency uniqueness.</summary>
    public const string CreateV003 = """
        CREATE TABLE mailer_messages (
            id uuid NOT NULL,
            tenant_id text NOT NULL,
            app_id text NOT NULL,
            stream_id text NOT NULL,
            template_id text NOT NULL,
            template_version integer NOT NULL,
            content_hash text NOT NULL,
            variables text NOT NULL,
            expires_at timestamptz NOT NULL,
            created_at timestamptz NOT NULL,
            CONSTRAINT pk_mailer_messages PRIMARY KEY (id),
            CONSTRAINT ck_mailer_messages_content_hash
                CHECK (length(content_hash) = 64 AND content_hash ~ '^[0-9a-f]{64}$'),
            CONSTRAINT ck_mailer_messages_template_version CHECK (template_version > 0),
            CONSTRAINT ck_mailer_messages_timestamps CHECK (expires_at > created_at),
            CONSTRAINT fk_mailer_messages_stream
                FOREIGN KEY (tenant_id, app_id, stream_id)
                REFERENCES mailer_streams (tenant_id, app_id, stream_id) ON DELETE CASCADE
        );

        CREATE INDEX ix_mailer_messages_scope ON mailer_messages (tenant_id, app_id, stream_id);

        CREATE TABLE mailer_recipients (
            id uuid NOT NULL,
            message_id uuid NOT NULL,
            sequence integer NOT NULL,
            address text NOT NULL,
            created_at timestamptz NOT NULL,
            CONSTRAINT pk_mailer_recipients PRIMARY KEY (id),
            CONSTRAINT ck_mailer_recipients_sequence CHECK (sequence >= 0),
            CONSTRAINT ck_mailer_recipients_address
                CHECK (length(address) BETWEEN 1 AND 254 AND address = btrim(address) AND address !~ '\s'),
            CONSTRAINT ux_mailer_recipients_message_recipient UNIQUE (message_id, id),
            CONSTRAINT fk_mailer_recipients_message
                FOREIGN KEY (message_id) REFERENCES mailer_messages (id) ON DELETE CASCADE
        );

        CREATE UNIQUE INDEX ux_mailer_recipients_message_sequence
            ON mailer_recipients (message_id, sequence);

        CREATE TABLE mailer_outbox (
            id uuid NOT NULL,
            message_id uuid NOT NULL,
            recipient_id uuid NOT NULL,
            sequence integer NOT NULL,
            available_at timestamptz NOT NULL,
            created_at timestamptz NOT NULL,
            state integer NOT NULL,
            CONSTRAINT pk_mailer_outbox PRIMARY KEY (id),
            CONSTRAINT ck_mailer_outbox_sequence CHECK (sequence >= 0),
            CONSTRAINT ck_mailer_outbox_timestamps CHECK (available_at >= created_at),
            CONSTRAINT ck_mailer_outbox_state CHECK (state IN (0, 1, 2, 3, 4)),
            CONSTRAINT fk_mailer_outbox_recipient
                FOREIGN KEY (message_id, recipient_id)
                REFERENCES mailer_recipients (message_id, id) ON DELETE CASCADE,
            CONSTRAINT fk_mailer_outbox_message
                FOREIGN KEY (message_id) REFERENCES mailer_messages (id) ON DELETE CASCADE
        );

        CREATE INDEX ix_mailer_outbox_recipient ON mailer_outbox (message_id, recipient_id);

        CREATE INDEX ix_mailer_outbox_claim ON mailer_outbox (state, available_at) WHERE state = 0;

        CREATE TABLE mailer_idempotency (
            id uuid NOT NULL,
            tenant_id text NOT NULL,
            app_id text NOT NULL,
            stream_id text NOT NULL,
            idempotency_key text NOT NULL,
            message_id uuid NOT NULL,
            content_hash text NOT NULL,
            expires_at timestamptz NOT NULL,
            created_at timestamptz NOT NULL,
            CONSTRAINT pk_mailer_idempotency PRIMARY KEY (id),
            CONSTRAINT ck_mailer_idempotency_key
                CHECK (length(idempotency_key) BETWEEN 1 AND 255 AND idempotency_key = btrim(idempotency_key) AND idempotency_key !~ '\s'),
            CONSTRAINT ck_mailer_idempotency_content_hash
                CHECK (length(content_hash) = 64 AND content_hash ~ '^[0-9a-f]{64}$'),
            CONSTRAINT ck_mailer_idempotency_timestamps CHECK (expires_at > created_at),
            CONSTRAINT fk_mailer_idempotency_stream
                FOREIGN KEY (tenant_id, app_id, stream_id)
                REFERENCES mailer_streams (tenant_id, app_id, stream_id) ON DELETE CASCADE,
            CONSTRAINT fk_mailer_idempotency_message
                FOREIGN KEY (message_id) REFERENCES mailer_messages (id) ON DELETE CASCADE
        );

        CREATE UNIQUE INDEX ux_mailer_idempotency_scope_key
            ON mailer_idempotency (tenant_id, app_id, stream_id, idempotency_key);

        CREATE INDEX ix_mailer_idempotency_message ON mailer_idempotency (message_id);
        """;

    /// <summary>Rolls version 003 back, dropping only the intake rows.</summary>
    public const string DownV003 = """
        DROP TABLE IF EXISTS mailer_idempotency;
        DROP TABLE IF EXISTS mailer_outbox;
        DROP TABLE IF EXISTS mailer_recipients;
        DROP TABLE IF EXISTS mailer_messages;
        """;
}