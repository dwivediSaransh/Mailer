using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Domain.Suppression;
using Mailer.Domain.Tenancy;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mailer.Persistence.PostgreSql;

/// <summary>
/// The durable view returned by <see cref="DispatchAdmissionStore"/>: the locked lease row and the
/// confirmed suppression rows that apply to one recipient and scope. The lease fields are the ones the
/// admission decision must evaluate against; the suppression rows are the input to the pure suppression
/// policy, so no policy rule is duplicated in the persistence layer.
/// </summary>
public sealed record PersistedAdmissionSnapshot(
    bool LeaseExists,
    string LeaseOwner,
    long Fence,
    DateTimeOffset LeaseExpiresAt,
    bool IsTerminal,
    IReadOnlyList<SuppressionRecord> SuppressionMatches);

/// <summary>
/// Atomic admission snapshot over the versioned <c>mailer_attempt_leases</c> and
/// <c>mailer_suppressions</c> tables. One transaction (1) locks the attempt lease row with
/// <c>SELECT ... FOR UPDATE</c>, pinning its fence, owner and expiry for the check, then (2) reads the
/// suppression rows for the recipient and scope in the same transaction. A concurrent lease takeover
/// blocks on the row lock until the snapshot commits, and a suppression inserted after the read is
/// not part of this snapshot; the caller treats the snapshot as the admission instant and makes the
/// transport handoff outside the transaction, so no network call is held across the database transaction.
/// The store performs no writes and no terminal transition; it only returns the consistent read.
/// </summary>
public sealed class DispatchAdmissionStore
{
    private const string LeaseSql = """
        SELECT lease_owner, fence, lease_expires_at, state
        FROM mailer_attempt_leases
        WHERE attempt_id = @attemptId
        FOR UPDATE;
        """;

    private const string SuppressionSql = """
        SELECT id, scope_kind, tenant_id, app_id, stream_id, recipient, reason,
               source_namespace, source_event_id, created_at
        FROM mailer_suppressions
        WHERE recipient = @recipient
          AND (scope_kind = 'global'
            OR (scope_kind = 'tenant' AND tenant_id = @tenant_id)
            OR (scope_kind = 'app' AND tenant_id = @tenant_id AND app_id = @app_id)
            OR (scope_kind = 'stream' AND tenant_id = @tenant_id AND app_id = @app_id AND stream_id = @stream_id))
        ORDER BY created_at, id;
        """;

    private readonly MailerDbContext _context;

    public DispatchAdmissionStore(MailerDbContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
    }

    /// <summary>
    /// Reads the locked lease row and the applicable suppression rows in one transaction. Returns a
    /// snapshot with <see cref="PersistedAdmissionSnapshot.LeaseExists"/> false when the attempt has no
    /// row; the caller decides the denial. Invalid input is rejected before the transaction opens, and
    /// any failure rolls the transaction back and is propagated rather than reported as a snapshot.
    /// </summary>
    /// <exception cref="ArgumentException">An id, owner, fence, scope or recipient is unusable.</exception>
    /// <exception cref="InvalidOperationException">The database cannot be opened or the transaction cannot be committed.</exception>
    public async Task<PersistedAdmissionSnapshot> ReadSnapshotAsync(
        Guid attemptId,
        string leaseOwner,
        long fence,
        Scope scope,
        string recipient,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        if (attemptId == Guid.Empty)
        {
            throw new ArgumentException("An admission snapshot requires a non-empty attempt id.", nameof(attemptId));
        }

        if (!IsValidOwner(leaseOwner))
        {
            throw new ArgumentException("An admission snapshot requires a valid lease owner of at most 255 characters without whitespace.", nameof(leaseOwner));
        }

        if (fence <= 0)
        {
            throw new ArgumentException("An admission snapshot requires a positive fence.", nameof(fence));
        }

        if (scope.Equals(default(Scope)))
        {
            throw new ArgumentException("An admission snapshot requires a non-default tenancy scope.", nameof(scope));
        }

        if (!IsValidRecipient(recipient))
        {
            throw new ArgumentException("An admission snapshot requires a valid recipient address.", nameof(recipient));
        }

        if (now == default)
        {
            throw new ArgumentException("An admission snapshot requires an explicit evaluation time.", nameof(now));
        }

        var connection = _context.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        var npgsqlConnection = (NpgsqlConnection)connection;
                await using var transaction = (NpgsqlTransaction)await connection
                    .BeginTransactionAsync(cancellationToken)
                    .ConfigureAwait(false);

                try
                {
                    PersistedAdmissionSnapshot snapshot = await ReadLeaseAsync(npgsqlConnection, transaction, attemptId, cancellationToken)
                        .ConfigureAwait(false);

                    if (snapshot.LeaseExists)
                    {
                        var matches = await ReadSuppressionsAsync(npgsqlConnection, transaction, scope, recipient, cancellationToken)
                            .ConfigureAwait(false);
                        snapshot = snapshot with { SuppressionMatches = matches };
                    }

                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    return snapshot;
                }
                catch
                {
                    try
                    {
                        await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (InvalidOperationException)
                    {
                        // The transaction already completed or was disposed; the original failure is the useful one.
                    }

                    throw;
                }
            }

    private static async Task<PersistedAdmissionSnapshot> ReadLeaseAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid attemptId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(LeaseSql, connection, transaction);
        command.Parameters.AddWithValue("attemptId", attemptId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return new PersistedAdmissionSnapshot(
                LeaseExists: false,
                LeaseOwner: string.Empty,
                Fence: 0,
                LeaseExpiresAt: default,
                IsTerminal: false,
                SuppressionMatches: Array.Empty<SuppressionRecord>());
        }

        return new PersistedAdmissionSnapshot(
            LeaseExists: true,
            LeaseOwner: reader.GetString(0),
            Fence: reader.GetInt64(1),
            LeaseExpiresAt: ToDateTimeOffset(reader.GetValue(2)),
            IsTerminal: reader.GetInt16(3) == 1,
            SuppressionMatches: Array.Empty<SuppressionRecord>());
    }

