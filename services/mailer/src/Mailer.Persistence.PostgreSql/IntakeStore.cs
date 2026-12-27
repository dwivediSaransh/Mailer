using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Domain.Messages;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mailer.Persistence.PostgreSql;

/// <summary>
/// Persistence decision for one atomic intake submission. This primitive owns its input and output
/// types so the persistence project does not reference the application project (the scoped commit
/// cannot carry that project reference, and persistence should not depend on the application layer
/// anyway). The application-facing <c>IIntakeStore</c> contract is adapted to this primitive by the
/// composition/adapter layer.
/// </summary>
public enum IntakeStoreDecision
{
    Accepted,
    Duplicate,
    Conflict
}

/// <summary>
/// Result of a persistence intake submission: the resolved message id and content hash, the
/// observation clock and the decision. <see cref="IsConflict"/> is the store-level signal the
/// transport maps to HTTP 409 for a key bound to different content.
/// </summary>
public sealed record IntakeStoreResult(
    Guid MessageId,
    string ContentHash,
    DateTimeOffset ObservedAt,
    IntakeStoreDecision Decision)
{
    public bool IsNew => Decision == IntakeStoreDecision.Accepted;

    public bool IsDuplicate => Decision == IntakeStoreDecision.Duplicate;

    public bool IsConflict => Decision == IntakeStoreDecision.Conflict;
}

/// <summary>
/// Atomic intake persistence. A single submission is one database transaction that writes the
/// message, every recipient row, one pending outbox dispatch per recipient and the idempotency
/// record. The unique scoped key index is the arbitration point: a concurrent loser gets
/// <see cref="PostgresException.SqlState"/> 23505, rolls the whole transaction back and re-reads
/// the winner so it can return the original id (same content) or a conflict (different content).
/// The commit is the acknowledgment point, so a process that dies before commit leaves no partial
/// intake and the caller receives no acknowledgment.
/// </summary>
public sealed class IntakeStore
{
    private readonly MailerDbContext _context;

    public IntakeStore(MailerDbContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
    }

    /// <summary>
    /// Executes <paramref name="action"/> inside a single PostgreSQL transaction on the shared
    /// <see cref="MailerDbContext"/>, committing only when <paramref name="shouldCommit"/> returns
    /// <c>true</c> and rolling back on rejection or exception. If a transaction is already active,
    /// participates in it without starting a nested transaction.
    /// </summary>
    public async Task<T> ExecuteInTransactionAsync<T>(
        Func<CancellationToken, Task<T>> action,
        Func<T, bool> shouldCommit,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(shouldCommit);

        if (_context.Database.CurrentTransaction is not null)
        {
            return await action(cancellationToken).ConfigureAwait(false);
        }

        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            T result = await action(cancellationToken).ConfigureAwait(false);

            if (_context.Database.CurrentTransaction is not null)
            {
                if (shouldCommit(result))
                {
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                    _context.ChangeTracker.Clear();
                }
            }

            return result;
        }
        catch
        {
            if (_context.Database.CurrentTransaction is not null)
            {
                try
                {
                    await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (InvalidOperationException)
                {
                    // The transaction already completed or rolled back.
                }
            }

            _context.ChangeTracker.Clear();
            throw;
        }
    }

