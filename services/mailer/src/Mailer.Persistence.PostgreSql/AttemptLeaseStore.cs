using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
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

    /// <summary>True while the lease is open and not closed by a terminal outcome.</summary>
    public bool IsActive => !IsTerminal;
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

    private const string ClassifySql = """
        SELECT fence, lease_owner, claimed_at, lease_expires_at, state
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

        await using var command = new NpgsqlCommand(ClaimSql, (NpgsqlConnection)connection);
        command.Parameters.AddWithValue("attemptId", attemptId);
        command.Parameters.AddWithValue("leaseOwner", leaseOwner);
        command.Parameters.AddWithValue("now", now.UtcDateTime);
        command.Parameters.AddWithValue("leaseExpiresAt", leaseExpiresAt.UtcDateTime);

        AttemptLease? claimed = null;

        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                claimed = new AttemptLease
                {
                    AttemptId = attemptId,
                    LeaseOwner = leaseOwner,
                    Fence = reader.GetInt64(0),
                    ClaimedAt = new DateTimeOffset(DateTime.SpecifyKind(reader.GetFieldValue<DateTime>(2), DateTimeKind.Utc)),
                    LeaseExpiresAt = new DateTimeOffset(DateTime.SpecifyKind(reader.GetFieldValue<DateTime>(3), DateTimeKind.Utc)),
                    IsTerminal = reader.GetInt16(4) == 1
                };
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
        var current = await ReadLeaseAsync((NpgsqlConnection)connection, attemptId, cancellationToken)
            .ConfigureAwait(false);

        return ClassifyClaim(current, leaseOwner, now);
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

        var current = await ReadLeaseAsync((NpgsqlConnection)connection, request.AttemptId, cancellationToken)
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

        return await ReadLeaseAsync((NpgsqlConnection)connection, attemptId, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<AttemptLease?> ReadLeaseAsync(
        NpgsqlConnection connection,
        Guid attemptId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(ClassifySql, connection);
        command.Parameters.AddWithValue("attemptId", attemptId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new AttemptLease
        {
            AttemptId = attemptId,
            LeaseOwner = reader.GetString(1),
            Fence = reader.GetInt64(0),
            ClaimedAt = new DateTimeOffset(DateTime.SpecifyKind(reader.GetFieldValue<DateTime>(2), DateTimeKind.Utc)),
            LeaseExpiresAt = new DateTimeOffset(DateTime.SpecifyKind(reader.GetFieldValue<DateTime>(3), DateTimeKind.Utc)),
            IsTerminal = reader.GetInt16(4) == 1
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