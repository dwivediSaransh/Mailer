using System;
using Mailer.Contracts;
using Mailer.Domain.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace Mailer.Persistence.PostgreSql;

/// <summary>
/// Persistence row for one append-only normalized delivery event. The row is the ledger fact:
/// immutable after insert, unique per source instance/dedupe key, and quarantined rows are retained
/// evidence with no attempt correlation. The composite recipient foreign key ties the recipient to
/// the same message, the tenant foreign key keeps the event inside an existing tenant scope, and the
/// message/recipient foreign keys are restrictive so an append-only fact can never be erased by
/// deleting the message or recipient it belongs to.
/// </summary>
public sealed class DeliveryEventRow
{
    public Guid Id { get; set; }

    public string EventId { get; set; } = string.Empty;

    public string SchemaVersion { get; set; } = DeliveryEventSchemaVersion.Value;

    public string TenantId { get; set; } = string.Empty;

    public Guid MessageId { get; set; }

    public Guid RecipientId { get; set; }

    /// <summary>
    /// The correlated attempt. Quarantined facts carry null because they have no attempt correlation;
    /// PostgreSQL treats NULL as distinct in the unique dedupe index, so quarantine evidence never
    /// suppresses an applied fact for the same source event while duplicate quarantine rows collide.
    /// </summary>
    public Guid? AttemptId { get; set; }

    public string RouteVersionId { get; set; } = string.Empty;

    public DeliveryEventType Type { get; set; }

    public DateTimeOffset OccurredAt { get; set; }

    public DateTimeOffset ObservedAt { get; set; }

    public DeliveryProvenanceClass ProvenanceClass { get; set; }

    public string SourceNamespace { get; set; } = string.Empty;

    public string SourceEventId { get; set; } = string.Empty;

    public bool Quarantined { get; set; }

    public string? QuarantineReason { get; set; }

    public string? RawEventRef { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public MessageRow Message { get; set; } = null!;

    public RecipientRow Recipient { get; set; } = null!;

    /// <summary>
    /// Maps a validated contract event to a ledger row with a fresh opaque row id and the ledger
    /// insert time. Quarantined events lose any attempt correlation, matching the contract invariant
    /// that a quarantined fact carries none.
    /// </summary>
    public static DeliveryEventRow CreateRow(DeliveryEvent deliveryEvent, DateTimeOffset recordedAt)
    {
        ArgumentNullException.ThrowIfNull(deliveryEvent);
        DeliveryEventInvariants.Validate(deliveryEvent);

        return new DeliveryEventRow
        {
            Id = Guid.NewGuid(),
            EventId = deliveryEvent.EventId,
            SchemaVersion = deliveryEvent.SchemaVersion,
            TenantId = deliveryEvent.TenantId,
            MessageId = Guid.Parse(deliveryEvent.MessageId),
            RecipientId = Guid.Parse(deliveryEvent.RecipientId),
            AttemptId = string.IsNullOrWhiteSpace(deliveryEvent.AttemptId)
                ? null
                : Guid.Parse(deliveryEvent.AttemptId),
            RouteVersionId = deliveryEvent.RouteVersionId,
            Type = deliveryEvent.Type,
            OccurredAt = deliveryEvent.OccurredAt,
            ObservedAt = deliveryEvent.ObservedAt,
            ProvenanceClass = deliveryEvent.ProvenanceClass,
            SourceNamespace = deliveryEvent.SourceNamespace,
            SourceEventId = deliveryEvent.SourceEventId,
            Quarantined = deliveryEvent.Quarantined,
            QuarantineReason = deliveryEvent.Quarantined ? deliveryEvent.QuarantineReason : null,
            RawEventRef = deliveryEvent.RawEventRef,
            CreatedAt = recordedAt
        };
    }

    /// <summary>
    /// Rebuilds the immutable contract event from the row, re-validating it so a drifted row cannot
    /// be presented as a trusted fact. A quarantined row must carry a reason and no attempt; a
    /// non-quarantined row must carry no reason.
    /// </summary>
    /// <exception cref="InvalidOperationException">The row violates the quarantine invariants.</exception>
    public DeliveryEvent ToDeliveryEvent()
    {
        if (Quarantined)
        {
            if (string.IsNullOrWhiteSpace(QuarantineReason))
            {
                throw new InvalidOperationException(
                    "A quarantined delivery event row requires a quarantine reason.");
            }

            if (AttemptId is not null)
            {
                throw new InvalidOperationException(
                    "A quarantined delivery event row must not carry an attempt correlation.");
            }
        }
        else if (QuarantineReason is not null)
        {
            throw new InvalidOperationException(
                "A non-quarantined delivery event row must not carry a quarantine reason.");
        }

        var deliveryEvent = new DeliveryEvent
        {
            EventId = EventId,
            SchemaVersion = SchemaVersion,
            TenantId = TenantId,
            MessageId = MessageId.ToString(),
            RecipientId = RecipientId.ToString(),
            AttemptId = AttemptId?.ToString(),
            RouteVersionId = RouteVersionId,
            Type = Type,
            OccurredAt = OccurredAt,
            ObservedAt = ObservedAt,
            ProvenanceClass = ProvenanceClass,
            SourceNamespace = SourceNamespace,
            SourceEventId = SourceEventId,
            Quarantined = Quarantined,
            QuarantineReason = Quarantined ? QuarantineReason : null,
            RawEventRef = RawEventRef
        };

        DeliveryEventInvariants.Validate(deliveryEvent);
        return deliveryEvent;
    }
}

/// <summary>
/// Maps the append-only delivery event ledger to PostgreSql. The unique index is the dedupe
/// arbitration: source namespace plus source event id plus the attempt correlation, with NULL
/// attempt distinct, so quarantined evidence is retained without suppressing an applied fact and
/// duplicate applied facts collide. Composite scope foreign keys keep every row inside a real
/// tenant, message and recipient, and the update/delete trigger makes fact rows append-only.
/// </summary>
public static class EventMapping
{
    public const string EventsTable = "mailer_delivery_events";

