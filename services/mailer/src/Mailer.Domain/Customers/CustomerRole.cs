using System;
using Mailer.Domain.Tenancy;

namespace Mailer.Domain.Customers;

/// <summary>
/// Explicit customer project role. Starts at 1 so <c>default(CustomerProjectRole)</c> is never
/// accepted as an implicit role.
/// </summary>
public enum CustomerProjectRole
{
    /// <summary>Project owner with full administrative and lifecycle control.</summary>
    Owner = 1,

    /// <summary>Project administrator able to manage members and configuration.</summary>
    Admin = 2,

    /// <summary>Developer able to manage integration keys and templates.</summary>
    Developer = 3,

    /// <summary>Read-only viewer.</summary>
    Viewer = 4
}

/// <summary>
/// Lifecycle state of an explicit customer role assignment.
/// </summary>
public enum CustomerRoleStatus
{
    /// <summary>Explicitly invited; not yet accepted or active.</summary>
    Invited = 1,

    /// <summary>Accepted by the invited member and currently active.</summary>
    Active = 2,

    /// <summary>Explicitly revoked; terminal for this assignment.</summary>
    Revoked = 3
}

/// <summary>
/// An immutable, explicit customer role assignment within a <see cref="TenantId"/> and
/// <see cref="AppId"/> project. Roles are always created via an explicit invitation and must be
/// accepted before becoming active.
/// </summary>
public sealed class CustomerRole
{
    /// <summary>Maximum accepted actor or member identifier length in characters.</summary>
    public const int MaxActorIdLength = 128;

    /// <summary>Opaque role assignment identifier.</summary>
    public Guid Id { get; }

    /// <summary>The owning tenant.</summary>
    public TenantId Tenant { get; }

    /// <summary>The owning project/app within the tenant.</summary>
    public AppId Project { get; }

    /// <summary>The explicit member identifier receiving the role.</summary>
    public string MemberId { get; }

    /// <summary>The explicit role granted by this assignment.</summary>
    public CustomerProjectRole Role { get; }

    /// <summary>The current lifecycle status of the role assignment.</summary>
    public CustomerRoleStatus Status { get; }

    /// <summary>The explicit actor who issued the invitation.</summary>
    public string InvitedBy { get; }

    /// <summary>The explicit timestamp when the invitation was issued.</summary>
    public DateTimeOffset InvitedAt { get; }

    /// <summary>When the invitation was accepted; null while <see cref="CustomerRoleStatus.Invited"/>.</summary>
    public DateTimeOffset? AcceptedAt { get; }

    /// <summary>The actor who revoked the role; null unless <see cref="CustomerRoleStatus.Revoked"/>.</summary>
    public string? RevokedBy { get; }

    /// <summary>When the role was revoked; null unless <see cref="CustomerRoleStatus.Revoked"/>.</summary>
    public DateTimeOffset? RevokedAt { get; }

    /// <summary>True while the role assignment is a pending invitation.</summary>
    public bool IsInvited => Status == CustomerRoleStatus.Invited;

    /// <summary>True while the role assignment is accepted and active.</summary>
    public bool IsActive => Status == CustomerRoleStatus.Active;

    /// <summary>True once the role assignment has been revoked.</summary>
    public bool IsRevoked => Status == CustomerRoleStatus.Revoked;

    private CustomerRole(
        Guid id,
        TenantId tenant,
        AppId project,
        string memberId,
        CustomerProjectRole role,
        CustomerRoleStatus status,
        string invitedBy,
        DateTimeOffset invitedAt,
        DateTimeOffset? acceptedAt,
        string? revokedBy,
        DateTimeOffset? revokedAt)
    {
        Id = id;
        Tenant = tenant;
        Project = project;
        MemberId = memberId;
        Role = role;
        Status = status;
        InvitedBy = invitedBy;
        InvitedAt = invitedAt;
        AcceptedAt = acceptedAt;
        RevokedBy = revokedBy;
        RevokedAt = revokedAt;
    }

