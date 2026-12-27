using System;
using Mailer.Application.Security;

namespace Mailer.Application.Operations;

/// <summary>
/// The authorization a human operator holds. The role is an ordered grant, so an
/// <see cref="OperatorRole.Admin"/> also passes every <see cref="OperatorRole.Viewer"/> and
/// <see cref="OperatorRole.Operator"/> check.
/// </summary>
public enum OperatorRole
{
    /// <summary>No privileges; only used for a principal that must not act.</summary>
    None = 0,

    /// <summary>May read tenant health.</summary>
    Viewer = 1,

    /// <summary>May read, pause and resolve, and may replay only a dead letter that is provably replayable inside its window.</summary>
    Operator = 2,

    /// <summary>Full operator privileges; the highest role in this policy.</summary>
    Admin = 3,
}

/// <summary>
/// The kinds of operator read and command this type can describe. A read is a safe observation;
/// every other action changes tenant state or re-sends a dead letter and therefore requires
/// the higher role and a recorded audit reason.
/// </summary>
public enum OperatorActionKind
{
    /// <summary>Read a scoped tenant's health and recent operator-visible facts. No state changes.</summary>
    ReadTenantHealth = 0,

    /// <summary>Pause a tenant's outbound intake.</summary>
    PauseTenant = 1,

    /// <summary>Resolve an unknown or unmatched attempt after review.</summary>
    ResolveUnknown = 2,

    /// <summary>Re-send a dead letter that the stored facts prove replayable and whose window is still open.</summary>
    ReplayDeadLetter = 3,
}

/// <summary>
/// The acting operator. The scope is the tenant the operator may touch; an unscoped principal
/// (null) can never authorize a command, because the tenant would otherwise have to be guessed.
/// </summary>
public sealed record OperatorPrincipal(
    string ActorId,
    OperatorRole Role,
    Guid? ScopedTenantId);

/// <summary>
/// One operator read or command. It names the tenant, the optional dead letter for a replay,
/// whether the recorded replay window is still open, and the audit reason that justifies the
/// action. It carries no recipient, address, subject, body or MIME fields: operator commands
/// never transport raw message content.
/// </summary>
public sealed record OperatorCommand(
    OperatorActionKind Action,
    Guid TargetTenantId,
    Guid? DeadLetterId,
    bool ReplayWindowOpen,
    string AuditReason,
    DateTimeOffset RequestedAt);

/// <summary>
/// The outcome of authorizing one operator request. A refusal is a recorded decision, not an
/// exception, so a caller that handles exceptions cannot accidentally fail open and execute a
/// command it should not run.
/// </summary>
public enum OperatorAuthorizationOutcome
{
    /// <summary>Nothing was authorized; the command must not be executed.</summary>
    Denied = 0,

    /// <summary>The request was authorized for the named tenant and action and its audit record is present.</summary>
    Authorized = 1,
}

/// <summary>
/// Why an operator request was refused. Every refusal names the exact gate that failed so the
/// audit line is self-explanatory and an operator can see which condition still protects the
/// tenant.
/// </summary>
public enum OperatorDenialReason
{
    /// <summary>No refusal; the only value paired with <see cref="OperatorAuthorizationOutcome.Authorized"/>.</summary>
    None = 0,

    /// <summary>No acting principal, or the principal carries no usable actor identity.</summary>
    Unauthenticated = 1,

    /// <summary>The actor identity is present but too long to be a safe audit key.</summary>
    InvalidActor = 2,

    /// <summary>The role is below what the action requires.</summary>
    InsufficientRole = 3,

    /// <summary>The target tenant is outside the principal's scope, or is empty and therefore unsafe to authorize.</summary>
    CrossTenantScopeDenied = 4,

    /// <summary>The audit reason is missing, blank, or longer than the audited length.</summary>
    MissingAuditReason = 5,

    /// <summary>A replay without a dead letter or without an open replay window is not definite and is rejected.</summary>
    UnsafeReplayRejected = 6,
}

/// <summary>
/// Result of authorizing one operator request. The denial reason names the gate that failed, the
/// trimmed inputs are echoed for the audit trail, and <see cref="AuditRecord"/> is the canonical
/// single-line record of the decision, refusals included.
/// </summary>
public sealed record OperatorCommandDecision(
    OperatorAuthorizationOutcome Outcome,
    OperatorDenialReason Denial,
    string ActorId,
    Guid TargetTenantId,
    OperatorActionKind Action,
    Guid? DeadLetterId,
    string AuditReason,
    DateTimeOffset RequestedAt,
    string AuditRecord)
{
    /// <summary>True when the command was authorized and may be executed.</summary>
    public bool IsAuthorized => Outcome == OperatorAuthorizationOutcome.Authorized;

    /// <summary>True when the command was refused and must not be executed.</summary>
    public bool IsRefused => !IsAuthorized;

    /// <summary>True when a named gate refused the request; false only for an authorized command.</summary>
    public bool HasDenial => Denial != OperatorDenialReason.None;
}

