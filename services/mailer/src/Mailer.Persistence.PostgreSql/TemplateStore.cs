using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Templates;
using Mailer.Domain.Messages;
using Mailer.Domain.Templates;
using Mailer.Domain.Tenancy;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Mailer.Persistence.PostgreSql;

/// <summary>
/// Outcome of one template write. The decision is the store-level signal the application adapter
/// maps to its own result; a version number that already exists in the scope is never overwritten.
/// </summary>
public enum TemplateStoreDecision
{
    /// <summary>A new draft was persisted.</summary>
    Created,

    /// <summary>The logical version already exists in the scope; nothing was written.</summary>
    DuplicateVersion,

    /// <summary>A draft was published and the immutable version is returned.</summary>
    Published,

    /// <summary>The row exists but is already published; nothing was rewritten.</summary>
    AlreadyPublished,

    /// <summary>No row exists in that scope for that logical template and version.</summary>
    NotFound
}

/// <summary>
/// Result of a template write. It carries the domain version when the operation produced or
/// inspected one, so the caller never sees a row or a transport value.
/// </summary>
public sealed record TemplateStoreResult(TemplateStoreDecision Decision, TemplateVersion? Version)
{
    public bool IsSuccess => Decision is TemplateStoreDecision.Created or TemplateStoreDecision.Published;
}

/// <summary>The exact published version and its recorded declarations. A legacy version can have no schema.</summary>
public sealed record PublishedTemplateWithSchema(TemplateVersion Version, TemplateVariableSchema? Schema);

/// <summary>
/// Persistence for immutable, versioned templates. One row is one logical version inside one
/// tenancy scope: the scoped key (tenant, app, stream, template id, version) is unique and the
/// published-row trigger forbids every update or delete once a version is published, so a wording
/// change is always a new version. Every statement is scoped, so a version owned by another tenant
/// or app/stream is indistinguishable from a missing one and cannot be read or published. The
/// persistence project owns the SQL; the application adapter adapts the decision to its contract.
/// </summary>
public sealed class TemplateStore
{
    private const string SelectColumns =
        "id, tenant_id, app_id, stream_id, template_id, version, content, content_hash, state, approved_by, created_at, published_at";

    private const string InsertColumns =
        "id, tenant_id, app_id, stream_id, template_id, version, content, content_hash, state, approved_by, created_at, published_at";
    private const string InsertValues =
        "@id, @tenantId, @appId, @streamId, @templateId, @version, @content, @contentHash, 0, NULL, @createdAt, NULL";

    private const string InsertSql = "INSERT INTO mailer_templates (" + InsertColumns + ") VALUES (" + InsertValues + ")";
    private const string InsertWithSchemaSql =
        "INSERT INTO mailer_templates (" + InsertColumns + ", variable_schema) VALUES (" + InsertValues + ", @variableSchema)";

    private const string SelectForUpdateSql =
        "SELECT " + SelectColumns + " " +
        "FROM mailer_templates " +
        "WHERE tenant_id = @tenantId AND app_id = @appId AND stream_id = @streamId " +
        "AND template_id = @templateId AND version = @version " +
        "FOR UPDATE";

    private const string PublishedVersionFilter =
        " FROM mailer_templates " +
        "WHERE tenant_id = @tenantId AND app_id = @appId AND stream_id = @streamId " +
        "AND template_id = @templateId AND version = @version AND state = 1";

    private const string SelectPublishedSql = "SELECT " + SelectColumns + PublishedVersionFilter;
    private const string SelectPublishedWithSchemaSql =
        "SELECT " + SelectColumns + ", variable_schema" + PublishedVersionFilter;

    private const string SelectLatestPublishedSql =
        "SELECT " + SelectColumns + " " +
        "FROM mailer_templates " +
        "WHERE tenant_id = @tenantId AND app_id = @appId AND stream_id = @streamId " +
        "AND template_id = @templateId AND state = 1 " +
        "ORDER BY version DESC LIMIT 1";

    private const string SelectVersionsSql =
        "SELECT " + SelectColumns + " " +
        "FROM mailer_templates " +
        "WHERE tenant_id = @tenantId AND app_id = @appId AND stream_id = @streamId " +
        "AND template_id = @templateId " +
        "ORDER BY version ASC";

