using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Domain.Dispatch;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mailer.Persistence.PostgreSql;

/// <summary>
/// Result of persisting one dead letter.
/// </summary>
public enum DeadLetterWriteStatus
{
    /// <summary>The row was inserted.</summary>
    Recorded,

    /// <summary>The pair was already recorded; the existing row was returned unchanged.</summary>
    AlreadyRecorded,

    /// <summary>The record was rejected before any write or conflicted with an existing row.</summary>
    Rejected,
}

/// <summary>Result of one dead-letter insert.<see cref="Record"/> is present for both write outcomes.</summary>
public sealed record DeadLetterWriteResult(
    DeadLetterWriteStatus Status,
    Guid DeadLetterId,
    string? Reason,
    PersistedDeadLetter? Record);

/// <summary>Result of recording the resolution of an unknown outcome.</summary>
public enum DeadLetterResolutionStatus
{
    /// <summary>The resolution was stored.</summary>
    Resolved,

    /// <summary>The record already carried that same resolution; nothing was rewritten.</summary>
    AlreadyResolved,

    /// <summary>The resolution was rejected or conflicted with an existing resolution.</summary>
    Rejected,
}

/// <summary>Result of one resolution write.<see cref="Record"/> is present when a resolution exists.</summary>
public sealed record DeadLetterResolutionResult(
    DeadLetterResolutionStatus Status,
    Guid DeadLetterId,
    string? Reason,
    PersistedDeadLetter? Record);

/// <summary>Result of one replay authorization.</summary>
public enum DeadLetterReplayRequestStatus
{
    /// <summary>The actor and reason were recorded inside the replay window.</summary>
    Recorded,

    /// <summary>This actor and reason already authorized the replay; the row was not rewritten.</summary>
    AlreadyRequested,

    /// <summary>The replay is not definite for this record and no authorization was recorded.</summary>
    Blocked,

    /// <summary>The request was rejected, or a different authorization already exists.</summary>
    Rejected,
}

/// <summary>Result of one replay authorization.<see cref="Record"/> is present after any write or lookup.</summary>
public sealed record DeadLetterReplayRequestResult(
    DeadLetterReplayRequestStatus Status,
    Guid DeadLetterId,
    string? Reason,
    PersistedDeadLetter? Record);

/// <summary>
/// A dead letter as stored: the safe domain record plus any recorded resolution and the first replay
/// authorization. The authorization is persisted beside the immutable record, not inside it, so the
/// domain type stays the predecessor's safe content-free shape.
/// </summary>
public sealed record PersistedDeadLetter(
    DeadLetterRecord Record,
    string? ReplayRequestedBy,
    DateTimeOffset? ReplayRequestedAt,
    string? ReplayReason)
{
    /// <summary>True once a replay authorization has been recorded.</summary>
    public bool HasReplayAuthorization => ReplayRequestedBy is not null;
}

/// <summary>
/// Durable dead letters and their replay authorizations on top of the versioned
/// <c>mailer_dead_letters</c> table created by migration 009_dlq.sql.
///
/// A dead letter is identified by its message and attempt and is immutable. A duplicate insert for
/// the same pair is a no-op: it returns the stored row when the content is identical and rejects
/// the conflicting insert without rewriting it, so a retry can never overwrite a recorded reason,
/// resolution or authorization. A resolution may only be added to an unknown outcome and only once;
/// a replay authorization may only be added once, by an actor, with a reason, strictly after the
/// creation time and strictly before the recorded expiry.
///
/// Replay eligibility is decided from the domain facts: a proven preacceptance transient
/// non-acceptance with an open window is replayable, while permanent non-acceptance, a policy
/// block, an unmatched attempt and an unresolved unknown outcome are not. Pause and suppression are
/// enforced at admission before a handoff and are not re-decided here; a record whose reason says
/// the handoff was policy-blocked therefore stays non-replayable.
/// </summary>
public sealed class DeadLetterStore
{
    private const string SelectByIdSql = """
        SELECT id, message_id, attempt_id, attempt_number, reason_code, reason, resolution,
               created_at, replay_expires_at, replay_requested_by, replay_requested_at, replay_reason
        FROM mailer_dead_letters
        WHERE id = @id;
        """;

    private const string SelectByAttemptSql = """
        SELECT id, message_id, attempt_id, attempt_number, reason_code, reason, resolution,
               created_at, replay_expires_at, replay_requested_by, replay_requested_at, replay_reason
        FROM mailer_dead_letters
        WHERE message_id = @messageId AND attempt_id = @attemptId;
        """;

