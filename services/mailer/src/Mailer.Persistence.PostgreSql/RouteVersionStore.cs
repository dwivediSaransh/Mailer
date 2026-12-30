using System;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Domain.Routing;
using Mailer.Domain.Tenancy;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mailer.Persistence.PostgreSql;

/// <summary>
/// Provider-neutral persistence for pinned routing decisions. This catalog stores references
/// only and resolves a previously chosen version. Runtime pauses and final handoff authorization
/// still apply after the read.
/// </summary>
public sealed class RouteVersionStore(MailerDbContext context)
{
    private const string InsertSql = """
        INSERT INTO mailer_route_versions (
            route_version_id, tenant_id, app_id, stream_id, sender_id,
            sender_verification_status, sender_verification_method,
            transport_key, instance_id, secret_ref, options_ref,
            max_recipients, max_payload_bytes, verification_state, is_enabled)
        SELECT @route, s.tenant_id, s.app_id, s.stream_id, s.id,
            s.verification_status, s.verification_method,
            @transport, @instance, @secret, @options,
            @recipients, @payload, @verification, @enabled
        FROM mailer_sender_identities s
        WHERE s.tenant_id = @tenant AND s.app_id = @app AND s.stream_id = @stream AND s.id = @sender
          AND s.verification_status = @sender_status AND s.verification_method = @sender_method
        FOR SHARE OF s
        ON CONFLICT (route_version_id) DO NOTHING
        """;

    private const string ReadSql = """
        SELECT r.transport_key, r.instance_id, r.secret_ref, r.options_ref,
            r.max_recipients, r.max_payload_bytes, r.verification_state, r.is_enabled, s.verification_method
        FROM mailer_route_versions r
        JOIN mailer_sender_identities s
          ON (s.tenant_id, s.app_id, s.stream_id, s.id) = (r.tenant_id, r.app_id, r.stream_id, r.sender_id)
        WHERE r.tenant_id = @tenant AND r.app_id = @app AND r.stream_id = @stream
          AND r.sender_id = @sender AND r.route_version_id = @route
          AND s.verification_status = @verified
          AND s.verification_status = r.sender_verification_status
          AND s.verification_method = r.sender_verification_method
        """;

    private readonly MailerDbContext _context = context ?? throw new ArgumentNullException(nameof(context));

    /// <summary>
    /// Records a new version if the sender evidence still matches. A repeated ID or stale or
    /// foreign sender binding returns false without changing an existing record.
    /// </summary>
    public async Task<bool> TryInsertAsync(
        RouteVersion route, Guid senderId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(route);
        if (senderId == Guid.Empty || route.Identity.Scope != route.Scope || route.Limits == default)
        {
            return false;
        }

        await _context.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = CreateCommand(InsertSql, route.Scope, senderId, route.Id);
            command.Parameters.AddWithValue("sender_status", (int)route.Identity.Verification);
            command.Parameters.AddWithValue("sender_method", route.Identity.VerificationMethod);
            command.Parameters.AddWithValue("transport", route.TransportKey);
            command.Parameters.AddWithValue("instance", route.InstanceId);
            command.Parameters.AddWithValue("secret", route.SecretRef);
            command.Parameters.AddWithValue("options", route.OptionsRef);
            command.Parameters.AddWithValue("recipients", route.Limits.MaxRecipientsPerDispatch);
            command.Parameters.AddWithValue("payload", route.Limits.MaxPayloadBytes);
            command.Parameters.AddWithValue("verification", (int)route.Verification);
            command.Parameters.AddWithValue("enabled", route.IsEnabled);
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
        }
        finally
        {
            await _context.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Resolves the exact version while its pinned sender remains currently verified.</summary>
    public async Task<RouteVersion?> FindUsableAsync(
        Scope scope, Guid senderId, RouteVersionId routeId, CancellationToken cancellationToken = default)
    {
        if (scope == default || senderId == Guid.Empty || routeId == default)
        {
            return null;
        }

        await _context.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = CreateCommand(ReadSql, scope, senderId, routeId);
            command.Parameters.AddWithValue("verified", (int)SenderVerificationStatus.Verified);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ||
                !SenderIdentity.TryCreate(scope, SenderVerificationStatus.Verified, reader.GetString(8), out var identity))
            {
                return null;
            }

            var limits = RouteLimits.Create(reader.GetInt32(4), reader.GetInt32(5));
            return RouteVersion.TryCreate(routeId, scope, identity, reader.GetString(0), reader.GetString(1),
                reader.GetString(2), reader.GetString(3), limits, (RouteVerificationState)reader.GetInt32(6),
                reader.GetBoolean(7), out var route)
                ? RouteBinding.Create(route!).Decide().Route
                : null;
        }
        finally
        {
            await _context.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    private NpgsqlCommand CreateCommand(string sql, Scope scope, Guid senderId, RouteVersionId routeId)
    {
        var command = new NpgsqlCommand(sql, (NpgsqlConnection)_context.Database.GetDbConnection());
        command.Parameters.AddWithValue("tenant", scope.Tenant.Value);
        command.Parameters.AddWithValue("app", scope.App.Value);
        command.Parameters.AddWithValue("stream", scope.Stream.Value);
        command.Parameters.AddWithValue("sender", senderId);
        command.Parameters.AddWithValue("route", routeId.Value);
        return command;
    }
}
