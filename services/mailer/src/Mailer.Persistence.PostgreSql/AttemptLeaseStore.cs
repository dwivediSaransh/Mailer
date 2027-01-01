using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mailer.Persistence.PostgreSql;

/// <summary>
/// Terminal outcome recorded when a worker closes an attempt lease. <see cref="AcceptedByTransport"/>
/// means the transport accepted the handoff; it is not inbox delivery. <see cref="Unknown"/> is the
/// ambiguous handoff state and is terminal: it is never automatically requeued.
/// </summary>
public enum AttemptCompletion
{
    AcceptedByTransport,
    Failed,
    Unknown
}

/// <summary>Outcome of claiming one attempt.</summary>
public enum AttemptLeaseStatus
{
    /// <summary>The attempt is leased to the caller for the requested duration.</summary>
    Claimed,

    /// <summary>No lease was granted: the attempt is held, stale to the caller, or already terminal.</summary>
    NotAvailable,

    /// <summary>The request was rejected before any write; no row changed.</summary>
    Rejected
}

/// <summary>
/// One persisted attempt lease. The fence is monotonic per attempt and increases on every takeover
/// after expiry, so an old holder can never write a result that belongs to a newer lease.
/// </summary>
public sealed record AttemptLease
{
    public required Guid AttemptId { get; init; }

    public required string LeaseOwner { get; init; }

    public required long Fence { get; init; }

    public required DateTimeOffset ClaimedAt { get; init; }

    public required DateTimeOffset LeaseExpiresAt { get; init; }

    public required bool IsTerminal { get; init; }

    public DateTimeOffset? SubmitFencedAt { get; init; }

    /// <summary>True while the lease is open and not closed by a terminal outcome.</summary>
    public bool IsActive => !IsTerminal;

    /// <summary>True once the forward-only submit fence marker has been durably recorded.</summary>
    public bool IsSubmitFenced => SubmitFencedAt.HasValue;
}

/// <summary>Result of claiming one attempt. The lease carries ids, timestamps and the fence only.</summary>
public sealed record AttemptLeaseResult
{
    public required AttemptLeaseStatus Status { get; init; }

    public AttemptLease? Lease { get; init; }

    public string? Reason { get; init; }

    public bool IsClaimed => Status == AttemptLeaseStatus.Claimed && Lease is not null;
}

/// <summary>Outcome of closing a lease with a fencing token.</summary>
public enum AttemptCompletionStatus
{
    /// <summary>The terminal outcome was recorded against the current lease.</summary>
    Recorded,

    /// <summary>The lease expired or the fence was superseded, so the write was fenced off.</summary>
    LeaseLost,

    /// <summary>The attempt is already terminal; the new outcome was discarded.</summary>
    AlreadyRecorded,

    /// <summary>The attempt does not exist; nothing was written.</summary>
    Rejected
}

/// <summary>Evidence for closing one attempt lease. The fence must be the one returned by the claim.</summary>
public sealed record AttemptCompletionRequest(
    Guid AttemptId,
    AttemptCompletion Outcome,
    long Fence);

/// <summary>Result of closing an attempt lease. The attempt id is echoed so the caller can correlate the write.</summary>
public sealed record AttemptCompletionResult
{
    public required AttemptCompletionStatus Status { get; init; }

    public required Guid AttemptId { get; init; }

    public string? Reason { get; init; }
}

/// <summary>Outcome of durably reserving an open lease immediately before crossing the transport boundary.</summary>
public enum AttemptSubmitReservationStatus
{
    Reserved,
    AlreadyReserved,
    LeaseLost,
    AlreadyTerminal,
    Rejected
}

/// <summary>Result of durably reserving an open attempt lease for outbound transport submission.</summary>
public sealed record AttemptSubmitReservationResult
{
    public required AttemptSubmitReservationStatus Status { get; init; }

    public required Guid AttemptId { get; init; }

    public DateTimeOffset? SubmitFencedAt { get; init; }

    public string? Reason { get; init; }

    public bool IsReserved => Status == AttemptSubmitReservationStatus.Reserved && SubmitFencedAt.HasValue;
}