    private const string InsertSql = """
        INSERT INTO mailer_dead_letters
            (id, message_id, attempt_id, attempt_number, reason_code, reason, resolution,
             created_at, replay_expires_at, replay_requested_by, replay_requested_at, replay_reason)
        VALUES (@id, @messageId, @attemptId, @attemptNumber, @reasonCode, @reason, @resolution,
                @createdAt, @replayExpiresAt, NULL, NULL, NULL)
        ON CONFLICT (message_id, attempt_id) DO NOTHING
        RETURNING id;
        """;

    private const string ResolveSql = """
        UPDATE mailer_dead_letters
        SET resolution = @resolution
        WHERE id = @id AND resolution IS NULL
        RETURNING id;
        """;

    private const string RequestReplaySql = """
        UPDATE mailer_dead_letters
        SET replay_requested_by = @actor,
            replay_requested_at = @requestedAt,
            replay_reason = @reason
        WHERE id = @id AND replay_requested_by IS NULL AND replay_requested_at IS NULL
        RETURNING id;
        """;

    private readonly MailerDbContext _context;

    public DeadLetterStore(MailerDbContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
    }

    /// <summary>
    /// Persists one dead letter, idempotently per (message id, attempt id). A duplicate with the
    /// same content returns <see cref="DeadLetterWriteStatus.AlreadyRecorded"/> with the stored row;
    /// a duplicate with different content returns <see cref="DeadLetterWriteStatus.Rejected"/> and
    /// leaves the row untouched. An unusable record is rejected before any write.
    /// </summary>
    public async Task<DeadLetterWriteResult> InsertAsync(
        DeadLetterRecord record,
        CancellationToken cancellationToken = default)
    {
        if (record is null)
        {
            throw new ArgumentNullException(nameof(record));
        }

        if (record.DeadLetterId == Guid.Empty || record.MessageId == Guid.Empty || record.AttemptId == Guid.Empty)
        {
            return RejectedWrite(record.DeadLetterId, "A dead letter requires non-empty dead letter, message and attempt ids.");
        }

        if (record.AttemptNumber < 1)
        {
            return RejectedWrite(record.DeadLetterId, "A dead letter requires an attempt number of at least one.");
        }

        if (record.Reason.Length == 0 || record.Reason.Length > DeadLetterRecord.MaxReasonLength)
        {
            return RejectedWrite(record.DeadLetterId, "The dead letter reason must be between one and 512 characters.");
        }

        if (record.Resolution is not null && (record.Resolution.Trim().Length == 0
                || record.Resolution.Length > DeadLetterRecord.MaxResolutionLength))
        {
            return RejectedWrite(record.DeadLetterId, "The resolution must be between one and 512 characters.");
        }

        if (record.ReplayExpiresAt is DateTimeOffset expiresAt && expiresAt <= record.CreatedAt)
        {
            return RejectedWrite(record.DeadLetterId, "The replay expiry must be after the dead letter creation time.");
        }

        var inserted = await ExecuteScalarAsync(
            InsertSql,
            new Dictionary<string, object?>
            {
                ["id"] = record.DeadLetterId,
                ["messageId"] = record.MessageId,
                ["attemptId"] = record.AttemptId,
                ["attemptNumber"] = record.AttemptNumber,
                ["reasonCode"] = record.ReasonCode.ToString(),
                ["reason"] = record.Reason,
                ["resolution"] = record.Resolution,
                ["createdAt"] = record.CreatedAt,
                ["replayExpiresAt"] = record.ReplayExpiresAt,
            },
            cancellationToken).ConfigureAwait(false);

        if (inserted)
        {
            return new DeadLetterWriteResult(
                DeadLetterWriteStatus.Recorded,
                record.DeadLetterId,
                null,
                new PersistedDeadLetter(record, null, null, null));
        }

        var existing = await GetByAttemptAsync(record.MessageId, record.AttemptId, cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            return new DeadLetterWriteResult(
                DeadLetterWriteStatus.Rejected,
                record.DeadLetterId,
                "The insert was reported as a no-op but the existing row could not be read; verify the row before retrying.",
                null);
        }

        return SameContent(existing, record)
            ? new DeadLetterWriteResult(DeadLetterWriteStatus.AlreadyRecorded, record.DeadLetterId, null, existing)
            : new DeadLetterWriteResult(
                DeadLetterWriteStatus.Rejected,
                record.DeadLetterId,
                "A different dead letter already exists for this message and attempt; the row is immutable and was not rewritten.",
                existing);
    }

