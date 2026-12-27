using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Domain.Usage;
using Mailer.Domain.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Mailer.Persistence.PostgreSql;

/// <summary>
/// Atomic bounded quota ledger. A reservation is one transaction that claims the scoped dedupe
/// key, creates the counter row on first use and increments it with a guarded UPDATE. The unique
/// scoped key index arbitrates duplicates and the row lock plus the
/// <c>quota_limit &gt;= used_units + units</c> predicate serialise concurrent reservations, so no
/// transaction can commit past the limit. A duplicate commits nothing new and a denial rolls the
/// whole transaction back, leaving the counter, the reservation rows and every caller write intact.
/// The persistence project owns the SQL for this primitive; the application adapter adapts the
/// result to the intake decision and HTTP 429.
/// </summary>
public sealed class QuotaReservationStore
{
    private readonly MailerDbContext _context;

    public QuotaReservationStore(MailerDbContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
    }

    /// <summary>
    /// Reserves <paramref name="units"/> in one scope under <paramref name="quotaLimit"/> keyed by
    /// <paramref name="reservationKey"/>. A repeated key returns the existing reservation without
    /// consuming again; a request that would exceed the limit returns
    /// <see cref="QuotaReservationDecision.Denied"/> with the observed counter values and writes
    /// nothing. Invalid arguments throw before any write. The counter limit is fixed when the
    /// counter row is first created, so a mismatched limit is an invariant violation rather than
    /// a silent change of bound.
    /// </summary>
    public async Task<QuotaReservationResult> ReserveAsync(
        Scope scope,
        string reservationKey,
        int units,
        int quotaLimit,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        if (quotaLimit <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(quotaLimit), quotaLimit, "A quota limit must be positive.");
        }