    /// <summary>
    /// Creates a new role assignment in the <see cref="CustomerRoleStatus.Invited"/> state.
    /// </summary>
    public static CustomerRole Invite(
        Guid id,
        TenantId tenant,
        AppId project,
        string? memberId,
        CustomerProjectRole role,
        string? invitedBy,
        DateTimeOffset invitedAt)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("A customer role assignment requires a non-empty identifier.", nameof(id));
        }

        IdentifierRules.RequireValid(tenant.Value, nameof(TenantId));
        IdentifierRules.RequireValid(project.Value, nameof(AppId));

        string validMember = RequireActorId(memberId, nameof(memberId));
        string validInviter = RequireActorId(invitedBy, nameof(invitedBy));

        if (!Enum.IsDefined(role))
        {
            throw new ArgumentOutOfRangeException(nameof(role), role, "Customer role must be explicit and defined.");
        }

        if (invitedAt == default)
        {
            throw new ArgumentException("Invitation timestamp must be an explicit timestamp.", nameof(invitedAt));
        }

        return new CustomerRole(
            id,
            tenant,
            project,
            validMember,
            role,
            CustomerRoleStatus.Invited,
            validInviter,
            invitedAt,
            acceptedAt: null,
            revokedBy: null,
            revokedAt: null);
    }

    /// <summary>
    /// Accepts an invited role assignment, transitioning it to <see cref="CustomerRoleStatus.Active"/>.
    /// </summary>
    public CustomerRole Accept(DateTimeOffset acceptedAt)
    {
        if (Status != CustomerRoleStatus.Invited)
        {
            throw new InvalidOperationException($"Cannot accept a role assignment in state {Status}.");
        }

        if (acceptedAt == default)
        {
            throw new ArgumentException("Acceptance timestamp must be an explicit timestamp.", nameof(acceptedAt));
        }

        if (acceptedAt < InvitedAt)
        {
            throw new ArgumentException("Acceptance timestamp cannot precede the invitation timestamp.", nameof(acceptedAt));
        }

        return new CustomerRole(
            Id,
            Tenant,
            Project,
            MemberId,
            Role,
            CustomerRoleStatus.Active,
            InvitedBy,
            InvitedAt,
            acceptedAt,
            revokedBy: null,
            revokedAt: null);
    }

    /// <summary>
    /// Explicitly changes the role on a non-revoked assignment.
    /// </summary>
    public CustomerRole ChangeRole(CustomerProjectRole newRole, string? changedBy, DateTimeOffset changedAt)
    {
        if (Status == CustomerRoleStatus.Revoked)
        {
            throw new InvalidOperationException("Cannot change the role of a revoked assignment.");
        }

        if (!Enum.IsDefined(newRole))
        {
            throw new ArgumentOutOfRangeException(nameof(newRole), newRole, "Customer role must be explicit and defined.");
        }

        _ = RequireActorId(changedBy, nameof(changedBy));

        if (changedAt == default)
        {
            throw new ArgumentException("Role change timestamp must be an explicit timestamp.", nameof(changedAt));
        }

        if (changedAt < InvitedAt)
        {
            throw new ArgumentException("Role change timestamp cannot precede the invitation timestamp.", nameof(changedAt));
        }

        return new CustomerRole(
            Id,
            Tenant,
            Project,
            MemberId,
            newRole,
            Status,
            InvitedBy,
            InvitedAt,
            AcceptedAt,
            RevokedBy,
            RevokedAt);
    }

    /// <summary>
    /// Revokes an invited or active role assignment.
    /// </summary>
    public CustomerRole Revoke(string? revokedBy, DateTimeOffset revokedAt)
    {
        if (Status == CustomerRoleStatus.Revoked)
        {
            throw new InvalidOperationException("The role assignment is already revoked.");
        }

        string validRevoker = RequireActorId(revokedBy, nameof(revokedBy));

        if (revokedAt == default)
        {
            throw new ArgumentException("Revocation timestamp must be an explicit timestamp.", nameof(revokedAt));
        }

        if (revokedAt < InvitedAt)
        {
            throw new ArgumentException("Revocation timestamp cannot precede the invitation timestamp.", nameof(revokedAt));
        }

        if (AcceptedAt is { } accepted && revokedAt < accepted)
        {
            throw new ArgumentException("Revocation timestamp cannot precede the acceptance timestamp.", nameof(revokedAt));
        }

        return new CustomerRole(
            Id,
            Tenant,
            Project,
            MemberId,
            Role,
            CustomerRoleStatus.Revoked,
            InvitedBy,
            InvitedAt,
            AcceptedAt,
            validRevoker,
            revokedAt);
    }

    internal static string RequireActorId(string? value, string paramName)
    {
        if (value is null)
        {
            throw new ArgumentNullException(paramName);
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"{paramName} must not be empty or whitespace.", paramName);
        }

        if (!string.Equals(value, value.Trim(), StringComparison.Ordinal))
        {
            throw new ArgumentException($"{paramName} must not have leading or trailing whitespace.", paramName);
        }

        if (value.Length > MaxActorIdLength)
        {
            throw new ArgumentException($"{paramName} must not exceed {MaxActorIdLength} characters.", paramName);
        }

        foreach (char c in value)
        {
            if (char.IsControl(c))
            {
                throw new ArgumentException($"{paramName} must not contain control characters.", paramName);
            }
        }

        return value;
    }

    /// <inheritdoc />
    public override string ToString() => $"{Tenant}/{Project}: {MemberId} ({Role}, {Status})";
}
