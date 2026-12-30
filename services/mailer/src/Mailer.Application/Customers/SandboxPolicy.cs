using System;
using System.Collections.Generic;
using System.Linq;
using Mailer.Application.Intake;
using Mailer.Domain.Customers;
using Mailer.Domain.Security;
using Mailer.Domain.Tenancy;
using Mailer.Domain.Usage;

namespace Mailer.Application.Customers;

public enum SandboxKeyPurpose
{
    Unknown,
    FakeEvents,
    LiveTrial
}

public enum SandboxDecision
{
    InvalidContext,
    WrongKeyPurpose,
    InvalidRecipients,
    TrialNotApproved,
    RecipientNotApproved,
    TrialQuotaUnavailable,
    FakeEventsOnly,
    ApprovedLiveTrial
}

/// <summary>Server-resolved key purpose and owning project. Request data cannot assign either.</summary>
public sealed record SandboxKey(ApiCredential Credential, Guid ProjectId, SandboxKeyPurpose Purpose);

/// <summary>
/// A current operator grant resolved by the host from its approval records. It names one key,
/// project, stream, bounded recipient list, and total recipient allowance for this trial.
/// </summary>
public sealed class SandboxTrialGrant
{
    private readonly HashSet<string> _recipients;

    public Guid ApprovalId { get; }
    public Guid ProjectId { get; }
    public Guid CredentialId { get; }
    public Scope Scope { get; }
    public string ApprovedBy { get; }
    public DateTimeOffset StartsAt { get; }
    public DateTimeOffset ExpiresAt { get; }
    public int TotalRecipientCap { get; }

    public SandboxTrialGrant(Guid approvalId, Guid projectId, Guid credentialId, Scope scope, string approvedBy,
        DateTimeOffset startsAt, DateTimeOffset expiresAt, int totalRecipientCap, IReadOnlyList<string> recipients)
    {
        if (approvalId == Guid.Empty || projectId == Guid.Empty || credentialId == Guid.Empty || scope == default)
            throw new ArgumentException("A trial grant must identify an approval, project, credential and stream.");

        ArgumentException.ThrowIfNullOrWhiteSpace(approvedBy);
        if (startsAt == default || expiresAt <= startsAt)
            throw new ArgumentException("A trial grant requires a finite approval window.", nameof(expiresAt));

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(totalRecipientCap);
        var validated = RecipientValidator.Validate(recipients, RecipientValidationMode.Remote);
        if (!validated.IsValid || validated.Recipients is null)
            throw new ArgumentException("A trial grant requires a bounded list of approved destinations.", nameof(recipients));

        ApprovalId = approvalId;
        ProjectId = projectId;
        CredentialId = credentialId;
        Scope = scope;
        ApprovedBy = approvedBy;
        StartsAt = startsAt;
        ExpiresAt = expiresAt;
        TotalRecipientCap = totalRecipientCap;
        _recipients = new HashSet<string>(validated.Recipients, StringComparer.Ordinal);
    }

    internal bool AllowsRecipient(string recipient) => _recipients.Contains(recipient);
}

/// <summary>Receipt from the host's atomic quota reservation for the approved trial.</summary>
public sealed record SandboxTrialReservation(Guid ApprovalId, Scope Scope, QuotaReservationResult Quota);

public sealed record SandboxAttempt(
    CustomerProject Project,
    Scope Scope,
    SandboxKey Key,
    SandboxKeyPurpose RequestedPurpose,
    IReadOnlyList<string> Recipients,
    DateTimeOffset Now,
    string? IntakeKey = null);

/// <summary>
/// Separates simulated events from controlled trials before a caller can select any transport.
/// Live trial eligibility supplements the existing intake transaction and live routing controls.
/// </summary>
public static class SandboxPolicy
{
    public static SandboxDecision Evaluate(SandboxAttempt attempt, SandboxTrialGrant? grant = null,
        SandboxTrialReservation? reservation = null)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        if (attempt.Project is null || attempt.Key?.Credential is not { } credential || attempt.Now == default
            || attempt.Scope == default || credential.Scope != attempt.Scope || attempt.Key.ProjectId != attempt.Project.Id
            || attempt.Scope.Tenant != attempt.Project.Tenant || attempt.Scope.App != attempt.Project.Project
            || attempt.Project.IsSuspended || attempt.Project.IsArchived
            || credential.IsExpiredAt(attempt.Now) || credential.IsRevokedAt(attempt.Now))
            return SandboxDecision.InvalidContext;

        if (attempt.Key.Purpose != attempt.RequestedPurpose
            || attempt.RequestedPurpose is not (SandboxKeyPurpose.FakeEvents or SandboxKeyPurpose.LiveTrial))
            return SandboxDecision.WrongKeyPurpose;

        var mode = attempt.RequestedPurpose == SandboxKeyPurpose.FakeEvents
            ? RecipientValidationMode.Local
            : RecipientValidationMode.Remote;
        var recipients = RecipientValidator.Validate(attempt.Recipients, mode);
        if (!recipients.IsValid || recipients.Recipients is null)
            return SandboxDecision.InvalidRecipients;

        if (mode == RecipientValidationMode.Local)
            return SandboxDecision.FakeEventsOnly;

        if (!attempt.Project.IsActive || !attempt.Project.ExternalActivationEnabled || grant is null
            || grant.ProjectId != attempt.Project.Id || grant.CredentialId != credential.Id || grant.Scope != attempt.Scope
            || attempt.Now < grant.StartsAt || attempt.Now >= grant.ExpiresAt)
            return SandboxDecision.TrialNotApproved;

        if (!recipients.Recipients.All(grant.AllowsRecipient))
            return SandboxDecision.RecipientNotApproved;

        int units = recipients.Recipients.Count;
        if (string.IsNullOrWhiteSpace(attempt.IntakeKey) || reservation?.Quota is not { IsGranted: true } quota
            || reservation.ApprovalId != grant.ApprovalId || reservation.Scope != attempt.Scope
            || quota.ReservationId == Guid.Empty || quota.ReservationKey != attempt.IntakeKey
            || quota.ReservedUnits != units || quota.QuotaLimit != grant.TotalRecipientCap
            || quota.UsedUnits < units || quota.UsedUnits > grant.TotalRecipientCap)
            return SandboxDecision.TrialQuotaUnavailable;

        return SandboxDecision.ApprovedLiveTrial;
    }
}
