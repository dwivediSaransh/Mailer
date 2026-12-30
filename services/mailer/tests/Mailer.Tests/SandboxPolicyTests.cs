using System;
using System.Linq;
using Mailer.Application.Customers;
using Mailer.Application.Intake;
using Mailer.Domain.Customers;
using Mailer.Domain.Security;
using Mailer.Domain.Tenancy;
using Mailer.Domain.Usage;
using Xunit;

namespace Mailer.Tests;

public sealed class SandboxPolicyTests
{
    private const string ApprovedRecipient = "approved@example.com";
    private const string IntakeKey = "fixture-intake-1";
    private static readonly DateTimeOffset Start = new(2026, 12, 29, 18, 0, 0, TimeSpan.Zero);
    private static readonly Scope TrialScope = Scope.Create(TenantId.Create("fixture-customer"),
        AppId.Create("notifications"), StreamId.Create("trial"));

    [Fact]
    public void InactiveCustomerCanExerciseOnlySyntheticEventsWithATestKey()
    {
        var request = FakeAttempt(CreateProject(active: false));
        Assert.Equal(SandboxDecision.FakeEventsOnly, SandboxPolicy.Evaluate(request));
        Assert.Equal(SandboxDecision.InvalidRecipients, SandboxPolicy.Evaluate(request with
        {
            Recipients = new[] { "recipient@public-domain.com" }
        }));
        Assert.Equal(SandboxDecision.InvalidRecipients, SandboxPolicy.Evaluate(request with
        {
            Recipients = Enumerable.Repeat("recipient@example.invalid", RecipientValidator.MaxRecipientsPerRequest + 1).ToArray()
        }));
    }

    [Fact]
    public void TestKeyCannotUseAnApprovedLiveTrialAndLiveKeyCannotSimulate()
    {
        var live = LiveAttempt();
        var grant = NewGrant(live);
        var test = FakeAttempt(live.Project);

        Assert.Equal(SandboxDecision.WrongKeyPurpose, SandboxPolicy.Evaluate(live with { Key = test.Key }, grant, Quota(grant)));
        Assert.Equal(SandboxDecision.WrongKeyPurpose, SandboxPolicy.Evaluate(test with { Key = live.Key }, grant, Quota(grant)));
    }

    [Fact]
    public void LiveTrialRequiresCurrentBoundApprovalAndProjectActivation()
    {
        var live = LiveAttempt();
        var grant = NewGrant(live);
        var quota = Quota(grant);
        Assert.Equal(SandboxDecision.ApprovedLiveTrial, SandboxPolicy.Evaluate(live, grant, quota));
        Assert.Equal(SandboxDecision.TrialNotApproved, SandboxPolicy.Evaluate(live));
        Assert.Equal(SandboxDecision.TrialNotApproved, SandboxPolicy.Evaluate(live with { Now = grant.ExpiresAt }, grant, quota));
        Assert.Equal(SandboxDecision.TrialNotApproved, SandboxPolicy.Evaluate(live with { Now = grant.StartsAt.AddSeconds(-1) }, grant, quota));

        var otherGrant = NewGrant(live with { Key = NewKey(live.Project, SandboxKeyPurpose.LiveTrial) });
        Assert.Equal(SandboxDecision.TrialNotApproved, SandboxPolicy.Evaluate(live, otherGrant, Quota(otherGrant)));

        var disabledProject = CreateProject(active: true, external: false);
        var disabled = live with { Project = disabledProject, Key = NewKey(disabledProject, SandboxKeyPurpose.LiveTrial) };
        var disabledGrant = NewGrant(disabled);
        Assert.Equal(SandboxDecision.TrialNotApproved, SandboxPolicy.Evaluate(disabled, disabledGrant, Quota(disabledGrant)));
    }

    [Fact]
    public void ScopeAndCurrentCredentialStatusAreRequiredForAnyDecision()
    {
        var request = FakeAttempt(CreateProject(active: false));
        var foreign = Scope.Create(TenantId.Create("other-tenant"), TrialScope.App, TrialScope.Stream);
        Assert.Equal(SandboxDecision.InvalidContext, SandboxPolicy.Evaluate(request with { Scope = foreign }));
        Assert.Equal(SandboxDecision.InvalidContext, SandboxPolicy.Evaluate(request with { Project = CreateProject(active: false) }));

        var revoked = ApiCredential.Create(Guid.NewGuid(), TrialScope, "fixture-revoked-key", revokedAt: Start);
        Assert.Equal(SandboxDecision.InvalidContext, SandboxPolicy.Evaluate(request with
        {
            Key = request.Key with { Credential = revoked }
        }));
    }

