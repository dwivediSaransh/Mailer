using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Domain.Messages;
using Mailer.Domain.Routing;
using Mailer.Domain.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Mailer.Persistence.PostgreSql;

/// <summary>Stores the immutable route choice for one exact leased outbox dispatch.</summary>
public sealed class OutboxRouteStore(MailerDbContext context)
{
    private const string CandidateSql = """
        FROM mailer_outbox o
        JOIN mailer_messages m ON m.id = o.message_id
        JOIN mailer_message_sender_bindings b
          ON (b.message_id, b.tenant_id, b.app_id, b.stream_id) = (m.id, m.tenant_id, m.app_id, m.stream_id)
        JOIN mailer_sender_identities s
          ON (s.tenant_id, s.app_id, s.stream_id, s.id) = (b.tenant_id, b.app_id, b.stream_id, b.sender_id)
        JOIN mailer_route_versions r
          ON (r.tenant_id, r.app_id, r.stream_id, r.sender_id) = (b.tenant_id, b.app_id, b.stream_id, b.sender_id)
        WHERE m.tenant_id = @tenant AND m.app_id = @app AND m.stream_id = @stream AND m.expires_at > @now
          AND o.id = @dispatch AND o.message_id = @message AND o.recipient_id = @recipient AND o.sequence = @sequence
          AND o.state = @in_progress AND o.lease_id = @lease AND o.lease_owner = @owner AND o.available_at > @now
          AND r.route_version_id = @route AND r.is_enabled AND r.verification_state = @verified_route
          AND s.verification_status = @verified_sender AND s.verification_status = r.sender_verification_status
          AND s.verification_method = r.sender_verification_method
        """;

    private const string PinSql = """
        INSERT INTO mailer_outbox_route_assignments (
            dispatch_id, message_id, recipient_id, tenant_id, app_id, stream_id, sender_id, route_version_id)
        SELECT o.id, o.message_id, o.recipient_id, b.tenant_id, b.app_id, b.stream_id, b.sender_id, r.route_version_id
        """ + "\n" + CandidateSql + "\nFOR UPDATE OF o FOR SHARE OF s\nON CONFLICT (dispatch_id) DO NOTHING;";

    private const string ConfirmPinnedSql = "SELECT true\n" + CandidateSql + "\n" + """
          AND EXISTS (
            SELECT 1 FROM mailer_outbox_route_assignments a
            WHERE a.dispatch_id = o.id AND a.route_version_id = r.route_version_id
          )
        FOR UPDATE OF o FOR SHARE OF s;
        """;

    private const string FindPinnedSql = """
        SELECT route_version_id FROM mailer_outbox_route_assignments
        WHERE dispatch_id = @dispatch AND tenant_id = @tenant AND app_id = @app AND stream_id = @stream;
        """;

    private const string ReadPinnedDispatchSql = """
        SELECT a.dispatch_id, a.message_id, a.recipient_id, a.sender_id, a.route_version_id,
               r.address, m.content_hash, m.created_at, m.expires_at
        FROM mailer_outbox_route_assignments a
        JOIN mailer_messages m
          ON (m.id, m.tenant_id, m.app_id, m.stream_id) = (a.message_id, a.tenant_id, a.app_id, a.stream_id)
        JOIN mailer_recipients r
          ON (r.id, r.message_id) = (a.recipient_id, a.message_id)
        WHERE a.dispatch_id = @dispatch
          AND a.tenant_id = @tenant
          AND a.app_id = @app
          AND a.stream_id = @stream
          AND a.route_version_id = @route
          AND m.expires_at > @now;
        """;

    private readonly MailerDbContext _context = context ?? throw new ArgumentNullException(nameof(context));

