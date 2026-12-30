using System;
using System.Collections.Generic;
using System.Linq;
using Mailer.Domain.Tenancy;

namespace Mailer.Domain.Customers;

/// <summary>
/// Onboarding policy for a customer project. Only invite-only onboarding is supported.
/// </summary>
public enum CustomerOnboardingMode
{
    /// <summary>Tenants and projects are provisioned exclusively by explicit invitation.</summary>
    InviteOnly = 1
}

/// <summary>
/// Lifecycle state of a customer project. Projects start <see cref="Inactive"/> and never
/// enable external activation by default.
/// </summary>
public enum CustomerProjectState
{
    /// <summary>Created in local/staged state; not yet activated.</summary>
    Inactive = 1,

    /// <summary>Locally active after explicit owner role acceptance and activation.</summary>
    Active = 2,

    /// <summary>Temporarily suspended; external activation is disabled.</summary>
    Suspended = 3,

    /// <summary>Permanently archived; no further role or activation changes permitted.</summary>
    Archived = 4
}

/// <summary>
/// Immutable customer project aggregate bound to a <see cref="TenantId"/> and <see cref="AppId"/>.
/// Enforces invite-only onboarding, explicit role assignments, inactive-by-default creation,
/// and no external activation by default.
/// </summary>
public sealed class CustomerProject
{
    /// <summary>Maximum accepted display name length in characters.</summary>
    public const int MaxDisplayNameLength = 128;

    /// <summary>Maximum accepted external activation approval reference length in characters.</summary>
    public const int MaxApprovalRefLength = 128;

    private readonly List<CustomerRole> _roles;

    /// <summary>Opaque project record identifier.</summary>
    public Guid Id { get; }

    /// <summary>The owning tenant identifier.</summary>
    public TenantId Tenant { get; }

    /// <summary>The project/app identifier within the tenant.</summary>
    public AppId Project { get; }

    /// <summary>Human-readable project name.</summary>
    public string DisplayName { get; }

    /// <summary>The onboarding policy; always <see cref="CustomerOnboardingMode.InviteOnly"/>.</summary>
    public CustomerOnboardingMode OnboardingMode { get; }

    /// <summary>The current project lifecycle state.</summary>
    public CustomerProjectState State { get; }

    /// <summary>Whether external activation has been explicitly authorized. Always false by default.</summary>
    public bool ExternalActivationEnabled { get; }

    /// <summary>Explicit owner gate/approval reference when external activation is enabled; otherwise null.</summary>
    public string? ExternalActivationApprovalRef { get; }

    /// <summary>Explicit approver who enabled external activation; otherwise null.</summary>
    public string? ExternalActivatedBy { get; }

    /// <summary>Timestamp when external activation was enabled; otherwise null.</summary>
    public DateTimeOffset? ExternalActivatedAt { get; }

    /// <summary>The explicit actor who created the invite-only project.</summary>
    public string CreatedBy { get; }

    /// <summary>Explicit creation timestamp.</summary>
    public DateTimeOffset CreatedAt { get; }

    /// <summary>Timestamp of the most recent local activation; null while never activated.</summary>
    public DateTimeOffset? ActivatedAt { get; }

    /// <summary>Timestamp of the most recent suspension; null when not suspended.</summary>
    public DateTimeOffset? SuspendedAt { get; }

    /// <summary>Timestamp when archived; null unless <see cref="CustomerProjectState.Archived"/>.</summary>
    public DateTimeOffset? ArchivedAt { get; }

    /// <summary>All explicit role assignments for this project.</summary>
    public IReadOnlyList<CustomerRole> Roles => _roles;

    /// <summary>True while the project is in its initial inactive state.</summary>
    public bool IsInactive => State == CustomerProjectState.Inactive;

    /// <summary>True while the project is locally active.</summary>
    public bool IsActive => State == CustomerProjectState.Active;

    /// <summary>True while the project is suspended.</summary>
    public bool IsSuspended => State == CustomerProjectState.Suspended;

    /// <summary>True once the project has been archived.</summary>
    public bool IsArchived => State == CustomerProjectState.Archived;

