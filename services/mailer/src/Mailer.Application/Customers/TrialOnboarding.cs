using System;
using System.Collections.Generic;
using System.Linq;
using Mailer.Domain.Customers;
using Mailer.Domain.Tenancy;

namespace Mailer.Application.Customers;

public enum TrialStage
{
    Invited,
    Approved,
    Active,
    Closed,
    Expired
}

public sealed record TrialFunnelCounts(int Invited, int Approved, int Activated, int Closed, int Expired);

/// <summary>
/// Invitation-only progression for a trial. The composition root supplies the authenticated operator,
/// current approval and project. The lifecycle never changes a project's external activation flag.
/// </summary>
public sealed record TrialOnboarding
{
    public Guid InvitationId { get; }
    public Guid ProjectId { get; }
    public Scope Scope { get; }
    public string InvitedBy { get; }
    public DateTimeOffset InvitedAt { get; }
    public DateTimeOffset InvitationExpiresAt { get; }
    public DateTimeOffset? ApprovedAt { get; private init; }
    public DateTimeOffset? ActivatedAt { get; private init; }
    public DateTimeOffset? ClosedAt { get; private init; }
    private SandboxTrialGrant? Grant { get; init; }

    private TrialOnboarding(CustomerProject project, Scope scope, string invitedBy,
        DateTimeOffset invitedAt, DateTimeOffset invitationExpiresAt)
    {
        InvitationId = Guid.NewGuid();
        ProjectId = project.Id;
        Scope = scope;
        InvitedBy = invitedBy;
        InvitedAt = invitedAt;
        InvitationExpiresAt = invitationExpiresAt;
    }

    public static TrialOnboarding Invite(CustomerProject project, Scope scope, string invitedBy,
        DateTimeOffset now, DateTimeOffset expiresAt)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(invitedBy);
        if (invitedBy.Length > CustomerRole.MaxActorIdLength || invitedBy.Any(char.IsControl))
            throw new ArgumentException("An invitation requires a valid operator identifier.", nameof(invitedBy));

        if (scope == default || scope.Tenant != project.Tenant || scope.App != project.Project
            || project.OnboardingMode != CustomerOnboardingMode.InviteOnly || project.IsSuspended || project.IsArchived)
            throw new InvalidOperationException("The project cannot be invited in this scope.");

        if (now == default || expiresAt <= now)
            throw new ArgumentException("An invitation requires a future expiry.", nameof(expiresAt));

        return new TrialOnboarding(project, scope, invitedBy, now, expiresAt);
    }

    public TrialOnboarding Approve(SandboxTrialGrant grant, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(grant);
        if (now < InvitedAt || ApprovedAt.HasValue || ClosedAt.HasValue
            || GetStage(now) != TrialStage.Invited || grant.ProjectId != ProjectId
            || grant.Scope != Scope || grant.StartsAt < InvitedAt || grant.ExpiresAt <= now)
            throw new InvalidOperationException("An open invitation requires a current grant for its project and stream.");

        return this with { Grant = grant, ApprovedAt = now };
    }

    public TrialOnboarding Activate(CustomerProject project, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (!ProductActivated(project, now) || ActivatedAt.HasValue || ClosedAt.HasValue || GetStage(now) != TrialStage.Approved
            || Grant is null || now < Grant.StartsAt)
            throw new InvalidOperationException("Trial activation requires current manual approval and external product activation.");

        return this with { ActivatedAt = now };
    }

    public TrialOnboarding Close(DateTimeOffset now)
    {
        if (now < (ClosedAt ?? ActivatedAt ?? ApprovedAt ?? InvitedAt))
            throw new ArgumentOutOfRangeException(nameof(now), "A trial cannot close before its latest decision.");

        return ClosedAt.HasValue ? this : this with { ClosedAt = now };
    }

    public TrialStage GetStage(DateTimeOffset now)
    {
        if (ClosedAt <= now)
            return TrialStage.Closed;

        bool activated = ActivatedAt <= now;
        bool approved = ApprovedAt <= now;
        if ((approved && Grant?.ExpiresAt <= now) || (!activated && now >= InvitationExpiresAt))
            return TrialStage.Expired;

        if (activated)
            return TrialStage.Active;

        return approved ? TrialStage.Approved : TrialStage.Invited;
    }

    public SandboxTrialGrant? ResolveLiveGrant(CustomerProject project, DateTimeOffset now) =>
        ProductActivated(project, now) && GetStage(now) == TrialStage.Active && now >= ActivatedAt ? Grant : null;

    /// <summary>Counts each invitation once, including when historical snapshots are supplied.</summary>
    public static TrialFunnelCounts CountFunnel(IEnumerable<TrialOnboarding> snapshots, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(snapshots);
        var trials = snapshots.Where(trial => trial.InvitedAt <= now).GroupBy(trial => trial.InvitationId).ToArray();
        return new TrialFunnelCounts(trials.Length,
            trials.Count(history => history.Any(trial => trial.ApprovedAt <= now)),
            trials.Count(history => history.Any(trial => trial.ActivatedAt <= now)),
            trials.Count(history => history.Any(trial => trial.ClosedAt <= now)),
            trials.Count(history => history.OrderByDescending(trial => trial.ClosedAt ?? trial.ActivatedAt ?? trial.ApprovedAt ?? trial.InvitedAt)
                .ThenByDescending(trial => trial.ClosedAt.HasValue)
                .ThenByDescending(trial => trial.ActivatedAt.HasValue)
                .ThenByDescending(trial => trial.ApprovedAt.HasValue)
                .First().GetStage(now) == TrialStage.Expired));
    }

    private bool ProductActivated(CustomerProject? project, DateTimeOffset now) =>
        project is { IsActive: true, ExternalActivationEnabled: true }
        && project.ExternalActivatedAt <= now
        && project.Id == ProjectId && project.Tenant == Scope.Tenant && project.Project == Scope.App;
}
