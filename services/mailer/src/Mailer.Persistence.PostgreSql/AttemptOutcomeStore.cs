using System;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Ports;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mailer.Persistence.PostgreSql;

/// <summary>
/// Durable terminal attempt outcomes on top of the versioned <c>mailer_attempt_leases</c> table.
/// This store only persists the two handoff outcomes the acceptance requires: AcceptedByTransport
/// and Unknown. Both are written through the lease store's fenced completion, so a stale fence, an
/// expired lease or an already terminal attempt never rewrites the row. The read-back assembles the
/// durable evidence (fence, lease owner, claimed/expiry/completed timestamps and the terminal
/// outcome). Permanent non-acceptance and policy blocks are not handoff outcomes and are rejected
/// here; they stay with the lease completion path.
/// </summary>
public enum PersistedAttemptOutcome
{
    AcceptedByTransport,
    Unknown
}

/// <summary>Evidence read back from a terminal attempt row.</summary>
public sealed record PersistedAttemptEvidence(
    Guid AttemptId,
    PersistedAttemptOutcome Outcome,
    long Fence,
    string LeaseOwner,
    DateTimeOffset ClaimedAt,
    DateTimeOffset LeaseExpiresAt,
    DateTimeOffset CompletedAt);

/// <summary>Result of recording one terminal outcome.</summary>
public enum AttemptOutcomeWriteStatus
{
    Recorded,
    AlreadyRecorded,
    LeaseLost,
    Rejected
}

/// <summary>Result of a terminal outcome write. <see cref="Evidence"/> is present only when the row
/// is terminal, and it is the durable row's evidence.</summary>
public sealed record AttemptOutcomeWriteResult(
    AttemptOutcomeWriteStatus Status,
    Guid AttemptId,
    string? Reason,
    PersistedAttemptEvidence? Evidence);

/// <summary>Request for one terminal outcome write: the fenced lease, the observation time and the
/// typed submission result that justifies the outcome.</summary>
public sealed record AttemptOutcomeWriteRequest(
    Guid AttemptId,
    long Fence,
    string LeaseOwner,
    DateTimeOffset ObservedAt,
    PersistedAttemptOutcome Outcome,
    SubmissionResult Result);

/// <summary>
/// Records one terminal Accepted or Unknown attempt outcome. The write is a single conditional
/// completion on the leased row: it applies only while the row is open, carries the caller's fence
/// and is inside the lease, so a stale owner cannot overwrite the current owner's outcome and a
/// duplicate cannot rewrite a terminal row. After a write the row is read back to return its
/// evidence; a read failure is reported as rejected rather than pretending the write did not happen
/// when the completion already succeeded.
/// </summary>
public sealed class AttemptOutcomeStore
{
    private const string SelectSql = """
        SELECT terminal_outcome, fence, lease_owner, claimed_at, lease_expires_at, completed_at
        FROM mailer_attempt_leases
        WHERE attempt_id = @attemptId;
        """;

    private readonly MailerDbContext _context;
    private readonly AttemptLeaseStore _leases;

    public AttemptOutcomeStore(MailerDbContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _leases = new AttemptLeaseStore(_context);
    }