    [Fact]
    public void TrialCannotSendToRecipientsOutsideTheManualList()
    {
        var request = LiveAttempt();
        var grant = NewGrant(request);
        Assert.Equal(SandboxDecision.RecipientNotApproved, SandboxPolicy.Evaluate(request with
        {
            Recipients = new[] { "other@example.com" }
        }, grant, Quota(grant)));
        Assert.Equal(SandboxDecision.InvalidRecipients, SandboxPolicy.Evaluate(request with
        {
            Recipients = new[] { "simulation@example.invalid" }
        }, grant, Quota(grant)));
    }

    [Fact]
    public void TrialRequiresFreshIntakeBoundReservationWithinTheExactGrantCap()
    {
        var request = LiveAttempt();
        var grant = NewGrant(request);
        var reservation = Quota(grant);
        Assert.Equal(SandboxDecision.ApprovedLiveTrial, SandboxPolicy.Evaluate(request, grant, reservation));
        Assert.Equal(SandboxDecision.TrialQuotaUnavailable, SandboxPolicy.Evaluate(request, grant));
        Assert.Equal(SandboxDecision.TrialQuotaUnavailable, SandboxPolicy.Evaluate(request with { IntakeKey = "another-intake" }, grant, reservation));
        Assert.Equal(SandboxDecision.TrialQuotaUnavailable, SandboxPolicy.Evaluate(request, grant, reservation with { ApprovalId = Guid.NewGuid() }));
        Assert.Equal(SandboxDecision.TrialQuotaUnavailable, SandboxPolicy.Evaluate(request, grant, reservation with
        {
            Quota = reservation.Quota with { UsedUnits = grant.TotalRecipientCap + 1 }
        }));
        Assert.Equal(SandboxDecision.TrialQuotaUnavailable, SandboxPolicy.Evaluate(request, grant, reservation with
        {
            Quota = reservation.Quota with { QuotaLimit = grant.TotalRecipientCap + 1 }
        }));
        Assert.Equal(SandboxDecision.TrialQuotaUnavailable, SandboxPolicy.Evaluate(request, grant, reservation with
        {
            Quota = reservation.Quota with { Decision = QuotaReservationDecision.Duplicate }
        }));
        Assert.Equal(SandboxDecision.TrialQuotaUnavailable, SandboxPolicy.Evaluate(request with
        {
            Recipients = new[] { ApprovedRecipient, ApprovedRecipient }
        }, grant, reservation));
    }

    private static SandboxAttempt FakeAttempt(CustomerProject project) => new(project, TrialScope,
        NewKey(project, SandboxKeyPurpose.FakeEvents), SandboxKeyPurpose.FakeEvents,
        new[] { "recipient@example.invalid" }, Start.AddHours(1));

    private static SandboxAttempt LiveAttempt()
    {
        var project = CreateProject(active: true);
        return new SandboxAttempt(project, TrialScope, NewKey(project, SandboxKeyPurpose.LiveTrial),
            SandboxKeyPurpose.LiveTrial, new[] { ApprovedRecipient }, Start.AddHours(1), IntakeKey);
    }

    private static SandboxTrialGrant NewGrant(SandboxAttempt request) => new(Guid.NewGuid(), request.Project.Id,
        request.Key.Credential.Id, request.Scope, "fixture-approver", Start, Start.AddHours(2), 3, new[] { ApprovedRecipient });

    private static SandboxKey NewKey(CustomerProject project, SandboxKeyPurpose purpose) => new(
        ApiCredential.Create(Guid.NewGuid(), TrialScope, "fixture-sandbox-key"), project.Id, purpose);

    private static SandboxTrialReservation Quota(SandboxTrialGrant grant) => new(grant.ApprovalId, grant.Scope,
        new QuotaReservationResult(Guid.NewGuid(), IntakeKey, 1, grant.TotalRecipientCap,
            grant.TotalRecipientCap, QuotaReservationDecision.Granted));

    private static CustomerProject CreateProject(bool active, bool external = true)
    {
        var ownerId = Guid.NewGuid();
        var project = CustomerProject.CreateInviteOnly(Guid.NewGuid(), TrialScope.Tenant, TrialScope.App, "Fixture", "ops", Start)
            .InviteRole(ownerId, "fixture-owner", CustomerProjectRole.Owner, "ops", Start)
            .AcceptRole(ownerId, Start.AddMinutes(1));
        if (!active)
            return project;

        var activated = project.Activate("ops", Start.AddMinutes(2));
        return external ? activated.EnableExternalActivation("fixture-approval", "ops", Start.AddMinutes(3)) : activated;
    }
}
