using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Data;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Domain.Consent;
using Mailer.Domain.Tenancy;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Mailer.Persistence.PostgreSql;

/// <summary>
/// Outcome of persisting a consent or preference version in PostgreSQL.
/// </summary>
public enum ConsentWriteStatus
{
    Recorded = 0,
    Idempotent = 1,
    Conflict = 2,
    Rejected = 3
}

/// <summary>
/// Result of a consent persistence operation.
/// </summary>
public sealed record ConsentWriteResult(
    ConsentWriteStatus Status,
    Guid Id,
    int Version,
    string? Reason);

/// <summary>
/// Persisted consent record row with exact database identity and domain-normalized attributes.
/// </summary>
public sealed record StoredConsentRecord(
    Guid Id,
    Scope Scope,
    string Recipient,
    string Purpose,
    int Version,
    ConsentStatus Status,
    ConsentSourceKind SourceKind,
    string SourceReference,
    DateTimeOffset RecordedAt,
    DateTimeOffset? WithdrawnAt,
    string? WithdrawalSource,
    string? WithdrawalReason)
{
    public bool IsEffective =>
        Scope != default
        && Status == ConsentStatus.Granted
        && WithdrawnAt is null;

    /// <summary>
    /// Converts this persisted row into a domain <see cref="ConsentRecord"/> for policy evaluation.
    /// </summary>
    public ConsentRecord ToDomainRecord()
    {
        var granted = ConsentRecord.Grant(
            Scope,
            Recipient,
            Purpose,
            Status == ConsentStatus.Withdrawn && Version > 1 ? Version - 1 : Version,
            SourceKind,
            SourceReference,
            RecordedAt);

        if (Status == ConsentStatus.Withdrawn)
        {
            return granted.Withdraw(
                WithdrawalSource ?? throw new InvalidOperationException("Withdrawn row is missing withdrawal_source."),
                WithdrawalReason,
                WithdrawnAt ?? throw new InvalidOperationException("Withdrawn row is missing withdrawn_at."));
        }

        return granted;
    }
}

/// <summary>
/// Persisted preference version row with exact database identity and version chain link.
/// </summary>
public sealed record StoredPreferenceVersion(
    Guid Id,
    Guid? PreviousVersionId,
    Scope Scope,
    string Recipient,
    int Version,
    ConsentSourceKind SourceKind,
    string SourceReference,
    IReadOnlyDictionary<string, bool> Categories,
    DateTimeOffset RecordedAt,
    DateTimeOffset? WithdrawnAt,
    string? WithdrawalSource,
    string? WithdrawalReason)
{
    public bool IsWithdrawn => WithdrawnAt is not null;
}

/// <summary>
/// Durable PostgreSQL consent and preference history store over <c>mailer_consents</c> and
/// <c>mailer_preference_versions</c> (migration 011). Enforces tenancy scoping, prohibits
/// purchased/scraped sources, preserves append-only version history, and handles retries and
/// repeated withdrawals idempotently.
/// </summary>
public sealed class ConsentStore
{
    private static readonly string[] ProhibitedSourceTokens =
    {
        "purchased",
        "scraped",
        "bought",
        "harvested"
    };

    private readonly MailerDbContext _context;

    public ConsentStore(MailerDbContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
    }

