using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Mailer.Domain.Messages;
using Mailer.Domain.Security;
using Mailer.Domain.Tenancy;
using Mailer.Persistence.PostgreSql;
using Mailer.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for the versioned 003 intake schema and its EF mapping. The create script matches
/// the versioned SQL, the model builds the same keys, foreign keys and unique indexes, composite scope
/// foreign keys reject messages and keys whose stream does not exist in their tenant/app, the
/// idempotency unique index is scoped, an outbox dispatch must reference a recipient of the same
/// message, recipient sequences are unique per message, and a written message round-trips through the
/// mapping back to an equal domain record. Runs on a disposable PostgreSQL instance; no live mail.
/// </summary>
[CollectionDefinition("IntakeMigration")]
public sealed class IntakeMigrationCollection : ICollectionFixture<IntakeMigrationFixture>
{
}

/// <summary>
/// One disposable database with 001+002+003 applied and a seeded baseline scope, shared by the tests
/// in the collection. Each test truncates the intake and tenancy rows and reseeds the baseline.
/// </summary>
public sealed class IntakeMigrationFixture : IAsyncLifetime
{
    private const string CreateFileName = "003_intake.sql";

    public PostgresFixture Fixture = null!;

    public string ConnectionString = "";

    private string _database = "";

    public async Task InitializeAsync()
    {
        Fixture = await PostgresFixture.StartAsync();
        _database = $"mailer_intake_{Guid.NewGuid():N}";
        ConnectionString = new NpgsqlConnectionStringBuilder(Fixture.ConnectionString)
        {
            Database = _database
        }.ConnectionString;

        await ExecuteAdminAsync($"CREATE DATABASE \"{_database}\";");
        await ExecuteAsync(ReadMigration("001_tenancy.sql"));
        await ExecuteAsync(ReadMigration("002_credentials.sql"));
        await ExecuteAsync(ReadMigration(CreateFileName));
    }

    public async Task DisposeAsync()
    {
        try
        {
            await ExecuteAdminAsync($"DROP DATABASE IF EXISTS \"{_database}\" WITH (FORCE)");
        }
        catch (PostgresException)
        {
            // The disposable database may already be gone; cleanup must not mask a result.
        }

        await Fixture.DisposeAsync();
    }

    public async Task ResetAsync()
    {
        await ExecuteAsync(
            "TRUNCATE mailer_idempotency, mailer_outbox, mailer_recipients, mailer_messages, " +
            "mailer_sender_identities, mailer_streams, mailer_applications, mailer_tenants CASCADE;");
        await SeedBaselineAsync();
    }

    private async Task SeedBaselineAsync()
    {
        await ExecuteAsync(
            """
            INSERT INTO mailer_tenants (tenant_id, created_at) VALUES ('acme', now()), ('globex', now());
            INSERT INTO mailer_applications (tenant_id, app_id, created_at)
                VALUES ('acme', 'billing', now()), ('globex', 'billing', now());
            INSERT INTO mailer_streams (tenant_id, app_id, stream_id, created_at) VALUES
                ('acme', 'billing', 'transactional', now()),
                ('globex', 'billing', 'transactional', now()),
                ('globex', 'billing', 'reports', now());
            INSERT INTO mailer_sender_identities
                (id, tenant_id, app_id, stream_id, verification_status, verification_method, created_at)
            VALUES ('11111111-1111-1111-1111-111111111111', 'acme', 'billing', 'transactional', 1, 'dkim', now());
            """);
    }

    public MailerDbContext CreateContext(string? connectionString = null) =>
        new(new DbContextOptionsBuilder<MailerDbContext>()
            .UseNpgsql(connectionString ?? ConnectionString)
            .Options);

    public async Task SaveAsync(params object[] entities)
    {
        await using var context = CreateContext();
        foreach (var entity in entities)
        {
            context.Add(entity);
        }

        await context.SaveChangesAsync();
    }

