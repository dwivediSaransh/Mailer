using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Mailer.Application.Templates;
using Mailer.Domain.Messages;
using Mailer.Domain.Templates;
using Mailer.Domain.Tenancy;
using Mailer.Persistence.PostgreSql;
using Mailer.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused persistence tests for versioned templates (MLR-0066). Local fixture only: a disposable
/// PostgreSQL database per test class built from migrations 001-006, no container creation and no
/// live server. The assertions pin the three acceptance behaviors: the scoped key makes a version
/// number unique per logical template and scope, a published version cannot be rewritten or removed
/// (the database trigger rejects the UPDATE/DELETE and re-publishing returns AlreadyPublished), and
/// every read or publish outside the owning scope is denied as NotFound instead of leaking the row.
/// </summary>
public sealed class TemplateStoreTests : IAsyncLifetime
{
    private const string TemplateId = "welcome_email";
    private const string OtherTemplateId = "reminder_email";
    private const string ContentV1 = "Hello {{Name}}, welcome to the mailbox.";
    private const string ContentV2 = "Hello {{Name}}, welcome to the mailbox (updated).";
    private const string ContentOther = "Hello {{Name}}, hello from another tenant.";
    private const string Approver = "billing-owner";
    private const string VariableSchemaMigration = "021_template_variable_schema.sql";

    private static readonly DateTimeOffset CreatedAt = new(2026, 12, 21, 3, 15, 0, TimeSpan.Zero);

    private static readonly DateTimeOffset PublishedAtV1 = new(2026, 12, 21, 4, 0, 0, TimeSpan.Zero);

    private static readonly DateTimeOffset PublishedAtV2 = new(2026, 12, 21, 5, 30, 0, TimeSpan.Zero);

    private PostgresFixture _fixture = null!;

    private string _database = string.Empty;

    private string _connectionString = string.Empty;

    public async Task InitializeAsync()
    {
        _fixture = await PostgresFixture.StartAsync();
        _database = $"mailer_template_{Guid.NewGuid():N}";
        _connectionString = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString)
        {
            Database = _database
        }.ConnectionString;

        await ExecuteAdminAsync($"CREATE DATABASE \"{_database}\";");
        await ExecuteAsync(ReadMigration("001_tenancy.sql"));
        await ExecuteAsync(ReadMigration("002_credentials.sql"));
        await ExecuteAsync(ReadMigration("003_intake.sql"));
        await ExecuteAsync(ReadMigration("004_quota.sql"));
        await ExecuteAsync(ReadMigration("005_attempt_lease.sql"));
        await ExecuteAsync(ReadMigration("006_templates.sql"));
        await SeedBaselineAsync();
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

