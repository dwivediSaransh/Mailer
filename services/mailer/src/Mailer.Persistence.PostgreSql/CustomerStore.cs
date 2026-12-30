using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Domain.Customers;
using Mailer.Domain.Tenancy;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Mailer.Persistence.PostgreSql;

/// <summary>
/// Persisted customer onboarding gate snapshot stored in <c>mailer_customer_onboarding</c>.
/// </summary>
public sealed record StoredCustomerOnboarding(
    Guid CustomerProjectId,
    TenantId Tenant,
    AppId Project,
    string Stage,
    string? DomainName,
    string DomainStatus,
    string DomainControlStatus,
    Guid? DomainControlChallengeId,
    string? IntendedUse,
    string IntendedUseStatus,
    string? TechnicalContactEmail,
    string? AbuseContactEmail,
    string ContactsStatus,
    string RiskClass,
    string RiskStatus,
    string? TermsVersion,
    string TermsStatus,
    string? DenialReason,
    string UpdatedBy,
    DateTimeOffset UpdatedAt);

public sealed record PortalCustomerMembership(CustomerProjectRole Role, bool ExternalActivationEnabled);

/// <summary>
/// PostgreSQL-backed store for <see cref="CustomerProject"/>, <see cref="CustomerRole"/>, and
/// <see cref="StoredCustomerOnboarding"/> over migration <c>015_customers.sql</c>.
/// </summary>
public sealed class CustomerStore
{
    private readonly MailerDbContext _context;

    public CustomerStore(MailerDbContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
    }

    /// <summary>
    /// Gets the current membership for one selected stream. An ambiguous assignment cannot authorize a read.
    /// </summary>
    public async Task<PortalCustomerMembership?> GetActivePortalMembershipAsync(
        Scope scope, string memberId, CancellationToken cancellationToken = default)
    {
        if (scope == default || string.IsNullOrWhiteSpace(memberId) ||
            memberId.Length > CustomerRole.MaxActorIdLength || memberId != memberId.Trim())
            return null;

        var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("""
            SELECT r.role, p.external_activation_enabled
            FROM mailer_customer_projects AS p
            JOIN mailer_customer_roles AS r
              ON r.customer_project_id = p.id AND r.tenant_id = p.tenant_id AND r.project_id = p.project_id
            JOIN mailer_streams AS s ON s.tenant_id = p.tenant_id AND s.app_id = p.project_id
            WHERE p.tenant_id = @tenant AND p.project_id = @app AND s.stream_id = @stream
              AND p.project_state = 'Active' AND r.member_id = @member AND r.status = 'Active'
            LIMIT 2;
            """, connection);
        command.Parameters.AddWithValue("tenant", NpgsqlDbType.Text, scope.Tenant.Value);
        command.Parameters.AddWithValue("app", NpgsqlDbType.Text, scope.App.Value);
        command.Parameters.AddWithValue("stream", NpgsqlDbType.Text, scope.Stream.Value);
        command.Parameters.AddWithValue("member", NpgsqlDbType.Text, memberId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ||
            !Enum.TryParse<CustomerProjectRole>(reader.GetString(0), out var role) || !Enum.IsDefined(role))
            return null;

        var membership = new PortalCustomerMembership(role, reader.GetBoolean(1));
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? null : membership;
    }

