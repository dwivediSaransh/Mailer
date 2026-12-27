using System;
using Mailer.Domain.Tenancy;

namespace Mailer.Domain.Usage;

/// <summary>
/// Bounded usage outcome category for recipient usage metering.
/// <see cref="Accepted"/> represents intake or transport acceptance only, never inbox delivery.
/// </summary>
public enum UsageCategory
{
    Accepted = 0,
    Rejected = 1,
    Suppressed = 2
}

/// <summary>
/// One immutable recipient usage fact within a tenancy scope.
/// The metering identity is <c>(Scope, SourceNamespace, SourceEventId, RecipientKey)</c>;
/// <see cref="Category"/> and <see cref="PayloadDigest"/> are immutable attributes of that fact
/// rather than extra key columns, so the same source event and recipient can never be metered twice.
/// </summary>
public sealed record UsageFact
{
    public const int MaxSourceNamespaceLength = 100;
    public const int MaxSourceEventIdLength = 200;
    public const int MaxRecipientKeyLength = 200;
    public const int MaxPayloadDigestLength = 128;

    public Guid Id { get; }

    public Scope Scope { get; }

    public string SourceNamespace { get; }

    public string SourceEventId { get; }

    /// <summary>
    /// Stable opaque recipient identity (never a raw email address).
    /// </summary>
    public string RecipientKey { get; }

    public UsageCategory Category { get; }

    public string PayloadDigest { get; }

    public DateTimeOffset OccurredAt { get; }

    private UsageFact(
        Guid id,
        Scope scope,
        string sourceNamespace,
        string sourceEventId,
        string recipientKey,
        UsageCategory category,
        string payloadDigest,
        DateTimeOffset occurredAt)
    {
        Id = id;
        Scope = scope;
        SourceNamespace = sourceNamespace;
        SourceEventId = sourceEventId;
        RecipientKey = recipientKey;
        Category = category;
        PayloadDigest = payloadDigest;
        OccurredAt = occurredAt;
    }

    /// <summary>
    /// Validates and constructs an immutable <see cref="UsageFact"/>.
    /// </summary>
    public static UsageFact Create(
        Guid id,
        Scope scope,
        string sourceNamespace,
        string sourceEventId,
        string recipientKey,
        UsageCategory category,
        string payloadDigest,
        DateTimeOffset occurredAt)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("A usage fact requires a non-empty identity.", nameof(id));
        }

        if (scope == default)
        {
            throw new ArgumentException("A usage fact requires a non-default tenancy scope.", nameof(scope));
        }

        Scope.Create(scope.Tenant, scope.App, scope.Stream);

        RequireToken(sourceNamespace, MaxSourceNamespaceLength, nameof(sourceNamespace), "source namespace");
        RequireToken(sourceEventId, MaxSourceEventIdLength, nameof(sourceEventId), "source event id");
        RequireToken(recipientKey, MaxRecipientKeyLength, nameof(recipientKey), "recipient key");

        if (recipientKey.Contains('@', StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "A usage fact recipient key must be an opaque identity, not a raw email address.",
                nameof(recipientKey));
        }

        if (!Enum.IsDefined(category))
        {
            throw new ArgumentException($"Unknown usage category '{category}'.", nameof(category));
        }

        RequireToken(payloadDigest, MaxPayloadDigestLength, nameof(payloadDigest), "payload digest");

        if (occurredAt == default)
        {
            throw new ArgumentException("A usage fact requires an occurrence timestamp.", nameof(occurredAt));
        }

        return new UsageFact(
            id,
            scope,
            sourceNamespace,
            sourceEventId,
            recipientKey,
            category,
            payloadDigest,
            occurredAt);
    }

    private static void RequireToken(string value, int maxLength, string paramName, string label)
    {
        if (string.IsNullOrEmpty(value))
        {
            throw new ArgumentException($"A usage fact {label} must not be empty.", paramName);
        }

        if (value.Length > maxLength)
        {
            throw new ArgumentException(
                $"A usage fact {label} must not exceed {maxLength} characters.",
                paramName);
        }

        if (value != value.Trim())
        {
            throw new ArgumentException(
                $"A usage fact {label} must not have leading or trailing whitespace.",
                paramName);
        }

        foreach (var ch in value)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch))
            {
                throw new ArgumentException(
                    $"A usage fact {label} must not contain whitespace or control characters.",
                    paramName);
            }
        }
    }
}

/// <summary>
/// Scoped usage aggregate separating event counts (distinct source events per recipient) from
/// distinct recipient counts, and keeping accepted, rejected, and suppressed totals separate.
/// </summary>
public sealed record UsageSummary(
    Scope Scope,
    long AcceptedEvents,
    long RejectedEvents,
    long SuppressedEvents,
    long TotalEvents,
    long DistinctAcceptedRecipients,
    long DistinctRejectedRecipients,
    long DistinctSuppressedRecipients,
    long DistinctRecipients);
