using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Domain.Tenancy;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mailer.Persistence.PostgreSql;

/// <summary>
/// Outcome of claiming one dispatch.
/// </summary>
public enum OutboxClaimStatus
{
    /// <summary>A dispatch is leased to this caller for the requested duration.</summary>
    Claimed,

    /// <summary>No dispatch is claimable at this time: none pending and due, or none in scope.</summary>
    NotAvailable,

    /// <summary>The request was rejected before any write; no row changed.</summary>
    Rejected
}

/// <summary>
/// One leased dispatch. The lease is held by moving the row to <see cref="OutboxState.InProgress"/>
/// and moving its <c>available_at</c> to the lease deadline, the only scheduling column the
/// schema provides. A claimed row is therefore never claimable again by another worker, and a
/// claim whose deadline has passed is visible as a stale lease instead of being silently
/// requeued: the queue never retries and the relay decides what an ambiguous lease means.
/// </summary>
public sealed record OutboxClaim
{
    public required Guid DispatchId { get; init; }

    public required Guid MessageId { get; init; }

    public required Guid RecipientId { get; init; }

    public required int Sequence { get; init; }

    public required string LeaseOwner { get; init; }

    public required Guid LeaseId { get; init; }

    public required DateTimeOffset ClaimedAt { get; init; }

    public required DateTimeOffset LeaseExpiresAt { get; init; }
}

/// <summary>
/// Result of a claim. A claim carries the ids only: no message body, recipient address or
/// transport receipt crosses this surface.
/// </summary>
public sealed record OutboxClaimResult
{
    public required OutboxClaimStatus Status { get; init; }

    public OutboxClaim? Claim { get; init; }

    public string? Reason { get; init; }

    public bool IsClaimed => Status == OutboxClaimStatus.Claimed;
}

/// <summary>
/// Typed outcome of one transport submission, recorded against a claimed dispatch.
/// </summary>
public enum OutboxOutcome
{
    /// <summary>The transport accepted the submission; the row is terminal and sent.</summary>
    Sent,

    /// <summary>A proven preacceptance failure; terminal unless the caller supplies a retry time.</summary>
    Failed,

    /// <summary>Outcome unknown after a possible handoff; quarantined and never requeued blindly.</summary>
    Unknown
}

/// <summary>
/// Result of recording an outcome. A duplicate or stale acknowledgement never overwrites a
/// terminal row and never authorizes a resend.
/// </summary>
public enum OutboxCompletionStatus
{
    /// <summary>The outcome was recorded.</summary>
    Recorded,

    /// <summary>The dispatch is already terminal; the new outcome was discarded.</summary>
    AlreadyRecorded,

    /// <summary>The lease expired before the completion, so the write was fenced off.</summary>
    LeaseLost,

    /// <summary>The dispatch does not exist; nothing was written.</summary>
    Rejected
}

/// <summary>
/// Evidence for recording one outcome. <see cref="RetryAfter"/> is set only for a proven
/// preacceptance failure when the caller wants a retry; the store never invents a backoff.
/// </summary>
public sealed record OutboxCompletionRequest
{
    public required Guid DispatchId { get; init; }

    public required Guid LeaseId { get; init; }

    public required OutboxOutcome Outcome { get; init; }

    public DateTimeOffset? RetryAfter { get; init; }
}

/// <summary>
/// Result of an outcome recording. The dispatch id is echoed so the relay can correlate the
/// write with the lease it was working on.
/// </summary>
public sealed record OutboxCompletionResult
{
    public required OutboxCompletionStatus Status { get; init; }

    public required Guid DispatchId { get; init; }

    public string? Reason { get; init; }
}

/// <summary>
/// Read model of one in-progress dispatch and its lease deadline, used to surface live claims
/// and claims whose lease has expired (for alerting or an explicit reconciliation decision).
/// </summary>
public sealed record OutboxLease
{
    public required Guid DispatchId { get; init; }

    public required Guid MessageId { get; init; }

    public required Guid RecipientId { get; init; }

    public required int Sequence { get; init; }

    public required DateTimeOffset LeaseExpiresAt { get; init; }

    /// <summary>True when the deadline has passed; the row is still held and must not be re-claimed blindly.</summary>
    public bool IsStale { get; init; }
}

