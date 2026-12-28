using System;
using System.Collections.Generic;
using Mailer.Ports;

namespace Mailer.Application.Intake;

/// <summary>
/// Fixture malware/content scan verdict for an attachment reference.
/// Only <see cref="Clean"/> is eligible for admission.
/// </summary>
public enum AttachmentScanVerdict
{
    /// <summary>No scan verdict has been recorded.</summary>
    Missing = 0,

    /// <summary>The fixture scanner verified the attachment as clean.</summary>
    Clean = 1,

    /// <summary>The scan is still in progress or queued.</summary>
    Pending = 2,

    /// <summary>The fixture scanner flagged the attachment as infected or malicious.</summary>
    Infected = 3,

    /// <summary>The scan failed or could not complete.</summary>
    Failed = 4
}

/// <summary>
/// Outcome of evaluating an attachment against <see cref="AttachmentPolicy"/>.
/// </summary>
public enum AttachmentPolicyOutcome
{
    /// <summary>The attachment satisfies all policy requirements.</summary>
    Allowed = 0,

    /// <summary>The attachment failed one or more policy requirements (fail closed).</summary>
    Denied = 1
}

/// <summary>
/// Specific reason an attachment candidate was denied by <see cref="AttachmentPolicy"/>.
/// </summary>
public enum AttachmentPolicyDenial
{
    None = 0,
    MalformedReference = 1,
    NonPrivateReference = 2,
    MissingScanVerdict = 3,
    NonCleanScanVerdict = 4,
    MissingExpiry = 5,
    ExpiredReference = 6,
    NonPositiveSize = 7,
    SizeExceedsLimit = 8,
    DisallowedContentType = 9
}

/// <summary>
/// Input metadata describing a candidate attachment reference for standalone policy evaluation.
/// </summary>
public sealed record AttachmentCandidate(
    string? Reference,
    string? ContentType,
    long SizeBytes,
    DateTimeOffset? ExpiresAt,
    AttachmentScanVerdict? ScanVerdict);

/// <summary>
/// Deterministic, fail-closed decision produced by <see cref="AttachmentPolicy"/>.
/// </summary>
public sealed record AttachmentPolicyDecision(
    AttachmentPolicyOutcome Outcome,
    AttachmentPolicyDenial Denial,
    ContentReference? ValidatedReference,
    string? NormalizedContentType,
    long? ValidatedSizeBytes,
    DateTimeOffset? ExpiresAt,
    string AuditReason)
{
    /// <summary>True when the attachment satisfied every policy rule.</summary>
    public bool IsAllowed => Outcome == AttachmentPolicyOutcome.Allowed;

    /// <summary>True when the attachment was rejected.</summary>
    public bool IsDenied => Outcome == AttachmentPolicyOutcome.Denied;
}

/// <summary>
/// Standalone bounded attachment validation policy.
/// Enforces a private opaque <see cref="ContentReference"/>, a clean fixture scan verdict,
/// an unexpired reference, positive bounded size (max 1 MiB), and an allowlisted media type
/// (<c>application/pdf</c> or <c>image/png</c>).
/// </summary>
public static class AttachmentPolicy
{
    /// <summary>Maximum allowed size per attachment: 1 MiB (1,048,576 bytes).</summary>
    public const int MaxAttachmentBytes = ContentSizeLimit.DefaultMaxBytes;

    /// <summary>PDF media type in the fixture allowlist.</summary>
    public const string PdfContentType = "application/pdf";

    /// <summary>PNG media type in the fixture allowlist.</summary>
    public const string PngContentType = "image/png";

    private static readonly HashSet<string> AllowedContentTypesSet = new(StringComparer.OrdinalIgnoreCase)
    {
        PdfContentType,
        PngContentType
    };

    private static readonly string[] DisallowedUriPrefixes =
    {
        "http://",
        "https://",
        "ftp://",
        "ftps://",
        "file://",
        "data:",
        "mailto:",
        "//"
    };

    /// <summary>Fixture allowlist of permitted attachment media types.</summary>
    public static IReadOnlySet<string> AllowedContentTypes => AllowedContentTypesSet;

