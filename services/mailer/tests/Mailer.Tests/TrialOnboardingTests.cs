using System;
using System.Text.Json;
using Mailer.Application.Customers;
using Mailer.Domain.Customers;
using Mailer.Domain.Tenancy;
using Xunit;

namespace Mailer.Tests;

public sealed class TrialOnboardingTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 29, 18, 0, 0, TimeSpan.Zero);
    private static readonly Scope Scope = Scope.Create(TenantId.Create("fixture-customer"),
        AppId.Create("notifications"), StreamId.Create("trial"));
    private const string Recipient = "approved@example.com";

    [Fact]
    public void InvitationAndManualApprovalDoNotActivateTheProjectOrTrial()
    {
        var project = NewProject();
        var invited = Invite(project);
        Assert.Equal(TrialStage.Invited, invited.GetStage(Start));
        Assert.Null(invited.ResolveLiveGrant(project, Start));
        Assert.Throws<InvalidOperationException>(() => invited.Activate(project, Start.AddMinutes(6)));

        var grant = Grant(project);
        var approved = invited.Approve(grant, Start.AddMinutes(6));
        Assert.Equal(TrialStage.Approved, approved.GetStage(Start.AddMinutes(7)));
        Assert.Null(approved.ResolveLiveGrant(project, Start.AddMinutes(7)));
        Assert.Throws<InvalidOperationException>(() => approved.Activate(project, Start.AddMinutes(7)));

        var authorizedProject = AllowExternal(project);
        Assert.Throws<InvalidOperationException>(() => approved.Activate(authorizedProject, Start.AddMinutes(6)));
        var trial = approved.Activate(authorizedProject, Start.AddMinutes(8));
        var liveGrant = Assert.IsType<SandboxTrialGrant>(trial.ResolveLiveGrant(authorizedProject, Start.AddMinutes(8)));
        Assert.Equal(TrialStage.Active, trial.GetStage(Start.AddMinutes(8)));
        Assert.Same(grant, liveGrant);
        Assert.Equal(4, liveGrant.TotalRecipientCap);
        Assert.Equal(Scope, liveGrant.Scope);
        Assert.Throws<InvalidOperationException>(() => trial.Activate(authorizedProject, Start.AddMinutes(9)));
    }

    [Fact]
    public void ApprovalCannotChangeTheInvitedProjectOrStreamOrUseAnExpiredInvitation()
    {
        var project = NewProject();
        var invited = Invite(project);
        var otherScope = Mailer.Domain.Tenancy.Scope.Create(Scope.Tenant, Scope.App, StreamId.Create("other-stream"));

        Assert.Throws<InvalidOperationException>(() => invited.Approve(Grant(NewProject()), Start.AddMinutes(6)));
        Assert.Throws<InvalidOperationException>(() => invited.Approve(Grant(project, otherScope), Start.AddMinutes(6)));
        Assert.Throws<InvalidOperationException>(() => invited.Approve(Grant(project), invited.InvitationExpiresAt));
        var approved = invited.Approve(Grant(project), Start.AddMinutes(6));
        Assert.Throws<InvalidOperationException>(() => approved.Approve(Grant(project), Start.AddMinutes(5)));
        Assert.Equal(TrialStage.Expired, invited.GetStage(invited.InvitationExpiresAt));
        Assert.Null(approved.ResolveLiveGrant(AllowExternal(NewProject()), Start.AddMinutes(7)));
    }

    [Fact]
    public void CurrentProductGateClosureAndTrialExpiryRevokeTheGrant()
    {
        var project = AllowExternal(NewProject());
        var grant = Grant(project);
        var trial = Invite(project).Approve(grant, Start.AddMinutes(6)).Activate(project, Start.AddMinutes(8));
        var closedAt = Start.AddMinutes(10);
        var closed = trial.Close(closedAt);

        Assert.Null(trial.ResolveLiveGrant(project, Start.AddMinutes(7)));
        Assert.Null(trial.ResolveLiveGrant(project.DisableExternalActivation("ops", closedAt), closedAt));
        Assert.Null(trial.ResolveLiveGrant(project.Suspend("ops", closedAt), closedAt));
        Assert.Null(trial.ResolveLiveGrant(project, grant.ExpiresAt));
        Assert.Equal(TrialStage.Expired, trial.GetStage(grant.ExpiresAt));
        Assert.Equal(TrialStage.Closed, closed.GetStage(closedAt));
        Assert.Null(closed.ResolveLiveGrant(project, closedAt));
        Assert.Same(closed, closed.Close(closedAt.AddMinutes(1)));
    }

    [Fact]
    public void FunnelAggregatesOnlyCountsAndDeduplicatesHistoricalSnapshots()
    {
        var project = AllowExternal(NewProject());
        var invited = Invite(project);
        var approved = invited.Approve(Grant(project), Start.AddMinutes(6));
        var active = approved.Activate(project, Start.AddMinutes(8));
        var closed = active.Close(Start.AddMinutes(10));
        var expired = TrialOnboarding.Invite(NewProject(), Scope, "fixture-operator", Start, Start.AddMinutes(9));

        TrialOnboarding[] history = [invited, approved, approved, active, closed, expired];
        var atSevenMinutes = TrialOnboarding.CountFunnel(history, Start.AddMinutes(7));
        Assert.Equal(new TrialFunnelCounts(2, 1, 0, 0, 0), atSevenMinutes);
        var counts = TrialOnboarding.CountFunnel(history, Start.AddMinutes(10));
        Assert.Equal(new TrialFunnelCounts(2, 1, 1, 1, 1), counts);
        var json = JsonSerializer.Serialize(counts);
        Assert.DoesNotContain(Recipient, json, StringComparison.Ordinal);
        Assert.DoesNotContain(Scope.Tenant.Value, json, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-operator", json, StringComparison.Ordinal);
    }

    private static TrialOnboarding Invite(CustomerProject project) =>
        TrialOnboarding.Invite(project, Scope, "fixture-operator", Start, Start.AddHours(1));

    private static SandboxTrialGrant Grant(CustomerProject project, Scope? scope = null) => new(
        Guid.NewGuid(), project.Id, Guid.NewGuid(), scope ?? Scope, "fixture-approver", Start.AddMinutes(5),
        Start.AddHours(2), 4, new[] { Recipient });

    private static CustomerProject AllowExternal(CustomerProject project) =>
        project.EnableExternalActivation("fixture-approval", "ops", Start.AddMinutes(7));

    private static CustomerProject NewProject()
    {
        var owner = Guid.NewGuid();
        return CustomerProject.CreateInviteOnly(Guid.NewGuid(), Scope.Tenant, Scope.App, "Fixture trial", "ops", Start)
            .InviteRole(owner, "fixture-owner", CustomerProjectRole.Owner, "ops", Start)
            .AcceptRole(owner, Start.AddMinutes(1))
            .Activate("ops", Start.AddMinutes(2));
    }
}
