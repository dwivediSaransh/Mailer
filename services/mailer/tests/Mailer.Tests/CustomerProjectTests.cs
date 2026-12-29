using System;
using Mailer.Domain.Customers;
using Mailer.Domain.Tenancy;
using Xunit;

namespace Mailer.Tests;

public sealed class CustomerProjectTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 29, 10, 0, 0, TimeSpan.Zero);

    private static CustomerProject CreateSampleProject() =>
        CustomerProject.CreateInviteOnly(
            Guid.NewGuid(),
            TenantId.Create("synth-tenant-01"),
            AppId.Create("synth-project-01"),
            "Synthetic Onboarding Project",
            "ops-admin",
            BaseTime);

    [Fact]
    public void CreateInviteOnly_StartsInactive_InviteOnly_AndExternalActivationDisabled()
    {
        CustomerProject project = CreateSampleProject();

        Assert.Equal(CustomerOnboardingMode.InviteOnly, project.OnboardingMode);
        Assert.Equal(CustomerProjectState.Inactive, project.State);
        Assert.True(project.IsInactive);
        Assert.False(project.IsActive);
        Assert.False(project.ExternalActivationEnabled);
        Assert.Null(project.ExternalActivationApprovalRef);
        Assert.Null(project.ExternalActivatedBy);
        Assert.Null(project.ExternalActivatedAt);
        Assert.Empty(project.Roles);
    }

    [Fact]
    public void InviteAndAcceptRole_RequiresExplicitOwnerBeforeActivation_AndKeepsExternalActivationDisabled()
    {
        CustomerProject project = CreateSampleProject();
        Guid ownerRoleId = Guid.NewGuid();

        CustomerProject withInvite = project.InviteRole(
            ownerRoleId,
            "usr-owner-01",
            CustomerProjectRole.Owner,
            "ops-admin",
            BaseTime.AddMinutes(5));

        Assert.Single(withInvite.Roles);
        Assert.True(withInvite.Roles[0].IsInvited);
        Assert.False(withInvite.Roles[0].IsActive);

        // Pending invite is not enough to activate.
        Assert.Throws<InvalidOperationException>(() =>
            withInvite.Activate("ops-admin", BaseTime.AddMinutes(10)));

        CustomerProject withActiveOwner = withInvite.AcceptRole(ownerRoleId, BaseTime.AddMinutes(6));
        Assert.True(withActiveOwner.Roles[0].IsActive);
        Assert.Equal(BaseTime.AddMinutes(6), withActiveOwner.Roles[0].AcceptedAt);

        CustomerProject activeProject = withActiveOwner.Activate("ops-admin", BaseTime.AddMinutes(10));
        Assert.Equal(CustomerProjectState.Active, activeProject.State);
        Assert.True(activeProject.IsActive);
        Assert.Equal(BaseTime.AddMinutes(10), activeProject.ActivatedAt);

        // Local activation never enables external activation by default.
        Assert.False(activeProject.ExternalActivationEnabled);
        Assert.Null(activeProject.ExternalActivationApprovalRef);
    }

    [Fact]
    public void Activate_RejectsNonOwnerOnlyProjects()
    {
        CustomerProject project = CreateSampleProject();
        Guid devRoleId = Guid.NewGuid();

        CustomerProject readyDev = project
            .InviteRole(devRoleId, "usr-dev-01", CustomerProjectRole.Developer, "ops-admin", BaseTime.AddMinutes(1))
            .AcceptRole(devRoleId, BaseTime.AddMinutes(2));

        Assert.Throws<InvalidOperationException>(() =>
            readyDev.Activate("ops-admin", BaseTime.AddMinutes(3)));
    }

    [Fact]
    public void RoleLifecycle_RejectsImplicitOrUndefinedRoles_AndDuplicateMemberAssignments()
    {
        CustomerProject project = CreateSampleProject();

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            CustomerRole.Invite(
                Guid.NewGuid(),
                TenantId.Create("synth-tenant-01"),
                AppId.Create("synth-project-01"),
                "usr-01",
                (CustomerProjectRole)0,
                "ops-admin",
                BaseTime));

        Guid firstRoleId = Guid.NewGuid();
        CustomerProject invited = project.InviteRole(
            firstRoleId,
            "usr-01",
            CustomerProjectRole.Admin,
            "ops-admin",
            BaseTime.AddMinutes(1));

        // Duplicate active/pending assignment for same member is rejected.
        Assert.Throws<InvalidOperationException>(() =>
            invited.InviteRole(
                Guid.NewGuid(),
                "usr-01",
                CustomerProjectRole.Viewer,
                "ops-admin",
                BaseTime.AddMinutes(2)));

        // After revocation, member can be explicitly re-invited with a new assignment.
        CustomerProject revoked = invited.RevokeRole(firstRoleId, "ops-admin", BaseTime.AddMinutes(3));
        Assert.True(revoked.Roles[0].IsRevoked);

        CustomerProject reInvited = revoked.InviteRole(
            Guid.NewGuid(),
            "usr-01",
            CustomerProjectRole.Viewer,
            "ops-admin",
            BaseTime.AddMinutes(4));
        Assert.Equal(2, reInvited.Roles.Count);
        Assert.True(reInvited.Roles[1].IsInvited);
    }

    [Fact]
    public void ActiveProject_RetainsAtLeastOneActiveOwner()
    {
        Guid ownerRoleId = Guid.NewGuid();
        CustomerProject activeProject = CreateSampleProject()
            .InviteRole(ownerRoleId, "usr-owner-01", CustomerProjectRole.Owner, "ops-admin", BaseTime.AddMinutes(1))
            .AcceptRole(ownerRoleId, BaseTime.AddMinutes(2))
            .Activate("ops-admin", BaseTime.AddMinutes(3));

        Assert.Throws<InvalidOperationException>(() =>
            activeProject.RevokeRole(ownerRoleId, "ops-admin", BaseTime.AddMinutes(4)));

        Assert.Throws<InvalidOperationException>(() =>
            activeProject.ChangeRole(ownerRoleId, CustomerProjectRole.Admin, "ops-admin", BaseTime.AddMinutes(4)));
    }

    [Fact]
    public void ExternalActivation_RequiresActiveProjectAndExplicitApproval_AndClearsOnSuspendOrArchive()
    {
        Guid ownerRoleId = Guid.NewGuid();
        CustomerProject inactive = CreateSampleProject()
            .InviteRole(ownerRoleId, "usr-owner-01", CustomerProjectRole.Owner, "ops-admin", BaseTime.AddMinutes(1))
            .AcceptRole(ownerRoleId, BaseTime.AddMinutes(2));

        // Cannot enable external activation while inactive.
        Assert.Throws<InvalidOperationException>(() =>
            inactive.EnableExternalActivation("GATE-123", "owner-approver", BaseTime.AddMinutes(3)));

        CustomerProject active = inactive.Activate("ops-admin", BaseTime.AddMinutes(4));

        // Cannot enable without an explicit approval reference.
        Assert.ThrowsAny<ArgumentException>(() =>
            active.EnableExternalActivation(" ", "owner-approver", BaseTime.AddMinutes(5)));

        CustomerProject externallyEnabled = active.EnableExternalActivation("GATE-123", "owner-approver", BaseTime.AddMinutes(5));
        Assert.True(externallyEnabled.ExternalActivationEnabled);
        Assert.Equal("GATE-123", externallyEnabled.ExternalActivationApprovalRef);
        Assert.Equal("owner-approver", externallyEnabled.ExternalActivatedBy);

        CustomerProject suspended = externallyEnabled.Suspend("ops-admin", BaseTime.AddMinutes(6));
        Assert.True(suspended.IsSuspended);
        Assert.False(suspended.ExternalActivationEnabled);
        Assert.Null(suspended.ExternalActivationApprovalRef);

        // Archived projects are terminal for invites and activation.
        CustomerProject archived = suspended.Archive("ops-admin", BaseTime.AddMinutes(7));
        Assert.True(archived.IsArchived);
        Assert.Throws<InvalidOperationException>(() =>
            archived.InviteRole(Guid.NewGuid(), "usr-02", CustomerProjectRole.Viewer, "ops-admin", BaseTime.AddMinutes(8)));
        Assert.Throws<InvalidOperationException>(() =>
            archived.Activate("ops-admin", BaseTime.AddMinutes(9)));
    }
}