    /// <summary>
    /// Evaluates an attachment candidate against the standalone policy using the supplied clock
    /// (or <see cref="TimeProvider.System"/> when <paramref name="clock"/> is null).
    /// </summary>
    public static AttachmentPolicyDecision Evaluate(
        AttachmentCandidate candidate,
        TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        var now = (clock ?? TimeProvider.System).GetUtcNow();

        if (!TryValidatePrivateOpaqueReference(candidate.Reference, out var contentRef, out var refDenial, out var refReason))
        {
            return Deny(refDenial, refReason);
        }

        if (candidate.ScanVerdict is null || candidate.ScanVerdict == AttachmentScanVerdict.Missing)
        {
            return Deny(AttachmentPolicyDenial.MissingScanVerdict, "attachment_scan_verdict_missing");
        }

        if (candidate.ScanVerdict != AttachmentScanVerdict.Clean)
        {
            return Deny(
                AttachmentPolicyDenial.NonCleanScanVerdict,
                $"attachment_scan_verdict_not_clean verdict={candidate.ScanVerdict}");
        }

        if (candidate.ExpiresAt is null)
        {
            return Deny(AttachmentPolicyDenial.MissingExpiry, "attachment_expiry_missing");
        }

        if (candidate.ExpiresAt.Value <= now)
        {
            return Deny(
                AttachmentPolicyDenial.ExpiredReference,
                $"attachment_reference_expired expires_at={candidate.ExpiresAt.Value:O} now={now:O}");
        }

        if (candidate.SizeBytes <= 0)
        {
            return Deny(
                AttachmentPolicyDenial.NonPositiveSize,
                $"attachment_size_non_positive size={candidate.SizeBytes}");
        }

        if (candidate.SizeBytes > MaxAttachmentBytes)
        {
            return Deny(
                AttachmentPolicyDenial.SizeExceedsLimit,
                $"attachment_size_exceeds_limit size={candidate.SizeBytes} max={MaxAttachmentBytes}");
        }

        if (!TryNormalizeAllowedContentType(candidate.ContentType, out var normalizedType))
        {
            return Deny(
                AttachmentPolicyDenial.DisallowedContentType,
                "attachment_content_type_disallowed");
        }

        return new AttachmentPolicyDecision(
            AttachmentPolicyOutcome.Allowed,
            AttachmentPolicyDenial.None,
            contentRef,
            normalizedType,
            candidate.SizeBytes,
            candidate.ExpiresAt.Value,
            $"attachment_allowed type={normalizedType} size={candidate.SizeBytes} expires_at={candidate.ExpiresAt.Value:O}");
    }

    private static bool TryValidatePrivateOpaqueReference(
        string? rawReference,
        out ContentReference? contentRef,
        out AttachmentPolicyDenial denial,
        out string reason)
    {
        contentRef = null;

        if (!ContentReference.TryCreate(rawReference, out var parsed) || parsed is null)
        {
            denial = AttachmentPolicyDenial.MalformedReference;
            reason = "attachment_reference_malformed";
            return false;
        }

        var value = parsed.Value;

        foreach (char c in value)
        {
            if (char.IsWhiteSpace(c))
            {
                denial = AttachmentPolicyDenial.MalformedReference;
                reason = "attachment_reference_contains_whitespace";
                return false;
            }
        }

        if (value.Contains('\\', StringComparison.Ordinal) ||
            value.Contains("..", StringComparison.Ordinal) ||
            value.Contains('?', StringComparison.Ordinal) ||
            value.Contains('#', StringComparison.Ordinal))
        {
            denial = AttachmentPolicyDenial.MalformedReference;
            reason = "attachment_reference_malformed_characters";
            return false;
        }

        foreach (var prefix in DisallowedUriPrefixes)
        {
            if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                denial = AttachmentPolicyDenial.NonPrivateReference;
                reason = "attachment_reference_not_private_opaque";
                return false;
            }
        }

        if (value.StartsWith("/", StringComparison.Ordinal))
        {
            denial = AttachmentPolicyDenial.NonPrivateReference;
            reason = "attachment_reference_not_private_opaque";
            return false;
        }

        contentRef = parsed;
        denial = AttachmentPolicyDenial.None;
        reason = string.Empty;
        return true;
    }

    private static bool TryNormalizeAllowedContentType(string? contentType, out string? normalized)
    {
        normalized = null;

        if (string.IsNullOrWhiteSpace(contentType))
        {
            return false;
        }

        if (!string.Equals(contentType, contentType.Trim(), StringComparison.Ordinal))
        {
            return false;
        }

        if (string.Equals(contentType, PdfContentType, StringComparison.OrdinalIgnoreCase))
        {
            normalized = PdfContentType;
            return true;
        }

        if (string.Equals(contentType, PngContentType, StringComparison.OrdinalIgnoreCase))
        {
            normalized = PngContentType;
            return true;
        }

        return false;
    }

    private static AttachmentPolicyDecision Deny(AttachmentPolicyDenial denial, string auditReason) =>
        new(
            AttachmentPolicyOutcome.Denied,
            denial,
            ValidatedReference: null,
            NormalizedContentType: null,
            ValidatedSizeBytes: null,
            ExpiresAt: null,
            AuditReason: auditReason);
}