    /// <summary>
    /// Submits one intake atomically. The message must not be expired, the key retention must be
    /// strictly in the future, and the key must be a single opaque token of at most 255 characters
    /// with no whitespace or control characters. On success the returned id is the newly committed
    /// message; a duplicate returns the original id and content hash; a conflict returns the existing
    /// hash. Invalid arguments throw <see cref="ArgumentException"/> before any write.
    /// </summary>
    public async Task<IntakeStoreResult> SubmitAsync(
        Message message,
        string idempotencyKey,
        DateTimeOffset keyExpiresAt,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        if (message is null)
        {
            throw new ArgumentNullException(nameof(message));
        }

        if (message.Scope == default)
        {
            throw new ArgumentException("An intake command requires a non-default tenancy scope.", nameof(message));
        }

        if (message.ExpiresAt <= now)
        {
            throw new ArgumentException(
                "An intake message must not be expired at the submission time.",
                nameof(message));
        }

        if (keyExpiresAt <= now)
        {
            throw new ArgumentException(
                "An idempotency key expiry must be strictly after the submission time.",
                nameof(keyExpiresAt));
        }

        ValidateKey(idempotencyKey);

        var activeTransaction = _context.Database.CurrentTransaction;
        var ownsTransaction = activeTransaction is null;

        var existing = await FindKeyAsync(message, idempotencyKey, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            if (existing.ExpiresAt > now)
            {
                return Classify(message, idempotencyKey, existing, now);
            }

            // Retention window closed: the key may be reused. The delete happens inside the same
            // transaction as the new rows, so a crash before commit leaves the old key and message
            // intact and nothing half-written.
            if (ownsTransaction)
            {
                await using var expiryTransaction =
                    await _context.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                _context.IdempotencyKeys.Remove(existing);
                await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await InsertNewIntakeAsync(message, idempotencyKey, keyExpiresAt, now, cancellationToken)
                    .ConfigureAwait(false);
                await expiryTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                _context.IdempotencyKeys.Remove(existing);
                await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await InsertNewIntakeAsync(message, idempotencyKey, keyExpiresAt, now, cancellationToken)
                    .ConfigureAwait(false);
            }

            return new IntakeStoreResult(
                message.Id,
                message.ContentHash,
                now,
                IntakeStoreDecision.Accepted);
        }

        if (!ownsTransaction)
        {
            try
            {
                await InsertNewIntakeAsync(message, idempotencyKey, keyExpiresAt, now, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (DbUpdateException exception) when (IsIdempotencyKeyConflict(exception))
            {
                await activeTransaction!.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                await activeTransaction.DisposeAsync().ConfigureAwait(false);
                _context.ChangeTracker.Clear();

                var winner = await FindKeyAsync(message, idempotencyKey, CancellationToken.None).ConfigureAwait(false);
                if (winner is null)
                {
                    throw;
                }

                return Classify(message, idempotencyKey, winner, now);
            }

            return new IntakeStoreResult(
                message.Id,
                message.ContentHash,
                now,
                IntakeStoreDecision.Accepted);
        }

        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await InsertNewIntakeAsync(message, idempotencyKey, keyExpiresAt, now, cancellationToken)
                .ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException exception) when (IsIdempotencyKeyConflict(exception))
        {
            // The loser's message, recipients and dispatches were inserted in this transaction and
            // are removed by the rollback; only the winner's row is visible afterwards.
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);

            var winner = await FindKeyAsync(message, idempotencyKey, CancellationToken.None).ConfigureAwait(false);
            if (winner is null)
            {
                throw;
            }

            return Classify(message, idempotencyKey, winner, now);
        }

        return new IntakeStoreResult(
            message.Id,
            message.ContentHash,
            now,
            IntakeStoreDecision.Accepted);
    }

    private async Task InsertNewIntakeAsync(
        Message message,
        string idempotencyKey,
        DateTimeOffset keyExpiresAt,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var messageRow = MessageMapping.CreateRow(message);
        var key = IdempotencyRecord.Create(
            message.Scope,
            idempotencyKey,
            message,
            keyExpiresAt,
            now);
        var keyRow = MessageMapping.CreateRow(key);

        var outboxRows = new List<OutboxRow>(message.Recipients.Count);
        foreach (var recipient in message.Recipients)
        {
            outboxRows.Add(MessageMapping.CreateRow(OutboxItem.Create(
                Guid.NewGuid(),
                message.Id,
                recipient.Id,
                recipient.Sequence,
                now,
                now)));
        }

        _context.Messages.Add(messageRow);
        _context.Outbox.AddRange(outboxRows);
        _context.IdempotencyKeys.Add(keyRow);
        await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<IdempotencyRow?> FindKeyAsync(
        Message message,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        var scope = message.Scope;
        return await _context.IdempotencyKeys
            .SingleOrDefaultAsync(
                row => row.TenantId == scope.Tenant
                    && row.AppId == scope.App
                    && row.StreamId == scope.Stream
                    && row.IdempotencyKey == idempotencyKey,
                cancellationToken).ConfigureAwait(false);
    }

    private static IntakeStoreResult Classify(
        Message message,
        string idempotencyKey,
        IdempotencyRow existing,
        DateTimeOffset now)
    {
        var decision = existing.ContentHash == message.ContentHash
            ? IntakeStoreDecision.Duplicate
            : IntakeStoreDecision.Conflict;

        return new IntakeStoreResult(existing.MessageId, existing.ContentHash, now, decision);
    }

    private static void ValidateKey(string? idempotencyKey)
    {
        if (string.IsNullOrEmpty(idempotencyKey))
        {
            throw new ArgumentException("An idempotency key must not be empty.", nameof(idempotencyKey));
        }

        if (idempotencyKey.Length > IdempotencyRecord.MaxKeyLength)
        {
            throw new ArgumentException(
                $"An idempotency key must not exceed {IdempotencyRecord.MaxKeyLength} characters.",
                nameof(idempotencyKey));
        }

        if (idempotencyKey != idempotencyKey.Trim())
        {
            throw new ArgumentException(
                "An idempotency key must not have leading or trailing whitespace.",
                nameof(idempotencyKey));
        }

        foreach (char character in idempotencyKey)
        {
            if (char.IsControl(character) || char.IsWhiteSpace(character))
            {
                throw new ArgumentException(
                    "An idempotency key must not contain whitespace or control characters.",
                    nameof(idempotencyKey));
            }
        }
    }

    private static bool IsIdempotencyKeyConflict(DbUpdateException exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException postgres
                && postgres.SqlState == "23505"
                && postgres.ConstraintName == MessageMapping.IdempotencyScopeKeyUnique)
            {
                return true;
            }
        }

        return false;
    }
}