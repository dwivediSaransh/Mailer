using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Domain.Tenancy;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Mailer.Persistence.PostgreSql;

public sealed record PortalSupportCaseRow(Guid Id, TenantId Tenant, AppId App, short State, short Diagnosis);

/// <summary>Reads the masked support projection only after committing its access record.</summary>
public sealed class PortalSupportCaseStore(MailerDbContext context)
{
    public async Task<PortalSupportCaseRow?> ReadAndAuditAsync(
        Guid caseId, string actorId, TenantId tenant, AppId app, CancellationToken cancellationToken = default)
    {
        if (caseId == Guid.Empty || tenant == default || app == default ||
            string.IsNullOrWhiteSpace(actorId) || actorId.Length > 200 || actorId != actorId.Trim())
            return null;

        var connection = (NpgsqlConnection)context.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("""
            SELECT case_id, state, diagnosis
            FROM mailer_read_portal_support_case(@case_id, @tenant_id, @app_id, @actor_id, @audit_id);
            """, connection, transaction);
        command.Parameters.AddWithValue("case_id", NpgsqlDbType.Uuid, caseId);
        command.Parameters.AddWithValue("tenant_id", NpgsqlDbType.Text, tenant.Value);
        command.Parameters.AddWithValue("app_id", NpgsqlDbType.Text, app.Value);
        command.Parameters.AddWithValue("actor_id", NpgsqlDbType.Text, actorId);
        command.Parameters.AddWithValue("audit_id", NpgsqlDbType.Uuid, Guid.NewGuid());

        PortalSupportCaseRow? result = null;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                result = new PortalSupportCaseRow(reader.GetGuid(0), tenant, app, reader.GetInt16(1), reader.GetInt16(2));
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }
}