    private const string UpdatePublishedSql =
        "UPDATE mailer_templates SET state = 1, approved_by = @approvedBy, published_at = @publishedAt " +
        "WHERE id = @id AND state = 0";

    private static readonly JsonSerializerOptions SchemaReadOptions = new()
    {
        RespectRequiredConstructorParameters = true
    };

    private readonly MailerDbContext _context;

    public TemplateStore(MailerDbContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
    }

    /// <summary>
    /// Persists one draft version in <paramref name="scope"/>. The content hash is derived from the
    /// content by the domain, so a caller cannot store a body that does not match its digest. A
    /// version number that already exists in the scope returns <see cref="TemplateStoreDecision.DuplicateVersion"/>
    /// and writes nothing; invalid arguments throw <see cref="ArgumentException"/> before any write.
    /// </summary>
    public Task<TemplateStoreResult> CreateDraftAsync(
        Scope scope,
        string templateId,
        int version,
        string content,
        DateTimeOffset createdAt,
        CancellationToken cancellationToken = default) =>
        InsertDraftAsync(scope, templateId, version, content, createdAt, null, cancellationToken);

    /// <summary>Persists a new draft with its explicit variable declarations, including an empty declaration set.</summary>
    public Task<TemplateStoreResult> CreateDraftWithSchemaAsync(
        Scope scope,
        string templateId,
        int version,
        string content,
        DateTimeOffset createdAt,
        TemplateVariableSchema schema,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(schema);
        if (schema.Variables.Count > Message.MaxVariables)
        {
            throw new ArgumentOutOfRangeException(nameof(schema), $"At most {Message.MaxVariables} variables may be declared.");
        }

        return InsertDraftAsync(scope, templateId, version, content, createdAt,
            JsonSerializer.Serialize(schema.Variables), cancellationToken);
    }

    private async Task<TemplateStoreResult> InsertDraftAsync(
        Scope scope,
        string templateId,
        int version,
        string content,
        DateTimeOffset createdAt,
        string? variableSchema,
        CancellationToken cancellationToken)
    {
        var definition = TemplateDefinition.Create(templateId, scope, createdAt);
        var draft = TemplateVersion.CreateDraft(definition, version, content, createdAt);

        var connection = (NpgsqlConnection)_context.Database.GetDbConnection();
        await _context.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(variableSchema is null ? InsertSql : InsertWithSchemaSql, connection);
        AddParameters(
            command,
            ("id", Guid.NewGuid()),
            ("tenantId", scope.Tenant.Value),
            ("appId", scope.App.Value),
            ("streamId", scope.Stream.Value),
            ("templateId", definition.TemplateId),
            ("version", draft.Version),
            ("content", draft.Content),
            ("contentHash", draft.ContentHash),
            ("createdAt", draft.CreatedAt));
        if (variableSchema is not null)
        {
            command.Parameters.AddWithValue("variableSchema", NpgsqlDbType.Jsonb, variableSchema);
        }

        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException exception) when (exception.SqlState == "23505")
        {
            return new TemplateStoreResult(TemplateStoreDecision.DuplicateVersion, null);
        }
        catch (PostgresException exception) when (exception.SqlState == "23503")
        {
            throw new InvalidOperationException(
                "The template scope does not resolve to an existing stream in that tenant.", exception);
        }

