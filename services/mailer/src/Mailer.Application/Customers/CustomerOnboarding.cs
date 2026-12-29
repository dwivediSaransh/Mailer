using System;
using System.Collections.Generic;
using System.Linq;
using Mailer.Domain.Customers;
using Mailer.Domain.Tenancy;

namespace Mailer.Application.Customers;

/// <summary>
/// Approval status for an individual customer onboarding gate.
/// </summary>
public enum CustomerOnboardingGateStatus
{
    Pending = 0,
    Approved = 1,
    Rejected = 2
}

/// <summary>
/// Risk classification assigned during customer onboarding review.
/// Only <see cref="Low"/>, <see cref="Standard"/>, and <see cref="Elevated"/> are eligible for activation.
/// </summary>
public enum CustomerRiskClass
{
    Unspecified = 0,
    Low = 1,
    Standard = 2,
    Elevated = 3,
    Prohibited = 4
}

/// <summary>
/// Overall onboarding lifecycle stage for an invite-only customer project.
/// </summary>
public enum CustomerOnboardingStage
{
    Draft = 0,
    ReadyForReview = 1,
    Activated = 2,
    Denied = 3,
    Suspended = 4
}

/// <summary>
/// Result of evaluating whether a customer onboarding record satisfies all activation gates.
/// </summary>
public sealed record OnboardingReadinessResult(
    bool IsEligible,
    IReadOnlyList<string> BlockingReasons);

/// <summary>
/// Immutable application-layer onboarding state wrapping a <see cref="CustomerProject"/> and the
/// six required activation gates: domain, domain control, intended use, contacts, risk class, and terms.
/// Unapproved or incomplete onboarding can never activate.
/// </summary>
public sealed class CustomerOnboardingState
{
    public const int MaxDomainLength = 253;
    public const int MaxIntendedUseLength = 512;
    public const int MaxContactEmailLength = 254;
    public const int MaxTermsVersionLength = 64;
    public const int MaxDenialReasonLength = 512;

    public CustomerProject Project { get; }
    public CustomerOnboardingStage Stage { get; }

    public string? DomainName { get; }
    public CustomerOnboardingGateStatus DomainStatus { get; }

    public CustomerOnboardingGateStatus DomainControlStatus { get; }
    public Guid? DomainControlChallengeId { get; }

    public string? IntendedUse { get; }
    public CustomerOnboardingGateStatus IntendedUseStatus { get; }

    public string? TechnicalContactEmail { get; }
    public string? AbuseContactEmail { get; }
    public CustomerOnboardingGateStatus ContactsStatus { get; }

    public CustomerRiskClass RiskClass { get; }
    public CustomerOnboardingGateStatus RiskStatus { get; }

    public string? TermsVersion { get; }
    public CustomerOnboardingGateStatus TermsStatus { get; }

    public string? DenialReason { get; }
    public string UpdatedBy { get; }
    public DateTimeOffset UpdatedAt { get; }

    private CustomerOnboardingState(
        CustomerProject project,
        CustomerOnboardingStage stage,
        string? domainName,
        CustomerOnboardingGateStatus domainStatus,
        CustomerOnboardingGateStatus domainControlStatus,
        Guid? domainControlChallengeId,
        string? intendedUse,
        CustomerOnboardingGateStatus intendedUseStatus,
        string? technicalContactEmail,
        string? abuseContactEmail,
        CustomerOnboardingGateStatus contactsStatus,
        CustomerRiskClass riskClass,
        CustomerOnboardingGateStatus riskStatus,
        string? termsVersion,
        CustomerOnboardingGateStatus termsStatus,
        string? denialReason,
        string updatedBy,
        DateTimeOffset updatedAt)
    {
        Project = project;
        Stage = stage;
        DomainName = domainName;
        DomainStatus = domainStatus;
        DomainControlStatus = domainControlStatus;
        DomainControlChallengeId = domainControlChallengeId;
        IntendedUse = intendedUse;
        IntendedUseStatus = intendedUseStatus;
        TechnicalContactEmail = technicalContactEmail;
        AbuseContactEmail = abuseContactEmail;
        ContactsStatus = contactsStatus;
        RiskClass = riskClass;
        RiskStatus = riskStatus;
        TermsVersion = termsVersion;
        TermsStatus = termsStatus;
        DenialReason = denialReason;
        UpdatedBy = updatedBy;
        UpdatedAt = updatedAt;
    }