    public const string DedupeAppliedIndex = "ux_mailer_delivery_events_dedupe_applied";

    public const string DedupeQuarantinedIndex = "ux_mailer_delivery_events_dedupe_quarantined";

    public const string ScopeIndex = "ix_mailer_delivery_events_scope";

    public const string MessageIndex = "ix_mailer_delivery_events_message";

    public const string RecipientIndex = "ix_mailer_delivery_events_recipient";

    public const string ImmutableTrigger = "trg_mailer_delivery_events_immutable";

    public const string ChangeFunction = "mailer_delivery_events_forbid_change";

    /// <summary>The newest applied schema version.</summary>
    public const string Current = "007";

    public static ModelBuilder Apply(ModelBuilder builder)
    {
        builder.Entity<DeliveryEventRow>(entity =>
        {
            entity.ToTable(EventsTable);
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasColumnName("id").HasColumnType("uuid");
            entity.Property(row => row.EventId)
                .HasColumnName("event_id")
                .HasColumnType("text")
                .HasMaxLength(100)
                .IsRequired();
            entity.Property(row => row.SchemaVersion)
                .HasColumnName("schema_version")
                .HasColumnType("text")
                .HasMaxLength(16)
                .IsRequired();
            entity.Property(row => row.TenantId)
                .HasColumnName("tenant_id")
                .HasColumnType("text")
                .HasMaxLength(TenantId.MaxLength)
                .IsRequired();
            entity.Property(row => row.MessageId).HasColumnName("message_id").HasColumnType("uuid");
            entity.Property(row => row.RecipientId).HasColumnName("recipient_id").HasColumnType("uuid");
            entity.Property(row => row.AttemptId).HasColumnName("attempt_id").HasColumnType("uuid");
            entity.Property(row => row.RouteVersionId)
                .HasColumnName("route_version_id")
                .HasColumnType("text")
                .HasMaxLength(100)
                .IsRequired();
            entity.Property(row => row.Type)
                .HasColumnName("event_type")
                .HasColumnType("integer")
                .HasConversion<int>();
            entity.Property(row => row.OccurredAt).HasColumnName("occurred_at").HasColumnType("timestamptz");
            entity.Property(row => row.ObservedAt).HasColumnName("observed_at").HasColumnType("timestamptz");
            entity.Property(row => row.ProvenanceClass)
                .HasColumnName("provenance_class")
                .HasColumnType("integer")
                .HasConversion<int>();
            entity.Property(row => row.SourceNamespace)
                .HasColumnName("source_namespace")
                .HasColumnType("text")
                .HasMaxLength(100)
                .IsRequired();
            entity.Property(row => row.SourceEventId)
                .HasColumnName("source_event_id")
                .HasColumnType("text")
                .HasMaxLength(200)
                .IsRequired();
            entity.Property(row => row.Quarantined)
                .HasColumnName("quarantined")
                .HasColumnType("boolean");
            entity.Property(row => row.QuarantineReason)
                .HasColumnName("quarantine_reason")
                .HasColumnType("text")
                .HasMaxLength(200);
            entity.Property(row => row.RawEventRef)
                .HasColumnName("raw_event_ref")
                .HasColumnType("text")
                .HasMaxLength(500);
            entity.Property(row => row.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");

            // The recipient must belong to the same message; the tenant must exist. Deletes are
            // restrictive because an append-only fact must never be erased by its parent.
            entity.HasOne(row => row.Message)
                .WithMany()
                .HasForeignKey(row => row.MessageId)
                .HasConstraintName("fk_mailer_delivery_events_message")
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(row => row.Recipient)
                .WithMany()
                .HasForeignKey(row => new { row.MessageId, row.RecipientId })
                .HasPrincipalKey(row => new { row.MessageId, row.Id })
                .HasConstraintName("fk_mailer_delivery_events_recipient")
                .OnDelete(DeleteBehavior.Restrict);

            // Dedupe arbitration has two partial indexes because quarantine evidence must not suppress an
            // applied fact: applied facts dedupe on source id plus attempt correlation, while
            // quarantined rows dedupe on source identity alone and are never compared across kinds.
            entity.HasIndex(row => new { row.SourceNamespace, row.SourceEventId, row.AttemptId })
                .IsUnique()
                .HasDatabaseName(DedupeAppliedIndex)
                .HasFilter("quarantined = false");

            entity.HasIndex(row => new { row.SourceNamespace, row.SourceEventId })
                .IsUnique()
                .HasDatabaseName(DedupeQuarantinedIndex)
                .HasFilter("quarantined = true");

            entity.HasIndex(row => new { row.TenantId, row.OccurredAt })
                .HasDatabaseName(ScopeIndex);
            entity.HasIndex(row => new { row.MessageId, row.OccurredAt })
                .HasDatabaseName(MessageIndex);
            entity.HasIndex(row => new { row.MessageId, row.RecipientId })
                .HasDatabaseName(RecipientIndex);
        });

        return builder;
    }
}

/// <summary>
/// Versioned schema for the append-only delivery event ledger. Version 007 adds the ledger after
/// the 006 template and 007 outbox fence migrations; the create script builds exactly the model in
/// <see cref="EventMapping"/>, which the focused tests apply and compare.
/// </summary>
public static class EventSchemaVersions
{
    /// <summary>The newest applied schema version.</summary>
    public const string Current = "007";

