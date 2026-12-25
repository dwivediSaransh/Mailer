using System;
using System.Linq;
using System.Reflection;
using Mailer.Application.Operations;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for the operator authorization gate: RBAC by action, tenant scope, the
/// mandatory audit reason, and rejection of unsafe replays. Every refusal is a recorded decision
/// naming the gate that failed. Pure in-memory coverage; no database, transport or live mail, and
/// no raw message content is carried by the types under test.
/// </summary>
public sealed class OperatorCommandTests
{
    private static readonly Guid TenantA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid TenantB = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid DeadLetterId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly DateTimeOffset Now = new(2026, 12, 26, 4, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Viewer_Can_Read_Tenant_Health_With_An_Audit_Reason()
    {
        var principal = Principal(OperatorRole.Viewer, TenantA);
        var command = Command(OperatorActionKind.ReadTenantHealth, TenantA, null, false, "Read tenant health for the current review window.", Now);

        var decision = OperatorCommandPolicy.Evaluate(principal, command);

        Assert.True(decision.IsAuthorized);
        Assert.False(decision.IsRefused);
        Assert.False(decision.HasDenial);
        Assert.Equal(OperatorDenialReason.None, decision.Denial);
        Assert.Equal(OperatorAuthorizationOutcome.Authorized, decision.Outcome);
        Assert.Equal("ops@example.invalid", decision.ActorId);
        Assert.Equal(TenantA, decision.TargetTenantId);
        Assert.Equal("Read tenant health for the current review window.", decision.AuditReason);
        Assert.Equal(Now, decision.RequestedAt);
        Assert.Contains("operator_command_authorized", decision.AuditRecord, StringComparison.Ordinal);
        Assert.Contains("action=ReadTenantHealth", decision.AuditRecord, StringComparison.Ordinal);
        Assert.Contains("denial=None", decision.AuditRecord, StringComparison.Ordinal);
    }

    [Fact]
    public void Operator_Can_Pause_A_Tenant_With_An_Audit_Reason()
    {
        var principal = Principal(OperatorRole.Operator, TenantA);

        var decision = OperatorCommandPolicy.Evaluate(
            principal,
            Command(OperatorActionKind.PauseTenant, TenantA, null, false, "Suspicious volume on this tenant; pausing for review.", Now));

        Assert.True(decision.IsAuthorized);
        Assert.Equal(OperatorActionKind.PauseTenant, decision.Action);
        Assert.Contains("operator_command_authorized", decision.AuditRecord, StringComparison.Ordinal);
        Assert.Contains("pausing for review", decision.AuditRecord, StringComparison.Ordinal);
    }

    [Fact]
    public void Admin_Can_Resolve_An_Unknown_Attempt_With_An_Audit_Reason()
    {
        var principal = Principal(OperatorRole.Admin, TenantA);

        var decision = OperatorCommandPolicy.Evaluate(
            principal,
            Command(OperatorActionKind.ResolveUnknown, TenantA, null, false, "Attempt was unmatched; review confirms it is a known submission.", Now));

        Assert.True(decision.IsAuthorized);
        Assert.Equal(OperatorActionKind.ResolveUnknown, decision.Action);
    }

    [Fact]
    public void Admin_Can_Replay_A_Dead_Letter_Only_When_Window_Is_Open_And_Id_Is_Present()
    {
        var principal = Principal(OperatorRole.Admin, TenantA);

        var decision = OperatorCommandPolicy.Evaluate(
            principal,
            Command(OperatorActionKind.ReplayDeadLetter, TenantA, DeadLetterId, true, "Preacceptance transient with an open replay window.", Now));

        Assert.True(decision.IsAuthorized);
        Assert.Equal(DeadLetterId, decision.DeadLetterId);
        Assert.Contains("dead_letter=33333333-3333-3333-3333-333333333333", decision.AuditRecord, StringComparison.Ordinal);
        Assert.Contains("replay_window=true", decision.AuditRecord, StringComparison.Ordinal);
    }

    [Fact]
    public void Missing_Principal_Is_Unauthenticated()
    {
        var decision = OperatorCommandPolicy.Evaluate(
            null,
            Command(OperatorActionKind.PauseTenant, TenantA, null, false, "Pause after review.", Now));

        Assert.True(decision.IsRefused);
        Assert.Equal(OperatorDenialReason.Unauthenticated, decision.Denial);
        Assert.Equal(string.Empty, decision.ActorId);
        Assert.Contains("denial=Unauthenticated", decision.AuditRecord, StringComparison.Ordinal);
    }

    [Fact]
    public void Blank_Actor_Is_Unauthenticated()
    {
        var decision = OperatorCommandPolicy.Evaluate(
            new OperatorPrincipal("   ", OperatorRole.Admin, TenantA),
            Command(OperatorActionKind.PauseTenant, TenantA, null, false, "Pause after review.", Now));

        Assert.Equal(OperatorDenialReason.Unauthenticated, decision.Denial);
    }

    [Fact]
    public void Overlong_Actor_Is_InvalidActor()
    {
        var principal = new OperatorPrincipal(new string('a', OperatorCommandPolicy.MaxActorIdLength + 1), OperatorRole.Admin, TenantA);

        var decision = OperatorCommandPolicy.Evaluate(
            principal,
            Command(OperatorActionKind.PauseTenant, TenantA, null, false, "Pause after review.", Now));

        Assert.Equal(OperatorDenialReason.InvalidActor, decision.Denial);
    }

    [Fact]
    public void Viewer_Cannot_Pause_Or_Resolve_Or_Replay()
    {
        var principal = Principal(OperatorRole.Viewer, TenantA);

        var pause = OperatorCommandPolicy.Evaluate(
            principal,
            Command(OperatorActionKind.PauseTenant, TenantA, null, false, "Pause after review.", Now));
        Assert.Equal(OperatorDenialReason.InsufficientRole, pause.Denial);

        var resolve = OperatorCommandPolicy.Evaluate(
            principal,
            Command(OperatorActionKind.ResolveUnknown, TenantA, null, false, "Resolve after review.", Now));
        Assert.Equal(OperatorDenialReason.InsufficientRole, resolve.Denial);

        var replay = OperatorCommandPolicy.Evaluate(
            principal,
            Command(OperatorActionKind.ReplayDeadLetter, TenantA, DeadLetterId, true, "Replay after review.", Now));
        Assert.Equal(OperatorDenialReason.InsufficientRole, replay.Denial);
    }

    [Fact]
    public void Tenant_Outside_Principal_Scope_Is_CrossTenantScopeDenied()
    {
        var principal = Principal(OperatorRole.Admin, TenantA);

        var decision = OperatorCommandPolicy.Evaluate(
            principal,
            Command(OperatorActionKind.PauseTenant, TenantB, null, false, "Pause tenant B after review.", Now));

        Assert.True(decision.IsRefused);
        Assert.Equal(OperatorDenialReason.CrossTenantScopeDenied, decision.Denial);
        Assert.Equal(TenantB, decision.TargetTenantId);
        Assert.Contains("tenant=22222222-2222-2222-2222-222222222222", decision.AuditRecord, StringComparison.Ordinal);
    }

    [Fact]
    public void Unscoped_Principal_Cannot_Authorize_Any_Tenant()
    {
        var principal = new OperatorPrincipal("ops@example.invalid", OperatorRole.Admin, null);

        var decision = OperatorCommandPolicy.Evaluate(
            principal,
            Command(OperatorActionKind.PauseTenant, TenantA, null, false, "Pause after review.", Now));

        Assert.Equal(OperatorDenialReason.CrossTenantScopeDenied, decision.Denial);
    }

    [Fact]
    public void Empty_Target_Tenant_Is_CrossTenantScopeDenied()
    {
        var decision = OperatorCommandPolicy.Evaluate(
            Principal(OperatorRole.Admin, TenantA),
            Command(OperatorActionKind.PauseTenant, Guid.Empty, null, false, "Pause after review.", Now));

        Assert.Equal(OperatorDenialReason.CrossTenantScopeDenied, decision.Denial);
    }

    [Fact]
    public void Missing_Audit_Reason_Is_MissingAuditReason()
    {
        var decision = OperatorCommandPolicy.Evaluate(
            Principal(OperatorRole.Admin, TenantA),
            Command(OperatorActionKind.PauseTenant, TenantA, null, false, "   ", Now));

        Assert.Equal(OperatorDenialReason.MissingAuditReason, decision.Denial);
        Assert.Equal(string.Empty, decision.AuditReason);
    }

    [Fact]
    public void Oversized_Audit_Reason_Is_MissingAuditReason()
    {
        var decision = OperatorCommandPolicy.Evaluate(
            Principal(OperatorRole.Admin, TenantA),
            Command(OperatorActionKind.PauseTenant, TenantA, null, false, new string('r', OperatorCommandPolicy.MaxAuditReasonLength + 1), Now));

        Assert.Equal(OperatorDenialReason.MissingAuditReason, decision.Denial);
    }

    [Fact]
    public void Replay_Without_Dead_Letter_Id_Is_UnsafeReplayRejected()
    {
        var decision = OperatorCommandPolicy.Evaluate(
            Principal(OperatorRole.Admin, TenantA),
            Command(OperatorActionKind.ReplayDeadLetter, TenantA, null, true, "Replay after review.", Now));

        Assert.Equal(OperatorDenialReason.UnsafeReplayRejected, decision.Denial);
    }

    [Fact]
    public void Replay_With_Empty_Dead_Letter_Id_Is_UnsafeReplayRejected()
    {
        var decision = OperatorCommandPolicy.Evaluate(
            Principal(OperatorRole.Admin, TenantA),
            Command(OperatorActionKind.ReplayDeadLetter, TenantA, Guid.Empty, true, "Replay after review.", Now));

        Assert.Equal(OperatorDenialReason.UnsafeReplayRejected, decision.Denial);
    }

    [Fact]
    public void Replay_With_Closed_Replay_Window_Is_UnsafeReplayRejected()
    {
        var decision = OperatorCommandPolicy.Evaluate(
            Principal(OperatorRole.Admin, TenantA),
            Command(OperatorActionKind.ReplayDeadLetter, TenantA, DeadLetterId, false, "Replay after review.", Now));

        Assert.Equal(OperatorDenialReason.UnsafeReplayRejected, decision.Denial);
        Assert.Contains("replay_window=false", decision.AuditRecord, StringComparison.Ordinal);
    }

    [Fact]
    public void Denied_Decision_Is_Refused_And_Never_Authorized()
    {
        var decision = OperatorCommandPolicy.Evaluate(
            Principal(OperatorRole.Viewer, TenantA),
            Command(OperatorActionKind.ReplayDeadLetter, TenantA, DeadLetterId, true, "Replay after review.", Now));

        Assert.True(decision.IsRefused);
        Assert.False(decision.IsAuthorized);
        Assert.Equal(OperatorAuthorizationOutcome.Denied, decision.Outcome);
        Assert.Contains("operator_command_denied", decision.AuditRecord, StringComparison.Ordinal);
        Assert.Contains("denial=InsufficientRole", decision.AuditRecord, StringComparison.Ordinal);
    }

    [Fact]
    public void Actor_And_Reason_Are_Trimmed_In_The_Recorded_Decision()
    {
        var decision = OperatorCommandPolicy.Evaluate(
            new OperatorPrincipal("  ops@example.invalid  ", OperatorRole.Operator, TenantA),
            Command(OperatorActionKind.PauseTenant, TenantA, null, false, "  Pause after review.  ", Now));

        Assert.True(decision.IsAuthorized);
        Assert.Equal("ops@example.invalid", decision.ActorId);
        Assert.Equal("Pause after review.", decision.AuditReason);
    }

    [Fact]
    public void Operator_Types_Carry_No_Raw_Email_Recipient_Or_Body_Fields()
    {
        var names = typeof(OperatorPrincipal)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(property => property.Name)
            .Concat(typeof(OperatorCommand).GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(property => property.Name))
            .Concat(typeof(OperatorCommandDecision).GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(property => property.Name))
            .ToList();

        Assert.NotEmpty(names);
        foreach (var name in names)
        {
            Assert.False(name.Contains("email", StringComparison.OrdinalIgnoreCase), name);
            Assert.False(name.Contains("recipient", StringComparison.OrdinalIgnoreCase), name);
            Assert.False(name.Contains("subject", StringComparison.OrdinalIgnoreCase), name);
            Assert.False(name.Contains("body", StringComparison.OrdinalIgnoreCase), name);
            Assert.False(name.Contains("mime", StringComparison.OrdinalIgnoreCase), name);
        }
    }

    private static OperatorPrincipal Principal(OperatorRole role, Guid tenant) =>
        new("ops@example.invalid", role, tenant);

    private static OperatorCommand Command(
        OperatorActionKind action,
        Guid tenant,
        Guid? deadLetterId,
        bool replayWindowOpen,
        string auditReason,
        DateTimeOffset requestedAt) =>
        new(action, tenant, deadLetterId, replayWindowOpen, auditReason, requestedAt);
}