/// <summary>
/// Durable outbox claim and publish state on top of the versioned <c>mailer_outbox</c> table.
///
/// Semantics, per the core contract:
/// <list type="number">
/// <item>A claim is a single atomic conditional update that selects at most one pending, due
/// dispatch in the caller's tenant scope with <c>FOR UPDATE SKIP LOCKED</c> and moves it to
/// in-progress with a lease deadline. Two workers can therefore never hold the same dispatch,
/// and a row that is pending but not due, already claimed, sent, failed or unknown is never
/// returned.</item>
/// <item>A completion is one guarded update that only applies to a row still in progress and
/// still inside its lease. Anything else is reported without writing, so a late acknowledgement
/// cannot overwrite a terminal state and an expired lease cannot complete a delivery.</item>
/// <item>A proven failure may be returned to pending with a caller-supplied retry time; unknown
/// and sent are terminal and unknown is never requeued.</item>
/// <item>A stale claim stays visible through
/// <see cref="GetActiveLeasesAsync"/> with <see cref="OutboxLease.IsStale"/> set, and is never
/// reclaimed automatically: the ambiguity is a decision, not a retry.</item>
/// <item>Every operation touches only this table inside one database transaction and makes no
/// network call, so a worker can claim and publish state without a transaction spanning a
/// transport call.</item>
/// </list>
/// </summary>
public sealed class OutboxStore
{
    private const int PendingState = 0;
    private const int InProgressState = 1;
    private const int SentState = 2;
    private const int FailedState = 3;
    private const int UnknownState = 4;

    private const string ClaimCandidateSql = """
        WITH candidate AS (
            SELECT o.id
            FROM mailer_outbox o
            INNER JOIN mailer_messages m ON m.id = o.message_id
            WHERE o.state = 0
              AND m.tenant_id = @tenantId
              AND o.available_at <= @now
        """;

    private const string ClaimLeaseSql = """
            ORDER BY o.available_at, o.sequence, o.id
            FOR UPDATE OF o SKIP LOCKED
            LIMIT 1
        )
        UPDATE mailer_outbox AS o
        SET state = 1,
            available_at = @leaseExpiresAt,
            lease_id = @leaseId,
            lease_owner = @leaseOwner
        FROM candidate c
        WHERE o.id = c.id
        RETURNING o.id, o.message_id, o.recipient_id, o.sequence, o.created_at, o.available_at;
        """;

    private const string ClaimSql = ClaimCandidateSql + "\n" + ClaimLeaseSql;
    private const string ClaimScopedSql = ClaimCandidateSql +
        "\n      AND m.app_id = @appId AND m.stream_id = @streamId\n" + ClaimLeaseSql;

    private const string CompleteSql = """
        UPDATE mailer_outbox
        SET state = @state,
            available_at = CASE WHEN @state = 0 THEN @retryAfter ELSE available_at END,
            lease_id = NULL,
            lease_owner = NULL
        WHERE id = @dispatchId
          AND state = 1
          AND lease_id = @leaseId
          AND available_at > @now
        RETURNING id;
        """;

    private const string ClassifySql = """
        SELECT state, available_at
        FROM mailer_outbox
        WHERE id = @dispatchId;
        """;

    private const string LeasesSql = """
        SELECT o.id, o.message_id, o.recipient_id, o.sequence, o.available_at
        FROM mailer_outbox o
        INNER JOIN mailer_messages m ON m.id = o.message_id
        WHERE o.state = 1
          AND m.tenant_id = @tenantId
        ORDER BY o.available_at, o.id;
        """;

    private readonly MailerDbContext _context;

    public OutboxStore(MailerDbContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
    }

    /// <summary>
    /// Claims one pending, due dispatch for <paramref name="leaseOwner"/>. The claim is atomic,
    /// scoped to the tenant and limited to rows whose availability time has been reached; the
    /// returned lease expires at <paramref name="now"/> plus <paramref name="leaseDuration"/>.
    /// Returns <see cref="OutboxClaimStatus.NotAvailable"/> with no claim when nothing is
    /// claimable, and throws <see cref="ArgumentException"/> for an empty scope/owner, a
    /// non-positive duration or a default evaluation time before writing anything.
    /// </summary>
    public Task<OutboxClaimResult> ClaimAsync(
        string tenantId,
        string leaseOwner,
        TimeSpan leaseDuration,
        DateTimeOffset now,
        CancellationToken cancellationToken = default) =>
        ClaimCoreAsync(tenantId, null, leaseOwner, leaseDuration, now, cancellationToken);

