using System;
using System.Collections.Generic;

namespace Mailer.Domain.Tenancy;

/// <summary>
/// Explicit verification lifecycle state for a domain ownership challenge.
/// </summary>
public enum DomainVerificationStatus
{
    /// <summary>The challenge has been issued and awaits DNS TXT verification.</summary>
    Pending = 0,

    /// <summary>The DNS TXT record matched the challenge token and ownership was confirmed.</summary>
    Verified = 1,

    /// <summary>Verification failed or DNS drift invalidated a previously verified domain.</summary>
    Failed = 2
}

/// <summary>
/// Immutable domain ownership challenge bound to a single tenancy <see cref="Scope"/> and
/// normalized domain name. Created only through <see cref="CreatePending"/> or
/// <see cref="Reconstitute"/>, with explicit state transitions for verification and failure/drift.
/// </summary>
public sealed class DomainChallenge
{
    /// <summary>Maximum accepted domain name length in characters (RFC 1035).</summary>
    public const int MaxDomainLength = 253;

    /// <summary>Maximum accepted verification token length in characters.</summary>
    public const int MaxTokenLength = 128;

    /// <summary>Minimum accepted verification token length in characters.</summary>
    public const int MinTokenLength = 16;

    /// <summary>Maximum accepted failure reason length in characters.</summary>
    public const int MaxFailureReasonLength = 512;

    /// <summary>DNS TXT record label prefix used for Mailer domain ownership challenges.</summary>
    public const string ChallengeLabelPrefix = "_mailer-challenge.";

    /// <summary>The opaque challenge identifier. Never <see cref="Guid.Empty"/>.</summary>
    public Guid Id { get; }

    /// <summary>The tenancy scope that owns this domain challenge. Never default.</summary>
    public Scope Scope { get; }

    /// <summary>The normalized lowercase ASCII domain name being verified.</summary>
    public string Domain { get; }

    /// <summary>The DNS TXT record name where <see cref="VerificationToken"/> must be published.</summary>
    public string ChallengeRecordName => $"{ChallengeLabelPrefix}{Domain}";

    /// <summary>The opaque ownership token expected in the DNS TXT record.</summary>
    public string VerificationToken { get; }

    /// <summary>The explicit verification state (<see cref="DomainVerificationStatus"/>).</summary>
    public DomainVerificationStatus Status { get; }

    /// <summary>When the challenge was created.</summary>
    public DateTimeOffset CreatedAt { get; }

    /// <summary>When the challenge was last checked against DNS, if ever.</summary>
    public DateTimeOffset? LastCheckedAt { get; }

    /// <summary>When the challenge was verified, if currently <see cref="DomainVerificationStatus.Verified"/>.</summary>
    public DateTimeOffset? VerifiedAt { get; }

    /// <summary>Non-sensitive reason when <see cref="Status"/> is <see cref="DomainVerificationStatus.Failed"/>.</summary>
    public string? FailureReason { get; }

    /// <summary>True when the domain challenge is currently verified.</summary>
    public bool IsVerified => Status == DomainVerificationStatus.Verified;

    private DomainChallenge(
        Guid id,
        Scope scope,
        string domain,
        string verificationToken,
        DomainVerificationStatus status,
        DateTimeOffset createdAt,
        DateTimeOffset? lastCheckedAt,
        DateTimeOffset? verifiedAt,
        string? failureReason)
    {
        Id = id;
        Scope = scope;
        Domain = domain;
        VerificationToken = verificationToken;
        Status = status;
        CreatedAt = createdAt;
        LastCheckedAt = lastCheckedAt;
        VerifiedAt = verifiedAt;
        FailureReason = failureReason;
    }

    /// <summary>
    /// Creates a new <see cref="DomainVerificationStatus.Pending"/> challenge for a scope and domain.
    /// </summary>
    public static DomainChallenge CreatePending(
        Guid id,
        Scope scope,
        string? domain,
        string? verificationToken,
        DateTimeOffset createdAt)
    {
        ValidateCommon(id, scope, createdAt);
        var normalizedDomain = NormalizeAndValidateDomain(domain);
        var validatedToken = ValidateToken(verificationToken);

        return new DomainChallenge(
            id,
            scope,
            normalizedDomain,
            validatedToken,
            DomainVerificationStatus.Pending,
            createdAt,
            lastCheckedAt: null,
            verifiedAt: null,
            failureReason: null);
    }