    private CustomerProject(
        Guid id,
        TenantId tenant,
        AppId project,
        string displayName,
        CustomerOnboardingMode onboardingMode,
        CustomerProjectState state,
        bool externalActivationEnabled,
        string? externalActivationApprovalRef,
        string? externalActivatedBy,
        DateTimeOffset? externalActivatedAt,
        string createdBy,
        DateTimeOffset createdAt,
        DateTimeOffset? activatedAt,
        DateTimeOffset? suspendedAt,
        DateTimeOffset? archivedAt,
        List<CustomerRole> roles)
    {
        Id = id;
        Tenant = tenant;
        Project = project;
        DisplayName = displayName;
        OnboardingMode = onboardingMode;
        State = state;
        ExternalActivationEnabled = externalActivationEnabled;
        ExternalActivationApprovalRef = externalActivationApprovalRef;
        ExternalActivatedBy = externalActivatedBy;
        ExternalActivatedAt = externalActivatedAt;
        CreatedBy = createdBy;
        CreatedAt = createdAt;
        ActivatedAt = activatedAt;
        SuspendedAt = suspendedAt;
        ArchivedAt = archivedAt;
        _roles = roles;
    }

    /// <summary>
    /// Creates an invite-only customer project in the <see cref="CustomerProjectState.Inactive"/>
    /// state with external activation disabled by default.
    /// </summary>
    public static CustomerProject CreateInviteOnly(
        Guid id,
        TenantId tenant,
        AppId project,
        string? displayName,
        string? createdBy,
        DateTimeOffset createdAt)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("A customer project requires a non-empty identifier.", nameof(id));
        }

        IdentifierRules.RequireValid(tenant.Value, nameof(TenantId));
        IdentifierRules.RequireValid(project.Value, nameof(AppId));

        string validDisplayName = RequireBoundedText(displayName, MaxDisplayNameLength, nameof(displayName));
        string validCreator = CustomerRole.RequireActorId(createdBy, nameof(createdBy));

        if (createdAt == default)
        {
            throw new ArgumentException("Creation timestamp must be an explicit timestamp.", nameof(createdAt));
        }

        return new CustomerProject(
            id,
            tenant,
            project,
            validDisplayName,
            CustomerOnboardingMode.InviteOnly,
            CustomerProjectState.Inactive,
            externalActivationEnabled: false,
            externalActivationApprovalRef: null,
            externalActivatedBy: null,
            externalActivatedAt: null,
            validCreator,
            createdAt,
            activatedAt: null,
            suspendedAt: null,
            archivedAt: null,
            new List<CustomerRole>());
    }

    /// <summary>
    /// Issues an explicit role invitation for a member within this project.
    /// </summary>
    public CustomerProject InviteRole(
        Guid roleId,
        string? memberId,
        CustomerProjectRole role,
        string? invitedBy,
        DateTimeOffset invitedAt)
    {
        if (State is CustomerProjectState.Suspended or CustomerProjectState.Archived)
        {
            throw new InvalidOperationException($"Cannot invite roles while the project is {State}.");
        }

        if (invitedAt < CreatedAt)
        {
            throw new ArgumentException("Invitation timestamp cannot precede project creation.", nameof(invitedAt));
        }

        CustomerRole invitation = CustomerRole.Invite(roleId, Tenant, Project, memberId, role, invitedBy, invitedAt);

        if (_roles.Any(existing => existing.Id == invitation.Id))
        {
            throw new InvalidOperationException($"A role assignment with id '{invitation.Id}' already exists.");
        }

        if (_roles.Any(existing => !existing.IsRevoked && string.Equals(existing.MemberId, invitation.MemberId, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException($"Member '{invitation.MemberId}' already has an active or pending role in this project.");
        }

        var nextRoles = new List<CustomerRole>(_roles.Count + 1);
        nextRoles.AddRange(_roles);
        nextRoles.Add(invitation);

        return WithRoles(nextRoles);
    }

    /// <summary>
    /// Accepts a pending role invitation.
    /// </summary>
    public CustomerProject AcceptRole(Guid roleId, DateTimeOffset acceptedAt)
    {
        if (State is CustomerProjectState.Suspended or CustomerProjectState.Archived)
        {
            throw new InvalidOperationException($"Cannot accept roles while the project is {State}.");
        }

        return UpdateRole(roleId, role => role.Accept(acceptedAt));
    }

    /// <summary>
    /// Changes the explicit role of an existing non-revoked assignment.
    /// </summary>
    public CustomerProject ChangeRole(Guid roleId, CustomerProjectRole newRole, string? changedBy, DateTimeOffset changedAt)
    {
        if (State == CustomerProjectState.Archived)
        {
            throw new InvalidOperationException("Cannot change roles on an archived project.");
        }

        int index = FindRoleIndex(roleId);
        CustomerRole current = _roles[index];

        if (State == CustomerProjectState.Active
            && current.IsActive
            && current.Role == CustomerProjectRole.Owner
            && newRole != CustomerProjectRole.Owner
            && CountActiveOwnersExcluding(roleId) == 0)
        {
            throw new InvalidOperationException("An active project must retain at least one active owner role.");
        }

        CustomerRole updated = current.ChangeRole(newRole, changedBy, changedAt);
        return ReplaceRoleAt(index, updated);
    }

    /// <summary>
    /// Revokes an invited or active role assignment.
    /// </summary>
    public CustomerProject RevokeRole(Guid roleId, string? revokedBy, DateTimeOffset revokedAt)
    {
        if (State == CustomerProjectState.Archived)
        {
            throw new InvalidOperationException("Cannot revoke roles on an archived project.");
        }

        int index = FindRoleIndex(roleId);
        CustomerRole current = _roles[index];

        if (State == CustomerProjectState.Active
            && current.IsActive
            && current.Role == CustomerProjectRole.Owner
            && CountActiveOwnersExcluding(roleId) == 0)
        {
            throw new InvalidOperationException("An active project must retain at least one active owner role.");
        }

        CustomerRole updated = current.Revoke(revokedBy, revokedAt);
        return ReplaceRoleAt(index, updated);
    }

    /// <summary>
    /// Activates the project locally. Requires at least one active <see cref="CustomerProjectRole.Owner"/>
    /// role and never enables external activation.
    /// </summary>
    public CustomerProject Activate(string? activatedBy, DateTimeOffset activatedAt)
    {
        if (State is not (CustomerProjectState.Inactive or CustomerProjectState.Suspended))
        {
            throw new InvalidOperationException($"Cannot activate a project in state {State}.");
        }

        _ = CustomerRole.RequireActorId(activatedBy, nameof(activatedBy));

        if (activatedAt == default)
        {
            throw new ArgumentException("Activation timestamp must be an explicit timestamp.", nameof(activatedAt));
        }

        if (activatedAt < CreatedAt)
        {
            throw new ArgumentException("Activation timestamp cannot precede project creation.", nameof(activatedAt));
        }

        if (!_roles.Any(role => role.IsActive && role.Role == CustomerProjectRole.Owner))
        {
            throw new InvalidOperationException("Project activation requires at least one active Owner role.");
        }

        return new CustomerProject(
            Id,
            Tenant,
            Project,
            DisplayName,
            OnboardingMode,
            CustomerProjectState.Active,
            externalActivationEnabled: false,
            externalActivationApprovalRef: null,
            externalActivatedBy: null,
            externalActivatedAt: null,
            CreatedBy,
            CreatedAt,
            activatedAt,
            suspendedAt: null,
            ArchivedAt,
            new List<CustomerRole>(_roles));
    }

    /// <summary>
    /// Explicitly enables external activation for an active project given a non-empty owner approval reference.
    /// </summary>
    public CustomerProject EnableExternalActivation(string? approvalRef, string? approvedBy, DateTimeOffset approvedAt)
    {
        if (State != CustomerProjectState.Active)
        {
            throw new InvalidOperationException($"External activation requires an Active project, but state is {State}.");
        }

        if (ExternalActivationEnabled)
        {
            throw new InvalidOperationException("External activation is already enabled.");
        }

        string validApprovalRef = RequireBoundedText(approvalRef, MaxApprovalRefLength, nameof(approvalRef));
        string validApprover = CustomerRole.RequireActorId(approvedBy, nameof(approvedBy));

        if (approvedAt == default)
        {
            throw new ArgumentException("External activation timestamp must be an explicit timestamp.", nameof(approvedAt));
        }

        if (approvedAt < CreatedAt)
        {
            throw new ArgumentException("External activation timestamp cannot precede project creation.", nameof(approvedAt));
        }

        return new CustomerProject(
            Id,
            Tenant,
            Project,
            DisplayName,
            OnboardingMode,
            State,
            externalActivationEnabled: true,
            validApprovalRef,
            validApprover,
            approvedAt,
            CreatedBy,
            CreatedAt,
            ActivatedAt,
            SuspendedAt,
            ArchivedAt,
            new List<CustomerRole>(_roles));
    }

    /// <summary>
    /// Disables external activation on the project.
    /// </summary>
    public CustomerProject DisableExternalActivation(string? disabledBy, DateTimeOffset disabledAt)
    {
        if (!ExternalActivationEnabled)
        {
            throw new InvalidOperationException("External activation is already disabled.");
        }

        _ = CustomerRole.RequireActorId(disabledBy, nameof(disabledBy));

        if (disabledAt == default)
        {
            throw new ArgumentException("Disablement timestamp must be an explicit timestamp.", nameof(disabledAt));
        }

        return new CustomerProject(
            Id,
            Tenant,
            Project,
            DisplayName,
            OnboardingMode,
            State,
            externalActivationEnabled: false,
            externalActivationApprovalRef: null,
            externalActivatedBy: null,
            externalActivatedAt: null,
            CreatedBy,
            CreatedAt,
            ActivatedAt,
            SuspendedAt,
            ArchivedAt,
            new List<CustomerRole>(_roles));
    }

    /// <summary>
    /// Suspends an active project and disables any external activation.
    /// </summary>
    public CustomerProject Suspend(string? suspendedBy, DateTimeOffset suspendedAt)
    {
        if (State != CustomerProjectState.Active)
        {
            throw new InvalidOperationException($"Cannot suspend a project in state {State}.");
        }

        _ = CustomerRole.RequireActorId(suspendedBy, nameof(suspendedBy));

        if (suspendedAt == default)
        {
            throw new ArgumentException("Suspension timestamp must be an explicit timestamp.", nameof(suspendedAt));
        }

        if (suspendedAt < CreatedAt)
        {
            throw new ArgumentException("Suspension timestamp cannot precede project creation.", nameof(suspendedAt));
        }

        return new CustomerProject(
            Id,
            Tenant,
            Project,
            DisplayName,
            OnboardingMode,
            CustomerProjectState.Suspended,
            externalActivationEnabled: false,
            externalActivationApprovalRef: null,
            externalActivatedBy: null,
            externalActivatedAt: null,
            CreatedBy,
            CreatedAt,
            ActivatedAt,
            suspendedAt,
            ArchivedAt,
            new List<CustomerRole>(_roles));
    }

    /// <summary>
    /// Permanently archives the project and disables any external activation.
    /// </summary>
    public CustomerProject Archive(string? archivedBy, DateTimeOffset archivedAt)
    {
        if (State == CustomerProjectState.Archived)
        {
            throw new InvalidOperationException("The project is already archived.");
        }

        _ = CustomerRole.RequireActorId(archivedBy, nameof(archivedBy));

        if (archivedAt == default)
        {
            throw new ArgumentException("Archive timestamp must be an explicit timestamp.", nameof(archivedAt));
        }

        if (archivedAt < CreatedAt)
        {
            throw new ArgumentException("Archive timestamp cannot precede project creation.", nameof(archivedAt));
        }

        return new CustomerProject(
            Id,
            Tenant,
            Project,
            DisplayName,
            OnboardingMode,
            CustomerProjectState.Archived,
            externalActivationEnabled: false,
            externalActivationApprovalRef: null,
            externalActivatedBy: null,
            externalActivatedAt: null,
            CreatedBy,
            CreatedAt,
            ActivatedAt,
            SuspendedAt,
            archivedAt,
            new List<CustomerRole>(_roles));
    }

    private int FindRoleIndex(Guid roleId)
    {
        int index = _roles.FindIndex(role => role.Id == roleId);
        if (index < 0)
        {
            throw new InvalidOperationException($"Role assignment '{roleId}' was not found on project '{Project}'.");
        }

        return index;
    }

    private int CountActiveOwnersExcluding(Guid excludedRoleId) =>
        _roles.Count(role => role.Id != excludedRoleId && role.IsActive && role.Role == CustomerProjectRole.Owner);

    private CustomerProject UpdateRole(Guid roleId, Func<CustomerRole, CustomerRole> transform)
    {
        int index = FindRoleIndex(roleId);
        CustomerRole updated = transform(_roles[index]);
        return ReplaceRoleAt(index, updated);
    }

    private CustomerProject ReplaceRoleAt(int index, CustomerRole updated)
    {
        var nextRoles = new List<CustomerRole>(_roles);
        nextRoles[index] = updated;
        return WithRoles(nextRoles);
    }

    private CustomerProject WithRoles(List<CustomerRole> nextRoles) =>
        new(
            Id,
            Tenant,
            Project,
            DisplayName,
            OnboardingMode,
            State,
            ExternalActivationEnabled,
            ExternalActivationApprovalRef,
            ExternalActivatedBy,
            ExternalActivatedAt,
            CreatedBy,
            CreatedAt,
            ActivatedAt,
            SuspendedAt,
            ArchivedAt,
            nextRoles);

    private static string RequireBoundedText(string? value, int maxLength, string paramName)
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

        if (value.Length > maxLength)
        {
            throw new ArgumentException($"{paramName} must not exceed {maxLength} characters.", paramName);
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
    public override string ToString() =>
        $"{Tenant}/{Project} ({OnboardingMode}, {State}, externalActivation={ExternalActivationEnabled})";
}