    /// <summary>Claims the next due dispatch within the exact tenant, application and stream.</summary>
    public Task<OutboxClaimResult> ClaimScopedAsync(
        Scope scope,
        string leaseOwner,
        TimeSpan leaseDuration,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        if (scope == default)
        {
            throw new ArgumentException("An outbox claim requires a complete tenancy scope.", nameof(scope));
        }

        return ClaimCoreAsync(scope.Tenant.Value, scope, leaseOwner, leaseDuration, now, cancellationToken);
    }

    private async Task<OutboxClaimResult> ClaimCoreAsync(
        string tenantId,
        Scope? scope,
        string leaseOwner,
        TimeSpan leaseDuration,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ValidateClaimArguments(tenantId, leaseOwner, leaseDuration, now);

        var leaseExpiresAt = now + leaseDuration;
        var leaseId = Guid.NewGuid();
        var connection = _context.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var transaction = await connection
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        var npgsqlConnection = (NpgsqlConnection)connection;
        var npgsqlTransaction = (NpgsqlTransaction)transaction;

        OutboxClaim? claimed = null;

        var sql = scope.HasValue ? ClaimScopedSql : ClaimSql;
        await using (var command = new NpgsqlCommand(sql, npgsqlConnection, npgsqlTransaction))
        {
            command.Parameters.AddWithValue("tenantId", tenantId);
            if (scope is Scope exact)
            {
                command.Parameters.AddWithValue("appId", exact.App.Value);
                command.Parameters.AddWithValue("streamId", exact.Stream.Value);
            }

            command.Parameters.AddWithValue("now", now.UtcDateTime);
            command.Parameters.AddWithValue("leaseExpiresAt", leaseExpiresAt.UtcDateTime);
            command.Parameters.AddWithValue("leaseId", leaseId);
            command.Parameters.AddWithValue("leaseOwner", leaseOwner);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);

            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                claimed = new OutboxClaim
                {
                    DispatchId = reader.GetGuid(0),
                    MessageId = reader.GetGuid(1),
                    RecipientId = reader.GetGuid(2),
                    Sequence = reader.GetInt32(3),
                    LeaseOwner = leaseOwner,
                    LeaseId = leaseId,
                    ClaimedAt = now,
                    LeaseExpiresAt = leaseExpiresAt
                };
            }
        }

        if (claimed is null)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);

            return new OutboxClaimResult
            {
                Status = OutboxClaimStatus.NotAvailable,
                Reason = scope.HasValue
                    ? "No pending, due dispatch is available in this application stream."
                    : "No pending, due dispatch is available in this tenant scope."
            };
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        return new OutboxClaimResult
        {
            Status = OutboxClaimStatus.Claimed,
            Claim = claimed
        };
    }

    /// <summary>
    /// Records a transport outcome against a claimed dispatch. The write is guarded by the row
    /// still being in progress and still inside its lease, so a duplicate acknowledgement is
    /// <see cref="OutboxCompletionStatus.AlreadyRecorded"/> and a completion after the lease
    /// expired is <see cref="OutboxCompletionStatus.LeaseLost"/>; neither writes. A failed
    /// outcome with a retry time returns the dispatch to pending at that time; a failure without
    /// one stays final, and unknown is always terminal.
    /// </summary>
    public async Task<OutboxCompletionResult> CompleteAsync(
        OutboxCompletionRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        if (request.DispatchId == Guid.Empty)
        {
            throw new ArgumentException("A completion requires a non-empty dispatch id.", nameof(request));
        }

        if (request.LeaseId == Guid.Empty)
        {
            throw new ArgumentException("A completion requires its non-empty claim token.", nameof(request));
        }

        if (now == default)
        {
            throw new ArgumentException("A completion requires an explicit evaluation time.", nameof(now));
        }

        if (request.RetryAfter is not null)
        {
            if (request.Outcome != OutboxOutcome.Failed)
            {
                throw new ArgumentException(
                    "A retry time is only valid for a failed outcome.",
                    nameof(request));
            }

            if (request.RetryAfter <= now)
            {
                throw new ArgumentException(
                    "A retry time must be strictly after the evaluation time.",
                    nameof(request));
            }
        }

        var state = request.Outcome switch
        {
            OutboxOutcome.Sent => SentState,
            OutboxOutcome.Failed => request.RetryAfter is null ? FailedState : PendingState,
            _ => UnknownState
        };

        var connection = _context.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var transaction = await connection
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        var npgsqlConnection = (NpgsqlConnection)connection;
        var npgsqlTransaction = (NpgsqlTransaction)transaction;

        await using (var command = new NpgsqlCommand(CompleteSql, npgsqlConnection, npgsqlTransaction))
        {
            command.Parameters.AddWithValue("dispatchId", request.DispatchId);
            command.Parameters.AddWithValue("leaseId", request.LeaseId);
            command.Parameters.AddWithValue("state", state);
            command.Parameters.AddWithValue("retryAfter", (object?)request.RetryAfter?.UtcDateTime ?? DBNull.Value);
            command.Parameters.AddWithValue("now", now.UtcDateTime);

            var affected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            if (affected == 1)
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

                return new OutboxCompletionResult
                {
                    Status = OutboxCompletionStatus.Recorded,
                    DispatchId = request.DispatchId
                };
            }
        }

        var classification = await ClassifyAsync(
            (NpgsqlConnection)connection,
            (NpgsqlTransaction)transaction,
            request.DispatchId,
            now,
            cancellationToken)
            .ConfigureAwait(false);

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        return classification;
    }

    /// <summary>
    /// Returns the leases currently held in the tenant scope, oldest deadline first, each with
    /// whether its lease has expired. This is how a stale claim is surfaced for alerting or an
    /// explicit reconciliation decision; it never reclaims or changes a row.
    /// </summary>
    public async Task<IReadOnlyList<OutboxLease>> GetActiveLeasesAsync(
        string tenantId,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            throw new ArgumentException("A lease query requires a non-empty tenant scope.", nameof(tenantId));
        }

        if (now == default)
        {
            throw new ArgumentException("A lease query requires an explicit evaluation time.", nameof(now));
        }

        var connection = _context.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var command = new NpgsqlCommand(LeasesSql, (NpgsqlConnection)connection);
        command.Parameters.AddWithValue("tenantId", tenantId);

        var leases = new List<OutboxLease>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            // Npgsql returns timestamptz as a kind-unspecified DateTime; it is stored and
            // compared in UTC, so restore the UTC kind before building the lease.
            var leaseExpiresAt = new DateTimeOffset(
                DateTime.SpecifyKind(reader.GetFieldValue<DateTime>(4), DateTimeKind.Utc));

            leases.Add(new OutboxLease
            {
                DispatchId = reader.GetGuid(0),
                MessageId = reader.GetGuid(1),
                RecipientId = reader.GetGuid(2),
                Sequence = reader.GetInt32(3),
                LeaseExpiresAt = leaseExpiresAt,
                IsStale = leaseExpiresAt <= now
            });
        }

        return leases;
    }

    private static async Task<OutboxCompletionResult> ClassifyAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid dispatchId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(ClassifySql, connection, transaction);
        command.Parameters.AddWithValue("dispatchId", dispatchId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return new OutboxCompletionResult
            {
                Status = OutboxCompletionStatus.Rejected,
                DispatchId = dispatchId,
                Reason = "The dispatch does not exist."
            };
        }

        var state = reader.GetInt32(0);
        var availableAt = new DateTimeOffset(
            DateTime.SpecifyKind(reader.GetFieldValue<DateTime>(1), DateTimeKind.Utc));

        if (state == InProgressState)
        {
            return new OutboxCompletionResult
            {
                Status = OutboxCompletionStatus.LeaseLost,
                DispatchId = dispatchId,
                Reason = availableAt <= now
                    ? "The lease expired before completion."
                    : "The claim token does not match the current lease."
            };
        }

        return new OutboxCompletionResult
        {
            Status = OutboxCompletionStatus.AlreadyRecorded,
            DispatchId = dispatchId,
            Reason = $"The dispatch is already in state {state}."
        };
    }

    private static void ValidateClaimArguments(
        string tenantId,
        string leaseOwner,
        TimeSpan leaseDuration,
        DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            throw new ArgumentException("A claim requires a non-empty tenant scope.", nameof(tenantId));
        }

        if (string.IsNullOrWhiteSpace(leaseOwner))
        {
            throw new ArgumentException("A claim requires a non-empty lease owner.", nameof(leaseOwner));
        }

        if (leaseDuration <= TimeSpan.Zero)
        {
            throw new ArgumentException("A lease duration must be positive.", nameof(leaseDuration));
        }

        if (now == default)
        {
            throw new ArgumentException("A claim requires an explicit evaluation time.", nameof(now));
        }
    }
}