    /// <summary>
    /// Persists the customer project, roles and onboarding decision in one transaction.
    /// </summary>
    public async Task SaveOnboardingAsync(
        CustomerProject project,
        StoredCustomerOnboarding record,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(record);

        if (project.Id != record.CustomerProjectId || project.Tenant != record.Tenant || project.Project != record.Project)
        {
            throw new InvalidOperationException("Customer project and onboarding must have the same identity and scope.");
        }

        bool matchingStages = (project.State, record.Stage) is
            (CustomerProjectState.Inactive, "Draft" or "ReadyForReview" or "Denied") or
            (CustomerProjectState.Active, "Activated") or
            (CustomerProjectState.Suspended, "Suspended");
        if (!matchingStages)
        {
            throw new InvalidOperationException("Customer project state does not match the onboarding stage.");
        }

        var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await WriteProjectAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        await WriteOnboardingAsync(connection, transaction, record, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteProjectAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CustomerProject project,
        CancellationToken cancellationToken)
    {
        const string upsertProjectSql = """
            INSERT INTO mailer_customer_projects (
                id,
                tenant_id,
                project_id,
                display_name,
                onboarding_mode,
                project_state,
                external_activation_enabled,
                external_activation_approval_ref,
                external_activated_by,
                external_activated_at,
                created_by,
                created_at,
                activated_at,
                suspended_at,
                archived_at)
            VALUES (
                @id,
                @tenant_id,
                @project_id,
                @display_name,
                @onboarding_mode,
                @project_state,
                @external_activation_enabled,
                @external_activation_approval_ref,
                @external_activated_by,
                @external_activated_at,
                @created_by,
                @created_at,
                @activated_at,
                @suspended_at,
                @archived_at)
            ON CONFLICT (id) DO UPDATE SET
                display_name = EXCLUDED.display_name,
                onboarding_mode = EXCLUDED.onboarding_mode,
                project_state = EXCLUDED.project_state,
                external_activation_enabled = EXCLUDED.external_activation_enabled,
                external_activation_approval_ref = EXCLUDED.external_activation_approval_ref,
                external_activated_by = EXCLUDED.external_activated_by,
                external_activated_at = EXCLUDED.external_activated_at,
                activated_at = EXCLUDED.activated_at,
                suspended_at = EXCLUDED.suspended_at,
                archived_at = EXCLUDED.archived_at
            WHERE mailer_customer_projects.tenant_id = EXCLUDED.tenant_id
              AND mailer_customer_projects.project_id = EXCLUDED.project_id;
            """;

        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText = upsertProjectSql;
            cmd.Parameters.Add(new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = project.Id });
            cmd.Parameters.Add(new NpgsqlParameter("tenant_id", NpgsqlDbType.Text) { Value = project.Tenant.Value });
            cmd.Parameters.Add(new NpgsqlParameter("project_id", NpgsqlDbType.Text) { Value = project.Project.Value });
            cmd.Parameters.Add(new NpgsqlParameter("display_name", NpgsqlDbType.Text) { Value = project.DisplayName });
            cmd.Parameters.Add(new NpgsqlParameter("onboarding_mode", NpgsqlDbType.Text) { Value = project.OnboardingMode.ToString() });
            cmd.Parameters.Add(new NpgsqlParameter("project_state", NpgsqlDbType.Text) { Value = project.State.ToString() });
            cmd.Parameters.Add(new NpgsqlParameter("external_activation_enabled", NpgsqlDbType.Boolean) { Value = project.ExternalActivationEnabled });
            cmd.Parameters.Add(new NpgsqlParameter("external_activation_approval_ref", NpgsqlDbType.Text) { Value = (object?)project.ExternalActivationApprovalRef ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("external_activated_by", NpgsqlDbType.Text) { Value = (object?)project.ExternalActivatedBy ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("external_activated_at", NpgsqlDbType.TimestampTz) { Value = (object?)project.ExternalActivatedAt ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("created_by", NpgsqlDbType.Text) { Value = project.CreatedBy });
            cmd.Parameters.Add(new NpgsqlParameter("created_at", NpgsqlDbType.TimestampTz) { Value = project.CreatedAt });
            cmd.Parameters.Add(new NpgsqlParameter("activated_at", NpgsqlDbType.TimestampTz) { Value = (object?)project.ActivatedAt ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("suspended_at", NpgsqlDbType.TimestampTz) { Value = (object?)project.SuspendedAt ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("archived_at", NpgsqlDbType.TimestampTz) { Value = (object?)project.ArchivedAt ?? DBNull.Value });
            if (await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
                throw new InvalidOperationException("Customer project identifier is already bound to another scope.");
        }

        await using (var deleteRoles = connection.CreateCommand())
        {
            deleteRoles.Transaction = transaction;
            deleteRoles.CommandText = "DELETE FROM mailer_customer_roles WHERE customer_project_id = @project_id;";
            deleteRoles.Parameters.Add(new NpgsqlParameter("project_id", NpgsqlDbType.Uuid) { Value = project.Id });
            await deleteRoles.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        const string insertRoleSql = """
            INSERT INTO mailer_customer_roles (
                id,
                customer_project_id,
                tenant_id,
                project_id,
                member_id,
                role,
                status,
                invited_by,
                invited_at,
                accepted_at,
                revoked_by,
                revoked_at)
            VALUES (
                @id,
                @customer_project_id,
                @tenant_id,
                @project_id,
                @member_id,
                @role,
                @status,
                @invited_by,
                @invited_at,
                @accepted_at,
                @revoked_by,
                @revoked_at);
            """;

        foreach (CustomerRole role in project.Roles)
        {
            await using var roleCmd = connection.CreateCommand();
            roleCmd.Transaction = transaction;
            roleCmd.CommandText = insertRoleSql;
            roleCmd.Parameters.Add(new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = role.Id });
            roleCmd.Parameters.Add(new NpgsqlParameter("customer_project_id", NpgsqlDbType.Uuid) { Value = project.Id });
            roleCmd.Parameters.Add(new NpgsqlParameter("tenant_id", NpgsqlDbType.Text) { Value = project.Tenant.Value });
            roleCmd.Parameters.Add(new NpgsqlParameter("project_id", NpgsqlDbType.Text) { Value = project.Project.Value });
            roleCmd.Parameters.Add(new NpgsqlParameter("member_id", NpgsqlDbType.Text) { Value = role.MemberId });
            roleCmd.Parameters.Add(new NpgsqlParameter("role", NpgsqlDbType.Text) { Value = role.Role.ToString() });
            roleCmd.Parameters.Add(new NpgsqlParameter("status", NpgsqlDbType.Text) { Value = role.Status.ToString() });
            roleCmd.Parameters.Add(new NpgsqlParameter("invited_by", NpgsqlDbType.Text) { Value = role.InvitedBy });
            roleCmd.Parameters.Add(new NpgsqlParameter("invited_at", NpgsqlDbType.TimestampTz) { Value = role.InvitedAt });
            roleCmd.Parameters.Add(new NpgsqlParameter("accepted_at", NpgsqlDbType.TimestampTz) { Value = (object?)role.AcceptedAt ?? DBNull.Value });
            roleCmd.Parameters.Add(new NpgsqlParameter("revoked_by", NpgsqlDbType.Text) { Value = (object?)role.RevokedBy ?? DBNull.Value });
            roleCmd.Parameters.Add(new NpgsqlParameter("revoked_at", NpgsqlDbType.TimestampTz) { Value = (object?)role.RevokedAt ?? DBNull.Value });
            await roleCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Loads a <see cref="CustomerProject"/> and its explicit roles for <paramref name="tenant"/>
    /// and <paramref name="projectId"/>, or null if not found.
    /// </summary>
    public async Task<CustomerProject?> GetProjectAsync(
        TenantId tenant,
        AppId projectId,
        CancellationToken cancellationToken = default)
    {
        var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        const string projectSql = """
            SELECT
                id,
                tenant_id,
                project_id,
                display_name,
                project_state,
                external_activation_enabled,
                external_activation_approval_ref,
                external_activated_by,
                external_activated_at,
                created_by,
                created_at,
                activated_at,
                suspended_at,
                archived_at
            FROM mailer_customer_projects
            WHERE tenant_id = @tenant_id
              AND project_id = @project_id;
            """;

        Guid id;
        string displayName;
        CustomerProjectState targetState;
        bool externalEnabled;
        string? externalRef;
        string? externalBy;
        DateTimeOffset? externalAt;
        string createdBy;
        DateTimeOffset createdAt;
        DateTimeOffset? activatedAt;
        DateTimeOffset? suspendedAt;
        DateTimeOffset? archivedAt;

        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = projectSql;
            cmd.Parameters.Add(new NpgsqlParameter("tenant_id", NpgsqlDbType.Text) { Value = tenant.Value });
            cmd.Parameters.Add(new NpgsqlParameter("project_id", NpgsqlDbType.Text) { Value = projectId.Value });

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            id = reader.GetGuid(0);
            displayName = reader.GetString(3);
            targetState = Enum.Parse<CustomerProjectState>(reader.GetString(4), ignoreCase: false);
            externalEnabled = reader.GetBoolean(5);
            externalRef = reader.IsDBNull(6) ? null : reader.GetString(6);
            externalBy = reader.IsDBNull(7) ? null : reader.GetString(7);
            externalAt = reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8);
            createdBy = reader.GetString(9);
            createdAt = reader.GetFieldValue<DateTimeOffset>(10);
            activatedAt = reader.IsDBNull(11) ? null : reader.GetFieldValue<DateTimeOffset>(11);
            suspendedAt = reader.IsDBNull(12) ? null : reader.GetFieldValue<DateTimeOffset>(12);
            archivedAt = reader.IsDBNull(13) ? null : reader.GetFieldValue<DateTimeOffset>(13);
        }

        CustomerProject project = CustomerProject.CreateInviteOnly(
            id,
            tenant,
            projectId,
            displayName,
            createdBy,
            createdAt);

        const string rolesSql = """
            SELECT
                id,
                member_id,
                role,
                status,
                invited_by,
                invited_at,
                accepted_at,
                revoked_by,
                revoked_at
            FROM mailer_customer_roles
            WHERE customer_project_id = @customer_project_id
            ORDER BY invited_at ASC, id ASC;
            """;

        await using (var roleCmd = connection.CreateCommand())
        {
            roleCmd.CommandText = rolesSql;
            roleCmd.Parameters.Add(new NpgsqlParameter("customer_project_id", NpgsqlDbType.Uuid) { Value = id });

            await using var reader = await roleCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                Guid roleId = reader.GetGuid(0);
                string memberId = reader.GetString(1);
                CustomerProjectRole role = Enum.Parse<CustomerProjectRole>(reader.GetString(2), ignoreCase: false);
                CustomerRoleStatus status = Enum.Parse<CustomerRoleStatus>(reader.GetString(3), ignoreCase: false);
                string invitedBy = reader.GetString(4);
                DateTimeOffset invitedAt = reader.GetFieldValue<DateTimeOffset>(5);
                DateTimeOffset? acceptedAt = reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6);
                string? revokedBy = reader.IsDBNull(7) ? null : reader.GetString(7);
                DateTimeOffset? revokedAt = reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8);

                project = project.InviteRole(roleId, memberId, role, invitedBy, invitedAt);
                if (acceptedAt is not null)
                {
                    project = project.AcceptRole(roleId, acceptedAt.Value);
                }

                if (status == CustomerRoleStatus.Revoked)
                {
                    project = project.RevokeRole(roleId, revokedBy, revokedAt!.Value);
                }
            }
        }

        if (activatedAt is not null)
        {
            project = project.Activate(createdBy, activatedAt.Value);
        }

        if (externalEnabled)
        {
            project = project.EnableExternalActivation(externalRef, externalBy, externalAt!.Value);
        }

        if (targetState == CustomerProjectState.Suspended)
        {
            project = project.Suspend(createdBy, suspendedAt!.Value);
        }
        else if (targetState == CustomerProjectState.Archived)
        {
            project = project.Archive(createdBy, archivedAt!.Value);
        }

        return project;
    }

    private static async Task WriteOnboardingAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        StoredCustomerOnboarding record,
        CancellationToken cancellationToken)
    {
        const string sql = """
            INSERT INTO mailer_customer_onboarding (
                customer_project_id,
                tenant_id,
                project_id,
                stage,
                domain_name,
                domain_status,
                domain_control_status,
                domain_control_challenge_id,
                intended_use,
                intended_use_status,
                technical_contact_email,
                abuse_contact_email,
                contacts_status,
                risk_class,
                risk_status,
                terms_version,
                terms_status,
                denial_reason,
                updated_by,
                updated_at)
            SELECT
                @customer_project_id,
                @tenant_id,
                @project_id,
                @stage,
                @domain_name,
                @domain_status,
                @domain_control_status,
                @domain_control_challenge_id,
                @intended_use,
                @intended_use_status,
                @technical_contact_email,
                @abuse_contact_email,
                @contacts_status,
                @risk_class,
                @risk_status,
                @terms_version,
                @terms_status,
                @denial_reason,
                @updated_by,
                @updated_at
            WHERE @domain_control_status <> 'Approved'
               OR @stage IN ('Denied', 'Suspended')
               OR EXISTS (
                   SELECT 1
                   FROM mailer_domain_challenges
                   WHERE id = @domain_control_challenge_id
                     AND tenant_id = @tenant_id
                     AND app_id = @project_id
                     AND domain = @domain_name
                     AND status = @verified_challenge_status
                     AND verified_at <= @updated_at
                   FOR SHARE
               )
            ON CONFLICT (customer_project_id) DO UPDATE SET
                stage = EXCLUDED.stage,
                domain_name = EXCLUDED.domain_name,
                domain_status = EXCLUDED.domain_status,
                domain_control_status = EXCLUDED.domain_control_status,
                domain_control_challenge_id = EXCLUDED.domain_control_challenge_id,
                intended_use = EXCLUDED.intended_use,
                intended_use_status = EXCLUDED.intended_use_status,
                technical_contact_email = EXCLUDED.technical_contact_email,
                abuse_contact_email = EXCLUDED.abuse_contact_email,
                contacts_status = EXCLUDED.contacts_status,
                risk_class = EXCLUDED.risk_class,
                risk_status = EXCLUDED.risk_status,
                terms_version = EXCLUDED.terms_version,
                terms_status = EXCLUDED.terms_status,
                denial_reason = EXCLUDED.denial_reason,
                updated_by = EXCLUDED.updated_by,
                updated_at = EXCLUDED.updated_at
            WHERE mailer_customer_onboarding.tenant_id = EXCLUDED.tenant_id
              AND mailer_customer_onboarding.project_id = EXCLUDED.project_id
              AND mailer_customer_onboarding.updated_at <= EXCLUDED.updated_at;
            """;

        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = sql;
        cmd.Parameters.Add(new NpgsqlParameter("customer_project_id", NpgsqlDbType.Uuid) { Value = record.CustomerProjectId });
        cmd.Parameters.Add(new NpgsqlParameter("tenant_id", NpgsqlDbType.Text) { Value = record.Tenant.Value });
        cmd.Parameters.Add(new NpgsqlParameter("project_id", NpgsqlDbType.Text) { Value = record.Project.Value });
        cmd.Parameters.Add(new NpgsqlParameter("stage", NpgsqlDbType.Text) { Value = record.Stage });
        cmd.Parameters.Add(new NpgsqlParameter("domain_name", NpgsqlDbType.Text) { Value = (object?)record.DomainName ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("domain_status", NpgsqlDbType.Text) { Value = record.DomainStatus });
        cmd.Parameters.Add(new NpgsqlParameter("domain_control_status", NpgsqlDbType.Text) { Value = record.DomainControlStatus });
        cmd.Parameters.Add(new NpgsqlParameter("domain_control_challenge_id", NpgsqlDbType.Uuid) { Value = (object?)record.DomainControlChallengeId ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("verified_challenge_status", NpgsqlDbType.Integer) { Value = (int)DomainVerificationStatus.Verified });
        cmd.Parameters.Add(new NpgsqlParameter("intended_use", NpgsqlDbType.Text) { Value = (object?)record.IntendedUse ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("intended_use_status", NpgsqlDbType.Text) { Value = record.IntendedUseStatus });
        cmd.Parameters.Add(new NpgsqlParameter("technical_contact_email", NpgsqlDbType.Text) { Value = (object?)record.TechnicalContactEmail ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("abuse_contact_email", NpgsqlDbType.Text) { Value = (object?)record.AbuseContactEmail ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("contacts_status", NpgsqlDbType.Text) { Value = record.ContactsStatus });
        cmd.Parameters.Add(new NpgsqlParameter("risk_class", NpgsqlDbType.Text) { Value = record.RiskClass });
        cmd.Parameters.Add(new NpgsqlParameter("risk_status", NpgsqlDbType.Text) { Value = record.RiskStatus });
        cmd.Parameters.Add(new NpgsqlParameter("terms_version", NpgsqlDbType.Text) { Value = (object?)record.TermsVersion ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("terms_status", NpgsqlDbType.Text) { Value = record.TermsStatus });
        cmd.Parameters.Add(new NpgsqlParameter("denial_reason", NpgsqlDbType.Text) { Value = (object?)record.DenialReason ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("updated_by", NpgsqlDbType.Text) { Value = record.UpdatedBy });
        cmd.Parameters.Add(new NpgsqlParameter("updated_at", NpgsqlDbType.TimestampTz) { Value = record.UpdatedAt });

        try
        {
            if (await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
                throw new InvalidOperationException("Customer onboarding is stale or its scope or verified domain proof does not match.");
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.CheckViolation or PostgresErrorCodes.ForeignKeyViolation)
        {
            throw new InvalidOperationException(
                "Customer onboarding record violates activation or gate integrity constraints.",
                ex);
        }
    }

    /// <summary>
    /// Returns the onboarding record for <paramref name="tenant"/> and <paramref name="projectId"/>,
    /// or null when absent.
    /// </summary>
    public async Task<StoredCustomerOnboarding?> GetOnboardingByScopeAsync(
        TenantId tenant,
        AppId projectId,
        CancellationToken cancellationToken = default)
    {
        var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        const string sql = """
            SELECT
                customer_project_id,
                tenant_id,
                project_id,
                stage,
                domain_name,
                domain_status,
                domain_control_status,
                domain_control_challenge_id,
                intended_use,
                intended_use_status,
                technical_contact_email,
                abuse_contact_email,
                contacts_status,
                risk_class,
                risk_status,
                terms_version,
                terms_status,
                denial_reason,
                updated_by,
                updated_at
            FROM mailer_customer_onboarding
            WHERE tenant_id = @tenant_id
              AND project_id = @project_id;
            """;

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.Add(new NpgsqlParameter("tenant_id", NpgsqlDbType.Text) { Value = tenant.Value });
        cmd.Parameters.Add(new NpgsqlParameter("project_id", NpgsqlDbType.Text) { Value = projectId.Value });

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new StoredCustomerOnboarding(
            reader.GetGuid(0),
            TenantId.Create(reader.GetString(1)),
            AppId.Create(reader.GetString(2)),
            reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetGuid(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.GetString(9),
            reader.IsDBNull(10) ? null : reader.GetString(10),
            reader.IsDBNull(11) ? null : reader.GetString(11),
            reader.GetString(12),
            reader.GetString(13),
            reader.GetString(14),
            reader.IsDBNull(15) ? null : reader.GetString(15),
            reader.GetString(16),
            reader.IsDBNull(17) ? null : reader.GetString(17),
            reader.GetString(18),
            reader.GetFieldValue<DateTimeOffset>(19));
    }

    private async Task<NpgsqlConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = (NpgsqlConnection)_context.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        return connection;
    }
}