    /// <summary>
    /// Version 007: the immutable delivery event ledger with the composite tenant/message/recipient
    /// scope foreign keys, the unique source dedupe index, the attempt/quarantine/provenance checks
    /// and the update/delete trigger.
    /// </summary>
    public const string CreateV007 = """
        CREATE TABLE mailer_delivery_events (
            id uuid NOT NULL,
            event_id text NOT NULL,
            schema_version text NOT NULL,
            tenant_id text NOT NULL,
            message_id uuid NOT NULL,
            recipient_id uuid NOT NULL,
            attempt_id uuid NULL,
            route_version_id text NOT NULL,
            event_type integer NOT NULL,
            occurred_at timestamptz NOT NULL,
            observed_at timestamptz NOT NULL,
            provenance_class integer NOT NULL,
            source_namespace text NOT NULL,
            source_event_id text NOT NULL,
            quarantined boolean NOT NULL,
            quarantine_reason text NULL,
            raw_event_ref text NULL,
            created_at timestamptz NOT NULL,
            CONSTRAINT pk_mailer_delivery_events PRIMARY KEY (id),
            CONSTRAINT ck_mailer_delivery_events_event_type CHECK (event_type BETWEEN 0 AND 10),
            CONSTRAINT ck_mailer_delivery_events_provenance CHECK (provenance_class IN (0, 1)),
            CONSTRAINT ck_mailer_delivery_events_timestamps CHECK (occurred_at <= observed_at),
            CONSTRAINT ck_mailer_delivery_events_quarantine CHECK (
                (quarantined AND quarantine_reason IS NOT NULL AND length(quarantine_reason) BETWEEN 1 AND 200 AND attempt_id IS NULL)
                OR (NOT quarantined AND quarantine_reason IS NULL)
            ),
            CONSTRAINT ck_mailer_delivery_events_submission_attempt CHECK (
                quarantined OR event_type NOT IN (2, 3, 4, 5, 6) OR attempt_id IS NOT NULL
            ),
            CONSTRAINT ck_mailer_delivery_events_remote_provenance CHECK (
                (event_type BETWEEN 7 AND 10) = (provenance_class = 1)
            ),
            CONSTRAINT ck_mailer_delivery_events_text_lengths CHECK (
                length(event_id) BETWEEN 1 AND 100
                AND length(route_version_id) BETWEEN 1 AND 100
                AND length(source_namespace) BETWEEN 1 AND 100
                AND length(source_event_id) BETWEEN 1 AND 200
                AND (quarantine_reason IS NULL OR length(quarantine_reason) BETWEEN 1 AND 200)
                AND (raw_event_ref IS NULL OR length(raw_event_ref) BETWEEN 1 AND 500)
            ),
            CONSTRAINT fk_mailer_delivery_events_tenant
                FOREIGN KEY (tenant_id) REFERENCES mailer_tenants (tenant_id) ON DELETE RESTRICT,
            CONSTRAINT fk_mailer_delivery_events_message
                FOREIGN KEY (message_id) REFERENCES mailer_messages (id) ON DELETE RESTRICT,
            CONSTRAINT fk_mailer_delivery_events_recipient
                FOREIGN KEY (message_id, recipient_id)
                REFERENCES mailer_recipients (message_id, id) ON DELETE RESTRICT
        );

        CREATE UNIQUE INDEX ux_mailer_delivery_events_dedupe_applied
            ON mailer_delivery_events (source_namespace, source_event_id, attempt_id)
            WHERE quarantined = false;

        CREATE UNIQUE INDEX ux_mailer_delivery_events_dedupe_quarantined
            ON mailer_delivery_events (source_namespace, source_event_id)
            WHERE quarantined = true;

        CREATE INDEX ix_mailer_delivery_events_scope
            ON mailer_delivery_events (tenant_id, occurred_at);

        CREATE INDEX ix_mailer_delivery_events_message
            ON mailer_delivery_events (message_id, occurred_at);

        CREATE INDEX ix_mailer_delivery_events_recipient
            ON mailer_delivery_events (message_id, recipient_id);

        CREATE OR REPLACE FUNCTION mailer_delivery_events_forbid_change()
        RETURNS trigger
        LANGUAGE plpgsql
        AS $$
        BEGIN
            RAISE EXCEPTION 'delivery events are append-only (event_id=%)', OLD.event_id
                USING ERRCODE = 'restrict_violation';
        END;
        $$;

        CREATE TRIGGER trg_mailer_delivery_events_immutable
        BEFORE UPDATE OR DELETE ON mailer_delivery_events
        FOR EACH ROW EXECUTE FUNCTION mailer_delivery_events_forbid_change();
        """;

    /// <summary>Rolls version 007 back, dropping only the ledger, its trigger helper and its indexes.</summary>
    public const string DownV007 = """
        DROP TABLE IF EXISTS mailer_delivery_events;
        DROP FUNCTION IF EXISTS mailer_delivery_events_forbid_change();
        """;
}