    /// <summary>
    /// Creates an initial <see cref="CustomerOnboardingStage.Draft"/> onboarding state for an
    /// inactive invite-only <see cref="CustomerProject"/> with all six gates pending.
    /// </summary>
    public static CustomerOnboardingState Start(
        CustomerProject project,
        string? startedBy,
        DateTimeOffset startedAt)
    {
        ArgumentNullException.ThrowIfNull(project);

        if (project.OnboardingMode != CustomerOnboardingMode.InviteOnly)
        {
            throw new InvalidOperationException("Only invite-only customer onboarding is supported.");
        }

        if (!project.IsInactive)
        {
            throw new InvalidOperationException($"Onboarding must start from an Inactive project, but state is {project.State}.");
        }

        if (project.ExternalActivationEnabled)
        {
            throw new InvalidOperationException("External activation must be disabled by default when starting onboarding.");
        }

        string actor = RequireActor(startedBy, nameof(startedBy));
        RequireTimestamp(startedAt, nameof(startedAt));

        return new CustomerOnboardingState(
            project,
            CustomerOnboardingStage.Draft,
            domainName: null,
            CustomerOnboardingGateStatus.Pending,
            CustomerOnboardingGateStatus.Pending,
            domainControlChallengeId: null,
            intendedUse: null,
            CustomerOnboardingGateStatus.Pending,
            technicalContactEmail: null,
            abuseContactEmail: null,
            CustomerOnboardingGateStatus.Pending,
            CustomerRiskClass.Unspecified,
            CustomerOnboardingGateStatus.Pending,
            termsVersion: null,
            CustomerOnboardingGateStatus.Pending,
            denialReason: null,
            actor,
            startedAt);
    }

    /// <summary>
    /// Reconstitutes an onboarding state from persisted values.
    /// </summary>
    public static CustomerOnboardingState Reconstitute(
        CustomerProject project,
        CustomerOnboardingStage stage,
        string? domainName,
        CustomerOnboardingGateStatus domainStatus,
        CustomerOnboardingGateStatus domainControlStatus,
        Guid? domainControlChallengeId,
        string? intendedUse,
        CustomerOnboardingGateStatus intendedUseStatus,
        string? technicalContactEmail,
        string? abuseContactEmail,
        CustomerOnboardingGateStatus contactsStatus,
        CustomerRiskClass riskClass,
        CustomerOnboardingGateStatus riskStatus,
        string? termsVersion,
        CustomerOnboardingGateStatus termsStatus,
        string? denialReason,
        string updatedBy,
        DateTimeOffset updatedAt)
    {
        ArgumentNullException.ThrowIfNull(project);
        string actor = RequireActor(updatedBy, nameof(updatedBy));
        RequireTimestamp(updatedAt, nameof(updatedAt));

        var state = new CustomerOnboardingState(
            project,
            stage,
            domainName,
            domainStatus,
            domainControlStatus,
            domainControlChallengeId,
            intendedUse,
            intendedUseStatus,
            technicalContactEmail,
            abuseContactEmail,
            contactsStatus,
            riskClass,
            riskStatus,
            termsVersion,
            termsStatus,
            denialReason,
            actor,
            updatedAt);

        if (stage == CustomerOnboardingStage.Activated)
        {
            OnboardingReadinessResult readiness = state.EvaluateActivationReadiness();
            if (!readiness.IsEligible)
            {
                throw new InvalidOperationException(
                    $"Cannot reconstitute an Activated onboarding state with unmet gates: {string.Join("; ", readiness.BlockingReasons)}");
            }
        }

        return state;
    }

    /// <summary>
    /// Updates the project aggregate (e.g. after inviting or accepting an explicit Owner role).
    /// </summary>
    public CustomerOnboardingState WithProject(
        CustomerProject project,
        string? updatedBy,
        DateTimeOffset updatedAt)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (project.Id != Project.Id || project.Tenant != Project.Tenant || project.Project != Project.Project)
        {
            throw new InvalidOperationException("Updated project identity does not match onboarding record.");
        }

        string actor = RequireActor(updatedBy, nameof(updatedBy));
        RequireTimestamp(updatedAt, nameof(updatedAt));