/// <summary>
/// Durable per-attempt leases on top of the versioned <c>mailer_attempt_leases</c> table.
///
/// Semantics:
/// <list type="number">
/// <item>A claim is a single atomic conditional statement that creates the lease with fence 1 or,
/// after the previous lease expired and a different worker asks, takes the row over with fence
/// previous + 1. A live lease is never re-claimed and never renewed by a claim, so two workers
/// cannot hold the same attempt at the same time.</item>
/// <item>The owner of an expired lease is stale: claiming the same attempt again is refused, so a
/// worker that lost its lease cannot resume it or create a new handoff. Only a different worker can
/// take the expired lease over, and that takeover is what advances the fence.</item>
/// <item>A completion is one guarded update that only applies to a row still open and still inside
/// its lease with the caller's fence. A stale fence, an expired lease or a duplicate completion is
/// reported without writing, so a stale worker can never overwrite the current owner's outcome.</item>
/// <item>Terminal outcomes are final: a closed attempt is never leased again, and a new attempt is a
/// new row with its own fence.</item>
/// <item>Every operation touches only this table and makes no network call, so a worker can lease and
/// close an attempt without holding a transaction across a transport call.</item>
/// </list>
/// </summary>
public sealed class AttemptLeaseStore
{
    private const string HasSubmitFenceColumnSql = """
        SELECT EXISTS (
            SELECT 1
            FROM pg_catalog.pg_attribute a
            JOIN pg_catalog.pg_class c ON c.oid = a.attrelid
            WHERE c.oid = to_regclass('mailer_attempt_leases')
              AND a.attname = 'submit_fenced_at'
              AND NOT a.attisdropped
        );
        """;

    private const string ClaimSql = """
        INSERT INTO mailer_attempt_leases
            (attempt_id, fence, lease_owner, claimed_at, lease_expires_at, state)
        VALUES (@attemptId, 1, @leaseOwner, @now, @leaseExpiresAt, 0)
        ON CONFLICT (attempt_id) DO UPDATE
        SET fence = mailer_attempt_leases.fence + 1,
            lease_owner = EXCLUDED.lease_owner,
            claimed_at = EXCLUDED.claimed_at,
            lease_expires_at = EXCLUDED.lease_expires_at
        WHERE mailer_attempt_leases.state = 0
          AND mailer_attempt_leases.lease_expires_at <= @now
          AND mailer_attempt_leases.lease_owner <> @leaseOwner
        RETURNING fence, lease_owner, claimed_at, lease_expires_at, state;
        """;

    private const string ClaimSqlWithSubmitFence = """
        INSERT INTO mailer_attempt_leases
            (attempt_id, fence, lease_owner, claimed_at, lease_expires_at, state)
        VALUES (@attemptId, 1, @leaseOwner, @now, @leaseExpiresAt, 0)
        ON CONFLICT (attempt_id) DO UPDATE
        SET fence = mailer_attempt_leases.fence + 1,
            lease_owner = EXCLUDED.lease_owner,
            claimed_at = EXCLUDED.claimed_at,
            lease_expires_at = EXCLUDED.lease_expires_at
        WHERE mailer_attempt_leases.state = 0
          AND mailer_attempt_leases.lease_expires_at <= @now
          AND mailer_attempt_leases.lease_owner <> @leaseOwner
          AND mailer_attempt_leases.submit_fenced_at IS NULL
        RETURNING fence, lease_owner, claimed_at, lease_expires_at, state, submit_fenced_at;
        """;

    private const string ClaimForRecoverySql = """
        UPDATE mailer_attempt_leases
        SET fence = fence + 1,
            lease_owner = @leaseOwner,
            claimed_at = @now,
            lease_expires_at = @leaseExpiresAt
        WHERE attempt_id = @attemptId
          AND state = 0
          AND submit_fenced_at IS NOT NULL
          AND lease_expires_at <= @now
          AND lease_owner <> @leaseOwner
        RETURNING fence, lease_owner, claimed_at, lease_expires_at, state, submit_fenced_at;
        """;

    private const string ReserveForSubmitSql = """
        UPDATE mailer_attempt_leases
        SET submit_fenced_at = @now
        WHERE attempt_id = @attemptId
          AND state = 0
          AND lease_owner = @leaseOwner
          AND fence = @fence
          AND lease_expires_at > @now
          AND submit_fenced_at IS NULL
        RETURNING submit_fenced_at;
        """;

    private const string ClassifySql = """
        SELECT fence, lease_owner, claimed_at, lease_expires_at, state
        FROM mailer_attempt_leases
        WHERE attempt_id = @attemptId;
        """;

    private const string ClassifySqlWithSubmitFence = """
        SELECT fence, lease_owner, claimed_at, lease_expires_at, state, submit_fenced_at
        FROM mailer_attempt_leases
        WHERE attempt_id = @attemptId;
        """;