    private static async Task<IReadOnlyList<SuppressionRecord>> ReadSuppressionsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Scope scope,
        string recipient,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(SuppressionSql, connection, transaction);
        command.Parameters.AddWithValue("recipient", recipient);
        command.Parameters.AddWithValue("tenant_id", scope.Tenant.Value);
        command.Parameters.AddWithValue("app_id", scope.App.Value);
        command.Parameters.AddWithValue("stream_id", scope.Stream.Value);

        var matches = new List<SuppressionRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            matches.Add(Map(reader));
        }

        return matches;
    }

    private static SuppressionRecord Map(NpgsqlDataReader reader)
    {
        var scopeKind = reader.GetString(1);
        var reason = reader.GetString(6);

        return SuppressionRecord.Restore(
            reader.GetGuid(0),
            ParseScope(scopeKind),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.GetString(5),
            ParseReason(reason),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.GetFieldValue<DateTimeOffset>(9));
    }

    private static SuppressionScopeKind ParseScope(string text) => text switch
    {
        "global" => SuppressionScopeKind.Global,
        "tenant" => SuppressionScopeKind.Tenant,
        "app" => SuppressionScopeKind.App,
        "stream" => SuppressionScopeKind.Stream,
        _ => throw new InvalidOperationException($"Unknown stored suppression scope '{text}'.")
    };

    private static SuppressionReason ParseReason(string text) => text switch
    {
        "invalid_recipient" => SuppressionReason.InvalidRecipient,
        "complaint" => SuppressionReason.Complaint,
        _ => throw new InvalidOperationException($"Unknown stored suppression reason '{text}'.")
    };

    private static DateTimeOffset ToDateTimeOffset(object value) =>
        new DateTimeOffset(DateTime.SpecifyKind(Convert.ToDateTime(value, System.Globalization.CultureInfo.InvariantCulture), DateTimeKind.Utc));

    private static bool IsValidOwner(string? owner) =>
        !string.IsNullOrWhiteSpace(owner)
        && owner.Length <= 255
        && owner == owner.Trim()
        && !owner.Any(char.IsWhiteSpace);

    private static bool IsValidRecipient(string recipient)
    {
        if (string.IsNullOrWhiteSpace(recipient))
        {
            return false;
        }

        var normalized = recipient.Trim();
        if (normalized.Length is 0 or > SuppressionRecord.MaxRecipientLength)
        {
            return false;
        }

        if (normalized.Any(char.IsWhiteSpace) || normalized.Any(char.IsControl))
        {
            return false;
        }

        return normalized.Contains('@');
    }
}