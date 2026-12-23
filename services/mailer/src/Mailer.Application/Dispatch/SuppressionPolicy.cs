using System;
using System.Collections.Generic;
using System.Linq;
using Mailer.Domain.Suppression;
using Mailer.Domain.Tenancy;

namespace Mailer.Application.Dispatch;

/// <summary>
/// Outcome of one pre-send suppression evaluation.
/// </summary>
public enum SuppressionPolicyOutcome
{
    /// <summary>No confirmed ledger row blocks this recipient at this scope.</summary>
    Allowed = 0,

    /// <summary>At least one confirmed row blocks this recipient at this scope.</summary>
    Blocked = 1
}

/// <summary>
/// The admission answer for one recipient at one scope. <see cref="Matches"/> carries every ledger
/// row that applies (there may be several: a tenant block plus a stream block), and
/// <see cref="AuditReason"/> is the stable, human-readable evidence an audit or a 4xx mapping can
/// quote without re-querying the ledger. The decision is a pure function of (scope, recipient,
/// ledger rows): it takes no route, transport or attempt input, so a block cannot be dodged by
/// choosing another candidate - every candidate sees the same decision.
/// </summary>
public sealed record SuppressionPolicyDecision(
    SuppressionPolicyOutcome Outcome,
    string Recipient,
    string ScopeDescription,
    IReadOnlyList<SuppressionRecord> Matches,
    string AuditReason)
{
    /// <summary>True when a confirmed suppression blocks admission.</summary>
    public bool IsBlocked => Outcome == SuppressionPolicyOutcome.Blocked;

    /// <summary>True when the ledger has no blocking row for this recipient and scope.</summary>
    public bool IsAllowed => Outcome == SuppressionPolicyOutcome.Allowed;
}

/// <summary>
/// Pre-send suppression policy: the gate that decides whether a recipient may be handed to any
/// candidate route right now. It consumes only confirmed ledger rows (the domain has no transient
/// reason, so a greylist, mailbox-busy or other retryable failure is never an input) and fails
/// closed: a malformed recipient, an empty scope or an unknown scope component throws instead of
/// silently allowing.
/// </summary>
public static class SuppressionPolicy
{
    /// <summary>Audit prefix for a blocked decision.</summary>
    public const string AuditRecipientSuppressed = "recipient_suppressed";

    /// <summary>Audit reason when the ledger holds no blocking row.</summary>
    public const string AuditNoSuppression = "no_suppression_record";

    /// <summary>Maximum recipient length, kept equal to the domain ledger's limit.</summary>
    public const int MaxRecipientLength = SuppressionRecord.MaxRecipientLength;

    /// <summary>
    /// Evaluates the ledger for the exact recipient and scope. Rows are matched by the same
    /// trimmed recipient string the store persists and by the scope chain (global covers all,
    /// tenant/app/stream require every component they cover), so a narrower block never leaks
    /// into another app, stream or tenant while a broader block still covers the scopes inside
    /// it. Results are ordered by creation time then id for deterministic audit output.
    /// </summary>
    /// <exception cref="ArgumentException">The scope is default, the recipient is empty, padded
    /// internally, over the length limit, or the ledger element is null.</exception>
    public static SuppressionPolicyDecision Evaluate(
        Scope scope,
        string recipient,
        IEnumerable<SuppressionRecord> records)
    {
        if (scope == default)
        {
            throw new ArgumentException("A suppression policy evaluation requires a non-default tenancy grant.", nameof(scope));
        }

        if (records is null)
        {
            throw new ArgumentNullException(nameof(records));
        }

        var normalized = NormalizeRecipient(recipient);
        var scopeDescription = DescribeScope(scope);

        var matches = records
            .Where(record => record is not null
                && record.AppliesTo(scope)
                && string.Equals(record.Recipient, normalized, StringComparison.Ordinal))
            .OrderBy(record => record.CreatedAt)
            .ThenBy(record => record.Id)
            .ToList();

        if (matches.Count == 0)
        {
            return new SuppressionPolicyDecision(
                SuppressionPolicyOutcome.Allowed,
                normalized,
                scopeDescription,
                Array.Empty<SuppressionRecord>(),
                $"{AuditNoSuppression} recipient={normalized} scope={scopeDescription}");
        }

        var audit = string.Join(
            "; ",
            matches.Select(record =>
                $"{AuditRecipientSuppressed} reason={ReasonText(record.Reason)} source={SourceLabel(record)} " +
                $"recipient={normalized} scope={scopeDescription} record={record.Id} created={record.CreatedAt:O}"));

        return new SuppressionPolicyDecision(
            SuppressionPolicyOutcome.Blocked,
            normalized,
            scopeDescription,
            matches,
            audit);
    }

    private static string NormalizeRecipient(string recipient)
    {
        if (recipient is null)
        {
            throw new ArgumentNullException(nameof(recipient));
        }

        var normalized = recipient.Trim();
        if (normalized.Length is 0 or > MaxRecipientLength)
        {
            throw new ArgumentException($"A recipient must be between 1 and {MaxRecipientLength} characters.", nameof(recipient));
        }

        if (normalized.Any(char.IsWhiteSpace) || normalized.Any(char.IsControl))
        {
            throw new ArgumentException("A recipient must not contain whitespace or control characters.", nameof(recipient));
        }

        if (!normalized.Contains('@'))
        {
            throw new ArgumentException("A recipient must contain an address separator.", nameof(recipient));
        }

        return normalized;
    }

    private static string DescribeScope(Scope scope) =>
        $"tenant={scope.Tenant.Value} app={scope.App.Value} stream={scope.Stream.Value}";

    private static string SourceLabel(SuppressionRecord record) =>
        record.SourceNamespace is null
            ? "programmatic"
            : $"{record.SourceNamespace}/{record.SourceEventId}";

    private static string ReasonText(SuppressionReason reason) => reason switch
    {
        SuppressionReason.InvalidRecipient => "invalid_recipient",
        SuppressionReason.Complaint => "complaint",
        _ => throw new ArgumentException($"Unknown suppression reason '{reason}'.", nameof(reason))
    };
}