        await _fixture.DisposeAsync();
    }

    [Fact]
    public async Task PublishedSchemaReadsAreFullyScopedAndKeepDeclarationOrder()
    {
        await ExecuteAsync(ReadMigration(VariableSchemaMigration));
        var owner = ScopeA();
        var other = ScopeB();
        var ownerSchema = TemplateVariableSchema.Create([
            TemplateVariableDefinition.Create("Name", TemplateVariableType.String, true, 42),
            TemplateVariableDefinition.Create("Due", TemplateVariableType.DateTime, false, 36)
        ]);
        var otherSchema = TemplateVariableSchema.Create([
            TemplateVariableDefinition.Create("Name", TemplateVariableType.Number, false, 10)
        ]);

        Assert.Throws<NotSupportedException>(() =>
            ((IList<TemplateVariableDefinition>)ownerSchema.Variables)[0] = otherSchema.Variables[0]);

        await using var context = CreateContext();
        var store = new TemplateStore(context);
        Assert.Equal(TemplateStoreDecision.Created,
            (await store.CreateDraftWithSchemaAsync(owner, TemplateId, 1, ContentV1, CreatedAt, ownerSchema)).Decision);
        Assert.Null(await store.GetPublishedWithSchemaAsync(owner, TemplateId, 1));
        Assert.Equal(TemplateStoreDecision.Published,
            (await store.PublishAsync(owner, TemplateId, 1, Approver, PublishedAtV1)).Decision);
        Assert.Null(await store.GetPublishedWithSchemaAsync(other, TemplateId, 1));

        Assert.Equal(TemplateStoreDecision.Created,
            (await store.CreateDraftWithSchemaAsync(other, TemplateId, 1, ContentOther, CreatedAt, otherSchema)).Decision);
        Assert.Equal(TemplateStoreDecision.Published,
            (await store.PublishAsync(other, TemplateId, 1, Approver, PublishedAtV1)).Decision);
        var ownerRead = Assert.IsType<PublishedTemplateWithSchema>(await store.GetPublishedWithSchemaAsync(owner, TemplateId, 1));
        var otherRead = Assert.IsType<PublishedTemplateWithSchema>(await store.GetPublishedWithSchemaAsync(other, TemplateId, 1));
        Assert.Equal(owner, ownerRead.Version.Template.Scope);
        Assert.Equal(other, otherRead.Version.Template.Scope);
        Assert.Collection(Assert.IsType<TemplateVariableSchema>(ownerRead.Schema).Variables,
            name => Assert.Equal(("Name", TemplateVariableType.String, true, 42), (name.Name, name.Type, name.Required, name.MaxLength)),
            due => Assert.Equal(("Due", TemplateVariableType.DateTime, false, 36), (due.Name, due.Type, due.Required, due.MaxLength)));
        var separate = Assert.Single(Assert.IsType<TemplateVariableSchema>(otherRead.Schema).Variables);
        Assert.Equal(("Name", TemplateVariableType.Number, false, 10),
            (separate.Name, separate.Type, separate.Required, separate.MaxLength));

        var foreignStream = Scope.Create(other.Tenant, other.App, StreamId.Create("reports"));
        var foreignApp = Scope.Create(other.Tenant, AppId.Create("reports"), other.Stream);
        Assert.Null(await store.GetPublishedWithSchemaAsync(foreignStream, TemplateId, 1));
        Assert.Null(await store.GetPublishedWithSchemaAsync(foreignApp, TemplateId, 1));
        Assert.Null(await store.GetPublishedWithSchemaAsync(owner, OtherTemplateId, 1));
        Assert.Null(await store.GetPublishedWithSchemaAsync(owner, TemplateId, 2));
    }

    [Fact]
    public async Task LegacyPublishedVersionSurvivesForwardMigrationAndDiffersFromEmptySchema()
    {
        var scope = ScopeA();
        await using var context = CreateContext();
        var store = new TemplateStore(context);
        await store.CreateDraftAsync(scope, TemplateId, 1, ContentV1, CreatedAt);
        Assert.Equal(TemplateStoreDecision.Published,
            (await store.PublishAsync(scope, TemplateId, 1, Approver, PublishedAtV1)).Decision);

        await ExecuteAsync(ReadMigration(VariableSchemaMigration));
        var legacy = Assert.IsType<PublishedTemplateWithSchema>(await store.GetPublishedWithSchemaAsync(scope, TemplateId, 1));
        Assert.Null(legacy.Schema);
        Assert.Equal(ContentV1, legacy.Version.Content);

        await store.CreateDraftWithSchemaAsync(scope, TemplateId, 2, "No variables.", CreatedAt, TemplateVariableSchema.Empty);
        Assert.Equal(TemplateStoreDecision.Published,
            (await store.PublishAsync(scope, TemplateId, 2, Approver, PublishedAtV2)).Decision);
        var empty = Assert.IsType<PublishedTemplateWithSchema>(await store.GetPublishedWithSchemaAsync(scope, TemplateId, 2));
        Assert.Empty(Assert.IsType<TemplateVariableSchema>(empty.Schema).Variables);

        var rejected = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
            "UPDATE mailer_templates SET variable_schema = '[]'::jsonb WHERE version = 1"));
        Assert.Equal(PostgresErrorCodes.RestrictViolation, rejected.SqlState);
        Assert.Null((await store.GetPublishedWithSchemaAsync(scope, TemplateId, 1))!.Schema);
    }

    [Fact]
    public async Task TypedDraftWriteRejectsTooManyDeclarationsAndSqlRejectsInvalidShapes()
    {
        await ExecuteAsync(ReadMigration(VariableSchemaMigration));
        var tooMany = TemplateVariableSchema.Create(Enumerable.Range(0, Message.MaxVariables + 1).Select(index =>
            TemplateVariableDefinition.Create($"v{index}", TemplateVariableType.String, false, 12)));
        var scope = ScopeA();
        await using var context = CreateContext();
        var store = new TemplateStore(context);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await store.CreateDraftWithSchemaAsync(scope, TemplateId, 1, ContentV1, CreatedAt, tooMany));
        Assert.Empty(await store.GetVersionsAsync(scope, TemplateId));

        Assert.Equal(TemplateStoreDecision.Created,
            (await store.CreateDraftAsync(scope, TemplateId, 1, ContentV1, CreatedAt)).Decision);
        foreach (string value in new[]
        {
            "'null'::jsonb", "'{}'::jsonb",
            $"(SELECT jsonb_agg(0) FROM generate_series(1, {Message.MaxVariables + 1}))"
        })
        {
            var rejected = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
                $"UPDATE mailer_templates SET variable_schema = {value}"));
            Assert.Equal(PostgresErrorCodes.CheckViolation, rejected.SqlState);
        }
    }

    [Theory]
    [InlineData("""[{"Name":"Name","Type":0,"MaxLength":10}]""")]
    [InlineData("""[{"Name":"Name","Type":123,"Required":true,"MaxLength":10}]""")]
    [InlineData("""[{"Name":"Name","Type":0,"Required":false,"MaxLength":0}]""")]
    [InlineData("""[{"Name":"Name","Type":0,"Required":false,"MaxLength":5},{"Name":"Name","Type":0,"Required":true,"MaxLength":10}]""")]
    [InlineData("[null]")]
    public async Task CorruptDeclarationsCannotResolveAsAnAuthoritativeSchema(string json)
    {
        await ExecuteAsync(ReadMigration(VariableSchemaMigration));
        var scope = ScopeA();
        await using var context = CreateContext();
        var store = new TemplateStore(context);
        await store.CreateDraftAsync(scope, TemplateId, 1, ContentV1, CreatedAt);
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "UPDATE mailer_templates SET variable_schema = CAST(@json AS jsonb)", connection);
        command.Parameters.AddWithValue("json", json);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
        Assert.Equal(TemplateStoreDecision.Published,
            (await store.PublishAsync(scope, TemplateId, 1, Approver, PublishedAtV1)).Decision);
        Assert.NotNull(await store.GetPublishedAsync(scope, TemplateId, 1));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.GetPublishedWithSchemaAsync(scope, TemplateId, 1));
    }

    [Fact]
    public async Task CreateDraft_Then_Publish_Returns_Immutable_Published_Version()
    {
        var store = CreateStore();
        var scope = ScopeA();

        var draft = await store.CreateDraftAsync(scope, TemplateId, 1, ContentV1, CreatedAt);
        Assert.Equal(TemplateStoreDecision.Created, draft.Decision);
        Assert.NotNull(draft.Version);
        Assert.True(draft.Version!.IsDraft);
        Assert.Equal(TemplateVersion.ComputeContentHash(ContentV1), draft.Version!.ContentHash);
        Assert.Null(draft.Version!.ApprovedBy);
        Assert.Null(draft.Version!.PublishedAt);

        // A draft is not a published version.
        Assert.Null(await store.GetPublishedAsync(scope, TemplateId, 1));
        Assert.Single(await store.GetVersionsAsync(scope, TemplateId));

        var published = await store.PublishAsync(scope, TemplateId, 1, Approver, PublishedAtV1);
        Assert.Equal(TemplateStoreDecision.Published, published.Decision);
        Assert.NotNull(published.Version);
        Assert.True(published.Version!.IsPublished);
        Assert.Equal(ContentV1, published.Version.Content);
        Assert.Equal(TemplateVersion.ComputeContentHash(ContentV1), published.Version.ContentHash);
        Assert.Equal(Approver, published.Version.ApprovedBy);
        Assert.Equal(scope, published.Version.ApprovedScope);
        Assert.Equal(PublishedAtV1, published.Version.PublishedAt);

        var read = await store.GetPublishedAsync(scope, TemplateId, 1);
        Assert.NotNull(read);
        Assert.Equal(published.Version, read);
        Assert.Equal(published.Version, await store.GetLatestPublishedAsync(scope, TemplateId));
    }

    [Fact]
    public async Task Duplicate_Version_In_Same_Scope_Is_Rejected_And_Writes_Nothing()
    {
        var store = CreateStore();
        var scope = ScopeA();

        Assert.Equal(TemplateStoreDecision.Created, (await store.CreateDraftAsync(scope, TemplateId, 1, ContentV1, CreatedAt)).Decision);

        var duplicate = await store.CreateDraftAsync(scope, TemplateId, 1, ContentV2, CreatedAt);
        Assert.Equal(TemplateStoreDecision.DuplicateVersion, duplicate.Decision);
        Assert.Null(duplicate.Version);
        Assert.Single(await store.GetVersionsAsync(scope, TemplateId));

        // A different version in the same scope is a new logical version, not a duplicate.
        Assert.Equal(TemplateStoreDecision.Created, (await store.CreateDraftAsync(scope, TemplateId, 2, ContentV2, CreatedAt)).Decision);
        Assert.Equal(new[] { 1, 2 }, (await store.GetVersionsAsync(scope, TemplateId)).Select(version => version.Version));

        // The same version number in a different scope is a different logical template version.
        Assert.Equal(TemplateStoreDecision.Created, (await store.CreateDraftAsync(ScopeB(), TemplateId, 1, ContentOther, CreatedAt)).Decision);
    }

    [Fact]
    public async Task Published_Version_Cannot_Be_Updated_Or_Deleted_At_Database_Level()
    {
        var store = CreateStore();
        var scope = ScopeA();
        await store.CreateDraftAsync(scope, TemplateId, 1, ContentV1, CreatedAt);
        var published = await store.PublishAsync(scope, TemplateId, 1, Approver, PublishedAtV1);
        Assert.NotNull(published.Version);

        var tampered = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
            $"UPDATE mailer_templates SET content = 'tampered' WHERE template_id = '{TemplateId}' AND version = 1"));
        Assert.Equal("23001", tampered.SqlState);

        var deleted = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
            $"DELETE FROM mailer_templates WHERE template_id = '{TemplateId}' AND version = 1"));
        Assert.Equal("23001", deleted.SqlState);

        // Re-publishing an existing version is refused by the store and changes nothing.
        var republish = await store.PublishAsync(scope, TemplateId, 1, "someone-else", PublishedAtV2);
        Assert.Equal(TemplateStoreDecision.AlreadyPublished, republish.Decision);
        Assert.NotNull(republish.Version);
        Assert.Equal(ContentV1, republish.Version!.Content);
        Assert.Equal(PublishedAtV1, republish.Version.PublishedAt);

        var row = await ScalarAsync<string>(
            $"SELECT content FROM mailer_templates WHERE template_id = '{TemplateId}' AND version = 1");
        Assert.Equal(ContentV1, row);
    }

    [Fact]
    public async Task Cross_Tenant_Read_Is_Denied_And_Cross_Scope_Publish_Finds_Nothing()
    {
        var store = CreateStore();
        var owner = ScopeA();
        var other = ScopeB();

        Assert.Equal(TemplateStoreDecision.Created, (await store.CreateDraftAsync(owner, TemplateId, 1, ContentV1, CreatedAt)).Decision);
        Assert.Equal(TemplateStoreDecision.Published, (await store.PublishAsync(owner, TemplateId, 1, Approver, PublishedAtV1)).Decision);

        // The same template id/version under another tenant is not visible at all.
        Assert.Null(await store.GetPublishedAsync(other, TemplateId, 1));
        Assert.Null(await store.GetLatestPublishedAsync(other, TemplateId));
        Assert.Empty(await store.GetVersionsAsync(other, TemplateId));

        // Publishing from the other scope refuses instead of modifying the owner's row.
        var foreignPublish = await store.PublishAsync(other, TemplateId, 1, Approver, PublishedAtV2);
        Assert.Equal(TemplateStoreDecision.NotFound, foreignPublish.Decision);
        Assert.Null(foreignPublish.Version);

        var ownerRow = await store.GetPublishedAsync(owner, TemplateId, 1);
        Assert.NotNull(ownerRow);
        Assert.Equal(ContentV1, ownerRow!.Content);
        Assert.Equal(PublishedAtV1, ownerRow.PublishedAt);

        // The other scope may have its own independent version 1 of the same template id.
        Assert.Equal(TemplateStoreDecision.Created, (await store.CreateDraftAsync(other, TemplateId, 1, ContentOther, CreatedAt)).Decision);
        Assert.Equal(TemplateStoreDecision.Published, (await store.PublishAsync(other, TemplateId, 1, Approver, PublishedAtV2)).Decision);
        Assert.Equal(ContentOther, (await store.GetPublishedAsync(other, TemplateId, 1))!.Content);
        Assert.Equal(ContentV1, (await store.GetPublishedAsync(owner, TemplateId, 1))!.Content);
    }

    [Fact]
    public async Task New_Published_Version_Does_Not_Alter_Earlier_Published_Version()
    {
        var store = CreateStore();
        var scope = ScopeA();

        await store.CreateDraftAsync(scope, TemplateId, 1, ContentV1, CreatedAt);
        Assert.Equal(TemplateStoreDecision.Published, (await store.PublishAsync(scope, TemplateId, 1, Approver, PublishedAtV1)).Decision);

        await store.CreateDraftAsync(scope, TemplateId, 2, ContentV2, CreatedAt);
        Assert.Equal(TemplateStoreDecision.Published, (await store.PublishAsync(scope, TemplateId, 2, Approver, PublishedAtV2)).Decision);

        Assert.Equal(ContentV1, (await store.GetPublishedAsync(scope, TemplateId, 1))!.Content);
        Assert.Equal(ContentV2, (await store.GetPublishedAsync(scope, TemplateId, 2))!.Content);
        Assert.Equal(new[] { 1, 2 }, (await store.GetVersionsAsync(scope, TemplateId)).Select(version => version.Version));
        Assert.Equal(2, (await store.GetLatestPublishedAsync(scope, TemplateId))!.Version);

        var versions = await store.GetVersionsAsync(scope, TemplateId);
        Assert.Equal(new[] { 1, 2 }, versions.Select(version => version.Version));
        Assert.All(versions, version => Assert.True(version.IsPublished));
        Assert.Equal(
            new[] { TemplateVersion.ComputeContentHash(ContentV1), TemplateVersion.ComputeContentHash(ContentV2) },
            versions.Select(version => version.ContentHash));
    }

    [Fact]
    public async Task Migration_Sql_Matches_Versioned_Ef_Sql_And_Carries_The_Scope_Unique_Key_And_Immutability_Trigger()
    {
        var migrations = FindMigrationsDirectory();
        var createPath = Path.Combine(migrations, "006_templates.sql");
        Assert.True(File.Exists(createPath));
        Assert.Equal(Normalize(TemplateSchemaVersions.CreateV006), Normalize(File.ReadAllText(createPath)));
        Assert.Contains("ux_mailer_templates_scope_version", File.ReadAllText(createPath));
        Assert.Contains("trg_mailer_templates_immutable", File.ReadAllText(createPath));
        Assert.Contains("mailer_templates_forbid_immutable_change", File.ReadAllText(createPath));
        Assert.Single(Regex.Matches(File.ReadAllText(createPath), @"CREATE\s+TRIGGER", RegexOptions.IgnoreCase));
        Assert.DoesNotContain("DROP TABLE", File.ReadAllText(createPath), StringComparison.OrdinalIgnoreCase);

        var catalog = await QueryAsync(
            """
            SELECT conrelid::regclass::text || ':' || conname || ':' || contype::text || ':' || pg_get_constraintdef(oid)
            FROM pg_constraint
            WHERE conrelid = 'mailer_templates'::regclass
            """);
        Assert.Contains(catalog, row => row.Contains("pk_mailer_templates", StringComparison.Ordinal));
        Assert.Contains(catalog, row => row.Contains("ux_mailer_templates_scope_version", StringComparison.Ordinal)
            && row.Contains("UNIQUE (tenant_id, app_id, stream_id, template_id, version)", StringComparison.Ordinal));
        Assert.Contains(catalog, row => row.Contains("fk_mailer_templates_stream", StringComparison.Ordinal)
            && row.Contains("REFERENCES mailer_streams", StringComparison.Ordinal));
        Assert.Contains(catalog, row => row.Contains("ck_mailer_templates_state", StringComparison.Ordinal)
            && row.Contains("= ANY (ARRAY[0, 1])", StringComparison.Ordinal));
        Assert.Contains(catalog, row => row.Contains("ck_mailer_templates_published", StringComparison.Ordinal)
            && row.Contains("approved_by IS NOT NULL", StringComparison.Ordinal));

        var indexes = await QueryAsync(
            "SELECT indexname || ':' || indexdef FROM pg_indexes WHERE schemaname = 'public' AND tablename = 'mailer_templates'");
        Assert.Contains(indexes, row => row.StartsWith("ux_mailer_templates_scope_version:", StringComparison.Ordinal));

        var triggers = await QueryAsync(
            "SELECT tgname FROM pg_trigger WHERE tgrelid = 'mailer_templates'::regclass AND NOT tgisinternal");
        Assert.Contains(triggers, row => row.Contains("trg_mailer_templates_immutable", StringComparison.Ordinal));

        // The EF mirror describes the same table, key, unique index and scope foreign key.
        var builder = new ModelBuilder();
        TemplateMapping.Apply(builder);
        var entity = builder.Entity<TemplateVersionRow>().Metadata;
        Assert.Equal(TemplateMapping.TemplatesTable, entity.GetTableName());
        Assert.Equal("id", entity.FindPrimaryKey()!.Properties.Single().GetColumnName());
        var uniqueIndex = Assert.Single(entity.GetIndexes(), index => index.IsUnique);
        Assert.Equal(TemplateMapping.ScopeVersionUniqueIndex, uniqueIndex.GetDatabaseName());
        Assert.Equal(5, uniqueIndex.Properties.Count);
        Assert.Equal("fk_mailer_templates_stream", entity.GetForeignKeys().Single().GetConstraintName());
    }

    private TemplateStore CreateStore() => new(CreateContext());

    private MailerDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<MailerDbContext>()
            .UseNpgsql(_connectionString)
            .Options);

    private static Scope ScopeA() => Scope.Create(
        TenantId.Create("acme"),
        AppId.Create("billing"),
        StreamId.Create("transactional"));

    private static Scope ScopeB() => Scope.Create(
        TenantId.Create("globex"),
        AppId.Create("billing"),
        StreamId.Create("transactional"));

    private async Task SeedBaselineAsync()
    {
        await ExecuteAsync("""
            INSERT INTO mailer_tenants (tenant_id, created_at) VALUES ('acme', now()), ('globex', now());
            INSERT INTO mailer_applications (tenant_id, app_id, created_at)
                VALUES ('acme', 'billing', now()), ('globex', 'billing', now());
            INSERT INTO mailer_streams (tenant_id, app_id, stream_id, created_at) VALUES
                ('acme', 'billing', 'transactional', now()),
                ('globex', 'billing', 'transactional', now()),
                ('globex', 'billing', 'reports', now());
            """);
    }

    private async Task<T?> ScalarAsync<T>(string sql)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        var value = await command.ExecuteScalarAsync();
        return value is T typed ? typed : default;
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<IReadOnlyList<string>> QueryAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    private async Task ExecuteAdminAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(_connectionString) { Database = "postgres" }.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private string ReadMigration(string fileName) =>
        File.ReadAllText(Path.Combine(FindMigrationsDirectory(), fileName));

    private static string FindMigrationsDirectory()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(
                directory.FullName,
                "services/mailer/src/Mailer.Persistence.PostgreSql/Migrations");
            if (File.Exists(Path.Combine(candidate, "006_templates.sql")))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException("Could not locate the Mailer migrations above the test output.");
    }

    private static string Normalize(string sql) => string.Join("\n",
        sql.Replace("\r\n", "\n").Split('\n').Select(line => line.Trim())).Trim();
}