/// <summary>
/// The authorization gate for operator reads and commands. It is pure: it performs no I/O and no
/// state change, and it decides nothing beyond the request it is given. Authorization order is
/// fixed so the audit trail shows the first failing gate: identity, tenant scope, role, audit
/// reason, then replay safety. A refused command never becomes authorized by a later retry with
/// the same inputs, and no path here grants a command without an audit reason.
/// </summary>
public static class OperatorCommandPolicy
{
    public const int MaxActorIdLength = 255;

    /// <summary>The audited reason length, reused from the abuse escalation audit rather than redefined.</summary>
    public const int MaxAuditReasonLength = AbuseEscalation.MaxAuditReasonLength;

    /// <summary>
    /// Evaluates one operator request. Null principal or a missing/blank actor is refused as
    /// unauthenticated; a mismatched or empty tenant scope is refused cross-tenant; a role below
    /// the action's requirement is refused for insufficiency; a missing or oversized reason is
    /// refused; and a replay without a dead letter or an open window is refused as unsafe.
    /// </summary>
    /// <exception cref="ArgumentNullException">The command is null.</exception>
    public static OperatorCommandDecision Evaluate(OperatorPrincipal? principal, OperatorCommand command)
    {
        if (command is null)
        {
            throw new ArgumentNullException(nameof(command));
        }

        if (principal is null || string.IsNullOrWhiteSpace(principal.ActorId))
        {
            return Deny(string.Empty, command, OperatorDenialReason.Unauthenticated);
        }

        if (principal.ActorId.Length > MaxActorIdLength)
        {
            return Deny(principal.ActorId, command, OperatorDenialReason.InvalidActor);
        }

        if (principal.ScopedTenantId is not Guid scopedTenant
            || scopedTenant == Guid.Empty
            || scopedTenant != command.TargetTenantId)
        {
            return Deny(principal.ActorId, command, OperatorDenialReason.CrossTenantScopeDenied);
        }

        var requiredRole = command.Action == OperatorActionKind.ReadTenantHealth
            ? OperatorRole.Viewer
            : OperatorRole.Operator;

        if (principal.Role < requiredRole)
        {
            return Deny(principal.ActorId, command, OperatorDenialReason.InsufficientRole);
        }

        var reason = command.AuditReason ?? string.Empty;
        var reasonText = reason.Trim();

        if (reasonText.Length == 0)
        {
            return Deny(principal.ActorId, command, OperatorDenialReason.MissingAuditReason);
        }

        if (reasonText.Length > MaxAuditReasonLength)
        {
            return Deny(principal.ActorId, command, OperatorDenialReason.MissingAuditReason);
        }

        if (command.Action == OperatorActionKind.ReplayDeadLetter
            && (command.DeadLetterId is not Guid deadLetterId || deadLetterId == Guid.Empty || !command.ReplayWindowOpen))
        {
            return Deny(principal.ActorId, command, OperatorDenialReason.UnsafeReplayRejected);
        }

        return new OperatorCommandDecision(
            OperatorAuthorizationOutcome.Authorized,
            OperatorDenialReason.None,
            principal.ActorId.Trim(),
            command.TargetTenantId,
            command.Action,
            command.DeadLetterId,
            reasonText,
            command.RequestedAt,
            BuildRecord(OperatorAuthorizationOutcome.Authorized, OperatorDenialReason.None, principal.ActorId.Trim(), command, reasonText));
    }

    private static OperatorCommandDecision Deny(
        string actorId,
        OperatorCommand command,
        OperatorDenialReason denial) =>
        new(
            OperatorAuthorizationOutcome.Denied,
            denial,
            actorId,
            command.TargetTenantId,
            command.Action,
            command.DeadLetterId,
            (command.AuditReason ?? string.Empty).Trim(),
            command.RequestedAt,
            BuildRecord(OperatorAuthorizationOutcome.Denied, denial, actorId, command, (command.AuditReason ?? string.Empty).Trim()));

    private static string BuildRecord(
        OperatorAuthorizationOutcome outcome,
        OperatorDenialReason denial,
        string actorId,
        OperatorCommand command,
        string reasonText) =>
        $"operator_command_{outcome.ToString().ToLowerInvariant()} actor={SingleLine(actorId)} " +
        $"action={command.Action} tenant={command.TargetTenantId:D} " +
        $"dead_letter={(command.DeadLetterId is Guid id ? id.ToString("D") : "none")} " +
        $"replay_window={command.ReplayWindowOpen.ToString().ToLowerInvariant()} " +
        $"denial={denial} reason=\"{SingleLine(reasonText)}\" at={command.RequestedAt:O}";

    private static string SingleLine(string value) =>
        value.Replace("\r", " ").Replace("\n", " ").Replace("\t", " ");
}