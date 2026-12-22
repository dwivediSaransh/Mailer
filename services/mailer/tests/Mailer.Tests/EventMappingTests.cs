using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Mailer.Contracts;
using Mailer.Persistence.PostgreSql;
using Mailer.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for the versioned 007 delivery event ledger (MLR-0083). The database is built
/// from migrations 001-006 plus the 007 outbox fence and 007_events, and the EF mirror in
/// <see cref="EventMapping"/> is compared with the applied schema. The tests pin the append-only
/// trigger, the unique source dedupe index, the composite tenant/message/recipient scope foreign
/// keys, the quarantine/attempt/provenance checks, and a full mapping round trip. Runs on the
/// pre-provisioned shared PostgreSQL test container; no live mail and no transport.
/// </summary>
public sealed class EventMappingTests : IAsyncLifetime
{
    private static readonly DateTimeOffset CreatedAt = new(2026, 12, 22, 0, 0, 0, TimeSpan.Zero);

    private readonly EventMappingFixture _fixture = new();

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [Fact]
    public async Task Migration_Creates_The_Append_Only_Ledger_With_Dedupe_Scope_And_Trigger()
    {
        Assert.Equal("007", EventSchemaVersions.Current);
        Assert.Equal(NormalizeSql(EventSchemaVersions.CreateV007), NormalizeSql(_fixture.ReadMigration("007_events.sql")));
        Assert.DoesNotContain("CREATE TABLE", EventSchemaVersions.DownV007, StringComparison.OrdinalIgnoreCase);
        Assert.Single(Regex.Matches(EventSchemaVersions.DownV007, @"DROP\s+TABLE", RegexOptions.IgnoreCase));

        var catalog = await _fixture.QueryAsync("""
            SELECT conrelid::regclass::text || ':' || conname || ':' || contype::text || ':' || pg_get_constraintdef(oid)
            FROM pg_constraint
            WHERE conrelid = 'mailer_delivery_events'::regclass
            """);

        Assert.Contains(catalog, row => row.Contains("pk_mailer_delivery_events") && row.Contains("PRIMARY KEY (id)"));
        Assert.Contains(catalog, row => row.Contains("fk_mailer_delivery_events_tenant")
            && row.Contains("FOREIGN KEY (tenant_id)")
            && row.Contains("REFERENCES mailer_tenants")
            && row.Contains("ON DELETE RESTRICT"));
        Assert.Contains(catalog, row => row.Contains("fk_mailer_delivery_events_message")
            && row.Contains("FOREIGN KEY (message_id)")
            && row.Contains("REFERENCES mailer_messages")
            && row.Contains("ON DELETE RESTRICT"));
        Assert.Contains(catalog, row => row.Contains("fk_mailer_delivery_events_recipient")
            && row.Contains("FOREIGN KEY (message_id, recipient_id)")
            && row.Contains("REFERENCES mailer_recipients")
            && row.Contains("ON DELETE RESTRICT"));
        Assert.Contains(catalog, row => row.Contains("ck_mailer_delivery_events_quarantine"));
        Assert.Contains(catalog, row => row.Contains("ck_mailer_delivery_events_submission_attempt"));
        Assert.Contains(catalog, row => row.Contains("ck_mailer_delivery_events_remote_provenance"));

        var indexes = await _fixture.QueryAsync("""
            SELECT indexname || ':' || indexdef
            FROM pg_indexes
            WHERE schemaname = 'public' AND tablename = 'mailer_delivery_events'
            """);
        Assert.Contains(indexes, row => row.Contains("ux_mailer_delivery_events_dedupe_applied")
            && row.Contains("UNIQUE")
            && row.Contains("btree (source_namespace, source_event_id)")
            && row.Contains("WHERE (quarantined = false)"));
        Assert.Contains(indexes, row => row.Contains("ux_mailer_delivery_events_dedupe_quarantined")
            && row.Contains("UNIQUE")
            && row.Contains("btree (source_namespace, source_event_id)")
            && row.Contains("WHERE (quarantined = true)"));
        Assert.Contains(indexes, row => row.Contains("ix_mailer_delivery_events_scope")
            && row.Contains("btree (tenant_id, occurred_at)"));
        Assert.Contains(indexes, row => row.Contains("ix_mailer_delivery_events_message")
            && row.Contains("btree (message_id, occurred_at)"));
        Assert.Contains(indexes, row => row.Contains("ix_mailer_delivery_events_recipient")
            && row.Contains("btree (message_id, recipient_id)"));

        var triggers = await _fixture.QueryAsync("""
            SELECT tgname
            FROM pg_trigger
            WHERE tgrelid = 'mailer_delivery_events'::regclass AND NOT tgisinternal
            """);
        Assert.Contains(triggers, row => row.Contains(EventMapping.ImmutableTrigger));

        // The EF mirror names the same table, key, dedupe index and composite recipient scope.
        var builder = new ModelBuilder();
        EventMapping.Apply(builder);
        var entity = builder.Entity<DeliveryEventRow>().Metadata;
        Assert.Equal(EventMapping.EventsTable, entity.GetTableName());
        Assert.Equal("Id", entity.FindPrimaryKey()!.Properties.Single().Name);

        var appliedDedupe = Assert.Single(entity.GetIndexes(), index => index.GetDatabaseName() == EventMapping.DedupeAppliedIndex);
        Assert.True(appliedDedupe.IsUnique);
        Assert.Equal(
            new[] { "SourceNamespace", "SourceEventId" },
            appliedDedupe.Properties.Select(property => property.Name).ToArray());
        Assert.Contains("quarantined = false", appliedDedupe.GetFilter(), StringComparison.Ordinal);

        var quarantinedDedupe = Assert.Single(
            entity.GetIndexes(),
            index => index.GetDatabaseName() == EventMapping.DedupeQuarantinedIndex);
        Assert.True(quarantinedDedupe.IsUnique);
        Assert.Equal(
            new[] { "SourceNamespace", "SourceEventId" },
            quarantinedDedupe.Properties.Select(property => property.Name).ToArray());
        Assert.Contains("quarantined = true", quarantinedDedupe.GetFilter(), StringComparison.Ordinal);

        var recipientForeignKey = Assert.Single(
            entity.GetForeignKeys(),
            foreignKey => foreignKey.GetConstraintName() == "fk_mailer_delivery_events_recipient");
        Assert.Equal(
            new[] { "MessageId", "RecipientId" },
            recipientForeignKey.Properties.Select(property => property.Name).ToArray());

        // The trigger rejects both an update and a delete of a stored fact.
        var row = DeliveryEventRow.CreateRow(
            BuildEvent(_fixture.MessageId, _fixture.RecipientId, "immutable-1", DeliveryEventType.AcceptedByTransport,
                DeliveryProvenanceClass.ServerObserved, false, null, Guid.NewGuid()),
            CreatedAt);
        await _fixture.SaveAsync(row);

        await _fixture.AssertSqlStateAsync(
            () => _fixture.ExecuteAsync(
                $"UPDATE mailer_delivery_events SET event_id = 'tampered' WHERE id = '{row.Id:D}'"),
            "23001");
        await _fixture.AssertSqlStateAsync(
            () => _fixture.ExecuteAsync($"DELETE FROM mailer_delivery_events WHERE id = '{row.Id:D}'"),
            "23001");
    }