    /// <summary>
    /// Persists an immutable <see cref="ConsentRecord"/> version. Identical retries at the same
    /// version return <see cref="ConsentWriteStatus.Idempotent"/>; conflicting payloads at an
    /// existing version return <see cref="ConsentWriteStatus.Conflict"/>; invalid or prohibited
    /// sources return <see cref="ConsentWriteStatus.Rejected"/> before any database write.
    /// </summary>
    public async Task<ConsentWriteResult> RecordConsentAsync(
        ConsentRecord record,
        CancellationToken cancellationToken = default)
    {
        if (record is null)
        {
            return new ConsentWriteResult(ConsentWriteStatus.Rejected, Guid.Empty, 0, "record is required");
        }

        try
        {
            ValidateConsentRecord(record);
        }
        catch (ArgumentException ex)
        {
            return new ConsentWriteResult(ConsentWriteStatus.Rejected, Guid.Empty, 0, ex.Message);
        }

        var database = await EnsureOpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        await using var insert = new NpgsqlCommand(
            """
            INSERT INTO mailer_consents
                (id, tenant_id, app_id, stream_id, recipient, purpose, version, status,
                 source_kind, source_reference, recorded_at, withdrawn_at, withdrawal_source, withdrawal_reason)
            VALUES
                (@id, @tenant_id, @app_id, @stream_id, @recipient, @purpose, @version, @status,
                 @source_kind, @source_reference, @recorded_at, @withdrawn_at, @withdrawal_source, @withdrawal_reason)
            ON CONFLICT (tenant_id, app_id, stream_id, recipient, purpose, version) DO NOTHING
            RETURNING id
            """,
            database);

        BindConsentParameters(insert, record);

        var inserted = await insert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (inserted is Guid insertedId)
        {
            return new ConsentWriteResult(ConsentWriteStatus.Recorded, insertedId, record.Version, null);
        }

        var existing = await ReadConsentByVersionAsync(
            database,
            record.Scope,
            record.Recipient,
            record.Purpose,
            record.Version,
            cancellationToken).ConfigureAwait(false);

        if (existing is not null && ConsentMatches(existing, record))
        {
            return new ConsentWriteResult(ConsentWriteStatus.Idempotent, existing.Id, existing.Version, null);
        }

        return new ConsentWriteResult(
            ConsentWriteStatus.Conflict,
            existing?.Id ?? Guid.Empty,
            record.Version,
            "A different consent record already exists for this scope, recipient, purpose, and version.");
    }

    /// <summary>
    /// Idempotently withdraws consent for a scope, recipient, and purpose. If the latest version is
    /// already withdrawn, returns <see cref="ConsentWriteStatus.Idempotent"/> without creating a
    /// duplicate withdrawal row. If no prior consent exists, records a withdrawn version 1
    /// (explicit opt-out) so unconsented or pre-emptively opted-out recipients stay blocked.
    /// </summary>
    public async Task<ConsentWriteResult> WithdrawConsentIdempotentAsync(
        Scope scope,
        string recipient,
        string purpose,
        string withdrawalSource,
        string? withdrawalReason,
        DateTimeOffset withdrawnAt,
        CancellationToken cancellationToken = default)
    {
        if (scope == default)
        {
            return new ConsentWriteResult(ConsentWriteStatus.Rejected, Guid.Empty, 0, "A non-default tenancy scope is required.");
        }

        string normalizedRecipient;
        string normalizedPurpose;
        string normalizedSource;
        string? normalizedReason;
        try
        {
            normalizedRecipient = NormalizeRecipient(recipient);
            normalizedPurpose = RequireBoundedText(purpose, ConsentRecord.MaxPurposeLength, nameof(purpose));
            normalizedSource = RequireBoundedText(withdrawalSource, ConsentRecord.MaxSourceReferenceLength, nameof(withdrawalSource));
            normalizedReason = withdrawalReason is null
                ? null
                : RequireBoundedText(withdrawalReason, ConsentRecord.MaxReasonLength, nameof(withdrawalReason));
            if (withdrawnAt == default)
            {
                throw new ArgumentException("An explicit withdrawal timestamp is required.", nameof(withdrawnAt));
            }
        }
        catch (ArgumentException ex)
        {
            return new ConsentWriteResult(ConsentWriteStatus.Rejected, Guid.Empty, 0, ex.Message);
        }

        var database = await EnsureOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);

        var latest = await ReadLatestConsentAsync(
            database,
            tx,
            scope,
            normalizedRecipient,
            normalizedPurpose,
            cancellationToken).ConfigureAwait(false);

        if (latest is not null && latest.Status == ConsentStatus.Withdrawn)
        {
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new ConsentWriteResult(ConsentWriteStatus.Idempotent, latest.Id, latest.Version, null);
        }

