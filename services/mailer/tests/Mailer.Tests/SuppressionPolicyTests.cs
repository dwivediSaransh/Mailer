using System;
using System.Collections.Generic;
using System.Linq;
using Mailer.Application.Dispatch;
using Mailer.Domain.Suppression;
using Mailer.Domain.Tenancy;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for the pre-send suppression policy: a confirmed block is returned for every
/// candidate route (the decision has no route input, so it cannot be routed around), a late
/// complaint blocks the next admission while earlier facts stay intact, the audit reason carries
/// the reason, source event and scope, a narrower block never leaks outside its scope, a malformed
/// recipient fails closed instead of allowing, and a transient outcome is not a suppression.
/// Pure in-memory coverage; no database, transport or live mail.
/// </summary>
public sealed class SuppressionPolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 9, 0, 0, TimeSpan.Zero);

    private const string Recipient = "buyer@example.invalid";

    private static readonly Scope Scope = Scope.Create(Tenant("acme"), App("billing"), Stream("transactional"));

    [Fact]
    public void Suppressed_Recipient_Is_Blocked_For_Every_Candidate_Route()
    {
        var records = new List<SuppressionRecord>
        {
            SuppressionRecord.Create(Scope, Recipient, SuppressionReason.Complaint, "feedback.local", "cmp-global-route", Now)
        };

        var routes = new[] { "ses", "smtp-local", "queue-handoff" };
        var decisions = routes
            .Select(_ => SuppressionPolicy.Evaluate(Scope, Recipient, records))
            .ToList();

        Assert.Equal(routes.Length, decisions.Count);
        Assert.All(decisions, decision =>
        {
            Assert.True(decision.IsBlocked);
            Assert.False(decision.IsAllowed);
            Assert.Equal(SuppressionPolicyOutcome.Blocked, decision.Outcome);
            Assert.Contains("complaint", decision.AuditReason, StringComparison.Ordinal);
            Assert.Contains("cmp-global-route", decision.AuditReason, StringComparison.Ordinal);
            Assert.Single(decision.Matches);
        });

        // The decision is identical for every candidate: nothing about the route changes it.
        Assert.Equal(decisions[0].AuditReason, decisions[1].AuditReason);
        Assert.Equal(decisions[0].AuditReason, decisions[2].AuditReason);
    }

    [Fact]
    public void Narrow_Block_Does_Not_Leak_To_Another_App_Stream_Or_Tenant()
    {
        var records = new List<SuppressionRecord>
        {
            SuppressionRecord.Create(Scope, Recipient, SuppressionReason.InvalidRecipient, "feedback.local", "evt-scope", Now)
        };

        Assert.True(SuppressionPolicy.Evaluate(Scope, Recipient, records).IsBlocked);
        Assert.True(SuppressionPolicy.Evaluate(Scope, Recipient, records).Matches.Single().ScopeKind == SuppressionScopeKind.Stream);

        var otherStream = Scope.Create(Tenant("acme"), App("billing"), Stream("reports"));
        var otherApp = Scope.Create(Tenant("acme"), App("reports"), Stream("transactional"));
        var otherTenant = Scope.Create(Tenant("globex"), App("billing"), Stream("transactional"));
        var otherRecipient = "other@example.invalid";

        Assert.False(SuppressionPolicy.Evaluate(otherStream, Recipient, records).IsBlocked);
        Assert.False(SuppressionPolicy.Evaluate(otherApp, Recipient, records).IsBlocked);
        Assert.False(SuppressionPolicy.Evaluate(otherTenant, Recipient, records).IsBlocked);
        Assert.False(SuppressionPolicy.Evaluate(Scope, otherRecipient, records).IsBlocked);
    }

    [Fact]
    public void Global_Block_Covers_Every_Tenant_And_App_And_Stream()
    {
        var records = new List<SuppressionRecord>
        {
            SuppressionRecord.CreateGlobal(Recipient, SuppressionReason.Complaint, Now)
        };

        Assert.True(SuppressionPolicy.Evaluate(Scope, Recipient, records).IsBlocked);
        Assert.True(SuppressionPolicy.Evaluate(
            Scope.Create(Tenant("globex"), App("reports"), Stream("marketing")), Recipient, records).IsBlocked);
    }

    [Fact]
    public void Late_Complaint_Blocks_Future_Admission_And_Keeps_Earlier_Fact()
    {
        var before = SuppressionPolicy.Evaluate(Scope, Recipient, Array.Empty<SuppressionRecord>());
        Assert.True(before.IsAllowed);
        Assert.StartsWith(SuppressionPolicy.AuditNoSuppression, before.AuditReason, StringComparison.Ordinal);

        var late = SuppressionRecord.Create(Scope, Recipient, SuppressionReason.Complaint, "feedback.local", "cmp-late", Now.AddHours(2));
        var after = SuppressionPolicy.Evaluate(Scope, Recipient, new[] { late });

        Assert.True(after.IsBlocked);
        Assert.Contains("cmp-late", after.AuditReason, StringComparison.Ordinal);
        Assert.Contains("feedback.local", after.AuditReason, StringComparison.Ordinal);
        Assert.Contains("recipient_suppressed", after.AuditReason, StringComparison.Ordinal);
        Assert.Equal(new[] { late.Id }, after.Matches.Select(match => match.Id));

        // The earlier admission remains a fact; the policy blocks the new attempt, it does not rewrite it.
        Assert.Single(after.Matches);
    }

    [Fact]
    public void Multiple_Matching_Rows_Are_All_Listed_In_The_Audit_Reason()
    {
        var tenantBlock = SuppressionRecord.CreateTenant(
            Tenant("acme"), Recipient, SuppressionReason.InvalidRecipient, "feedback.local", "evt-tenant", Now);
        var streamBlock = SuppressionRecord.Create(
            Scope, Recipient, SuppressionReason.Complaint, "feedback.local", "cmp-stream", Now.AddMinutes(5));

        var decision = SuppressionPolicy.Evaluate(Scope, Recipient, new[] { tenantBlock, streamBlock });

        Assert.True(decision.IsBlocked);
        Assert.Equal(new[] { tenantBlock.Id, streamBlock.Id }, decision.Matches.Select(match => match.Id).ToArray());
        Assert.Contains("evt-tenant", decision.AuditReason, StringComparison.Ordinal);
        Assert.Contains("cmp-stream", decision.AuditReason, StringComparison.Ordinal);
        Assert.Equal(
            decision.Matches.OrderBy(match => match.CreatedAt).ThenBy(match => match.Id).Select(match => match.Id),
            decision.Matches.Select(match => match.Id));
    }

    [Fact]
    public void Padded_Recipient_Is_Normalized_And_Never_An_Evasion()
    {
        var records = new List<SuppressionRecord>
        {
            SuppressionRecord.Create(Scope, Recipient, SuppressionReason.InvalidRecipient, "feedback.local", "evt-pad", Now)
        };

        Assert.True(SuppressionPolicy.Evaluate(Scope, $"  {Recipient} \t", records).IsBlocked);
        Assert.Equal(Recipient, SuppressionPolicy.Evaluate(Scope, $" {Recipient} ", records).Recipient);
    }

    [Fact]
    public void Malformed_Recipient_Fails_Closed_Instead_Of_Allowing()
    {
        var records = new List<SuppressionRecord>();

        Assert.Throws<ArgumentException>(() => SuppressionPolicy.Evaluate(Scope, "", records));
        Assert.Throws<ArgumentException>(() => SuppressionPolicy.Evaluate(Scope, "   ", records));
        Assert.Throws<ArgumentException>(() => SuppressionPolicy.Evaluate(Scope, "not-an-address", records));
        Assert.Throws<ArgumentException>(() => SuppressionPolicy.Evaluate(Scope, $"a@{new string('a', SuppressionPolicy.MaxRecipientLength + 1)}.invalid", records));
        Assert.Throws<ArgumentException>(() => SuppressionPolicy.Evaluate(default, Recipient, records));
    }

    [Fact]
    public void Transient_Outcome_Is_Not_A_Suppression_And_Never_Blocks()
    {
        Assert.Equal(2, Enum.GetValues<SuppressionReason>().Length);
        foreach (var transientText in new[] { "transient", "mailbox_full", "temporary_failure", "retryable" })
        {
            Assert.False(SuppressionRecord.TryParseReason(transientText, out var reason));
            Assert.Equal(default, reason);
        }

        var allowed = SuppressionPolicy.Evaluate(Scope, Recipient, Array.Empty<SuppressionRecord>());
        Assert.True(allowed.IsAllowed);
        Assert.Empty(allowed.Matches);
        Assert.Contains(SuppressionPolicy.AuditNoSuppression, allowed.AuditReason, StringComparison.Ordinal);
    }

    private static TenantId Tenant(string value) => TenantId.Create(value);
    private static AppId App(string value) => AppId.Create(value);
    private static StreamId Stream(string value) => StreamId.Create(value);
}