    /// <summary>
    /// Reads one dead letter by id, or null when it does not exist. Read-only; never writes.
    /// </summary>
    public async Task<PersistedDeadLetter?> GetAsync(Guid deadLetterId, CancellationToken cancellationToken = default)
    {
        if (deadLetterId == Guid.Empty)
        {
            throw new ArgumentException("A dead letter read requires a non-empty dead letter id.", nameof(deadLetterId));
        }

        return await ReadOneAsync(SelectByIdSql, new Dictionary<string, object?> { ["id"] = deadLetterId }, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the dead letter for one message attempt, or null when the attempt has none. Read-only;
    /// never writes or requeues.
    /// </summary>
    public async Task<PersistedDeadLetter?> GetByAttemptAsync(
        Guid messageId,
        Guid attemptId,
        CancellationToken cancellationToken = default)
    {
        if (messageId == Guid.Empty || attemptId == Guid.Empty)
        {
            throw new ArgumentException("A dead letter read requires non-empty message and attempt ids.", nameof(messageId));
        }

        return await ReadOneAsync(
            SelectByAttemptSql,
            new Dictionary<string, object?>
            {
                ["messageId"] = messageId,
                ["attemptId"] = attemptId,
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Records the resolution of an unknown outcome. Only an unknown outcome accepts a resolution,
    /// the resolution must be non-empty and at most 512 characters, and a second write with the same
    /// text is a no-op. Resolving never authorizes a replay; the replay authorization remains a
    /// separate, later decision.
    /// </summary>
    public async Task<DeadLetterResolutionResult> ResolveAsync(
        Guid deadLetterId,
        string resolution,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        if (deadLetterId == Guid.Empty)
        {
            throw new ArgumentException("A resolution requires a non-empty dead letter id.", nameof(deadLetterId));
        }

        if (string.IsNullOrWhiteSpace(resolution))
        {
            return new DeadLetterResolutionResult(DeadLetterResolutionStatus.Rejected, deadLetterId, "The resolution must not be blank.", null);
        }

        if (resolution.Length > DeadLetterRecord.MaxResolutionLength)
        {
            return new DeadLetterResolutionResult(
                DeadLetterResolutionStatus.Rejected,
                deadLetterId,
                $"The resolution must not exceed {DeadLetterRecord.MaxResolutionLength} characters.",
                null);
        }

        var current = await GetAsync(deadLetterId, cancellationToken).ConfigureAwait(false);
        if (current is null)
        {
            return new DeadLetterResolutionResult(DeadLetterResolutionStatus.Rejected, deadLetterId, "No dead letter exists with that id.", null);
        }

        if (!current.Record.RequiresResolution)
        {
            return new DeadLetterResolutionResult(
                DeadLetterResolutionStatus.Rejected,
                deadLetterId,
                "A resolution is only accepted for an unknown outcome.",
                current);
        }

        if (string.Equals(current.Record.Resolution, resolution, StringComparison.Ordinal))
        {
            return new DeadLetterResolutionResult(DeadLetterResolutionStatus.AlreadyResolved, deadLetterId, null, current);
        }

        if (now == default)
        {
            return new DeadLetterResolutionResult(
                DeadLetterResolutionStatus.Rejected,
                deadLetterId,
                "A resolution requires an explicit observation time.",
                current);
        }

        if (now < current.Record.CreatedAt)
        {
            return new DeadLetterResolutionResult(
                DeadLetterResolutionStatus.Rejected,
                deadLetterId,
                "The resolution precedes the dead letter and cannot be recorded.",
                current);
        }

        var updated = await ExecuteScalarAsync(
            ResolveSql,
            new Dictionary<string, object?>
            {
                ["id"] = deadLetterId,
                ["resolution"] = resolution,
            },
            cancellationToken).ConfigureAwait(false);

        if (updated)
        {
            var stored = await GetAsync(deadLetterId, cancellationToken).ConfigureAwait(false);
            return new DeadLetterResolutionResult(DeadLetterResolutionStatus.Resolved, deadLetterId, null, stored);
        }

        var afterRace = await GetAsync(deadLetterId, cancellationToken).ConfigureAwait(false);
        return string.Equals(afterRace?.Record.Resolution, resolution, StringComparison.Ordinal)
            ? new DeadLetterResolutionResult(DeadLetterResolutionStatus.AlreadyResolved, deadLetterId, null, afterRace)
            : new DeadLetterResolutionResult(
                DeadLetterResolutionStatus.Rejected,
                deadLetterId,
                "The resolution could not be recorded; verify the row before retrying.",
                afterRace);
    }

    /// <summary>
    /// Records one replay authorization by an actor with a reason, inside the recorded window, and
    /// only for a record whose outcome is replayable under the domain facts. The first authorization
    /// wins: a repeat with the same actor and reason returns <see cref="DeadLetterReplayRequestStatus.AlreadyRequested"/>
    /// and rewrites nothing, while a different actor or reason is rejected. A missing expiry, a
    /// request before creation, a request at or after expiry, a non-replayable reason, an unresolved
    /// unknown outcome and a missing authorization or reason all return <see cref="DeadLetterReplayRequestStatus.Blocked"/>
    /// or <see cref="DeadLetterReplayRequestStatus.Rejected"/> without writing anything.
    /// </summary>
    public async Task<DeadLetterReplayRequestResult> RequestReplayAsync(
        ReplayAuthorizationRequest request,
        Guid deadLetterId,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        if (deadLetterId == Guid.Empty)
        {
            throw new ArgumentException("A replay requires a non-empty dead letter id.", nameof(deadLetterId));
        }

        if (string.IsNullOrWhiteSpace(request.Authorization))
        {
            return new DeadLetterReplayRequestResult(
                DeadLetterReplayRequestStatus.Rejected,
                deadLetterId,
                "Replay authorization is required; record the authorizing actor or ticket.",
                null);
        }

        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            return new DeadLetterReplayRequestResult(
                DeadLetterReplayRequestStatus.Blocked,
                deadLetterId,
                "A replay requires a non-empty reason.",
                null);
        }

        if (!request.ResendAuthorized)
        {
            return new DeadLetterReplayRequestResult(
                DeadLetterReplayRequestStatus.Blocked,
                deadLetterId,
                "Resend is not authorized; this dead letter is not replayable.",
                null);
        }

        var record = await GetAsync(deadLetterId, cancellationToken).ConfigureAwait(false);
        if (record is null)
        {
            return new DeadLetterReplayRequestResult(DeadLetterReplayRequestStatus.Rejected, deadLetterId, "No dead letter exists with that id.", null);
        }

        var blockReason = ReplayBlockReason(record.Record, request, now);
        if (blockReason is not null)
        {
            return new DeadLetterReplayRequestResult(DeadLetterReplayRequestStatus.Blocked, deadLetterId, blockReason, record);
        }

        if (record.ReplayRequestedBy is not null || record.ReplayRequestedAt is not null)
        {
            return string.Equals(record.ReplayRequestedBy, request.Authorization, StringComparison.Ordinal)
                    && string.Equals(record.ReplayReason, request.Reason, StringComparison.Ordinal)
                ? new DeadLetterReplayRequestResult(DeadLetterReplayRequestStatus.AlreadyRequested, deadLetterId, null, record)
                : new DeadLetterReplayRequestResult(
                    DeadLetterReplayRequestStatus.Rejected,
                    deadLetterId,
                    "A different actor or reason already authorized this replay; the existing authorization was not rewritten.",
                    record);
        }

        var updated = await ExecuteScalarAsync(
            RequestReplaySql,
            new Dictionary<string, object?>
            {
                ["id"] = deadLetterId,
                ["actor"] = request.Authorization,
                ["requestedAt"] = now,
                ["reason"] = request.Reason,
            },
            cancellationToken).ConfigureAwait(false);

        if (updated)
        {
            var stored = await GetAsync(deadLetterId, cancellationToken).ConfigureAwait(false);
            return new DeadLetterReplayRequestResult(DeadLetterReplayRequestStatus.Recorded, deadLetterId, null, stored);
        }

        var afterRace = await GetAsync(deadLetterId, cancellationToken).ConfigureAwait(false);
        if (afterRace is null)
        {
            return new DeadLetterReplayRequestResult(
                DeadLetterReplayRequestStatus.Rejected,
                deadLetterId,
                "The replay authorization was reported as written but the row could not be read; verify the row before retrying.",
                null);
        }

        return string.Equals(afterRace.ReplayRequestedBy, request.Authorization, StringComparison.Ordinal)
                && string.Equals(afterRace.ReplayReason, request.Reason, StringComparison.Ordinal)
            ? new DeadLetterReplayRequestResult(DeadLetterReplayRequestStatus.AlreadyRequested, deadLetterId, null, afterRace)
            : new DeadLetterReplayRequestResult(
                DeadLetterReplayRequestStatus.Rejected,
                deadLetterId,
                "A different actor or reason already authorized this replay; the existing authorization was not rewritten.",
                afterRace);
    }

    /// <summary>
    /// The three mandatory facts of a replay request, carried by the persistence layer so the store
    /// does not depend on the application assembly. The application request maps one-to-one onto it.
    /// </summary>
    public sealed record ReplayAuthorizationRequest(
        bool ResendAuthorized,
        string Authorization,
        string Reason);

    private static string? ReplayBlockReason(DeadLetterRecord record, ReplayAuthorizationRequest request, DateTimeOffset now)
    {
        if (!record.IsRetryableReason)
        {
            return record.ReasonCode switch
            {
                DeadLetterReasonCode.PermanentNonAcceptance => "The outcome is permanent; replay is not authorized.",
                DeadLetterReasonCode.PolicyBlocked => "The handoff was blocked by policy; replay is not authorized.",
                DeadLetterReasonCode.UnknownOutcome => "The outcome is unknown; a resolution is required before replay.",
                DeadLetterReasonCode.UnmatchedAttempt => "The attempt could not be matched to a known submission; review is required.",
                _ => "The dead letter outcome is not replayable.",
            };
        }

        if (record.ReplayExpiresAt is not DateTimeOffset expiresAt)
        {
            return "No replay expiry is recorded; retry is not definite.";
        }

        if (now < record.CreatedAt)
        {
            return "The replay request precedes the dead letter; replay is not definite.";
        }

        if (now >= expiresAt)
        {
            return $"The replay window expired at {expiresAt:O}; replay is no longer definite.";
        }

        return null;
    }

    private static bool SameContent(PersistedDeadLetter left, DeadLetterRecord right) => SameContent(left.Record, right);

    private static bool SameContent(DeadLetterRecord left, DeadLetterRecord right) =>
        left.DeadLetterId == right.DeadLetterId
        && left.MessageId == right.MessageId
        && left.AttemptId == right.AttemptId
        && left.AttemptNumber == right.AttemptNumber
        && left.ReasonCode == right.ReasonCode
        && string.Equals(left.Reason, right.Reason, StringComparison.Ordinal)
        && string.Equals(left.Resolution, right.Resolution, StringComparison.Ordinal)
        && left.CreatedAt == right.CreatedAt
        && left.ReplayExpiresAt == right.ReplayExpiresAt;

    private static DeadLetterWriteResult RejectedWrite(Guid deadLetterId, string reason) =>
        new(DeadLetterWriteStatus.Rejected, deadLetterId, reason, null);

    private async Task<PersistedDeadLetter?> ReadOneAsync(
        string sql,
        Dictionary<string, object?> parameters,
        CancellationToken cancellationToken)
    {
        var connection = _context.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var command = new NpgsqlCommand(sql, (NpgsqlConnection)connection);
        foreach (var parameter in parameters)
        {
            command.Parameters.AddWithValue(parameter.Key, parameter.Value ?? DBNull.Value);
        }

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Map(reader) : null;
    }

    private static PersistedDeadLetter Map(NpgsqlDataReader reader) =>
        new(
            new DeadLetterRecord(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetGuid(2),
            reader.GetInt32(3),
            Enum.Parse<DeadLetterReasonCode>(reader.GetString(4), ignoreCase: false),
            reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
                ToDateTimeOffset(reader.GetValue(7)),
                reader.IsDBNull(8) ? null : ToDateTimeOffset(reader.GetValue(8))),
            reader.IsDBNull(9) ? null : reader.GetString(9),
            reader.IsDBNull(10) ? null : ToDateTimeOffset(reader.GetValue(10)),
            reader.IsDBNull(11) ? null : reader.GetString(11));

    private async Task<bool> ExecuteScalarAsync(
        string sql,
        Dictionary<string, object?> parameters,
        CancellationToken cancellationToken)
    {
        var connection = _context.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var command = new NpgsqlCommand(sql, (NpgsqlConnection)connection);
        foreach (var parameter in parameters)
        {
            command.Parameters.AddWithValue(parameter.Key, parameter.Value ?? DBNull.Value);
        }

        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is not null and not DBNull;
    }

    private static DateTimeOffset ToDateTimeOffset(object value) =>
        new DateTimeOffset(DateTime.SpecifyKind(Convert.ToDateTime(value, System.Globalization.CultureInfo.InvariantCulture), DateTimeKind.Utc));
}