    /// <summary>
    /// Reconstitutes a challenge from persisted state, enforcing state invariants.
    /// </summary>
    public static DomainChallenge Reconstitute(
        Guid id,
        Scope scope,
        string? domain,
        string? verificationToken,
        DomainVerificationStatus status,
        DateTimeOffset createdAt,
        DateTimeOffset? lastCheckedAt,
        DateTimeOffset? verifiedAt,
        string? failureReason)
    {
        ValidateCommon(id, scope, createdAt);
        if (!Enum.IsDefined(status))
        {
            throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown domain verification status.");
        }

        var normalizedDomain = NormalizeAndValidateDomain(domain);
        var validatedToken = ValidateToken(verificationToken);

        switch (status)
        {
            case DomainVerificationStatus.Pending:
                if (verifiedAt is not null)
                {
                    throw new ArgumentException("A pending challenge cannot have a verification timestamp.", nameof(verifiedAt));
                }

                if (!string.IsNullOrWhiteSpace(failureReason))
                {
                    throw new ArgumentException("A pending challenge cannot have a failure reason.", nameof(failureReason));
                }

                return new DomainChallenge(
                    id, scope, normalizedDomain, validatedToken, status, createdAt, lastCheckedAt, null, null);

            case DomainVerificationStatus.Verified:
                if (verifiedAt is null || verifiedAt.Value == default)
                {
                    throw new ArgumentException("A verified challenge requires a verification timestamp.", nameof(verifiedAt));
                }

                if (!string.IsNullOrWhiteSpace(failureReason))
                {
                    throw new ArgumentException("A verified challenge cannot have a failure reason.", nameof(failureReason));
                }

                return new DomainChallenge(
                    id,
                    scope,
                    normalizedDomain,
                    validatedToken,
                    status,
                    createdAt,
                    lastCheckedAt ?? verifiedAt,
                    verifiedAt,
                    null);

            case DomainVerificationStatus.Failed:
                var normalizedReason = ValidateFailureReason(failureReason);
                if (lastCheckedAt is null || lastCheckedAt.Value == default)
                {
                    throw new ArgumentException("A failed challenge requires a check timestamp.", nameof(lastCheckedAt));
                }

                return new DomainChallenge(
                    id,
                    scope,
                    normalizedDomain,
                    validatedToken,
                    status,
                    createdAt,
                    lastCheckedAt,
                    verifiedAt: null,
                    normalizedReason);

            default:
                throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown domain verification status.");
        }
    }

    /// <summary>
    /// Transitions this challenge to <see cref="DomainVerificationStatus.Verified"/>.
    /// </summary>
    public DomainChallenge MarkVerified(DateTimeOffset verifiedAt)
    {
        if (verifiedAt == default)
        {
            throw new ArgumentException("Verification timestamp is required.", nameof(verifiedAt));
        }

        if (verifiedAt < CreatedAt)
        {
            throw new ArgumentException("Verification timestamp cannot precede challenge creation.", nameof(verifiedAt));
        }

        return new DomainChallenge(
            Id,
            Scope,
            Domain,
            VerificationToken,
            DomainVerificationStatus.Verified,
            CreatedAt,
            lastCheckedAt: verifiedAt,
            verifiedAt: verifiedAt,
            failureReason: null);
    }

    /// <summary>
    /// Transitions this challenge to <see cref="DomainVerificationStatus.Failed"/> with an explicit reason.
    /// </summary>
    public DomainChallenge MarkFailed(DateTimeOffset checkedAt, string? reason)
    {
        if (checkedAt == default)
        {
            throw new ArgumentException("Check timestamp is required.", nameof(checkedAt));
        }

        if (checkedAt < CreatedAt)
        {
            throw new ArgumentException("Check timestamp cannot precede challenge creation.", nameof(checkedAt));
        }

        var validatedReason = ValidateFailureReason(reason);

        return new DomainChallenge(
            Id,
            Scope,
            Domain,
            VerificationToken,
            DomainVerificationStatus.Failed,
            CreatedAt,
            lastCheckedAt: checkedAt,
            verifiedAt: null,
            failureReason: validatedReason);
    }