    public async Task AssertSqlStateAsync(Func<Task> action, string expectedSqlState)
    {
        var exception = await Assert.ThrowsAnyAsync<Exception>(async () => await action());
        var postgres = exception as PostgresException
            ?? Assert.IsType<DbUpdateException>(exception).InnerException as PostgresException;

        Assert.NotNull(postgres);
        Assert.Equal(expectedSqlState, postgres!.SqlState);
    }

    public async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<T?> ScalarAsync<T>(string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        var value = await command.ExecuteScalarAsync();
        return value is T typed ? typed : default;
    }

    public async Task<string[]> QueryAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync();

        var rows = new List<string>();
        while (await reader.ReadAsync())
        {
            rows.Add(string.Join(':', Enumerable.Range(0, reader.FieldCount)
                .Select(index => reader.GetValue(index)?.ToString() ?? "")));
        }

        return rows.ToArray();
    }

    /// <summary>
    /// Captures the intake tables' keys, foreign keys, unique indexes and indexes in a normalized,
    /// order-independent form so the versioned SQL and the EF model can be compared structurally.
    /// CHECK constraints are excluded here because the EF model does not declare them; their presence
    /// and effect are asserted against the applied SQL in the migration test.
    /// </summary>
    public async Task<string> CaptureIntakeSchemaAsync(string connectionString)
    {
        var lines = new List<string>();

        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync();

            await using (var constraints = new NpgsqlCommand("""
                SELECT conrelid::regclass::text || ':' || contype::text || ':' || conname || '|' ||
                       COALESCE((SELECT string_agg(a.attname, ',' ORDER BY k.ord)
                                 FROM unnest(con.conkey) WITH ORDINALITY AS k(attnum, ord)
                                 JOIN pg_attribute a ON a.attrelid = con.conrelid AND a.attnum = k.attnum), '') || '|' ||
                       COALESCE(con.confrelid::regclass::text, '') || '|' ||
                       COALESCE((SELECT string_agg(a.attname, ',' ORDER BY k.ord)
                                 FROM unnest(con.confkey) WITH ORDINALITY AS k(attnum, ord)
                                 JOIN pg_attribute a ON a.attrelid = con.conrelid AND a.attnum = k.attnum), '') || '|' ||
                       COALESCE(con.confdeltype::text, '')
                FROM pg_constraint con
                WHERE con.contype IN ('p', 'f', 'u')
                  AND con.conrelid IN ('public.mailer_messages'::regclass, 'public.mailer_recipients'::regclass,
                                      'public.mailer_outbox'::regclass, 'public.mailer_idempotency'::regclass)
                """, connection))
            {
                await using var reader = await constraints.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    lines.Add(reader.GetString(0));
                }
            }

            await using (var indexes = new NpgsqlCommand("""
                SELECT ic.relname || '|' || tc.relname || '|' || ix.indisunique::text || '|' ||
                       COALESCE((SELECT string_agg(a.attname, ',' ORDER BY k.ord)
                                 FROM unnest(ix.indkey) WITH ORDINALITY AS k(attnum, ord)
                                 JOIN pg_attribute a ON a.attrelid = ix.indrelid AND a.attnum = k.attnum), '') || '|' ||
                       COALESCE(pg_get_expr(ix.indpred, ix.indrelid), '')
                FROM pg_index ix
                JOIN pg_class ic ON ic.oid = ix.indexrelid
                JOIN pg_class tc ON tc.oid = ix.indrelid
                WHERE tc.relname IN ('mailer_messages', 'mailer_recipients', 'mailer_outbox', 'mailer_idempotency')
                """, connection))
            {
                await using var reader = await indexes.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    lines.Add(reader.GetString(0));
                }
            }
        }

        return string.Join("\n",
            lines.Select(NormalizeLine).OrderBy(line => line, StringComparer.Ordinal));
    }

    private static string NormalizeLine(string line) =>
        line.Replace(" ", string.Empty).Replace("\"", string.Empty);

    public static string Normalize(string sql) => sql.Replace("\r\n", "\n").TrimEnd();

    public string ReadMigration(string fileName) =>
        File.ReadAllText(Path.Combine(FindMigrationsDirectory(), fileName));

    internal static string FindMigrationsDirectory()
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

    public async Task ExecuteAdminAsync(string sql) => await ExecuteAdminOnAsync(ConnectionString, sql);

    public static async Task ExecuteAdminOnAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(connectionString) { Database = "postgres" }.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}