        if (units <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(units), units, "A quota reservation must request at least one unit.");
        }

        var reservation = QuotaReservation.Create(Guid.NewGuid(), scope, reservationKey, units, now);

        var activeTransaction = _context.Database.CurrentTransaction;
        var ownsTransaction = activeTransaction is null;

        var database = (NpgsqlConnection)_context.Database.GetDbConnection();
        if (database.State != ConnectionState.Open)
        {
            await database.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        NpgsqlTransaction? ownedTransaction = ownsTransaction
            ? (NpgsqlTransaction)await database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false)
            : null;
        var scopeTransaction = ownedTransaction ?? (NpgsqlTransaction)activeTransaction!.GetDbTransaction();
        var finished = false;

        try
        {
            // The dedupe key is claimed first: the unique scoped index makes the loser wait for
            // the winner and then affect no rows, so a duplicate can never consume quota twice.
            var claimed = await ExecuteReservationInsertAsync(
                """
                INSERT INTO mailer_quota_reservations
                    (id, tenant_id, app_id, stream_id, reservation_key, units, created_at)
                VALUES (@id, @tenant_id, @app_id, @stream_id, @reservation_key, @units, @created_at)
                ON CONFLICT (tenant_id, app_id, stream_id, reservation_key) DO NOTHING
                """,
                scope,
                reservation.Id,
                reservationKey,
                units,
                now,
                scopeTransaction,
                cancellationToken).ConfigureAwait(false);

            if (claimed == 0)
            {
                NpgsqlTransaction? readTransaction;
                if (ownsTransaction)
                {
                    await ownedTransaction!.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                    finished = true;
                    readTransaction = null;
                }
                else
                {
                    // ON CONFLICT DO NOTHING leaves the outer transaction healthy; read within it.
                    readTransaction = scopeTransaction;
                }

                var existing = await ReadReservationAsync(scope, reservationKey, readTransaction, cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException(
                        "The quota reservation key conflicted but no row is visible.");

                var (duplicateUsed, duplicateLimit) = await ReadCounterAsync(scope, readTransaction, cancellationToken)
                    .ConfigureAwait(false);

                return new QuotaReservationResult(
                    existing.Id,
                    reservationKey,
                    existing.Units,
                    duplicateUsed,
                    duplicateLimit,
                    QuotaReservationDecision.Duplicate);
            }

            // First use creates the counter row with the caller's limit; later uses keep it.
            await ExecuteCounterInsertAsync(
                """
                INSERT INTO mailer_quota_counters
                    (tenant_id, app_id, stream_id, quota_limit, used_units, updated_at)
                VALUES (@tenant_id, @app_id, @stream_id, @quota_limit, 0, @now)
                ON CONFLICT (tenant_id, app_id, stream_id) DO NOTHING
                """,
                scope,
                quotaLimit,
                now,
                scopeTransaction,
                cancellationToken).ConfigureAwait(false);

            var storedLimit = await ScalarAsync<int>(
                """
                SELECT quota_limit
                FROM mailer_quota_counters
                WHERE tenant_id = @tenant_id AND app_id = @app_id AND stream_id = @stream_id
                """,
                scope,
                scopeTransaction,
                cancellationToken).ConfigureAwait(false);

            if (storedLimit != quotaLimit)
            {
                if (ownsTransaction)
                {
                    await ownedTransaction!.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                    finished = true;
                }

                throw new InvalidOperationException(
                    $"The quota limit for scope {scope.Tenant.Value}/{scope.App.Value}/{scope.Stream.Value} is fixed at {storedLimit}, not {quotaLimit}.");
            }

            // The guarded UPDATE is the atomic bound: the row lock serialises concurrent callers
            // and the predicate is re-evaluated against the committed value after each lock wait.
            var updated = await ExecuteIncrementAsync(
                """
                UPDATE mailer_quota_counters
                SET used_units = used_units + @units, updated_at = @now
                WHERE tenant_id = @tenant_id AND app_id = @app_id AND stream_id = @stream_id
                  AND quota_limit >= used_units + @units
                """,
                scope,
                units,
                now,
                scopeTransaction,
                cancellationToken).ConfigureAwait(false);

            if (updated == 0)
            {
                NpgsqlTransaction? readTransaction;
                if (ownsTransaction)
                {
                    await ownedTransaction!.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                    finished = true;
                    readTransaction = null;
                }
                else
                {
                    readTransaction = scopeTransaction;
                }

                var (deniedUsed, deniedLimit) = await ReadCounterAsync(scope, readTransaction, cancellationToken)
                    .ConfigureAwait(false);

                return new QuotaReservationResult(
                    Guid.Empty,
                    reservationKey,
                    0,
                    deniedUsed,
                    deniedLimit,
                    QuotaReservationDecision.Denied);
            }

            var (usedUnits, limit) = await ReadCounterAsync(scope, scopeTransaction, cancellationToken)
                .ConfigureAwait(false);

            if (ownsTransaction)
            {
                await ownedTransaction!.CommitAsync(cancellationToken).ConfigureAwait(false);
                finished = true;
            }

            return new QuotaReservationResult(
                reservation.Id,
                reservationKey,
                units,
                usedUnits,
                limit,
                QuotaReservationDecision.Granted);
        }
        catch
        {
            if (ownsTransaction && !finished && ownedTransaction is not null)
            {
                try
                {
                    await ownedTransaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (InvalidOperationException)
                {
                    // The transaction already completed; the original failure is the useful one.
                }
            }

            throw;
        }
        finally
        {
            if (ownedTransaction is not null)
            {
                await ownedTransaction.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task<int> ExecuteReservationInsertAsync(
        string sql,
        Scope scope,
        Guid id,
        string reservationKey,
        int units,
        DateTimeOffset now,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        var command = CreateCommand(sql, scope, transaction, cancellationToken);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("reservation_key", reservationKey);
        command.Parameters.AddWithValue("units", units);
        command.Parameters.AddWithValue("created_at", now);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> ExecuteCounterInsertAsync(
        string sql,
        Scope scope,
        int quotaLimit,
        DateTimeOffset now,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        var command = CreateCommand(sql, scope, transaction, cancellationToken);
        command.Parameters.AddWithValue("quota_limit", quotaLimit);
        command.Parameters.AddWithValue("now", now);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> ExecuteIncrementAsync(
        string sql,
        Scope scope,
        int units,
        DateTimeOffset now,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        var command = CreateCommand(sql, scope, transaction, cancellationToken);
        command.Parameters.AddWithValue("units", units);
        command.Parameters.AddWithValue("now", now);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private NpgsqlCommand CreateCommand(
        string sql,
        Scope scope,
        NpgsqlTransaction? transaction,
        CancellationToken cancellationToken)
    {
        var connection = (NpgsqlConnection)_context.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            connection.Open();
        }

        var command = new NpgsqlCommand(sql, connection);

        if (transaction is not null)
        {
            command.Transaction = transaction;
        }

        command.Parameters.AddWithValue("tenant_id", scope.Tenant.Value);
        command.Parameters.AddWithValue("app_id", scope.App.Value);
        command.Parameters.AddWithValue("stream_id", scope.Stream.Value);
        return command;
    }

    private async Task<Scalar?> ReadReservationAsync(
        Scope scope,
        string reservationKey,
        NpgsqlTransaction? transaction,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(
            """
            SELECT id, units
            FROM mailer_quota_reservations
            WHERE tenant_id = @tenant_id AND app_id = @app_id AND stream_id = @stream_id
              AND reservation_key = @reservation_key
            """,
            scope,
            transaction,
            cancellationToken);

        command.Parameters.AddWithValue("reservation_key", reservationKey);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new Scalar(reader.GetGuid(0), reader.GetInt32(1));
    }

    private async Task<(int UsedUnits, int QuotaLimit)> ReadCounterAsync(
        Scope scope,
        NpgsqlTransaction? transaction,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(
            """
            SELECT used_units, quota_limit
            FROM mailer_quota_counters
            WHERE tenant_id = @tenant_id AND app_id = @app_id AND stream_id = @stream_id
            """,
            scope,
            transaction,
            cancellationToken);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The quota counter disappeared before the reservation completed.");
        }

        return (reader.GetInt32(0), reader.GetInt32(1));
    }

    private async Task<T?> ScalarAsync<T>(
        string sql,
        Scope scope,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(sql, scope, transaction, cancellationToken);
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is T typed ? typed : default;
    }

    private readonly record struct Scalar(Guid Id, int Units);
}