    /// <summary>
    /// Returns true only when <paramref name="scope"/>, <paramref name="domain"/> and
    /// <paramref name="token"/> all match this challenge's ownership binding.
    /// </summary>
    public bool OwnsToken(Scope scope, string? domain, string? token)
    {
        if (scope != Scope || string.IsNullOrWhiteSpace(domain) || string.IsNullOrEmpty(token))
        {
            return false;
        }

        string normalized;
        try
        {
            normalized = NormalizeAndValidateDomain(domain);
        }
        catch (ArgumentException)
        {
            return false;
        }

        return string.Equals(Domain, normalized, StringComparison.Ordinal)
            && string.Equals(VerificationToken, token, StringComparison.Ordinal);
    }

    /// <summary>
    /// Checks whether any observed DNS TXT record proves ownership for this challenge.
    /// </summary>
    public bool MatchesDnsTxtRecords(IReadOnlyCollection<string>? txtRecords)
    {
        if (txtRecords is null || txtRecords.Count == 0)
        {
            return false;
        }

        foreach (var record in txtRecords)
        {
            if (string.Equals(record?.Trim(), VerificationToken, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Normalizes and validates a domain name as lowercase ASCII labels separated by '.'.
    /// </summary>
    public static string NormalizeAndValidateDomain(string? domain)
    {
        if (domain is null)
        {
            throw new ArgumentNullException(nameof(domain));
        }

        var trimmed = domain.Trim().TrimEnd('.');
        if (trimmed.Length == 0 || trimmed.Length > MaxDomainLength)
        {
            throw new ArgumentException(
                $"Domain name must be between 1 and {MaxDomainLength} characters.",
                nameof(domain));
        }

        var normalized = trimmed.ToLowerInvariant();
        var labels = normalized.Split('.');
        if (labels.Length < 2)
        {
            throw new ArgumentException(
                "Domain name must include at least two DNS labels.",
                nameof(domain));
        }

        foreach (var label in labels)
        {
            if (label.Length is 0 or > 63)
            {
                throw new ArgumentException(
                    "Each DNS label must be between 1 and 63 characters.",
                    nameof(domain));
            }

            if (!char.IsAsciiLetterOrDigit(label[0]) || !char.IsAsciiLetterOrDigit(label[^1]))
            {
                throw new ArgumentException(
                    "DNS labels must start and end with an ASCII letter or digit.",
                    nameof(domain));
            }

            foreach (char c in label)
            {
                if (!char.IsAsciiLetterOrDigit(c) && c != '-')
                {
                    throw new ArgumentException(
                        "DNS labels may contain only ASCII letters, digits, and '-'.",
                        nameof(domain));
                }
            }
        }

        return normalized;
    }

    /// <summary>Canonical log form without exposing raw token material.</summary>
    public override string ToString() => $"{Id} {Scope} {Domain} ({Status})";

    private static void ValidateCommon(Guid id, Scope scope, DateTimeOffset createdAt)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("A domain challenge requires a non-empty identifier.", nameof(id));
        }

        if (scope.Equals(default(Scope)))
        {
            throw new ArgumentException(
                "A domain challenge requires a valid tenancy scope; the default scope is not allowed.",
                nameof(scope));
        }

        if (createdAt == default)
        {
            throw new ArgumentException("Creation timestamp is required.", nameof(createdAt));
        }
    }

    private static string ValidateToken(string? token)
    {
        if (token is null)
        {
            throw new ArgumentNullException(nameof(token));
        }

        if (token.Length < MinTokenLength || token.Length > MaxTokenLength)
        {
            throw new ArgumentException(
                $"Verification token must be between {MinTokenLength} and {MaxTokenLength} characters.",
                nameof(token));
        }

        foreach (char c in token)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '=' or '.'))
            {
                throw new ArgumentException(
                    "Verification token may contain only ASCII letters, digits, '-', '_', '=' and '.'.",
                    nameof(token));
            }
        }

        return token;
    }

    private static string ValidateFailureReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new ArgumentException("A failure reason is required.", nameof(reason));
        }

        var trimmed = reason.Trim();
        if (trimmed.Length > MaxFailureReasonLength)
        {
            throw new ArgumentException(
                $"Failure reason must not exceed {MaxFailureReasonLength} characters.",
                nameof(reason));
        }

        return trimmed;
    }
}