/// <summary>
/// Focused coverage for the versioned 003 intake schema and its EF mapping. The create script matches
/// the versioned SQL, the model builds the same keys, foreign keys and unique indexes, composite scope
/// foreign keys reject messages and keys whose stream does not exist in their tenant/app, the
/// idempotency unique index is scoped, an outbox dispatch must reference a recipient of the same
/// message, recipient sequences are unique per message, and a written message round-trips through the
/// mapping back to an equal domain record. Runs on a disposable PostgreSQL instance; no live mail.
/// </summary>
public sealed class IntakeMigrationTests : IClassFixture<IntakeMigrationFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset CreatedAt = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset ExpiresAt = CreatedAt.AddDays(1);

    private readonly IntakeMigrationFixture _fixture;

    public IntakeMigrationTests(IntakeMigrationFixture fixture) => _fixture = fixture;

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Migration_Sql_Matches_Versioned_Sql_And_Schema_Enforces_Intake_Constraints()
    {
        Assert.Equal("003", IntakeSchemaVersions.Current);
        Assert.Equal(IntakeMigrationFixture.Normalize(IntakeSchemaVersions.CreateV003),
            IntakeMigrationFixture.Normalize(_fixture.ReadMigration("003_intake.sql")));
        Assert.DoesNotContain("CREATE TABLE", IntakeSchemaVersions.DownV003, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(4, Regex.Matches(IntakeSchemaVersions.DownV003, @"DROP\s+TABLE", RegexOptions.IgnoreCase).Count);

        var catalog = await _fixture.QueryAsync("""
            SELECT conrelid::regclass::text || ':' || conname || ':' || contype::text || ':' || pg_get_constraintdef(oid)
            FROM pg_constraint
            WHERE conrelid IN ('mailer_messages'::regclass, 'mailer_recipients'::regclass,
                              'mailer_outbox'::regclass, 'mailer_idempotency'::regclass)
            """);

        Assert.Contains(catalog, row => row.Contains("pk_mailer_messages") && row.Contains("PRIMARY KEY (id)"));
        Assert.Contains(catalog, row => row.Contains("pk_mailer_recipients") && row.Contains("PRIMARY KEY (id)"));
        Assert.Contains(catalog, row => row.Contains("pk_mailer_outbox") && row.Contains("PRIMARY KEY (id)"));
        Assert.Contains(catalog, row => row.Contains("pk_mailer_idempotency") && row.Contains("PRIMARY KEY (id)"));

        Assert.Contains(catalog, row => row.Contains("fk_mailer_messages_stream")
            && row.Contains("FOREIGN KEY (tenant_id, app_id, stream_id)")
            && row.Contains("REFERENCES mailer_streams")
            && row.Contains("ON DELETE CASCADE"));
        Assert.Contains(catalog, row => row.Contains("fk_mailer_recipients_message")
            && row.Contains("FOREIGN KEY (message_id)")
            && row.Contains("REFERENCES mailer_messages")
            && row.Contains("ON DELETE CASCADE"));
        Assert.Contains(catalog, row => row.Contains("fk_mailer_outbox_recipient")
            && row.Contains("FOREIGN KEY (message_id, recipient_id)")
            && row.Contains("REFERENCES mailer_recipients")
            && row.Contains("ON DELETE CASCADE"));
        Assert.Contains(catalog, row => row.Contains("fk_mailer_outbox_message")
            && row.Contains("FOREIGN KEY (message_id)")
            && row.Contains("REFERENCES mailer_messages"));
        Assert.Contains(catalog, row => row.Contains("fk_mailer_idempotency_stream")
            && row.Contains("FOREIGN KEY (tenant_id, app_id, stream_id)")
            && row.Contains("REFERENCES mailer_streams")
            && row.Contains("ON DELETE CASCADE"));
        Assert.Contains(catalog, row => row.Contains("fk_mailer_idempotency_message")
            && row.Contains("FOREIGN KEY (message_id)")
            && row.Contains("REFERENCES mailer_messages"));

        Assert.Contains(catalog, row => row.Contains("ux_mailer_recipients_message_recipient")
            && row.Contains("UNIQUE (message_id, id)"));

        Assert.Contains(catalog, row => row.Contains("ck_mailer_messages_content_hash"));
        Assert.Contains(catalog, row => row.Contains("ck_mailer_messages_template_version"));
        Assert.Contains(catalog, row => row.Contains("ck_mailer_messages_timestamps"));
        Assert.Contains(catalog, row => row.Contains("ck_mailer_recipients_sequence"));
        Assert.Contains(catalog, row => row.Contains("ck_mailer_recipients_address"));
        Assert.Contains(catalog, row => row.Contains("ck_mailer_outbox_sequence"));
        Assert.Contains(catalog, row => row.Contains("ck_mailer_outbox_timestamps"));
        Assert.Contains(catalog, row => row.Contains("ck_mailer_outbox_state"));
        Assert.Contains(catalog, row => row.Contains("ck_mailer_idempotency_key"));
        Assert.Contains(catalog, row => row.Contains("ck_mailer_idempotency_content_hash"));
        Assert.Contains(catalog, row => row.Contains("ck_mailer_idempotency_timestamps"));

        var indexes = await _fixture.QueryAsync("""
            SELECT indexname || ':' || indexdef
            FROM pg_indexes
            WHERE schemaname = 'public'
              AND tablename IN ('mailer_messages', 'mailer_recipients', 'mailer_outbox', 'mailer_idempotency')
            """);
        Assert.Contains(indexes, row => row.Contains("ix_mailer_messages_scope")
            && row.Contains("btree (tenant_id, app_id, stream_id)"));
        Assert.Contains(indexes, row => row.Contains("ux_mailer_recipients_message_sequence")
            && row.Contains("btree (message_id, sequence)"));
        Assert.Contains(indexes, row => row.Contains("ix_mailer_outbox_claim")
            && row.Contains("btree (state, available_at)")
            && row.Contains("WHERE (state = 0)"));
        Assert.Contains(indexes, row => row.Contains("ix_mailer_idempotency_message")
            && row.Contains("btree (message_id)"));
        Assert.Contains(indexes, row => row.Contains("ux_mailer_idempotency_scope_key")
            && row.Contains("USING btree (tenant_id, app_id, stream_id, idempotency_key)"));

        var columns = await _fixture.QueryAsync("""
            SELECT table_name || '.' || column_name || ':' || data_type
            FROM information_schema.columns
            WHERE table_schema = 'public'
              AND table_name IN ('mailer_messages', 'mailer_recipients', 'mailer_outbox', 'mailer_idempotency')
            ORDER BY table_name, ordinal_position
            """);
        Assert.Contains(columns, row => row.StartsWith("mailer_messages.content_hash:text", StringComparison.Ordinal));
        Assert.Contains(columns, row => row.StartsWith("mailer_messages.variables:text", StringComparison.Ordinal));
        Assert.Contains(columns, row => row.StartsWith("mailer_recipients.address:text", StringComparison.Ordinal));
        Assert.DoesNotContain(columns, row =>
            row.Contains("receipt", StringComparison.OrdinalIgnoreCase)
            || row.Contains("provider", StringComparison.OrdinalIgnoreCase)
            || row.Contains("raw_key", StringComparison.OrdinalIgnoreCase)
            || row.Contains("secret", StringComparison.OrdinalIgnoreCase));

        // The rollback removes only the intake rows and the create script is repeatable.
        await _fixture.ExecuteAsync(IntakeSchemaVersions.DownV003);
        Assert.Equal(0, await _fixture.ScalarAsync<long>(
            "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' " +
            "AND table_name IN ('mailer_messages', 'mailer_recipients', 'mailer_outbox', 'mailer_idempotency')"));

        await _fixture.ExecuteAsync(_fixture.ReadMigration("003_intake.sql"));
        Assert.Equal(4, await _fixture.ScalarAsync<long>(
            "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' " +
            "AND table_name IN ('mailer_messages', 'mailer_recipients', 'mailer_outbox', 'mailer_idempotency')"));
    }

    [Fact]
    public async Task Versioned_Sql_And_Model_Build_Matching_Keys_Foreign_Keys_And_Unique_Indexes()
    {
        var fromSql = await _fixture.CaptureIntakeSchemaAsync(_fixture.ConnectionString);

        var modelDatabase = $"mailer_intake_model_{Guid.NewGuid():N}";
        var modelConnectionString = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString)
        {
            Database = modelDatabase
        }.ConnectionString;

        try
        {
            await IntakeMigrationFixture.ExecuteAdminOnAsync(modelConnectionString, $"CREATE DATABASE \"{modelDatabase}\";");
            await using (var context = _fixture.CreateContext(modelConnectionString))
            {
                await context.Database.EnsureCreatedAsync();
            }

            var fromModel = await _fixture.CaptureIntakeSchemaAsync(modelConnectionString);
            Assert.True(
                string.Equals(fromModel, fromSql, StringComparison.Ordinal),
                "MODEL SCHEMA:\n" + fromModel + "\n\nVERSIONED SQL SCHEMA:\n" + fromSql);
        }
        finally
        {
            await IntakeMigrationFixture.ExecuteAdminOnAsync(modelConnectionString, $"DROP DATABASE IF EXISTS \"{modelDatabase}\" WITH (FORCE)");
        }
    }

    [Fact]
    public async Task Message_Recipients_Outbox_And_Key_Round_Trip_Through_The_Mapping()
    {
        var scope = Scope.Create(TenantId.Create("acme"), AppId.Create("billing"), StreamId.Create("transactional"));
        var sender = SenderIdentity.Create(scope, SenderVerificationStatus.Verified, "dkim");
        var variables = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["orderId"] = "A-1",
            ["variant"] = "a"
        };

        var message = Message.Create(
            scope,
            sender,
            "welcome",
            3,
            variables,
            new[]
            {
                Recipient.Create("alice@invalid.test", 0, CreatedAt),
                Recipient.Create("bob@invalid.test", 1, CreatedAt)
            },
            ExpiresAt,
            CreatedAt);

        var messageRow = MessageMapping.CreateRow(message);
        var dispatch = OutboxItem.Create(
            Guid.NewGuid(), message.Id, message.Recipients[0].Id, 0, CreatedAt, CreatedAt);
        var key = IdempotencyRecord.Create(scope, "key-0043", message, CreatedAt.AddDays(7), CreatedAt);

        await _fixture.SaveAsync(messageRow, MessageMapping.CreateRow(dispatch), MessageMapping.CreateRow(key));

        await using var read = _fixture.CreateContext();
        var loaded = await read.Messages.Include(row => row.Recipients)
            .SingleAsync(row => row.Id == message.Id);
        var loadedDispatch = await read.Outbox.SingleAsync(row => row.Id == dispatch.Id);
        var loadedKey = await read.IdempotencyKeys.SingleAsync(row => row.MessageId == message.Id);

        Assert.Equal(message.ContentHash, loaded.ContentHash);
        Assert.Equal("welcome", loaded.TemplateId);
        Assert.Equal(3, loaded.TemplateVersion);
        Assert.Equal(CreatedAt, loaded.CreatedAt);
        Assert.Equal(ExpiresAt, loaded.ExpiresAt);
        Assert.Equal(2, loaded.Recipients.Count);
        Assert.Equal(
            message.Recipients.Select(recipient => recipient.Sequence).OrderBy(sequence => sequence),
            loaded.Recipients.Select(recipient => recipient.Sequence).OrderBy(sequence => sequence));
        Assert.Equal(
            message.Recipients.Select(recipient => recipient.Address).OrderBy(address => address, StringComparer.Ordinal),
            loaded.Recipients.Select(recipient => recipient.Address).OrderBy(address => address, StringComparer.Ordinal));

        Assert.Equal(0, (int)loadedDispatch.State);
        Assert.Equal(CreatedAt, loadedDispatch.AvailableAt);
        Assert.Equal("key-0043", loadedKey.IdempotencyKey);
        Assert.Equal(message.ContentHash, loadedKey.ContentHash);
        Assert.Equal(scope, Scope.Create(loadedKey.TenantId, loadedKey.AppId, loadedKey.StreamId));

        var restored = messageRow.ToMessage(sender, loaded.Recipients);
        Assert.Equal(message.Id, restored.Id);
        Assert.Equal(message.ContentHash, restored.ContentHash);
        Assert.Equal(message.TemplateId, restored.TemplateId);
        Assert.Equal(message.TemplateVersion, restored.TemplateVersion);
        Assert.Equal(message.Variables.Count, restored.Variables.Count);
        Assert.Equal(message.Variables["orderId"], restored.Variables["orderId"]);
        Assert.Equal(message.Variables["variant"], restored.Variables["variant"]);
        Assert.Equal(message.Recipients.Count, restored.Recipients.Count);

        foreach (var recipient in message.Recipients)
        {
            var restoredRecipient = restored.Recipients.Single(candidate => candidate.Id == recipient.Id);
            Assert.Equal(recipient.Sequence, restoredRecipient.Sequence);
            Assert.Equal(recipient.Address, restoredRecipient.Address);
        }

        Assert.True(key.Matches(restored.Id, restored.ContentHash));
        Assert.True(loadedKey.ToRecord(restored).IsActiveAt(CreatedAt.AddHours(1)));
    }

    [Fact]
    public async Task Duplicate_Idempotency_Key_In_Same_Scope_Is_Rejected_But_Scoped_To_That_Scope()
    {
        var acme = Scope.Create(TenantId.Create("acme"), AppId.Create("billing"), StreamId.Create("transactional"));
        var globex = Scope.Create(TenantId.Create("globex"), AppId.Create("billing"), StreamId.Create("transactional"));

        var first = CreateMessage(acme, "welcome", 1);
        var conflicting = CreateMessage(acme, "welcome", 2);
        var otherScope = CreateMessage(globex, "welcome", 1);

        await _fixture.SaveAsync(
            MessageMapping.CreateRow(first),
            MessageMapping.CreateRow(IdempotencyRecord.Create(acme, "duplicate-key", first, ExpiresAt, CreatedAt)));

        await _fixture.AssertSqlStateAsync(
            () => _fixture.SaveAsync(
                MessageMapping.CreateRow(conflicting),
                MessageMapping.CreateRow(IdempotencyRecord.Create(acme, "duplicate-key", conflicting, ExpiresAt, CreatedAt))),
            "23505");

        // The same key text in another scope is a different record and must be accepted.
        await _fixture.SaveAsync(
            MessageMapping.CreateRow(otherScope),
            MessageMapping.CreateRow(IdempotencyRecord.Create(globex, "duplicate-key", otherScope, ExpiresAt, CreatedAt)));

        Assert.Equal(2, await _fixture.ScalarAsync<long>(
            "SELECT count(*) FROM mailer_idempotency WHERE idempotency_key = 'duplicate-key'"));
        Assert.Equal(1, await _fixture.ScalarAsync<long>(
            "SELECT count(*) FROM mailer_idempotency WHERE idempotency_key = 'duplicate-key' AND tenant_id = 'acme'"));
    }

    [Fact]
    public async Task Cross_Tenant_Message_And_Key_Attach_Are_Rejected_By_The_Composite_Scope_Foreign_Keys()
    {
        var missingStream = Scope.Create(TenantId.Create("acme"), AppId.Create("billing"), StreamId.Create("reports"));
        var message = CreateMessage(missingStream, "welcome", 1);

        // acme has no reports stream, so the composite scope foreign key must reject the message.
        await _fixture.AssertSqlStateAsync(
            () => _fixture.SaveAsync(MessageMapping.CreateRow(message)),
            "23503");

        var valid = CreateMessage(
            Scope.Create(TenantId.Create("acme"), AppId.Create("billing"), StreamId.Create("transactional")),
            "welcome",
            1);
        var key = IdempotencyRecord.Create(
            Scope.Create(TenantId.Create("acme"), AppId.Create("billing"), StreamId.Create("transactional")),
            "orphan-key",
            valid,
            ExpiresAt,
            CreatedAt);

        var keyRow = MessageMapping.CreateRow(key);
        keyRow.StreamId = StreamId.Create("missing");

        await _fixture.AssertSqlStateAsync(
            () => _fixture.SaveAsync(MessageMapping.CreateRow(valid), keyRow),
            "23503");
    }

    [Fact]
    public async Task Outbox_Dispatch_To_Another_Messages_Recipient_Is_Rejected_By_The_Composite_Foreign_Key()
    {
        var scope = Scope.Create(TenantId.Create("acme"), AppId.Create("billing"), StreamId.Create("transactional"));
        var first = CreateMessage(scope, "welcome", 1);
        var second = CreateMessage(scope, "welcome", 2);

        await _fixture.SaveAsync(MessageMapping.CreateRow(first), MessageMapping.CreateRow(second));

        var valid = OutboxItem.Create(
            Guid.NewGuid(), first.Id, first.Recipients[0].Id, 0, CreatedAt, CreatedAt);
        await _fixture.SaveAsync(MessageMapping.CreateRow(valid));

        // The recipient belongs to the first message, so a dispatch under the second message must fail.
        var foreign = OutboxItem.Create(
            Guid.NewGuid(), second.Id, first.Recipients[0].Id, 0, CreatedAt, CreatedAt);
        await _fixture.AssertSqlStateAsync(
            () => _fixture.SaveAsync(MessageMapping.CreateRow(foreign)),
            "23503");

        Assert.Equal(1, await _fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_outbox"));
    }

    [Fact]
    public async Task Duplicate_Recipient_Sequence_Is_Rejected_And_Sequences_Are_Per_Message()
    {
        var scope = Scope.Create(TenantId.Create("acme"), AppId.Create("billing"), StreamId.Create("transactional"));
        var first = CreateMessage(scope, "welcome", 1, "alice@invalid.test", "bob@invalid.test");
        var second = CreateMessage(scope, "welcome", 2, "alice@invalid.test");

        await _fixture.SaveAsync(MessageMapping.CreateRow(first), MessageMapping.CreateRow(second));

        var duplicateSequence = new RecipientRow
        {
            Id = Guid.NewGuid(),
            MessageId = first.Id,
            Sequence = 1,
            Address = "carol@invalid.test",
            CreatedAt = CreatedAt
        };

        await _fixture.AssertSqlStateAsync(
            () => _fixture.SaveAsync(duplicateSequence),
            "23505");

        // The same sequence is valid in another message.
        var otherMessageSequence = new RecipientRow
        {
            Id = Guid.NewGuid(),
            MessageId = second.Id,
            Sequence = 1,
            Address = "dave@invalid.test",
            CreatedAt = CreatedAt
        };
        await _fixture.SaveAsync(otherMessageSequence);

        // The address column rejects whitespace (header injection) while sequences stay valid.
        var invalidAddress = new RecipientRow
        {
            Id = Guid.NewGuid(),
            MessageId = second.Id,
            Sequence = 2,
            Address = "eve invalid@invalid.test",
            CreatedAt = CreatedAt
        };
        await _fixture.AssertSqlStateAsync(
            () => _fixture.SaveAsync(invalidAddress),
            "23514");
    }

    private static Message CreateMessage(Scope scope, string templateId, int templateVersion, params string[] addresses)
    {
        var sender = SenderIdentity.Create(scope, SenderVerificationStatus.Verified, "dkim");
        var list = addresses.Length == 0
            ? new[] { "alice@invalid.test", "bob@invalid.test" }
            : addresses;
        var recipients = list.Select((address, index) => Recipient.Create(address, index, CreatedAt)).ToArray();

        return Message.Create(
            scope,
            sender,
            templateId,
            templateVersion,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["template"] = templateId },
            recipients,
            ExpiresAt,
            CreatedAt);
    }
}
