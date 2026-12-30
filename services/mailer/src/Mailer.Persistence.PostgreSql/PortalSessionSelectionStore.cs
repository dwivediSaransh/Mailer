using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Domain.Tenancy;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Mailer.Persistence.PostgreSql;

public sealed record PortalSessionSelection(
    Scope Scope, string ActorId, bool IsSupportOperator, bool CanReadProjectLog);

/// <summary>
/// Reads current server-side scope for an already authenticated session.
/// The selection is independent of current customer membership and case assignment.
/// </summary>
public sealed class PortalSessionSelectionStore(MailerDbContext context)
{
    public async Task<PortalSessionSelection?> ReadCurrentAsync(
        Guid selectionId, string issuer, string subject, CancellationToken cancellationToken = default)
    {
        if (selectionId == Guid.Empty || !IsValidIdentityText(issuer) || !IsValidIdentityText(subject))
            return null;

        var connection = (NpgsqlConnection)context.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var command = new NpgsqlCommand("""
            SELECT tenant_id, app_id, stream_id, actor_id, is_support_operator, can_read_project_log
            FROM mailer_portal_session_selections
            WHERE id = @id AND identity_issuer = @issuer AND identity_subject = @subject
              AND revoked_at IS NULL
              AND valid_from <= statement_timestamp() AND expires_at > statement_timestamp();
            """, connection);
        command.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, selectionId);
        command.Parameters.AddWithValue("issuer", NpgsqlDbType.Text, issuer);
        command.Parameters.AddWithValue("subject", NpgsqlDbType.Text, subject);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ||
            !TenantId.TryCreate(reader.GetString(0), out var tenant) ||
            !AppId.TryCreate(reader.GetString(1), out var app) ||
            !StreamId.TryCreate(reader.GetString(2), out var stream))
            return null;

        return new PortalSessionSelection(
            Scope.Create(tenant, app, stream), reader.GetString(3), reader.GetBoolean(4), reader.GetBoolean(5));
    }

    private static bool IsValidIdentityText(string text) =>
        !string.IsNullOrWhiteSpace(text) && text.Length <= 256 &&
        string.Equals(text, text.Trim(), StringComparison.Ordinal) && !text.Contains('\0');
}