    /// <summary>
    /// Pins a route under the current qualified lease or confirms an identical existing pin.
    /// A false result confers no permission to publish a new queue message.
    /// </summary>
    public async Task<bool> TryPinAsync(
        Scope scope, OutboxClaim claim, RouteVersionId routeId, DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(claim);
        if (scope == default || routeId == default || now == default || now < claim.ClaimedAt ||
            claim.DispatchId == Guid.Empty || claim.MessageId == Guid.Empty || claim.RecipientId == Guid.Empty ||
            claim.LeaseId == Guid.Empty || string.IsNullOrWhiteSpace(claim.LeaseOwner))
        {
            return false;
        }

        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateScopeCommand(PinSql, scope, claim.DispatchId);
        command.Transaction = (NpgsqlTransaction)transaction.GetDbTransaction();
        command.Parameters.AddWithValue("message", claim.MessageId);
        command.Parameters.AddWithValue("recipient", claim.RecipientId);
        command.Parameters.AddWithValue("sequence", claim.Sequence);
        command.Parameters.AddWithValue("in_progress", (int)OutboxState.InProgress);
        command.Parameters.AddWithValue("lease", claim.LeaseId);
        command.Parameters.AddWithValue("owner", claim.LeaseOwner);
        command.Parameters.AddWithValue("now", now.UtcDateTime);
        command.Parameters.AddWithValue("route", routeId.Value);
        command.Parameters.AddWithValue("verified_route", (int)RouteVerificationState.Verified);
        command.Parameters.AddWithValue("verified_sender", (int)SenderVerificationStatus.Verified);
        bool pinned = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
        if (!pinned)
        {
            // A fresh statement can see a concurrent winning insert. Recheck the lease and
            // current sender evidence as well as the pinned route before treating it as a replay.
            command.CommandText = ConfirmPinnedSql;
            pinned = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return pinned;
    }

    /// <summary>Returns a pinned route as historical evidence, without evaluating current eligibility.</summary>
    public async Task<RouteVersionId?> FindPinnedAsync(
        Scope scope, Guid dispatchId, CancellationToken cancellationToken = default)
    {
        if (scope == default || dispatchId == Guid.Empty)
        {
            return null;
        }

        await _context.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = CreateScopeCommand(FindPinnedSql, scope, dispatchId);
            var stored = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
            return RouteVersionId.TryCreate(stored, out var route) ? route : null;
        }
        finally
        {
            await _context.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Reads the persisted message and recipient inputs for a pinned outbox dispatch in the exact
    /// scope and expected route version, without mutating rows or inferring send eligibility.
    /// </summary>
    public async Task<PinnedOutboxDispatch?> ReadPinnedDispatchAsync(
        Scope scope,
        Guid dispatchId,
        RouteVersionId expectedRouteId,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        if (scope == default)
        {
            throw new ArgumentException("A scoped dispatch read requires a tenant, application and stream.", nameof(scope));
        }

        if (dispatchId == Guid.Empty)
        {
            throw new ArgumentException("A dispatch id is required.", nameof(dispatchId));
        }

        if (expectedRouteId == default)
        {
            throw new ArgumentException("An expected route version is required.", nameof(expectedRouteId));
        }

        if (now == default)
        {
            throw new ArgumentException("An explicit evaluation timestamp is required.", nameof(now));
        }

        await _context.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = CreateScopeCommand(ReadPinnedDispatchSql, scope, dispatchId);
            command.Parameters.AddWithValue("route", expectedRouteId.Value);
            command.Parameters.AddWithValue("now", now.UtcDateTime);
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, cancellationToken)
                .ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            return new PinnedOutboxDispatch(
                DispatchId: reader.GetGuid(0),
                MessageId: reader.GetGuid(1),
                RecipientId: reader.GetGuid(2),
                SenderId: reader.GetGuid(3),
                RouteVersion: RouteVersionId.Create(reader.GetString(4)),
                RecipientAddress: reader.GetString(5),
                ContentHash: reader.GetString(6),
                CreatedAt: reader.GetFieldValue<DateTimeOffset>(7).ToUniversalTime(),
                ExpiresAt: reader.GetFieldValue<DateTimeOffset>(8).ToUniversalTime());
        }
        finally
        {
            await _context.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    private NpgsqlCommand CreateScopeCommand(string sql, Scope scope, Guid dispatchId)
    {
        var command = new NpgsqlCommand(sql, (NpgsqlConnection)_context.Database.GetDbConnection());
        command.Parameters.AddWithValue("dispatch", dispatchId);
        command.Parameters.AddWithValue("tenant", scope.Tenant.Value);
        command.Parameters.AddWithValue("app", scope.App.Value);
        command.Parameters.AddWithValue("stream", scope.Stream.Value);
        return command;
    }
}

/// <summary>Read-only projection of a pinned outbox dispatch and its persisted message and recipient inputs.</summary>
public sealed record PinnedOutboxDispatch(
    Guid DispatchId,
    Guid MessageId,
    Guid RecipientId,
    Guid SenderId,
    RouteVersionId RouteVersion,
    string RecipientAddress,
    string ContentHash,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt)
{
    /// <summary>Formats non-PII identifiers without exposing the recipient address in diagnostics.</summary>
    public override string ToString() =>
        $"PinnedOutboxDispatch {{ DispatchId = {DispatchId}, MessageId = {MessageId}, RecipientId = {RecipientId}, SenderId = {SenderId}, RouteVersion = {RouteVersion} }}";
}