        if (latest is not null && withdrawnAt < latest.RecordedAt)
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return new ConsentWriteResult(
                ConsentWriteStatus.Rejected,
                latest.Id,
                latest.Version,
                "Withdrawal timestamp cannot precede the latest consent record timestamp.");
        }

        var nextVersion = latest is null ? 1 : checked(latest.Version + 1);
        var sourceKind = latest?.SourceKind ?? ConsentSourceKind.PreferenceCenter;
        var sourceReference = latest?.SourceReference ?? normalizedSource;
        var recordedAt = latest?.RecordedAt ?? withdrawnAt;
        var newId = Guid.NewGuid();

        await using var insert = new NpgsqlCommand(
            """
            INSERT INTO mailer_consents
                (id, tenant_id, app_id, stream_id, recipient, purpose, version, status,
                 source_kind, source_reference, recorded_at, withdrawn_at, withdrawal_source, withdrawal_reason)
            VALUES
                (@id, @tenant_id, @app_id, @stream_id, @recipient, @purpose, @version, 'withdrawn',
                 @source_kind, @source_reference, @recorded_at, @withdrawn_at, @withdrawal_source, @withdrawal_reason)
            """,
            database,
            tx);

        insert.Parameters.Add("@id", NpgsqlDbType.Uuid).Value = newId;
        insert.Parameters.Add("@tenant_id", NpgsqlDbType.Text).Value = scope.Tenant.Value;
        insert.Parameters.Add("@app_id", NpgsqlDbType.Text).Value = scope.App.Value;
        insert.Parameters.Add("@stream_id", NpgsqlDbType.Text).Value = scope.Stream.Value;
        insert.Parameters.Add("@recipient", NpgsqlDbType.Text).Value = normalizedRecipient;
        insert.Parameters.Add("@purpose", NpgsqlDbType.Text).Value = normalizedPurpose;
        insert.Parameters.Add("@version", NpgsqlDbType.Integer).Value = nextVersion;
        insert.Parameters.Add("@source_kind", NpgsqlDbType.Text).Value = SourceKindText(sourceKind);
        insert.Parameters.Add("@source_reference", NpgsqlDbType.Text).Value = sourceReference;
        insert.Parameters.Add("@recorded_at", NpgsqlDbType.TimestampTz).Value = recordedAt;
        insert.Parameters.Add("@withdrawn_at", NpgsqlDbType.TimestampTz).Value = withdrawnAt;
        insert.Parameters.Add("@withdrawal_source", NpgsqlDbType.Text).Value = normalizedSource;
        insert.Parameters.Add("@withdrawal_reason", NpgsqlDbType.Text).Value = (object?)normalizedReason ?? DBNull.Value;

        await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);

        return new ConsentWriteResult(ConsentWriteStatus.Recorded, newId, nextVersion, null);
    }

    /// <summary>
    /// Returns the ordered append-only consent history for a single tenancy scope, recipient, and purpose.
    /// </summary>
    public async Task<IReadOnlyList<StoredConsentRecord>> GetConsentHistoryAsync(
        Scope scope,
        string recipient,
        string purpose,
        CancellationToken cancellationToken = default)
    {
        RequireScope(scope);
        var normalizedRecipient = NormalizeRecipient(recipient);
        var normalizedPurpose = RequireBoundedText(purpose, ConsentRecord.MaxPurposeLength, nameof(purpose));

        var database = await EnsureOpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        await using var command = new NpgsqlCommand(
            """
            SELECT id, tenant_id, app_id, stream_id, recipient, purpose, version, status,
                   source_kind, source_reference, recorded_at, withdrawn_at, withdrawal_source, withdrawal_reason
            FROM mailer_consents
            WHERE tenant_id = @tenant_id
              AND app_id = @app_id
              AND stream_id = @stream_id
              AND recipient = @recipient
              AND lower(purpose) = lower(@purpose)
            ORDER BY version ASC, recorded_at ASC, id ASC
            """,
            database);

        command.Parameters.Add("@tenant_id", NpgsqlDbType.Text).Value = scope.Tenant.Value;
        command.Parameters.Add("@app_id", NpgsqlDbType.Text).Value = scope.App.Value;
        command.Parameters.Add("@stream_id", NpgsqlDbType.Text).Value = scope.Stream.Value;
        command.Parameters.Add("@recipient", NpgsqlDbType.Text).Value = normalizedRecipient;
        command.Parameters.Add("@purpose", NpgsqlDbType.Text).Value = normalizedPurpose;

        var history = new List<StoredConsentRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            history.Add(MapConsent(reader));
        }

        return history;
    }

    /// <summary>
    /// Returns the latest consent record for a scope, recipient, and purpose, or null when none exists.
    /// </summary>
    public async Task<StoredConsentRecord?> GetLatestConsentAsync(
        Scope scope,
        string recipient,
        string purpose,
        CancellationToken cancellationToken = default)
    {
        RequireScope(scope);
        var normalizedRecipient = NormalizeRecipient(recipient);
        var normalizedPurpose = RequireBoundedText(purpose, ConsentRecord.MaxPurposeLength, nameof(purpose));

        var database = await EnsureOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ReadLatestConsentAsync(database, null, scope, normalizedRecipient, normalizedPurpose, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Persists an immutable <see cref="PreferenceVersion"/> row. Identical retries at the same
    /// version return <see cref="ConsentWriteStatus.Idempotent"/>.
    /// </summary>
    public async Task<ConsentWriteResult> RecordPreferenceVersionAsync(
        PreferenceVersion preference,
        CancellationToken cancellationToken = default)
    {
        if (preference is null)
        {
            return new ConsentWriteResult(ConsentWriteStatus.Rejected, Guid.Empty, 0, "preference is required");
        }

        try
        {
            ValidatePreferenceVersion(preference);
        }
        catch (ArgumentException ex)
        {
            return new ConsentWriteResult(ConsentWriteStatus.Rejected, Guid.Empty, 0, ex.Message);
        }

        var database = await EnsureOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var categoriesJson = JsonSerializer.Serialize(preference.Categories);

        await using var insert = new NpgsqlCommand(
            """
            INSERT INTO mailer_preference_versions
                (id, previous_version_id, tenant_id, app_id, stream_id, recipient, version,
                 source_kind, source_reference, categories_json, recorded_at, withdrawn_at,
                 withdrawal_source, withdrawal_reason)
            VALUES
                (@id, @previous_version_id, @tenant_id, @app_id, @stream_id, @recipient, @version,
                 @source_kind, @source_reference, @categories_json::jsonb, @recorded_at, @withdrawn_at,
                 @withdrawal_source, @withdrawal_reason)
            ON CONFLICT (tenant_id, app_id, stream_id, recipient, version) DO NOTHING
            RETURNING id
            """,
            database);

        insert.Parameters.Add("@id", NpgsqlDbType.Uuid).Value = preference.Id;
        insert.Parameters.Add("@previous_version_id", NpgsqlDbType.Uuid).Value = (object?)preference.PreviousVersionId ?? DBNull.Value;
        insert.Parameters.Add("@tenant_id", NpgsqlDbType.Text).Value = preference.Scope.Tenant.Value;
        insert.Parameters.Add("@app_id", NpgsqlDbType.Text).Value = preference.Scope.App.Value;
        insert.Parameters.Add("@stream_id", NpgsqlDbType.Text).Value = preference.Scope.Stream.Value;
        insert.Parameters.Add("@recipient", NpgsqlDbType.Text).Value = preference.Recipient;
        insert.Parameters.Add("@version", NpgsqlDbType.Integer).Value = preference.Version;
        insert.Parameters.Add("@source_kind", NpgsqlDbType.Text).Value = SourceKindText(preference.SourceKind);
        insert.Parameters.Add("@source_reference", NpgsqlDbType.Text).Value = preference.SourceReference;
        insert.Parameters.Add("@categories_json", NpgsqlDbType.Text).Value = categoriesJson;
        insert.Parameters.Add("@recorded_at", NpgsqlDbType.TimestampTz).Value = preference.RecordedAt;
        insert.Parameters.Add("@withdrawn_at", NpgsqlDbType.TimestampTz).Value = (object?)preference.WithdrawnAt ?? DBNull.Value;
        insert.Parameters.Add("@withdrawal_source", NpgsqlDbType.Text).Value = (object?)preference.WithdrawalSource ?? DBNull.Value;
        insert.Parameters.Add("@withdrawal_reason", NpgsqlDbType.Text).Value = (object?)preference.WithdrawalReason ?? DBNull.Value;

        var inserted = await insert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (inserted is Guid insertedId)
        {
            return new ConsentWriteResult(ConsentWriteStatus.Recorded, insertedId, preference.Version, null);
        }

        var existing = await ReadPreferenceByVersionAsync(
            database,
            preference.Scope,
            preference.Recipient,
            preference.Version,
            cancellationToken).ConfigureAwait(false);

        if (existing is not null && PreferenceMatches(existing, preference))
        {
            return new ConsentWriteResult(ConsentWriteStatus.Idempotent, existing.Id, existing.Version, null);
        }

        return new ConsentWriteResult(
            ConsentWriteStatus.Conflict,
            existing?.Id ?? Guid.Empty,
            preference.Version,
            "A different preference version already exists for this scope, recipient, and version.");
    }

    /// <summary>
    /// Returns the ordered append-only preference history for a single tenancy scope and recipient.
    /// </summary>
    public async Task<IReadOnlyList<StoredPreferenceVersion>> GetPreferenceHistoryAsync(
        Scope scope,
        string recipient,
        CancellationToken cancellationToken = default)
    {
        RequireScope(scope);
        var normalizedRecipient = NormalizeRecipient(recipient);

        var database = await EnsureOpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        await using var command = new NpgsqlCommand(
            """
            SELECT id, previous_version_id, tenant_id, app_id, stream_id, recipient, version,
                   source_kind, source_reference, categories_json::text, recorded_at,
                   withdrawn_at, withdrawal_source, withdrawal_reason
            FROM mailer_preference_versions
            WHERE tenant_id = @tenant_id
              AND app_id = @app_id
              AND stream_id = @stream_id
              AND recipient = @recipient
            ORDER BY version ASC, recorded_at ASC, id ASC
            """,
            database);

        command.Parameters.Add("@tenant_id", NpgsqlDbType.Text).Value = scope.Tenant.Value;
        command.Parameters.Add("@app_id", NpgsqlDbType.Text).Value = scope.App.Value;
        command.Parameters.Add("@stream_id", NpgsqlDbType.Text).Value = scope.Stream.Value;
        command.Parameters.Add("@recipient", NpgsqlDbType.Text).Value = normalizedRecipient;

        var history = new List<StoredPreferenceVersion>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            history.Add(MapPreference(reader));
        }

        return history;
    }

    private async Task<NpgsqlConnection> EnsureOpenConnectionAsync(CancellationToken cancellationToken)
    {
        var database = (NpgsqlConnection)_context.Database.GetDbConnection();
        if (database.State != ConnectionState.Open)
        {
            await database.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        return database;
    }

    private static async Task<StoredConsentRecord?> ReadLatestConsentAsync(
        NpgsqlConnection database,
        NpgsqlTransaction? transaction,
        Scope scope,
        string normalizedRecipient,
        string normalizedPurpose,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT id, tenant_id, app_id, stream_id, recipient, purpose, version, status,
                   source_kind, source_reference, recorded_at, withdrawn_at, withdrawal_source, withdrawal_reason
            FROM mailer_consents
            WHERE tenant_id = @tenant_id
              AND app_id = @app_id
              AND stream_id = @stream_id
              AND recipient = @recipient
              AND lower(purpose) = lower(@purpose)
            ORDER BY version DESC, recorded_at DESC, id DESC
            LIMIT 1
            """,
            database,
            transaction);

        command.Parameters.Add("@tenant_id", NpgsqlDbType.Text).Value = scope.Tenant.Value;
        command.Parameters.Add("@app_id", NpgsqlDbType.Text).Value = scope.App.Value;
        command.Parameters.Add("@stream_id", NpgsqlDbType.Text).Value = scope.Stream.Value;
        command.Parameters.Add("@recipient", NpgsqlDbType.Text).Value = normalizedRecipient;
        command.Parameters.Add("@purpose", NpgsqlDbType.Text).Value = normalizedPurpose;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? MapConsent(reader)
            : null;
    }

    private static async Task<StoredConsentRecord?> ReadConsentByVersionAsync(
        NpgsqlConnection database,
        Scope scope,
        string normalizedRecipient,
        string normalizedPurpose,
        int version,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT id, tenant_id, app_id, stream_id, recipient, purpose, version, status,
                   source_kind, source_reference, recorded_at, withdrawn_at, withdrawal_source, withdrawal_reason
            FROM mailer_consents
            WHERE tenant_id = @tenant_id
              AND app_id = @app_id
              AND stream_id = @stream_id
              AND recipient = @recipient
              AND lower(purpose) = lower(@purpose)
              AND version = @version
            LIMIT 1
            """,
            database);

        command.Parameters.Add("@tenant_id", NpgsqlDbType.Text).Value = scope.Tenant.Value;
        command.Parameters.Add("@app_id", NpgsqlDbType.Text).Value = scope.App.Value;
        command.Parameters.Add("@stream_id", NpgsqlDbType.Text).Value = scope.Stream.Value;
        command.Parameters.Add("@recipient", NpgsqlDbType.Text).Value = normalizedRecipient;
        command.Parameters.Add("@purpose", NpgsqlDbType.Text).Value = normalizedPurpose;
        command.Parameters.Add("@version", NpgsqlDbType.Integer).Value = version;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? MapConsent(reader)
            : null;
    }

    private static async Task<StoredPreferenceVersion?> ReadPreferenceByVersionAsync(
        NpgsqlConnection database,
        Scope scope,
        string normalizedRecipient,
        int version,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT id, previous_version_id, tenant_id, app_id, stream_id, recipient, version,
                   source_kind, source_reference, categories_json::text, recorded_at,
                   withdrawn_at, withdrawal_source, withdrawal_reason
            FROM mailer_preference_versions
            WHERE tenant_id = @tenant_id
              AND app_id = @app_id
              AND stream_id = @stream_id
              AND recipient = @recipient
              AND version = @version
            LIMIT 1
            """,
            database);

        command.Parameters.Add("@tenant_id", NpgsqlDbType.Text).Value = scope.Tenant.Value;
        command.Parameters.Add("@app_id", NpgsqlDbType.Text).Value = scope.App.Value;
        command.Parameters.Add("@stream_id", NpgsqlDbType.Text).Value = scope.Stream.Value;
        command.Parameters.Add("@recipient", NpgsqlDbType.Text).Value = normalizedRecipient;
        command.Parameters.Add("@version", NpgsqlDbType.Integer).Value = version;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? MapPreference(reader)
            : null;
    }

    private static void BindConsentParameters(NpgsqlCommand command, ConsentRecord record)
    {
        command.Parameters.Add("@id", NpgsqlDbType.Uuid).Value = record.Id;
        command.Parameters.Add("@tenant_id", NpgsqlDbType.Text).Value = record.Scope.Tenant.Value;
        command.Parameters.Add("@app_id", NpgsqlDbType.Text).Value = record.Scope.App.Value;
        command.Parameters.Add("@stream_id", NpgsqlDbType.Text).Value = record.Scope.Stream.Value;
        command.Parameters.Add("@recipient", NpgsqlDbType.Text).Value = record.Recipient;
        command.Parameters.Add("@purpose", NpgsqlDbType.Text).Value = record.Purpose;
        command.Parameters.Add("@version", NpgsqlDbType.Integer).Value = record.Version;
        command.Parameters.Add("@status", NpgsqlDbType.Text).Value = StatusText(record.Status);
        command.Parameters.Add("@source_kind", NpgsqlDbType.Text).Value = SourceKindText(record.SourceKind);
        command.Parameters.Add("@source_reference", NpgsqlDbType.Text).Value = record.SourceReference;
        command.Parameters.Add("@recorded_at", NpgsqlDbType.TimestampTz).Value = record.RecordedAt;
        command.Parameters.Add("@withdrawn_at", NpgsqlDbType.TimestampTz).Value = (object?)record.WithdrawnAt ?? DBNull.Value;
        command.Parameters.Add("@withdrawal_source", NpgsqlDbType.Text).Value = (object?)record.WithdrawalSource ?? DBNull.Value;
        command.Parameters.Add("@withdrawal_reason", NpgsqlDbType.Text).Value = (object?)record.WithdrawalReason ?? DBNull.Value;
    }

    private static StoredConsentRecord MapConsent(NpgsqlDataReader reader)
    {
        var scope = Scope.Create(
            TenantId.Create(reader.GetString(1)),
            AppId.Create(reader.GetString(2)),
            StreamId.Create(reader.GetString(3)));

        return new StoredConsentRecord(
            reader.GetGuid(0),
            scope,
            reader.GetString(4),
            reader.GetString(5),
            reader.GetInt32(6),
            ParseStatus(reader.GetString(7)),
            ParseSourceKind(reader.GetString(8)),
            reader.GetString(9),
            reader.GetFieldValue<DateTimeOffset>(10),
            reader.IsDBNull(11) ? null : reader.GetFieldValue<DateTimeOffset>(11),
            reader.IsDBNull(12) ? null : reader.GetString(12),
            reader.IsDBNull(13) ? null : reader.GetString(13));
    }

    private static StoredPreferenceVersion MapPreference(NpgsqlDataReader reader)
    {
        var scope = Scope.Create(
            TenantId.Create(reader.GetString(2)),
            AppId.Create(reader.GetString(3)),
            StreamId.Create(reader.GetString(4)));

        var parsed = JsonSerializer.Deserialize<Dictionary<string, bool>>(reader.GetString(9))
            ?? new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        var categories = new Dictionary<string, bool>(parsed, StringComparer.OrdinalIgnoreCase);

        return new StoredPreferenceVersion(
            reader.GetGuid(0),
            reader.IsDBNull(1) ? null : reader.GetGuid(1),
            scope,
            reader.GetString(5),
            reader.GetInt32(6),
            ParseSourceKind(reader.GetString(7)),
            reader.GetString(8),
            new ReadOnlyDictionary<string, bool>(categories),
            reader.GetFieldValue<DateTimeOffset>(10),
            reader.IsDBNull(11) ? null : reader.GetFieldValue<DateTimeOffset>(11),
            reader.IsDBNull(12) ? null : reader.GetString(12),
            reader.IsDBNull(13) ? null : reader.GetString(13));
    }

    private static bool ConsentMatches(StoredConsentRecord existing, ConsentRecord candidate) =>
        existing.Scope.Equals(candidate.Scope)
        && string.Equals(existing.Recipient, candidate.Recipient, StringComparison.Ordinal)
        && string.Equals(existing.Purpose, candidate.Purpose, StringComparison.OrdinalIgnoreCase)
        && existing.Version == candidate.Version
        && existing.Status == candidate.Status
        && existing.SourceKind == candidate.SourceKind
        && string.Equals(existing.SourceReference, candidate.SourceReference, StringComparison.Ordinal)
        && existing.RecordedAt == candidate.RecordedAt
        && existing.WithdrawnAt == candidate.WithdrawnAt
        && string.Equals(existing.WithdrawalSource, candidate.WithdrawalSource, StringComparison.Ordinal)
        && string.Equals(existing.WithdrawalReason, candidate.WithdrawalReason, StringComparison.Ordinal);

    private static bool PreferenceMatches(StoredPreferenceVersion existing, PreferenceVersion candidate) =>
        existing.Scope.Equals(candidate.Scope)
        && string.Equals(existing.Recipient, candidate.Recipient, StringComparison.Ordinal)
        && existing.Version == candidate.Version
        && existing.PreviousVersionId == candidate.PreviousVersionId
        && existing.SourceKind == candidate.SourceKind
        && string.Equals(existing.SourceReference, candidate.SourceReference, StringComparison.Ordinal)
        && existing.RecordedAt == candidate.RecordedAt
        && existing.WithdrawnAt == candidate.WithdrawnAt
        && string.Equals(existing.WithdrawalSource, candidate.WithdrawalSource, StringComparison.Ordinal)
        && string.Equals(existing.WithdrawalReason, candidate.WithdrawalReason, StringComparison.Ordinal)
        && CategoriesEqual(existing.Categories, candidate.Categories);

    private static bool CategoriesEqual(
        IReadOnlyDictionary<string, bool> left,
        IReadOnlyDictionary<string, bool> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        foreach (var kvp in left)
        {
            if (!right.TryGetValue(kvp.Key, out var value) || value != kvp.Value)
            {
                return false;
            }
        }

        return true;
    }

    private static void ValidateConsentRecord(ConsentRecord record)
    {
        RequireScope(record.Scope);
        NormalizeRecipient(record.Recipient);
        RequireBoundedText(record.Purpose, ConsentRecord.MaxPurposeLength, nameof(record.Purpose));
        if (record.Version < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(record), "Version must be at least 1.");
        }

        ValidateAllowedSource(record.SourceKind, record.SourceReference);
        if (record.RecordedAt == default)
        {
            throw new ArgumentException("An explicit recordedAt timestamp is required.", nameof(record));
        }

        if (record.Status == ConsentStatus.Withdrawn && (record.WithdrawnAt is null || string.IsNullOrWhiteSpace(record.WithdrawalSource)))
        {
            throw new ArgumentException("Withdrawn consent must include withdrawal timestamp and source.", nameof(record));
        }
    }

    private static void ValidatePreferenceVersion(PreferenceVersion preference)
    {
        RequireScope(preference.Scope);
        NormalizeRecipient(preference.Recipient);
        if (preference.Version < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(preference), "Version must be at least 1.");
        }

        ValidateAllowedSource(preference.SourceKind, preference.SourceReference);
        if (preference.RecordedAt == default)
        {
            throw new ArgumentException("An explicit recordedAt timestamp is required.", nameof(preference));
        }
    }

    private static void ValidateAllowedSource(ConsentSourceKind sourceKind, string sourceReference)
    {
        if (!Enum.IsDefined(sourceKind)
            || sourceKind is ConsentSourceKind.Unknown or ConsentSourceKind.PurchasedList or ConsentSourceKind.ScrapedList)
        {
            throw new ArgumentException($"Consent source '{sourceKind}' is not allowed.", nameof(sourceKind));
        }

        var trimmed = RequireBoundedText(sourceReference, ConsentRecord.MaxSourceReferenceLength, nameof(sourceReference));
        foreach (var token in ProhibitedSourceTokens)
        {
            if (trimmed.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"Consent source reference '{trimmed}' indicates a prohibited source.", nameof(sourceReference));
            }
        }
    }

    private static void RequireScope(Scope scope)
    {
        if (scope == default)
        {
            throw new ArgumentException("A consent operation requires a non-default tenancy scope.", nameof(scope));
        }
    }

    private static string NormalizeRecipient(string recipient)
    {
        if (string.IsNullOrWhiteSpace(recipient))
        {
            throw new ArgumentException("A recipient address is required.", nameof(recipient));
        }

        var normalized = recipient.Trim().ToLowerInvariant();
        if (normalized.Length is 0 or > ConsentRecord.MaxRecipientLength)
        {
            throw new ArgumentException($"Recipient must be between 1 and {ConsentRecord.MaxRecipientLength} characters.", nameof(recipient));
        }

        if (normalized.Any(char.IsWhiteSpace) || normalized.Any(char.IsControl) || !normalized.Contains('@'))
        {
            throw new ArgumentException("Recipient must be a valid address without whitespace or control characters.", nameof(recipient));
        }

        return normalized;
    }

    private static string RequireBoundedText(string value, int maxLength, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"Value for {paramName} must not be empty.", paramName);
        }

        var trimmed = value.Trim();
        if (trimmed.Length > maxLength || trimmed.Any(char.IsControl))
        {
            throw new ArgumentException($"Value for {paramName} is invalid or exceeds {maxLength} characters.", paramName);
        }

        return trimmed;
    }

    private static string StatusText(ConsentStatus status) => status switch
    {
        ConsentStatus.Denied => "denied",
        ConsentStatus.Granted => "granted",
        ConsentStatus.Withdrawn => "withdrawn",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unsupported consent status.")
    };

    private static ConsentStatus ParseStatus(string status) => status switch
    {
        "denied" => ConsentStatus.Denied,
        "granted" => ConsentStatus.Granted,
        "withdrawn" => ConsentStatus.Withdrawn,
        _ => throw new InvalidOperationException($"Unknown consent status '{status}' in database.")
    };

    private static string SourceKindText(ConsentSourceKind sourceKind) => sourceKind switch
    {
        ConsentSourceKind.ExplicitOptIn => "explicit_opt_in",
        ConsentSourceKind.DoubleOptIn => "double_opt_in",
        ConsentSourceKind.PreferenceCenter => "preference_center",
        ConsentSourceKind.ApiOptIn => "api_opt_in",
        _ => throw new ArgumentOutOfRangeException(nameof(sourceKind), sourceKind, "Unsupported consent source kind.")
    };

    private static ConsentSourceKind ParseSourceKind(string sourceKind) => sourceKind switch
    {
        "explicit_opt_in" => ConsentSourceKind.ExplicitOptIn,
        "double_opt_in" => ConsentSourceKind.DoubleOptIn,
        "preference_center" => ConsentSourceKind.PreferenceCenter,
        "api_opt_in" => ConsentSourceKind.ApiOptIn,
        _ => throw new InvalidOperationException($"Unknown consent source kind '{sourceKind}' in database.")
    };
}