    private const string CompleteSql = """
        UPDATE mailer_attempt_leases
        SET state = 1,
            completed_at = @now,
            terminal_outcome = @outcome
        WHERE attempt_id = @attemptId
          AND state = 0
          AND fence = @fence
          AND lease_expires_at > @now
        RETURNING fence;
        """;

    private readonly MailerDbContext _context;

    public AttemptLeaseStore(MailerDbContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
    }

    /// <summary>
    /// Claims one attempt for <paramref name="leaseOwner"/>. The claim is atomic and creates lease
    /// fence 1, or takes an expired lease over with fence previous + 1 when a different worker asks.
    /// A live lease is never re-claimed or renewed, and the owner of an expired lease is refused as
    /// stale. Returns <see cref="AttemptLeaseStatus.NotAvailable"/> with no lease when nothing was
    /// granted, and throws <see cref="ArgumentException"/> for an empty attempt/owner, a non-positive
    /// duration or a default evaluation time before writing anything.
    /// </summary>
    public async Task<AttemptLeaseResult> ClaimAsync(
        Guid attemptId,
        string leaseOwner,
        TimeSpan leaseDuration,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ValidateClaimArguments(attemptId, leaseOwner, leaseDuration, now);

        var leaseExpiresAt = now + leaseDuration;
        var connection = _context.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        var npgsqlConnection = (NpgsqlConnection)connection;
        bool hasSubmitFence = await HasSubmitFenceColumnAsync(npgsqlConnection, cancellationToken).ConfigureAwait(false);

        await using var command = new NpgsqlCommand(hasSubmitFence ? ClaimSqlWithSubmitFence : ClaimSql, npgsqlConnection);
        command.Parameters.AddWithValue("attemptId", attemptId);
        command.Parameters.AddWithValue("leaseOwner", leaseOwner);
        command.Parameters.AddWithValue("now", now.UtcDateTime);
        command.Parameters.AddWithValue("leaseExpiresAt", leaseExpiresAt.UtcDateTime);

        AttemptLease? claimed = null;

        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                claimed = ReadAttemptLease(reader, attemptId, hasSubmitFence);
            }
        }

        if (claimed is not null)
        {
            return new AttemptLeaseResult
            {
                Status = AttemptLeaseStatus.Claimed,
                Lease = claimed
            };
        }

        // The reader must be closed before the classifying read reuses the connection.
        var current = await ReadLeaseAsync(npgsqlConnection, attemptId, hasSubmitFence, cancellationToken)
            .ConfigureAwait(false);

        return ClassifyClaim(current, leaseOwner, now);
    }

    /// <summary>
    /// Atomically marks an open lease with the forward-only submit fence immediately before crossing
    /// the transport boundary. Commits in its own standalone transaction outside any settlement
    /// transaction and refuses ambient or pre-existing transactions.
    /// </summary>
    public async Task<AttemptSubmitReservationResult> ReserveForSubmitAsync(
        Guid attemptId,
        string leaseOwner,
        long fence,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        if (attemptId == Guid.Empty)
        {
            throw new ArgumentException("A submit reservation requires a non-empty attempt id.", nameof(attemptId));
        }

        if (string.IsNullOrWhiteSpace(leaseOwner) || leaseOwner.Length > 255 || leaseOwner != leaseOwner.Trim() || HasWhitespace(leaseOwner))
        {
            throw new ArgumentException("A submit reservation requires a valid lease owner of at most 255 characters without whitespace.", nameof(leaseOwner));
        }

        if (fence <= 0)
        {
            throw new ArgumentException("A submit reservation requires a positive fence token.", nameof(fence));
        }

        if (now == default)
        {
            throw new ArgumentException("A submit reservation requires an explicit evaluation time.", nameof(now));
        }

        if (Transaction.Current is not null || _context.Database.CurrentTransaction is not null)
        {
            return new AttemptSubmitReservationResult
            {
                Status = AttemptSubmitReservationStatus.Rejected,
                AttemptId = attemptId,
                Reason = "Submit reservation refuses ambient or pre-existing transactions."
            };
        }

        var connection = _context.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        var npgsqlConnection = (NpgsqlConnection)connection;
        if (!await HasSubmitFenceColumnAsync(npgsqlConnection, cancellationToken).ConfigureAwait(false))
        {
            return new AttemptSubmitReservationResult
            {
                Status = AttemptSubmitReservationStatus.Rejected,
                AttemptId = attemptId,
                Reason = "Submit reservation requires migration 026_attempt_submit_fence.sql."
            };
        }

        await using var transaction = await npgsqlConnection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        DateTimeOffset? fencedAt = null;
        await using (var command = new NpgsqlCommand(ReserveForSubmitSql, npgsqlConnection, transaction))
        {
            command.Parameters.AddWithValue("attemptId", attemptId);
            command.Parameters.AddWithValue("leaseOwner", leaseOwner);
            command.Parameters.AddWithValue("fence", fence);
            command.Parameters.AddWithValue("now", now.UtcDateTime);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                fencedAt = new DateTimeOffset(DateTime.SpecifyKind(reader.GetFieldValue<DateTime>(0), DateTimeKind.Utc));
            }
        }

        if (fencedAt.HasValue)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new AttemptSubmitReservationResult
            {
                Status = AttemptSubmitReservationStatus.Reserved,
                AttemptId = attemptId,
                SubmitFencedAt = fencedAt.Value
            };
        }

        await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
        var current = await ReadLeaseAsync(npgsqlConnection, attemptId, hasSubmitFence: true, cancellationToken)
            .ConfigureAwait(false);

        if (current is null)
        {
            return new AttemptSubmitReservationResult
            {
                Status = AttemptSubmitReservationStatus.Rejected,
                AttemptId = attemptId,
                Reason = "The attempt has no lease row and cannot be reserved for submit."
            };
        }

        if (current.IsTerminal)
        {
            return new AttemptSubmitReservationResult
            {
                Status = AttemptSubmitReservationStatus.AlreadyTerminal,
                AttemptId = attemptId,
                SubmitFencedAt = current.SubmitFencedAt,
                Reason = "The attempt is already terminal and cannot be reserved for submit."
            };
        }

        if (current.IsSubmitFenced)
        {
            return new AttemptSubmitReservationResult
            {
                Status = AttemptSubmitReservationStatus.AlreadyReserved,
                AttemptId = attemptId,
                SubmitFencedAt = current.SubmitFencedAt,
                Reason = "The attempt already has a durable submit fence and cannot be reserved again."
            };
        }

        return new AttemptSubmitReservationResult
        {
            Status = AttemptSubmitReservationStatus.LeaseLost,
            AttemptId = attemptId,
            Reason = "The lease owner, fence or deadline no longer matches an open unmarked lease."
        };
    }

    /// <summary>
    /// Explicitly claims an expired, submit-fenced lease for recovery without clearing the submit
    /// fence marker. Advances the monotonic fence and assigns a fresh recovery owner.
    /// </summary>
    public async Task<AttemptLeaseResult> ClaimForRecoveryAsync(
        Guid attemptId,
        string recoveryOwner,
        TimeSpan leaseDuration,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ValidateClaimArguments(attemptId, recoveryOwner, leaseDuration, now);

        if (Transaction.Current is not null || _context.Database.CurrentTransaction is not null)
        {
            return new AttemptLeaseResult
            {
                Status = AttemptLeaseStatus.Rejected,
                Reason = "Recovery claim refuses ambient or pre-existing transactions."
            };
        }

        var leaseExpiresAt = now + leaseDuration;
        var connection = _context.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        var npgsqlConnection = (NpgsqlConnection)connection;
        if (!await HasSubmitFenceColumnAsync(npgsqlConnection, cancellationToken).ConfigureAwait(false))
        {
            return new AttemptLeaseResult
            {
                Status = AttemptLeaseStatus.Rejected,
                Reason = "Recovery claim requires migration 026_attempt_submit_fence.sql."
            };
        }

        AttemptLease? claimed = null;
        await using (var command = new NpgsqlCommand(ClaimForRecoverySql, npgsqlConnection))
        {
            command.Parameters.AddWithValue("attemptId", attemptId);
            command.Parameters.AddWithValue("leaseOwner", recoveryOwner);
            command.Parameters.AddWithValue("now", now.UtcDateTime);
            command.Parameters.AddWithValue("leaseExpiresAt", leaseExpiresAt.UtcDateTime);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                claimed = ReadAttemptLease(reader, attemptId, hasSubmitFence: true);
            }
        }

        if (claimed is not null)
        {
            return new AttemptLeaseResult
            {
                Status = AttemptLeaseStatus.Claimed,
                Lease = claimed
            };
        }

        var current = await ReadLeaseAsync(npgsqlConnection, attemptId, hasSubmitFence: true, cancellationToken)
            .ConfigureAwait(false);

        return ClassifyRecoveryClaim(current, recoveryOwner, now);
    }

    /// <summary>
    /// Closes an attempt lease with the fence returned by its claim. The write applies only while the
    /// row is open, inside its lease and carrying that fence; anything else is reported without
    /// writing, so a stale completion cannot overwrite the current owner's outcome and a duplicate
    /// completion cannot rewrite a terminal row.
    /// </summary>
    public async Task<AttemptCompletionResult> CompleteAsync(
        AttemptCompletionRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        if (request.AttemptId == Guid.Empty)
        {
            throw new ArgumentException("A completion requires a non-empty attempt id.", nameof(request));
        }

        if (request.Fence <= 0)
        {
            throw new ArgumentException("A completion requires a positive fence token.", nameof(request));
        }

        if (!Enum.IsDefined(request.Outcome))
        {
            throw new ArgumentOutOfRangeException(nameof(request), request.Outcome, "Unknown attempt completion.");
        }

        if (now == default)
        {
            throw new ArgumentException("A completion requires an explicit evaluation time.", nameof(now));
        }

        var connection = _context.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var command = new NpgsqlCommand(CompleteSql, (NpgsqlConnection)connection);
        command.Parameters.AddWithValue("attemptId", request.AttemptId);
        command.Parameters.AddWithValue("outcome", (int)request.Outcome);
        command.Parameters.AddWithValue("fence", request.Fence);
        command.Parameters.AddWithValue("now", now.UtcDateTime);

        var affected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (affected == 1)
        {
            return new AttemptCompletionResult
            {
                Status = AttemptCompletionStatus.Recorded,
                AttemptId = request.AttemptId
            };
        }

        var npgsqlConnection = (NpgsqlConnection)connection;
        bool hasSubmitFence = await HasSubmitFenceColumnAsync(npgsqlConnection, cancellationToken).ConfigureAwait(false);
        var current = await ReadLeaseAsync(npgsqlConnection, request.AttemptId, hasSubmitFence, cancellationToken)
            .ConfigureAwait(false);

        if (current is null)
        {
            return new AttemptCompletionResult
            {
                Status = AttemptCompletionStatus.Rejected,
                AttemptId = request.AttemptId,
                Reason = "The attempt does not exist."
            };
        }

        if (current.IsTerminal)
        {
            return new AttemptCompletionResult
            {
                Status = AttemptCompletionStatus.AlreadyRecorded,
                AttemptId = request.AttemptId,
                Reason = "The attempt is already terminal; the new outcome was discarded."
            };
        }

        return new AttemptCompletionResult
        {
            Status = AttemptCompletionStatus.LeaseLost,
            AttemptId = request.AttemptId,
            Reason = "The lease expired or the fence was superseded, so the completion was fenced off."
        };
    }

    /// <summary>
    /// Returns the current lease row for an attempt, including the fence, holder and terminal flag,
    /// or null when the attempt has no lease row. Reads only.
    /// </summary>
    public async Task<AttemptLease?> GetLeaseAsync(
        Guid attemptId,
        CancellationToken cancellationToken = default)
    {
        if (attemptId == Guid.Empty)
        {
            throw new ArgumentException("A lease read requires a non-empty attempt id.", nameof(attemptId));
        }

        var connection = _context.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        var npgsqlConnection = (NpgsqlConnection)connection;
        bool hasSubmitFence = await HasSubmitFenceColumnAsync(npgsqlConnection, cancellationToken).ConfigureAwait(false);
        return await ReadLeaseAsync(npgsqlConnection, attemptId, hasSubmitFence, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> HasSubmitFenceColumnAsync(
        NpgsqlConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(HasSubmitFenceColumnSql, connection);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is true;
    }

    private static async Task<AttemptLease?> ReadLeaseAsync(
        NpgsqlConnection connection,
        Guid attemptId,
        bool hasSubmitFence,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(hasSubmitFence ? ClassifySqlWithSubmitFence : ClassifySql, connection);
        command.Parameters.AddWithValue("attemptId", attemptId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return ReadAttemptLease(reader, attemptId, hasSubmitFence);
    }

    private static AttemptLease ReadAttemptLease(
        NpgsqlDataReader reader,
        Guid attemptId,
        bool hasSubmitFence)
    {
        DateTimeOffset? submitFencedAt = null;
        if (hasSubmitFence && !reader.IsDBNull(5))
        {
            submitFencedAt = new DateTimeOffset(DateTime.SpecifyKind(reader.GetFieldValue<DateTime>(5), DateTimeKind.Utc));
        }

        return new AttemptLease
        {
            AttemptId = attemptId,
            LeaseOwner = reader.GetString(1),
            Fence = reader.GetInt64(0),
            ClaimedAt = new DateTimeOffset(DateTime.SpecifyKind(reader.GetFieldValue<DateTime>(2), DateTimeKind.Utc)),
            LeaseExpiresAt = new DateTimeOffset(DateTime.SpecifyKind(reader.GetFieldValue<DateTime>(3), DateTimeKind.Utc)),
            IsTerminal = reader.GetInt16(4) == 1,
            SubmitFencedAt = submitFencedAt
        };
    }

    private static AttemptLeaseResult ClassifyClaim(
        AttemptLease? current,
        string leaseOwner,
        DateTimeOffset now)
    {
        if (current is null)
        {
            return new AttemptLeaseResult
            {
                Status = AttemptLeaseStatus.NotAvailable,
                Reason = "The attempt has no lease row and could not be claimed."
            };
        }

        if (current.IsTerminal)
        {
            return new AttemptLeaseResult
            {
                Status = AttemptLeaseStatus.NotAvailable,
                Reason = "The attempt is already terminal and cannot be leased again."
            };
        }

        if (current.IsSubmitFenced)
        {
            return new AttemptLeaseResult
            {
                Status = AttemptLeaseStatus.NotAvailable,
                Reason = "The attempt has a durable submit fence and requires recovery instead of an ordinary takeover."
            };
        }

        if (current.LeaseOwner == leaseOwner && current.LeaseExpiresAt <= now)
        {
            return new AttemptLeaseResult
            {
                Status = AttemptLeaseStatus.NotAvailable,
                Reason = "The caller holds a stale lease and cannot claim a new lease; a fresh worker must take over."
            };
        }

        return new AttemptLeaseResult
        {
            Status = AttemptLeaseStatus.NotAvailable,
            Reason = "The attempt is held by another worker for the remainder of its lease."
        };
    }

    private static AttemptLeaseResult ClassifyRecoveryClaim(
        AttemptLease? current,
        string recoveryOwner,
        DateTimeOffset now)
    {
        if (current is null)
        {
            return new AttemptLeaseResult
            {
                Status = AttemptLeaseStatus.NotAvailable,
                Reason = "The attempt has no lease row and cannot be recovered."
            };
        }

        if (current.IsTerminal)
        {
            return new AttemptLeaseResult
            {
                Status = AttemptLeaseStatus.NotAvailable,
                Reason = "The attempt is already terminal and does not need recovery."
            };
        }

        if (!current.IsSubmitFenced)
        {
            return new AttemptLeaseResult
            {
                Status = AttemptLeaseStatus.NotAvailable,
                Reason = "The attempt has no durable submit fence; pre-admission recovery applies instead."
            };
        }

        if (current.LeaseExpiresAt > now)
        {
            return new AttemptLeaseResult
            {
                Status = AttemptLeaseStatus.NotAvailable,
                Reason = "The submit-fenced lease is still live and cannot be recovered yet."
            };
        }

        if (current.LeaseOwner == recoveryOwner)
        {
            return new AttemptLeaseResult
            {
                Status = AttemptLeaseStatus.NotAvailable,
                Reason = "The caller holds a stale recovery lease; a fresh recovery owner must take over."
            };
        }

        return new AttemptLeaseResult
        {
            Status = AttemptLeaseStatus.NotAvailable,
            Reason = "The submit-fenced lease could not be claimed for recovery."
        };
    }

    private static bool HasWhitespace(string value)
    {
        foreach (char c in value)
        {
            if (char.IsWhiteSpace(c))
            {
                return true;
            }
        }

        return false;
    }

    private static void ValidateClaimArguments(
        Guid attemptId,
        string leaseOwner,
        TimeSpan leaseDuration,
        DateTimeOffset now)
    {
        if (attemptId == Guid.Empty)
        {
            throw new ArgumentException("A claim requires a non-empty attempt id.", nameof(attemptId));
        }

        if (string.IsNullOrWhiteSpace(leaseOwner) || leaseOwner.Length > 255)
        {
            throw new ArgumentException("A claim requires a non-empty lease owner of at most 255 characters.", nameof(leaseOwner));
        }

        if (leaseDuration <= TimeSpan.Zero)
        {
            throw new ArgumentException("A claim requires a positive lease duration.", nameof(leaseDuration));
        }

        if (now == default)
        {
            throw new ArgumentException("A claim requires an explicit evaluation time.", nameof(now));
        }
    }
}