    /// <summary>
    /// Records one terminal outcome. Returns <see cref="AttemptOutcomeWriteStatus.Recorded"/> when
    /// the row was newly completed, <see cref="AttemptOutcomeWriteStatus.AlreadyRecorded"/> when the
    /// attempt was already terminal (the existing evidence is returned and the row is not
    /// rewritten), <see cref="AttemptOutcomeWriteStatus.LeaseLost"/> when the fence/lease no longer
    /// matches, and <see cref="AttemptOutcomeWriteStatus.Rejected"/> for an unusable request or an
    /// invalid result. Only AcceptedByTransport and Unknown are accepted; every other outcome is
    /// rejected before any write.
    /// </summary>
    public async Task<AttemptOutcomeWriteResult> RecordOutcomeAsync(
        AttemptOutcomeWriteRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        if (request.AttemptId == Guid.Empty)
        {
            throw new ArgumentException("A terminal outcome requires a non-empty attempt id.", nameof(request));
        }

        if (request.Fence <= 0)
        {
            throw new ArgumentException("A terminal outcome requires a positive lease fence.", nameof(request));
        }

        if (!IsValidOwner(request.LeaseOwner))
        {
            throw new ArgumentException("A terminal outcome requires a valid lease owner of at most 255 characters without whitespace.", nameof(request));
        }

        if (request.ObservedAt == default)
        {
            throw new ArgumentException("A terminal outcome requires an explicit observation time.", nameof(request));
        }

        if (!Enum.IsDefined(request.Outcome))
        {
            throw new ArgumentOutOfRangeException(nameof(request), request.Outcome, "Only AcceptedByTransport or Unknown can be persisted.");
        }

        try
        {
            SubmissionResult.Invariants.Validate(request.Result);
        }
        catch (ArgumentException ex)
        {
            return new AttemptOutcomeWriteResult(AttemptOutcomeWriteStatus.Rejected, request.AttemptId, ex.Message, null);
        }

        var completion = request.Outcome == PersistedAttemptOutcome.AcceptedByTransport
            ? AttemptCompletion.AcceptedByTransport
            : AttemptCompletion.Unknown;

        var write = await _leases.CompleteAsync(
            new AttemptCompletionRequest(request.AttemptId, completion, request.Fence),
            request.ObservedAt,
            cancellationToken).ConfigureAwait(false);

        switch (write.Status)
        {
            case AttemptCompletionStatus.Recorded:
            case AttemptCompletionStatus.AlreadyRecorded:
                var evidence = await ReadEvidenceAsync(request.AttemptId, cancellationToken).ConfigureAwait(false);
                if (evidence is null)
                {
                    return new AttemptOutcomeWriteResult(
                        AttemptOutcomeWriteStatus.Rejected,
                        request.AttemptId,
                        "The completion was reported but the terminal row could not be read back; verify the row before retrying.",
                        null);
                }

                return new AttemptOutcomeWriteResult(
                    write.Status == AttemptCompletionStatus.Recorded
                        ? AttemptOutcomeWriteStatus.Recorded
                        : AttemptOutcomeWriteStatus.AlreadyRecorded,
                    request.AttemptId,
                    write.Status == AttemptCompletionStatus.Recorded
                        ? null
                        : "The attempt was already terminal; the new outcome was discarded and the durable row is unchanged.",
                    evidence);

            case AttemptCompletionStatus.LeaseLost:
                return new AttemptOutcomeWriteResult(
                    AttemptOutcomeWriteStatus.LeaseLost,
                    request.AttemptId,
                    write.Reason ?? "The lease expired or the fence was superseded, so the outcome was fenced off.",
                    null);

            default:
                return new AttemptOutcomeWriteResult(
                    AttemptOutcomeWriteStatus.Rejected,
                    request.AttemptId,
                    write.Reason ?? "The attempt was rejected before any outcome was written.",
                    null);
        }
    }

    /// <summary>
    /// Reads the persisted Accepted/Unknown outcome for an attempt, or null when the attempt has no
    /// row, is still open, or is terminal with a different outcome (for example a settled failure).
    /// Read-only; it never writes or requeues.
    /// </summary>
    public async Task<PersistedAttemptEvidence?> GetOutcomeAsync(
        Guid attemptId,
        CancellationToken cancellationToken = default)
    {
        if (attemptId == Guid.Empty)
        {
            throw new ArgumentException("An outcome read requires a non-empty attempt id.", nameof(attemptId));
        }

        var evidence = await ReadEvidenceAsync(attemptId, cancellationToken).ConfigureAwait(false);
        return evidence is { Outcome: PersistedAttemptOutcome.AcceptedByTransport or PersistedAttemptOutcome.Unknown }
            ? evidence
            : null;
    }

    private async Task<PersistedAttemptEvidence?> ReadEvidenceAsync(
        Guid attemptId,
        CancellationToken cancellationToken)
    {
        var connection = _context.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var command = new NpgsqlCommand(SelectSql, (NpgsqlConnection)connection);
        command.Parameters.AddWithValue("attemptId", attemptId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) || reader.IsDBNull(0))
        {
            return null;
        }

        var terminal = reader.GetInt16(0);
        if (terminal != 0 && terminal != 2)
        {
            // A settled failure (1) is not an Accepted/Unknown handoff and is not returned here.
            return null;
        }

        return new PersistedAttemptEvidence(
            attemptId,
            terminal == 0 ? PersistedAttemptOutcome.AcceptedByTransport : PersistedAttemptOutcome.Unknown,
            reader.GetInt64(1),
            reader.GetString(2),
            ToDateTimeOffset(reader.GetValue(3)),
            ToDateTimeOffset(reader.GetValue(4)),
            ToDateTimeOffset(reader.GetValue(5)));
    }

    private static DateTimeOffset ToDateTimeOffset(object value) =>
        new DateTimeOffset(DateTime.SpecifyKind(Convert.ToDateTime(value, System.Globalization.CultureInfo.InvariantCulture), DateTimeKind.Utc));

    private static bool IsValidOwner(string? owner) =>
        !string.IsNullOrWhiteSpace(owner)
        && owner.Length <= 255
        && owner == owner.Trim()
        && !owner.Any(char.IsWhiteSpace);
}