    [Fact]
    public async Task Event_Round_Trip_Preserves_Facts_And_Quarantine_State()
    {
        var attempt = Guid.NewGuid();
        var applied = BuildEvent(
            _fixture.MessageId, _fixture.RecipientId, "round-applied", DeliveryEventType.AcceptedByTransport,
            DeliveryProvenanceClass.ServerObserved, false, null, attempt);
        var quarantined = BuildEvent(
            _fixture.MessageId, _fixture.RecipientId, "round-quarantined", DeliveryEventType.Bounce,
            DeliveryProvenanceClass.TransportRemote, true, DeliveryQuarantineReasons.UnmatchedCorrelation, null);

        await _fixture.SaveAsync(
            DeliveryEventRow.CreateRow(applied, CreatedAt),
            DeliveryEventRow.CreateRow(quarantined, CreatedAt));

        await using var context = _fixture.CreateContext();
        var loadedApplied = await context.Events.SingleAsync(row => row.EventId == applied.EventId);
        var loadedQuarantined = await context.Events.SingleAsync(row => row.EventId == quarantined.EventId);

        Assert.Equal(applied, loadedApplied.ToDeliveryEvent());
        Assert.Equal(quarantined, loadedQuarantined.ToDeliveryEvent());
        Assert.Null(loadedQuarantined.AttemptId);
        Assert.Equal(DeliveryQuarantineReasons.UnmatchedCorrelation, loadedQuarantined.QuarantineReason);
        Assert.Equal(2, await _fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_delivery_events"));
    }

    [Fact]
    public async Task Duplicate_Source_Fact_Is_Rejected_But_Quarantined_Evidence_Is_Not_Suppressed()
    {
        var attempt = Guid.NewGuid();
        var first = BuildEvent(
            _fixture.MessageId, _fixture.RecipientId, "dedupe-1", DeliveryEventType.AcceptedByTransport,
            DeliveryProvenanceClass.ServerObserved, false, null, attempt);
        await _fixture.SaveAsync(DeliveryEventRow.CreateRow(first, CreatedAt));

        // Same source instance/event id and same attempt is a duplicate and must collide.
        var duplicate = BuildEvent(
            _fixture.MessageId, _fixture.RecipientId, "dedupe-1", DeliveryEventType.AcceptedByTransport,
            DeliveryProvenanceClass.ServerObserved, false, null, attempt);
        await _fixture.AssertSqlStateAsync(
            () => _fixture.SaveAsync(DeliveryEventRow.CreateRow(duplicate, CreatedAt)),
            "23505");

        // A different source event id in the same scope is a different fact.
        var different = BuildEvent(
            _fixture.MessageId, _fixture.RecipientId, "dedupe-2", DeliveryEventType.AcceptedByTransport,
            DeliveryProvenanceClass.ServerObserved, false, null, attempt);
        await _fixture.SaveAsync(DeliveryEventRow.CreateRow(different, CreatedAt));

        // Quarantined evidence lives in a separate partial index, so it can coexist with the applied
        // fact for the same source event instead of suppressing it.
        var quarantined = BuildEvent(
            _fixture.MessageId, _fixture.RecipientId, "dedupe-1", DeliveryEventType.Bounce,
            DeliveryProvenanceClass.TransportRemote, true, DeliveryQuarantineReasons.UnmatchedCorrelation, null);
        await _fixture.SaveAsync(DeliveryEventRow.CreateRow(quarantined, CreatedAt));

        // A second quarantined row for the same source identity is still duplicate evidence.
        var quarantinedAgain = BuildEvent(
            _fixture.MessageId, _fixture.RecipientId, "dedupe-1", DeliveryEventType.Delay,
            DeliveryProvenanceClass.TransportRemote, true, DeliveryQuarantineReasons.UnknownSourceNamespace, null);
        await _fixture.AssertSqlStateAsync(
            () => _fixture.SaveAsync(DeliveryEventRow.CreateRow(quarantinedAgain, CreatedAt)),
            "23505");

        Assert.Equal(1, await _fixture.ScalarAsync<long>(
            "SELECT count(*) FROM mailer_delivery_events WHERE quarantined = false AND source_event_id = 'dedupe-1'"));
        Assert.Equal(1, await _fixture.ScalarAsync<long>(
            "SELECT count(*) FROM mailer_delivery_events WHERE quarantined = true AND source_event_id = 'dedupe-1'"));
        Assert.Equal(3, await _fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_delivery_events"));
    }

    [Fact]
    public async Task Applied_Facts_Dedupe_On_Source_Id_Regardless_Of_Attempt_And_Null_Attempt_Duplicate_Is_Rejected()
    {
        // A non-quarantined fact may legitimately carry no attempt (lifecycle/remote facts). It still
        // must dedupe on source identity: a second fact with the same namespace/source id is rejected
        // whether or not it carries an attempt, so NULL attempt can never slip a duplicate through.
        var first = BuildEvent(
            _fixture.MessageId, _fixture.RecipientId, "null-attempt-dedupe", DeliveryEventType.Queued,
            DeliveryProvenanceClass.ServerObserved, false, null, attempt: null);
        await _fixture.SaveAsync(DeliveryEventRow.CreateRow(first, CreatedAt));

        var sameSourceWithAttempt = BuildEvent(
            _fixture.MessageId, _fixture.RecipientId, "null-attempt-dedupe", DeliveryEventType.Queued,
            DeliveryProvenanceClass.ServerObserved, false, null, Guid.NewGuid());
        await _fixture.AssertSqlStateAsync(
            () => _fixture.SaveAsync(DeliveryEventRow.CreateRow(sameSourceWithAttempt, CreatedAt)),
            "23505");

        var sameSourceWithoutAttempt = BuildEvent(
            _fixture.MessageId, _fixture.RecipientId, "null-attempt-dedupe", DeliveryEventType.Queued,
            DeliveryProvenanceClass.ServerObserved, false, null, attempt: null);
        await _fixture.AssertSqlStateAsync(
            () => _fixture.SaveAsync(DeliveryEventRow.CreateRow(sameSourceWithoutAttempt, CreatedAt)),
            "23505");

        Assert.Equal(1, await _fixture.ScalarAsync<long>(
            "SELECT count(*) FROM mailer_delivery_events WHERE quarantined = false AND source_event_id = 'null-attempt-dedupe'"));
        Assert.Equal(1, await _fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_delivery_events"));
    }

    [Fact]
    public async Task Quarantine_And_Submission_Checks_Reject_Invalid_Rows()
    {
        var attempt = Guid.NewGuid();

        // A non-quarantined row must not carry a quarantine reason.
        var withReason = DeliveryEventRow.CreateRow(
            BuildEvent(_fixture.MessageId, _fixture.RecipientId, "check-reason", DeliveryEventType.Delay,
                DeliveryProvenanceClass.TransportRemote, false, null, attempt),
            CreatedAt);
        withReason.QuarantineReason = "unexpected";
        await _fixture.AssertSqlStateAsync(
            () => _fixture.SaveAsync(withReason),
            "23514");

        // A quarantined row must not carry an attempt correlation.
        var quarantined = DeliveryEventRow.CreateRow(
            BuildEvent(_fixture.MessageId, _fixture.RecipientId, "check-attempt", DeliveryEventType.Bounce,
                DeliveryProvenanceClass.TransportRemote, true, DeliveryQuarantineReasons.UnmatchedCorrelation, null),
            CreatedAt);
        quarantined.AttemptId = attempt;
        await _fixture.AssertSqlStateAsync(
            () => _fixture.SaveAsync(quarantined),
            "23514");

        Assert.Equal(0, await _fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_delivery_events"));
    }

    private static DeliveryEvent BuildEvent(
        Guid messageId,
        Guid recipientId,
        string sourceId,
        DeliveryEventType type,
        DeliveryProvenanceClass provenance,
        bool quarantined,
        string? reason,
        Guid? attempt)
    {
        var occurredAt = CreatedAt.AddMinutes(5);
        return new DeliveryEvent
        {
            EventId = $"evt-{sourceId}",
            SchemaVersion = DeliveryEventSchemaVersion.Value,
            TenantId = "acme",
            MessageId = messageId.ToString(),
            RecipientId = recipientId.ToString(),
            AttemptId = quarantined ? null : attempt?.ToString(),
            RouteVersionId = "route-1",
            Type = type,
            OccurredAt = occurredAt,
            ObservedAt = occurredAt.AddMinutes(1),
            ProvenanceClass = provenance,
            SourceNamespace = "test-source",
            SourceEventId = sourceId,
            Quarantined = quarantined,
            QuarantineReason = quarantined ? reason : null,
            RawEventRef = quarantined ? null : "ref-1"
        };
    }

    private static string NormalizeSql(string sql) =>
        string.Join(' ', Regex.Split(sql, @"\s+").Where(part => part.Length > 0));

    private sealed class EventMappingFixture : IAsyncLifetime
    {
        private const string CreateFileName = "007_events.sql";

        public PostgresFixture Fixture = null!;

        public string ConnectionString = "";

        public Guid MessageId { get; private set; }

        public Guid RecipientId { get; private set; }

        public async Task InitializeAsync()
        {
            Fixture = await PostgresFixture.StartAsync();
            var database = $"mailer_events_{Guid.NewGuid():N}";
            ConnectionString = new NpgsqlConnectionStringBuilder(Fixture.ConnectionString)
            {
                Database = database
            }.ConnectionString;

            await ExecuteAdminAsync($"CREATE DATABASE \"{database}\";");
            await ExecuteAsync(ReadMigration("001_tenancy.sql"));
            await ExecuteAsync(ReadMigration("002_credentials.sql"));
            await ExecuteAsync(ReadMigration("003_intake.sql"));
            await ExecuteAsync(ReadMigration("004_quota.sql"));
            await ExecuteAsync(ReadMigration("005_attempt_lease.sql"));
            await ExecuteAsync(ReadMigration("006_templates.sql"));
            await ExecuteAsync(ReadMigration("007_outbox_claim_fence.sql"));
            await ExecuteAsync(ReadMigration(CreateFileName));

            // Seed one message and two recipients directly so the ledger foreign keys have a real
            // composite scope without pulling the intake mapping into the focused test context.
            await ExecuteAsync("""
                INSERT INTO mailer_tenants (tenant_id, created_at) VALUES ('acme', now());
                INSERT INTO mailer_applications (tenant_id, app_id, created_at)
                    VALUES ('acme', 'billing', now());
                INSERT INTO mailer_streams (tenant_id, app_id, stream_id, created_at)
                    VALUES ('acme', 'billing', 'transactional', now());
                INSERT INTO mailer_messages
                    (id, tenant_id, app_id, stream_id, template_id, template_version, content_hash,
                     variables, expires_at, created_at)
                VALUES ('11111111-1111-1111-1111-111111111111', 'acme', 'billing', 'transactional',
                    'welcome', 1, repeat('a', 64), '{}', now() + interval '1 day', now());
                INSERT INTO mailer_recipients (id, message_id, sequence, address, created_at) VALUES
                    ('22222211-1111-1111-1111-111111111111',
                        '11111111-1111-1111-1111-111111111111', 0, 'alice@invalid.test', now()),
                    ('33333311-1111-1111-1111-111111111111',
                        '11111111-1111-1111-1111-111111111111', 1, 'bob@invalid.test', now());
                """);

            MessageId = Guid.Parse("11111111-1111-1111-1111-111111111111");
            RecipientId = Guid.Parse("22222211-1111-1111-1111-111111111111");
        }

        public async Task DisposeAsync()
        {
            try
            {
                await ExecuteAdminAsync($"DROP DATABASE IF EXISTS \"{new NpgsqlConnectionStringBuilder(ConnectionString).Database}\" WITH (FORCE)");
            }
            catch (PostgresException)
            {
                // The disposable database may already be gone; cleanup must not mask a result.
            }

            await Fixture.DisposeAsync();
        }

        public EventTestDbContext CreateContext() =>
            new(new DbContextOptionsBuilder<EventTestDbContext>().UseNpgsql(ConnectionString).Options);

        public async Task SaveAsync(params object[] entities)
        {
            await using var context = CreateContext();
            foreach (var entity in entities)
            {
                context.Add(entity);
            }

            await context.SaveChangesAsync();
        }

        public async Task<long> ScalarAsync<T>(string sql)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            var value = await command.ExecuteScalarAsync();
            return value is long typed ? typed : 0;
        }

        public async Task<string[]> QueryAsync(string sql)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            await using var reader = await command.ExecuteReaderAsync();
            var rows = new System.Collections.Generic.List<string>();
            while (await reader.ReadAsync())
            {
                rows.Add(string.Join(':', Enumerable.Range(0, reader.FieldCount)
                    .Select(index => reader.GetValue(index)?.ToString() ?? "")));
            }

            return rows.ToArray();
        }

        public async Task ExecuteAsync(string sql)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }

        public async Task AssertSqlStateAsync(Func<Task> action, string expectedSqlState)
        {
            var exception = await Assert.ThrowsAnyAsync<Exception>(async () => await action());
            var postgres = exception as PostgresException;
            if (postgres is null && exception is DbUpdateException update)
            {
                postgres = update.InnerException as PostgresException;
            }

            Assert.NotNull(postgres);
            Assert.Equal(expectedSqlState, postgres!.SqlState);
        }

        public async Task ExecuteAdminAsync(string sql) => await ExecuteAdminOnAsync(ConnectionString, sql);

        public static async Task ExecuteAdminOnAsync(string connectionString, string sql)
        {
            await using var connection = new NpgsqlConnection(
                new NpgsqlConnectionStringBuilder(connectionString) { Database = "postgres" }.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }

        public string ReadMigration(string fileName) =>
            File.ReadAllText(Path.Combine(FindMigrationsDirectory(), fileName));

        private static string FindMigrationsDirectory()
        {
            for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            {
                var candidate = Path.Combine(
                    directory.FullName,
                    "services/mailer/src/Mailer.Persistence.PostgreSql/Migrations");
                if (File.Exists(Path.Combine(candidate, CreateFileName)))
                {
                    return candidate;
                }
            }

            throw new InvalidOperationException(
                $"Could not locate {CreateFileName} above the test output; run the tests from the Mailer checkout.");
        }
    }

    private sealed class EventTestDbContext : DbContext
    {
        public EventTestDbContext(DbContextOptions<EventTestDbContext> options) : base(options)
        {
        }

        public DbSet<DeliveryEventRow> Events => Set<DeliveryEventRow>();

        protected override void OnModelCreating(ModelBuilder builder)
        {
            // Mirror the persistence context's existing mappings so the ledger's message/recipient
            // navigations resolve through the already-approved tenancy and intake models.
            TenancyMapping.Apply(builder);
            MessageMapping.Apply(builder);
            EventMapping.Apply(builder);
        }
    }
}