        return CopyWith(project: project, updatedBy: actor, updatedAt: updatedAt).RecomputeStage();
    }

    /// <summary>
    /// Records the customer's onboarding domain gate decision.
    /// </summary>
    public CustomerOnboardingState ReviewDomain(
        string? domainName,
        CustomerOnboardingGateStatus status,
        string? reviewedBy,
        DateTimeOffset reviewedAt,
        string? denialReason = null)
    {
        EnsureMutable();
        string normalizedDomain = NormalizeDomain(domainName);
        string actor = RequireActor(reviewedBy, nameof(reviewedBy));
        RequireTimestamp(reviewedAt, nameof(reviewedAt));

        string? nextDenial = status == CustomerOnboardingGateStatus.Rejected
            ? RequireReason(denialReason ?? "Domain gate rejected.", nameof(denialReason))
            : DenialReason;

        return CopyWith(
            domainName: normalizedDomain,
            domainStatus: status,
            denialReason: nextDenial,
            updatedBy: actor,
            updatedAt: reviewedAt).RecomputeStage();
    }

    /// <summary>
    /// Verifies domain control using a verified <see cref="DomainChallenge"/> belonging to the same
    /// tenant and project and matching the onboarded domain.
    /// </summary>
    public CustomerOnboardingState VerifyDomainControl(
        DomainChallenge challenge,
        string? verifiedBy,
        DateTimeOffset verifiedAt)
    {
        ArgumentNullException.ThrowIfNull(challenge);
        EnsureMutable();
        string actor = RequireActor(verifiedBy, nameof(verifiedBy));
        RequireTimestamp(verifiedAt, nameof(verifiedAt));

        if (challenge.Scope.Tenant != Project.Tenant || challenge.Scope.App != Project.Project)
        {
            throw new InvalidOperationException("Domain challenge belongs to a different tenant or project.");
        }

        if (string.IsNullOrEmpty(DomainName)
            || !string.Equals(challenge.Domain, DomainName, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Domain challenge does not match the customer onboarding domain.");
        }

        CustomerOnboardingGateStatus controlStatus = challenge.Status switch
        {
            DomainVerificationStatus.Verified => CustomerOnboardingGateStatus.Approved,
            DomainVerificationStatus.Failed => CustomerOnboardingGateStatus.Rejected,
            _ => CustomerOnboardingGateStatus.Pending
        };

        string? nextDenial = controlStatus == CustomerOnboardingGateStatus.Rejected
            ? RequireReason(challenge.FailureReason ?? "Domain control verification failed.", nameof(challenge))
            : DenialReason;

        return CopyWith(
            domainControlStatus: controlStatus,
            domainControlChallengeId: challenge.Id,
            denialReason: nextDenial,
            updatedBy: actor,
            updatedAt: verifiedAt).RecomputeStage();
    }

    /// <summary>
    /// Records the domain control gate status directly (e.g. pending/approved/rejected by control review).
    /// </summary>
    public CustomerOnboardingState ReviewDomainControl(
        CustomerOnboardingGateStatus status,
        Guid? challengeId,
        string? reviewedBy,
        DateTimeOffset reviewedAt,
        string? denialReason = null)
    {
        EnsureMutable();
        string actor = RequireActor(reviewedBy, nameof(reviewedBy));
        RequireTimestamp(reviewedAt, nameof(reviewedAt));

        if (status == CustomerOnboardingGateStatus.Approved && (challengeId is null || challengeId == Guid.Empty))
        {
            throw new ArgumentException("Approved domain control requires a non-empty challenge identifier.", nameof(challengeId));
        }

        string? nextDenial = status == CustomerOnboardingGateStatus.Rejected
            ? RequireReason(denialReason ?? "Domain control gate rejected.", nameof(denialReason))
            : DenialReason;

        return CopyWith(
            domainControlStatus: status,
            domainControlChallengeId: challengeId,
            denialReason: nextDenial,
            updatedBy: actor,
            updatedAt: reviewedAt).RecomputeStage();
    }

    /// <summary>
    /// Records the intended use gate decision.
    /// </summary>
    public CustomerOnboardingState ReviewIntendedUse(
        string? intendedUse,
        CustomerOnboardingGateStatus status,
        string? reviewedBy,
        DateTimeOffset reviewedAt,
        string? denialReason = null)
    {
        EnsureMutable();
        string validUse = RequireBoundedText(intendedUse, MaxIntendedUseLength, nameof(intendedUse));
        string actor = RequireActor(reviewedBy, nameof(reviewedBy));
        RequireTimestamp(reviewedAt, nameof(reviewedAt));

        string? nextDenial = status == CustomerOnboardingGateStatus.Rejected
            ? RequireReason(denialReason ?? "Intended use gate rejected.", nameof(denialReason))
            : DenialReason;

        return CopyWith(
            intendedUse: validUse,
            intendedUseStatus: status,
            denialReason: nextDenial,
            updatedBy: actor,
            updatedAt: reviewedAt).RecomputeStage();
    }

    /// <summary>
    /// Records the technical and abuse contacts gate decision.
    /// </summary>
    public CustomerOnboardingState ReviewContacts(
        string? technicalContactEmail,
        string? abuseContactEmail,
        CustomerOnboardingGateStatus status,
        string? reviewedBy,
        DateTimeOffset reviewedAt,
        string? denialReason = null)
    {
        EnsureMutable();
        string tech = NormalizeEmail(technicalContactEmail, nameof(technicalContactEmail));
        string abuse = NormalizeEmail(abuseContactEmail, nameof(abuseContactEmail));
        string actor = RequireActor(reviewedBy, nameof(reviewedBy));
        RequireTimestamp(reviewedAt, nameof(reviewedAt));

        string? nextDenial = status == CustomerOnboardingGateStatus.Rejected
            ? RequireReason(denialReason ?? "Contacts gate rejected.", nameof(denialReason))
            : DenialReason;

        return CopyWith(
            technicalContactEmail: tech,
            abuseContactEmail: abuse,
            contactsStatus: status,
            denialReason: nextDenial,
            updatedBy: actor,
            updatedAt: reviewedAt).RecomputeStage();
    }

    /// <summary>
    /// Records the risk classification and risk gate decision.
    /// </summary>
    public CustomerOnboardingState ReviewRisk(
        CustomerRiskClass riskClass,
        CustomerOnboardingGateStatus status,
        string? reviewedBy,
        DateTimeOffset reviewedAt,
        string? denialReason = null)
    {
        EnsureMutable();
        if (!Enum.IsDefined(riskClass) || riskClass == CustomerRiskClass.Unspecified)
        {
            throw new ArgumentOutOfRangeException(nameof(riskClass), riskClass, "Risk class must be explicitly specified.");
        }

        if (riskClass == CustomerRiskClass.Prohibited && status == CustomerOnboardingGateStatus.Approved)
        {
            throw new InvalidOperationException("A Prohibited risk class cannot be approved for activation.");
        }

        string actor = RequireActor(reviewedBy, nameof(reviewedBy));
        RequireTimestamp(reviewedAt, nameof(reviewedAt));

        string? nextDenial = status == CustomerOnboardingGateStatus.Rejected
            ? RequireReason(denialReason ?? "Risk gate rejected.", nameof(denialReason))
            : DenialReason;

        return CopyWith(
            riskClass: riskClass,
            riskStatus: status,
            denialReason: nextDenial,
            updatedBy: actor,
            updatedAt: reviewedAt).RecomputeStage();
    }

    /// <summary>
    /// Records terms acceptance and terms gate decision.
    /// </summary>
    public CustomerOnboardingState ReviewTerms(
        string? termsVersion,
        CustomerOnboardingGateStatus status,
        string? reviewedBy,
        DateTimeOffset reviewedAt,
        string? denialReason = null)
    {
        EnsureMutable();
        string version = RequireBoundedText(termsVersion, MaxTermsVersionLength, nameof(termsVersion));
        string actor = RequireActor(reviewedBy, nameof(reviewedBy));
        RequireTimestamp(reviewedAt, nameof(reviewedAt));

        string? nextDenial = status == CustomerOnboardingGateStatus.Rejected
            ? RequireReason(denialReason ?? "Terms gate rejected.", nameof(denialReason))
            : DenialReason;

        return CopyWith(
            termsVersion: version,
            termsStatus: status,
            denialReason: nextDenial,
            updatedBy: actor,
            updatedAt: reviewedAt).RecomputeStage();
    }

    /// <summary>
    /// Evaluates all six onboarding gates plus invite-only project and owner-role requirements.
    /// </summary>
    public OnboardingReadinessResult EvaluateActivationReadiness()
    {
        var reasons = new List<string>();

        if (Project.OnboardingMode != CustomerOnboardingMode.InviteOnly)
        {
            reasons.Add("Project must use InviteOnly onboarding mode.");
        }

        if (!Project.Roles.Any(role => role.IsActive && role.Role == CustomerProjectRole.Owner))
        {
            reasons.Add("Project requires at least one active Owner role.");
        }

        if (DomainStatus != CustomerOnboardingGateStatus.Approved || string.IsNullOrEmpty(DomainName))
        {
            reasons.Add($"Domain gate is not approved ({DomainStatus}).");
        }

        if (DomainControlStatus != CustomerOnboardingGateStatus.Approved)
        {
            reasons.Add($"Domain control gate is not approved ({DomainControlStatus}).");
        }

        if (IntendedUseStatus != CustomerOnboardingGateStatus.Approved || string.IsNullOrEmpty(IntendedUse))
        {
            reasons.Add($"Intended use gate is not approved ({IntendedUseStatus}).");
        }

        if (ContactsStatus != CustomerOnboardingGateStatus.Approved
            || string.IsNullOrEmpty(TechnicalContactEmail)
            || string.IsNullOrEmpty(AbuseContactEmail))
        {
            reasons.Add($"Contacts gate is not approved ({ContactsStatus}).");
        }

        if (RiskStatus != CustomerOnboardingGateStatus.Approved
            || RiskClass is CustomerRiskClass.Unspecified or CustomerRiskClass.Prohibited)
        {
            reasons.Add($"Risk gate is not approved ({RiskStatus}, class={RiskClass}).");
        }

        if (TermsStatus != CustomerOnboardingGateStatus.Approved || string.IsNullOrEmpty(TermsVersion))
        {
            reasons.Add($"Terms gate is not approved ({TermsStatus}).");
        }

        if (Stage == CustomerOnboardingStage.Denied)
        {
            reasons.Add("Onboarding has been explicitly denied.");
        }

        return new OnboardingReadinessResult(reasons.Count == 0, reasons);
    }

    /// <summary>
    /// Activates the customer project locally once all six gates are approved and an active Owner
    /// role exists. Keeps external activation disabled by default.
    /// </summary>
    public CustomerOnboardingState Activate(string? activatedBy, DateTimeOffset activatedAt)
    {
        OnboardingReadinessResult readiness = EvaluateActivationReadiness();
        if (!readiness.IsEligible)
        {
            throw new InvalidOperationException(
                $"Customer onboarding cannot activate: {string.Join(" ", readiness.BlockingReasons)}");
        }

        CustomerProject activatedProject = Project.Activate(activatedBy, activatedAt);

        return new CustomerOnboardingState(
            activatedProject,
            CustomerOnboardingStage.Activated,
            DomainName,
            DomainStatus,
            DomainControlStatus,
            DomainControlChallengeId,
            IntendedUse,
            IntendedUseStatus,
            TechnicalContactEmail,
            AbuseContactEmail,
            ContactsStatus,
            RiskClass,
            RiskStatus,
            TermsVersion,
            TermsStatus,
            denialReason: null,
            RequireActor(activatedBy, nameof(activatedBy)),
            activatedAt);
    }

    /// <summary>
    /// Explicitly denies onboarding with a recorded reason.
    /// </summary>
    public CustomerOnboardingState Deny(string? reason, string? deniedBy, DateTimeOffset deniedAt)
    {
        string validReason = RequireReason(reason, nameof(reason));
        string actor = RequireActor(deniedBy, nameof(deniedBy));
        RequireTimestamp(deniedAt, nameof(deniedAt));

        return CopyWith(
            stage: CustomerOnboardingStage.Denied,
            denialReason: validReason,
            updatedBy: actor,
            updatedAt: deniedAt);
    }

    /// <summary>
    /// Suspends an activated onboarding record and its underlying project.
    /// </summary>
    public CustomerOnboardingState Suspend(string? suspendedBy, DateTimeOffset suspendedAt)
    {
        if (Stage != CustomerOnboardingStage.Activated)
        {
            throw new InvalidOperationException($"Cannot suspend onboarding in stage {Stage}.");
        }

        CustomerProject suspendedProject = Project.Suspend(suspendedBy, suspendedAt);
        return CopyWith(
            project: suspendedProject,
            stage: CustomerOnboardingStage.Suspended,
            updatedBy: RequireActor(suspendedBy, nameof(suspendedBy)),
            updatedAt: suspendedAt);
    }

    private CustomerOnboardingState RecomputeStage()
    {
        if (Stage == CustomerOnboardingStage.Activated)
        {
            return this;
        }

        if (DomainStatus == CustomerOnboardingGateStatus.Rejected
            || DomainControlStatus == CustomerOnboardingGateStatus.Rejected
            || IntendedUseStatus == CustomerOnboardingGateStatus.Rejected
            || ContactsStatus == CustomerOnboardingGateStatus.Rejected
            || RiskStatus == CustomerOnboardingGateStatus.Rejected
            || TermsStatus == CustomerOnboardingGateStatus.Rejected
            || RiskClass == CustomerRiskClass.Prohibited)
        {
            return CopyWith(stage: CustomerOnboardingStage.Denied);
        }

        OnboardingReadinessResult readiness = EvaluateActivationReadiness();
        CustomerOnboardingStage nextStage = readiness.IsEligible
            ? CustomerOnboardingStage.ReadyForReview
            : CustomerOnboardingStage.Draft;

        return CopyWith(stage: nextStage, denialReason: null);
    }

    private void EnsureMutable()
    {
        if (Stage is CustomerOnboardingStage.Activated or CustomerOnboardingStage.Suspended)
        {
            throw new InvalidOperationException($"Cannot modify onboarding gates while in stage {Stage}.");
        }
    }

    private CustomerOnboardingState CopyWith(
        CustomerProject? project = null,
        CustomerOnboardingStage? stage = null,
        string? domainName = null,
        CustomerOnboardingGateStatus? domainStatus = null,
        CustomerOnboardingGateStatus? domainControlStatus = null,
        Guid? domainControlChallengeId = null,
        string? intendedUse = null,
        CustomerOnboardingGateStatus? intendedUseStatus = null,
        string? technicalContactEmail = null,
        string? abuseContactEmail = null,
        CustomerOnboardingGateStatus? contactsStatus = null,
        CustomerRiskClass? riskClass = null,
        CustomerOnboardingGateStatus? riskStatus = null,
        string? termsVersion = null,
        CustomerOnboardingGateStatus? termsStatus = null,
        string? denialReason = null,
        string? updatedBy = null,
        DateTimeOffset? updatedAt = null)
    {
        return new CustomerOnboardingState(
            project ?? Project,
            stage ?? Stage,
            domainName ?? DomainName,
            domainStatus ?? DomainStatus,
            domainControlStatus ?? DomainControlStatus,
            domainControlChallengeId ?? DomainControlChallengeId,
            intendedUse ?? IntendedUse,
            intendedUseStatus ?? IntendedUseStatus,
            technicalContactEmail ?? TechnicalContactEmail,
            abuseContactEmail ?? AbuseContactEmail,
            contactsStatus ?? ContactsStatus,
            riskClass ?? RiskClass,
            riskStatus ?? RiskStatus,
            termsVersion ?? TermsVersion,
            termsStatus ?? TermsStatus,
            denialReason,
            updatedBy ?? UpdatedBy,
            updatedAt ?? UpdatedAt);
    }

    private static string NormalizeDomain(string? domain)
    {
        string value = RequireBoundedText(domain, MaxDomainLength, nameof(domain)).ToLowerInvariant();
        if (value.Any(char.IsWhiteSpace) || !value.Contains('.', StringComparison.Ordinal))
        {
            throw new ArgumentException("Domain must be a valid host name without whitespace.", nameof(domain));
        }

        return value;
    }

    private static string NormalizeEmail(string? email, string paramName)
    {
        string value = RequireBoundedText(email, MaxContactEmailLength, paramName).ToLowerInvariant();
        int atIndex = value.IndexOf('@');
        if (value.Any(char.IsWhiteSpace)
            || atIndex <= 0
            || atIndex != value.LastIndexOf('@')
            || atIndex >= value.Length - 1
            || !value[(atIndex + 1)..].Contains('.', StringComparison.Ordinal))
        {
            throw new ArgumentException($"{paramName} must be a valid email address.", paramName);
        }

        return value;
    }

    private static string RequireActor(string? actor, string paramName) =>
        RequireBoundedText(actor, 128, paramName);

    private static string RequireReason(string? reason, string paramName) =>
        RequireBoundedText(reason, MaxDenialReasonLength, paramName);

    private static void RequireTimestamp(DateTimeOffset timestamp, string paramName)
    {
        if (timestamp == default)
        {
            throw new ArgumentException("An explicit non-default timestamp is required.", paramName);
        }
    }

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
}