        return new TemplateStoreResult(TemplateStoreDecision.Created, draft);
    }

    /// <summary>
    /// Publishes the draft at the given logical version in <paramref name="scope"/>. Publishing is a
    /// single guarded row transition: the row lock serialises concurrent approvals, the update only
    /// matches a draft, and a published row cannot be rewritten because of the database trigger.
    /// The approver must be explicit and the approval scope is the row's owning scope, so a
    /// cross-scope approval cannot publish anything. A missing row returns
    /// <see cref="TemplateStoreDecision.NotFound"/>, an existing published version returns
    /// <see cref="TemplateStoreDecision.AlreadyPublished"/>, and a successful publish returns the
    /// immutable version with the approver and publication timestamp.
    /// </summary>
    public async Task<TemplateStoreResult> PublishAsync(
        Scope scope,
        string templateId,
        int version,
        string approvedBy,
        DateTimeOffset publishedAt,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(approvedBy))
        {
            throw new ArgumentException("Publishing requires an explicit approver identity or role.", nameof(approvedBy));
        }

        if (approvedBy.Length > TemplateDefinition.MaxIdLength)
        {
            throw new ArgumentException(
                $"Approver must not exceed {TemplateDefinition.MaxIdLength} characters.", nameof(approvedBy));
        }

        if (publishedAt == default)
        {
            throw new ArgumentException(
                "Publishing requires an explicit publication timestamp; the default timestamp is not allowed.",
                nameof(publishedAt));
        }

        var connection = Connection;
        await _context.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var row = await ReadForUpdateAsync(scope, templateId, version, transaction, cancellationToken).ConfigureAwait(false);

        if (row is null)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return new TemplateStoreResult(TemplateStoreDecision.NotFound, null);
        }

        if (row.State == TemplateVersionState.Published)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return new TemplateStoreResult(TemplateStoreDecision.AlreadyPublished, row.ToTemplateVersion());
        }

        // Validate the approval through the domain: the approval scope is the row's owning scope
        // (the scope the caller supplied) and the domain enforces the approver and timestamp rules.
        var draft = row.ToTemplateVersion();
        TemplateVersion.Publish(draft, approvedBy, scope, publishedAt);

        await using var command = new NpgsqlCommand(UpdatePublishedSql, connection, transaction);
        AddParameters(
            command,
            ("id", row.Id),
            ("approvedBy", approvedBy),
            ("publishedAt", publishedAt));

        var affected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (affected != 1)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return new TemplateStoreResult(TemplateStoreDecision.AlreadyPublished, row.ToTemplateVersion());
        }

        var published = await ReadPublishedAsync(connection, transaction, scope, templateId, version, cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        return new TemplateStoreResult(TemplateStoreDecision.Published, published);
    }

    /// <summary>
    /// Reads one published version in <paramref name="scope"/>, or null when the version does not
    /// exist there or is still a draft. A version owned by another tenant or app/stream is not
    /// visible, so the read is denied rather than filtered with a partial match.
    /// </summary>
    public async Task<TemplateVersion?> GetPublishedAsync(
        Scope scope,
        string templateId,
        int version,
        CancellationToken cancellationToken = default)
    {
        var connection = (NpgsqlConnection)_context.Database.GetDbConnection();
        await _context.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(SelectPublishedSql, connection);
        AddParameters(
            command,
            ("tenantId", scope.Tenant.Value),
            ("appId", scope.App.Value),
            ("streamId", scope.Stream.Value),
            ("templateId", templateId),
            ("version", version));

        return await ReadOneAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the published version and its declarations from the same fully scoped row.
    /// A null schema represents a published legacy version. Invalid stored declarations fail the read.
    /// </summary>
    public async Task<PublishedTemplateWithSchema?> GetPublishedWithSchemaAsync(
        Scope scope,
        string templateId,
        int version,
        CancellationToken cancellationToken = default)
    {
        await _context.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(SelectPublishedWithSchemaSql, Connection);
        AddParameters(command, ("tenantId", scope.Tenant.Value), ("appId", scope.App.Value),
            ("streamId", scope.Stream.Value), ("templateId", templateId), ("version", version));

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var published = ReadRow(reader).ToTemplateVersion();
        int schemaOrdinal = reader.GetOrdinal("variable_schema");
        var schema = reader.IsDBNull(schemaOrdinal) ? null : ReadVariableSchema(reader.GetString(schemaOrdinal));
        return new PublishedTemplateWithSchema(published, schema);
    }

    private static TemplateVariableSchema ReadVariableSchema(string json)
    {
        try
        {
            var declarations = JsonSerializer.Deserialize<StoredVariable[]>(json, SchemaReadOptions);
            if (declarations is null || declarations.Length > Message.MaxVariables)
            {
                throw new InvalidDataException("Invalid stored template variable schema.");
            }

            var definitions = new TemplateVariableDefinition[declarations.Length];
            for (int index = 0; index < definitions.Length; index++)
            {
                var variable = declarations[index] ?? throw new InvalidDataException("Invalid stored template variable declaration.");
                definitions[index] = TemplateVariableDefinition.Create(variable.Name, variable.Type, variable.Required, variable.MaxLength);
            }

            return TemplateVariableSchema.Create(definitions);
        }
        catch (Exception error) when (error is JsonException or ArgumentException)
        {
            throw new InvalidDataException("Invalid stored template variable schema.");
        }
    }

    private sealed record StoredVariable(string Name, TemplateVariableType Type, bool Required, int MaxLength);

    /// <summary>
    /// Reads the newest published version of a logical template in <paramref name="scope"/>, or null
    /// when that scope has no published version. Drafts never satisfy this read.
    /// </summary>
    public async Task<TemplateVersion?> GetLatestPublishedAsync(
        Scope scope,
        string templateId,
        CancellationToken cancellationToken = default)
    {
        var connection = (NpgsqlConnection)_context.Database.GetDbConnection();
        await _context.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(SelectLatestPublishedSql, connection);
        AddParameters(
            command,
            ("tenantId", scope.Tenant.Value),
            ("appId", scope.App.Value),
            ("streamId", scope.Stream.Value),
            ("templateId", templateId));

        return await ReadOneAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads every version of a logical template in <paramref name="scope"/> in ascending version
    /// order, drafts included, so callers can see the full immutable history without guessing.
    /// </summary>
    public async Task<IReadOnlyList<TemplateVersion>> GetVersionsAsync(
        Scope scope,
        string templateId,
        CancellationToken cancellationToken = default)
    {
        var connection = (NpgsqlConnection)_context.Database.GetDbConnection();
        await _context.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(SelectVersionsSql, connection);
        AddParameters(
            command,
            ("tenantId", scope.Tenant.Value),
            ("appId", scope.App.Value),
            ("streamId", scope.Stream.Value),
            ("templateId", templateId));

        var versions = new List<TemplateVersion>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            versions.Add(ReadRow(reader).ToTemplateVersion());
        }

        return versions;
    }

    private NpgsqlConnection Connection => (NpgsqlConnection)_context.Database.GetDbConnection();

    private async Task<TemplateVersionRow?> ReadForUpdateAsync(
        Scope scope,
        string templateId,
        int version,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(SelectForUpdateSql, Connection, transaction);
        AddParameters(
            command,
            ("tenantId", scope.Tenant.Value),
            ("appId", scope.App.Value),
            ("streamId", scope.Stream.Value),
            ("templateId", templateId),
            ("version", version));

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadRow(reader) : null;
    }

    private async Task<TemplateVersion?> ReadPublishedAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Scope scope,
        string templateId,
        int version,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(SelectPublishedSql, connection, transaction);
        AddParameters(
            command,
            ("tenantId", scope.Tenant.Value),
            ("appId", scope.App.Value),
            ("streamId", scope.Stream.Value),
            ("templateId", templateId),
            ("version", version));

        return await ReadOneAsync(command, cancellationToken).ConfigureAwait(false);
    }

    private async Task<TemplateVersion?> ReadOneAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadRow(reader).ToTemplateVersion() : null;
    }

    private static TemplateVersionRow ReadRow(NpgsqlDataReader reader)
    {
        return new TemplateVersionRow
        {
            Id = reader.GetGuid(reader.GetOrdinal("id")),
            TenantId = TenantId.Create(reader.GetString(reader.GetOrdinal("tenant_id"))),
            AppId = AppId.Create(reader.GetString(reader.GetOrdinal("app_id"))),
            StreamId = StreamId.Create(reader.GetString(reader.GetOrdinal("stream_id"))),
            TemplateId = reader.GetString(reader.GetOrdinal("template_id")),
            Version = reader.GetInt32(reader.GetOrdinal("version")),
            Content = reader.GetString(reader.GetOrdinal("content")),
            ContentHash = reader.GetString(reader.GetOrdinal("content_hash")),
            State = (TemplateVersionState)reader.GetInt32(reader.GetOrdinal("state")),
            ApprovedBy = reader.IsDBNull(reader.GetOrdinal("approved_by")) ? null : reader.GetString(reader.GetOrdinal("approved_by")),
            CreatedAt = reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("created_at")),
            PublishedAt = reader.IsDBNull(reader.GetOrdinal("published_at"))
                ? null
                : reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("published_at"))
        };
    }

    private static void AddParameters(NpgsqlCommand command, params (string Name, object Value)[] parameters)
    {
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }
    }
}
