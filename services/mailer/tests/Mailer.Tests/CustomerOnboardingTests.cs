using System;
using System.Threading.Tasks;
using Mailer.Application.Customers;
using Mailer.Domain.Customers;
using Mailer.Domain.Tenancy;
using Mailer.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for MLR-0195: customer onboarding state, six activation gates
/// (domain, domain control, intended use, contacts, risk class, terms), denial when
/// unapproved, and PostgreSQL persistence/constraint enforcement using the isolated fixture.
/// </summary>
public sealed class CustomerOnboardingTests : IClassFixture<IntakeMigrationFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 29, 13, 0, 0, TimeSpan.Zero);

    private readonly IntakeMigrationFixture _fixture;

    public CustomerOnboardingTests(IntakeMigrationFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await _fixture.ResetAsync();
        if (await _fixture.ScalarAsync<long>(
                "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name = 'mailer_customer_onboarding'") == 0)
        {
            await _fixture.ExecuteAsync(_fixture.ReadMigration("013_domain_challenge.sql"));
            await _fixture.ExecuteAsync(_fixture.ReadMigration("015_customers.sql"));
        }

        await _fixture.ExecuteAsync("TRUNCATE mailer_customer_onboarding, mailer_customer_roles, mailer_customer_projects;");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task PortalMembershipReportsOnlyOneCurrentRoleForTheSelectedStream()
    {
        var active = CreateReadyState(out var challenge).Activate("ops-approver", BaseTime.AddMinutes(30));
        var project = active.Project.InviteRole(Guid.NewGuid(), "pending-viewer", CustomerProjectRole.Viewer,
            "ops-admin", BaseTime.AddMinutes(31));
        await SaveVerificationAsync(challenge);
        await using (var writes = _fixture.CreateContext())
            await new CustomerStore(writes).SaveOnboardingAsync(project, ToRecord(active));

        var readConnection = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString)
        {
            Options = "-c default_transaction_read_only=on",
        }.ConnectionString;
        await using var reads = _fixture.CreateContext(readConnection);
        var store = new CustomerStore(reads);
        var stream = StreamId.Create("default");
        var selected = Scope.Create(project.Tenant, project.Project, stream);
        const string member = "usr-owner-01";
        Assert.Equal(new PortalCustomerMembership(CustomerProjectRole.Owner, false),
            await store.GetActivePortalMembershipAsync(selected, member));
        Assert.Null(await store.GetActivePortalMembershipAsync(selected, "pending-viewer"));
        Assert.Null(await store.GetActivePortalMembershipAsync(selected, "missing-member"));
        Assert.Null(await store.GetActivePortalMembershipAsync(
            Scope.Create(TenantId.Create("globex"), project.Project, stream), member));
        Assert.Null(await store.GetActivePortalMembershipAsync(
            Scope.Create(project.Tenant, AppId.Create("alerts"), stream), member));
        Assert.Null(await store.GetActivePortalMembershipAsync(
            Scope.Create(project.Tenant, project.Project, StreamId.Create("foreign-stream")), member));

        await _fixture.ExecuteAsync("""
            UPDATE mailer_customer_projects
            SET external_activation_enabled = true, external_activation_approval_ref = 'fixture-approval',
                external_activated_by = 'fixture-owner', external_activated_at = now();
            """);
        Assert.Equal(new PortalCustomerMembership(CustomerProjectRole.Owner, true),
            await store.GetActivePortalMembershipAsync(selected, member));

        await _fixture.ExecuteAsync("""
            UPDATE mailer_customer_projects
            SET project_state = 'Suspended', suspended_at = now(), external_activation_enabled = false,
                external_activation_approval_ref = NULL, external_activated_by = NULL, external_activated_at = NULL;
            """);
        Assert.Null(await store.GetActivePortalMembershipAsync(selected, member));
        await _fixture.ExecuteAsync("UPDATE mailer_customer_projects SET project_state = 'Inactive', suspended_at = NULL;");
        Assert.Null(await store.GetActivePortalMembershipAsync(selected, member));
        await _fixture.ExecuteAsync("UPDATE mailer_customer_projects SET project_state = 'Active';");

        await _fixture.ExecuteAsync("""
            INSERT INTO mailer_customer_roles
                (id, customer_project_id, tenant_id, project_id, member_id, role, status, invited_by, invited_at, accepted_at)
            SELECT '33000000-0000-4000-8000-000000000001', customer_project_id, tenant_id, project_id,
                   member_id, 'Admin', status, invited_by, invited_at, accepted_at
            FROM mailer_customer_roles WHERE member_id = 'usr-owner-01';
            """);
        Assert.Null(await store.GetActivePortalMembershipAsync(selected, member));
        await _fixture.ExecuteAsync("""
            DELETE FROM mailer_customer_roles WHERE id = '33000000-0000-4000-8000-000000000001';
            UPDATE mailer_customer_roles SET status = 'Revoked', revoked_by = 'fixture-admin', revoked_at = now()
            WHERE member_id = 'usr-owner-01';
            """);
        Assert.Null(await store.GetActivePortalMembershipAsync(selected, member));
    }

    [Fact]
    public async Task AllSixGatesApproved_WithActiveOwner_AllowsLocalActivation_AndPersists()
    {
        CustomerOnboardingState state = CreateReadyState(out DomainChallenge challenge);

        Assert.Equal(CustomerOnboardingStage.ReadyForReview, state.Stage);
        OnboardingReadinessResult readiness = state.EvaluateActivationReadiness();
        Assert.True(readiness.IsEligible);
        Assert.Empty(readiness.BlockingReasons);

        CustomerOnboardingState activated = state.Activate("ops-approver", BaseTime.AddMinutes(30));
        Assert.Equal(CustomerOnboardingStage.Activated, activated.Stage);
        Assert.Equal(CustomerProjectState.Active, activated.Project.State);
        Assert.False(activated.Project.ExternalActivationEnabled);

        CustomerStore store = NewStore();
        await SaveVerificationAsync(challenge);
        await store.SaveOnboardingAsync(activated.Project, ToRecord(activated));

        CustomerProject? loadedProject = await store.GetProjectAsync(activated.Project.Tenant, activated.Project.Project);
        StoredCustomerOnboarding? loadedOnboarding = await store.GetOnboardingByScopeAsync(activated.Project.Tenant, activated.Project.Project);

        Assert.NotNull(loadedProject);
        Assert.Equal(CustomerProjectState.Active, loadedProject!.State);
        Assert.False(loadedProject.ExternalActivationEnabled);
        Assert.Single(loadedProject.Roles);

        Assert.NotNull(loadedOnboarding);
        Assert.Equal("Activated", loadedOnboarding!.Stage);
        Assert.Equal("example.invalid", loadedOnboarding.DomainName);
        Assert.Equal("Approved", loadedOnboarding.DomainControlStatus);

        CustomerOnboardingState suspended = activated.Suspend("ops-approver", BaseTime.AddMinutes(31));
        await store.SaveOnboardingAsync(suspended.Project, ToRecord(suspended));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveOnboardingAsync(activated.Project, ToRecord(activated)));
        Assert.Equal(CustomerProjectState.Suspended,
            (await store.GetProjectAsync(activated.Project.Tenant, activated.Project.Project))?.State);
    }

    [Fact]
    public void MissingOrRejectedGate_BlocksActivation_WithExplicitReasons()
    {
        CustomerOnboardingState initial = CreateWithActiveOwner();

        // Pending all 6 gates cannot activate.
        OnboardingReadinessResult pending = initial.EvaluateActivationReadiness();
        Assert.False(pending.IsEligible);
        Assert.Equal(6, pending.BlockingReasons.Count);
        Assert.Throws<InvalidOperationException>(() => initial.Activate("ops-approver", BaseTime.AddMinutes(10)));

        // Approve 5 gates, reject terms -> still blocked and stage becomes Denied.
        CustomerOnboardingState rejectedTerms = initial
            .ReviewDomain("example.invalid", CustomerOnboardingGateStatus.Approved, "ops-reviewer", BaseTime.AddMinutes(5))
            .VerifyDomainControl(CreateVerifiedChallenge(initial.Project), "ops-reviewer", BaseTime.AddMinutes(6))
            .ReviewIntendedUse("Transactional receipts only", CustomerOnboardingGateStatus.Approved, "ops-reviewer", BaseTime.AddMinutes(7))
            .ReviewContacts("tech@example.invalid", "abuse@example.invalid", CustomerOnboardingGateStatus.Approved, "ops-reviewer", BaseTime.AddMinutes(8))
            .ReviewRisk(CustomerRiskClass.Low, CustomerOnboardingGateStatus.Approved, "risk-reviewer", BaseTime.AddMinutes(9))
            .ReviewTerms("beta-terms-v1", CustomerOnboardingGateStatus.Rejected, "legal-reviewer", BaseTime.AddMinutes(10), "Terms declined");

        Assert.Equal(CustomerOnboardingStage.Denied, rejectedTerms.Stage);
        Assert.Throws<InvalidOperationException>(() => rejectedTerms.Activate("ops-approver", BaseTime.AddMinutes(11)));
    }

    [Fact]
    public void ProhibitedRiskClass_And_ForeignDomainChallenge_AreRejected()
    {
        CustomerOnboardingState initial = CreateWithActiveOwner()
            .ReviewDomain("example.invalid", CustomerOnboardingGateStatus.Approved, "ops-reviewer", BaseTime.AddMinutes(2));

        Assert.Throws<InvalidOperationException>(() =>
            initial.ReviewRisk(CustomerRiskClass.Prohibited, CustomerOnboardingGateStatus.Approved, "risk-reviewer", BaseTime.AddMinutes(3)));

        DomainChallenge foreignChallenge = DomainChallenge.CreatePending(
                Guid.NewGuid(),
                Scope.Create(TenantId.Create("other-tenant"), AppId.Create("synth-project-01"), StreamId.Create("default")),
                "example.invalid",
                "tok_1234567890abcdef",
                BaseTime.AddMinutes(1))
            .MarkVerified(BaseTime.AddMinutes(2));

        Assert.Throws<InvalidOperationException>(() =>
            initial.VerifyDomainControl(foreignChallenge, "ops-reviewer", BaseTime.AddMinutes(3)));
    }

    [Fact]
    public void ChangingTheDomainInvalidatesThePreviousDomainProof()
    {
        CustomerOnboardingState ready = CreateReadyState(out DomainChallenge originalChallenge);
        CustomerOnboardingState sameDomain = ready.ReviewDomain(
            "EXAMPLE.INVALID", CustomerOnboardingGateStatus.Approved, "ops-reviewer", BaseTime.AddMinutes(11));
        Assert.Equal(originalChallenge.Id, sameDomain.DomainControlChallengeId);
        Assert.True(sameDomain.EvaluateActivationReadiness().IsEligible);

        CustomerOnboardingState changed = sameDomain.ReviewDomain(
            "new.example.invalid", CustomerOnboardingGateStatus.Approved, "ops-reviewer", BaseTime.AddMinutes(12));

        Assert.Equal(CustomerOnboardingStage.Draft, changed.Stage);
        Assert.Equal(CustomerOnboardingGateStatus.Pending, changed.DomainControlStatus);
        Assert.Null(changed.DomainControlChallengeId);
        Assert.Throws<InvalidOperationException>(() => changed.VerifyDomainControl(
            originalChallenge, "ops-reviewer", BaseTime.AddMinutes(13)));
        Assert.Throws<InvalidOperationException>(() => changed.Activate("ops-approver", BaseTime.AddMinutes(14)));

        DomainChallenge replacement = DomainChallenge.CreatePending(
            Guid.NewGuid(), originalChallenge.Scope, "new.example.invalid", "tok_replacement_abcdef", BaseTime.AddMinutes(13));
        CustomerOnboardingState pending = changed.VerifyDomainControl(replacement, "ops-reviewer", BaseTime.AddMinutes(14));
        Assert.False(pending.EvaluateActivationReadiness().IsEligible);
        Assert.True(pending.VerifyDomainControl(replacement.MarkVerified(BaseTime.AddMinutes(15)),
            "ops-reviewer", BaseTime.AddMinutes(15)).EvaluateActivationReadiness().IsEligible);
    }

    [Fact]
    public async Task PersistenceCheckConstraint_RejectsUnapprovedActivatedStage()
    {
        CustomerOnboardingState unapproved = CreateWithActiveOwner();
        CustomerStore store = NewStore();
        CustomerProject unverifiedProject = unapproved.Project.Activate("ops-approver", BaseTime.AddMinutes(10));
        StoredCustomerOnboarding forgedActivated = ToRecord(unapproved) with
        {
            Stage = "Activated"
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveOnboardingAsync(unverifiedProject, forgedActivated));
        Assert.Null(await store.GetProjectAsync(unverifiedProject.Tenant, unverifiedProject.Project));
        Assert.Null(await store.GetOnboardingByScopeAsync(unverifiedProject.Tenant, unverifiedProject.Project));
    }

    [Fact]
    public async Task PersistenceRequiresCurrentVerifiedProofForTheSameDomain()
    {
        CustomerOnboardingState ready = CreateReadyState(out DomainChallenge challenge);
        CustomerOnboardingState activated = ready.Activate("ops-approver", BaseTime.AddMinutes(30));
        CustomerStore store = NewStore();
        StoredCustomerOnboarding record = ToRecord(activated);
        CustomerOnboardingState draft = ready.ReviewDomain("draft.example.invalid",
            CustomerOnboardingGateStatus.Pending, "ops-reviewer", BaseTime.AddMinutes(11));
        await store.SaveOnboardingAsync(draft.Project, ToRecord(draft));

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveOnboardingAsync(activated.Project, record));
        Assert.Equal(CustomerProjectState.Inactive, (await store.GetProjectAsync(record.Tenant, record.Project))?.State);
        Assert.Equal("Draft", (await store.GetOnboardingByScopeAsync(record.Tenant, record.Project))?.Stage);

        await SaveVerificationAsync(challenge);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveOnboardingAsync(activated.Project, record with
        {
            DomainControlChallengeId = null
        }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveOnboardingAsync(activated.Project, record with
        {
            DomainName = "other.example.invalid"
        }));
        await store.SaveOnboardingAsync(activated.Project, record);
        Assert.Equal(CustomerProjectState.Active, (await store.GetProjectAsync(record.Tenant, record.Project))?.State);

        await using var context = _fixture.CreateContext();
        var domainStore = new DomainChallengeStore(context);
        await domainStore.UpdateAsync(challenge.MarkFailed(BaseTime.AddMinutes(31), "DNS proof was removed."));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveOnboardingAsync(activated.Project, record));
        CustomerOnboardingState suspended = activated.Suspend("ops-approver", BaseTime.AddMinutes(32));
        await store.SaveOnboardingAsync(suspended.Project, ToRecord(suspended));
        Assert.Equal(CustomerProjectState.Suspended, (await store.GetProjectAsync(record.Tenant, record.Project))?.State);
        Assert.Equal("Suspended", (await store.GetOnboardingByScopeAsync(record.Tenant, record.Project))?.Stage);
    }

    [Fact]
    public async Task ProjectAndOnboardingWritesRejectAMismatchedScopeAndPreserveTheOriginal()
    {
        CustomerOnboardingState state = CreateReadyState(out DomainChallenge challenge);
        CustomerProject project = state.Project;
        CustomerStore store = NewStore();
        await SaveVerificationAsync(challenge);

        TenantId foreignTenant = TenantId.Create("other-tenant");
        CustomerProject foreignProject = CustomerProject.CreateInviteOnly(
            project.Id, foreignTenant, project.Project, "Foreign project", "ops-admin", BaseTime);
        StoredCustomerOnboarding ownRecord = ToRecord(state);
        StoredCustomerOnboarding foreignRecord = ownRecord with
        {
            Tenant = foreignTenant,
            Stage = "Draft",
            DomainControlStatus = "Pending",
            DomainControlChallengeId = null,
            TermsVersion = "other-terms"
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveOnboardingAsync(project, foreignRecord));
        await store.SaveOnboardingAsync(project, ownRecord);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveOnboardingAsync(foreignProject, foreignRecord));

        Assert.Null(await store.GetOnboardingByScopeAsync(foreignTenant, project.Project));
        Assert.Equal(ownRecord.TermsVersion,
            (await store.GetOnboardingByScopeAsync(project.Tenant, project.Project))?.TermsVersion);
        CustomerProject? persisted = await store.GetProjectAsync(project.Tenant, project.Project);
        Assert.NotNull(persisted);
        Assert.Equal(project.DisplayName, persisted.DisplayName);
        Assert.Single(persisted.Roles);
    }

    private CustomerStore NewStore()
    {
        DbContextOptions<MailerDbContext> options = new DbContextOptionsBuilder<MailerDbContext>()
            .UseNpgsql(_fixture.ConnectionString)
            .Options;
        return new CustomerStore(new MailerDbContext(options));
    }

    private static CustomerOnboardingState CreateWithActiveOwner()
    {
        Guid ownerRoleId = Guid.NewGuid();
        CustomerProject project = CustomerProject.CreateInviteOnly(
                Guid.NewGuid(),
                TenantId.Create("synth-tenant-01"),
                AppId.Create("synth-project-01"),
                "Synthetic Beta Customer",
                "ops-admin",
                BaseTime)
            .InviteRole(ownerRoleId, "usr-owner-01", CustomerProjectRole.Owner, "ops-admin", BaseTime.AddMinutes(1))
            .AcceptRole(ownerRoleId, BaseTime.AddMinutes(2));

        return CustomerOnboardingState.Start(project, "ops-admin", BaseTime.AddMinutes(3));
    }

    private async Task SaveVerificationAsync(DomainChallenge challenge)
    {
        await _fixture.ExecuteAsync("""
            INSERT INTO mailer_tenants (tenant_id, created_at) VALUES ('synth-tenant-01', now());
            INSERT INTO mailer_applications (tenant_id, app_id, created_at)
            VALUES ('synth-tenant-01', 'synth-project-01', now());
            INSERT INTO mailer_streams (tenant_id, app_id, stream_id, created_at)
            VALUES ('synth-tenant-01', 'synth-project-01', 'default', now());
            """);
        await using var context = _fixture.CreateContext();
        var store = new DomainChallengeStore(context);
        await store.CreateAsync(challenge);
    }

    private static CustomerOnboardingState CreateReadyState(out DomainChallenge challenge)
    {
        CustomerOnboardingState state = CreateWithActiveOwner();
        challenge = CreateVerifiedChallenge(state.Project);

        return state
            .ReviewDomain("example.invalid", CustomerOnboardingGateStatus.Approved, "ops-reviewer", BaseTime.AddMinutes(5))
            .VerifyDomainControl(challenge, "ops-reviewer", BaseTime.AddMinutes(6))
            .ReviewIntendedUse("Transactional account notifications", CustomerOnboardingGateStatus.Approved, "ops-reviewer", BaseTime.AddMinutes(7))
            .ReviewContacts("tech@example.invalid", "abuse@example.invalid", CustomerOnboardingGateStatus.Approved, "ops-reviewer", BaseTime.AddMinutes(8))
            .ReviewRisk(CustomerRiskClass.Standard, CustomerOnboardingGateStatus.Approved, "risk-reviewer", BaseTime.AddMinutes(9))
            .ReviewTerms("beta-terms-v1", CustomerOnboardingGateStatus.Approved, "legal-reviewer", BaseTime.AddMinutes(10));
    }

    private static DomainChallenge CreateVerifiedChallenge(CustomerProject project) =>
        DomainChallenge.CreatePending(
                Guid.NewGuid(),
                Scope.Create(project.Tenant, project.Project, StreamId.Create("default")),
                "example.invalid",
                "tok_1234567890abcdef",
                BaseTime.AddMinutes(1))
            .MarkVerified(BaseTime.AddMinutes(4));

    private static StoredCustomerOnboarding ToRecord(CustomerOnboardingState state) =>
        new(
            state.Project.Id,
            state.Project.Tenant,
            state.Project.Project,
            state.Stage.ToString(),
            state.DomainName,
            state.DomainStatus.ToString(),
            state.DomainControlStatus.ToString(),
            state.DomainControlChallengeId,
            state.IntendedUse,
            state.IntendedUseStatus.ToString(),
            state.TechnicalContactEmail,
            state.AbuseContactEmail,
            state.ContactsStatus.ToString(),
            state.RiskClass.ToString(),
            state.RiskStatus.ToString(),
            state.TermsVersion,
            state.TermsStatus.ToString(),
            state.DenialReason,
            state.UpdatedBy,
            state.UpdatedAt);
}
