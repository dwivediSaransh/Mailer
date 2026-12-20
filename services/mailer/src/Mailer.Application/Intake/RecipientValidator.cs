using System;
using System.Collections.Generic;
using System.Linq;

namespace Mailer.Application.Intake;

/// <summary>
/// Runtime posture for recipient admission, kept local to Application so the intake layer never
/// references Infrastructure (which owns <c>RuntimeMode</c> and the local transport guard) and so
/// the same rules apply to any host composition root.
/// </summary>
public enum RecipientValidationMode
{
    /// <summary>Local/test runtime: only synthetic fixture addresses are deliverable.</summary>
    Local,

    /// <summary>
    /// Remote runtime: syntactically valid public destinations only. Reserved, single-label and
    /// local/reserved domains are rejected because they are not deliverable outside a test network.
    /// </summary>
    Remote
}

/// <summary>
/// Outcome of validating a bounded recipient list. Only <see cref="RecipientValidationStatus.Valid"/>
/// carries recipients, so a denial can never be mistaken for an accepted set.
/// </summary>
public enum RecipientValidationStatus
{
    /// <summary>The list is non-empty, within the bound and every address is valid for the mode.</summary>
    Valid,

    /// <summary>The recipient list is null or empty; a message must name at least one recipient.</summary>
    EmptyRecipients,

    /// <summary>The list exceeds the per-stream recipient bound for this request.</summary>
    TooManyRecipients,

    /// <summary>
    /// An address is malformed: list/display syntax, missing or repeated '@', an invalid local part
    /// or domain, or the length bound is exceeded.
    /// </summary>
    InvalidAddress,

    /// <summary>
    /// An address carries CR/LF, another control character or internal whitespace, i.e. a header
    /// injection or raw MIME payload that must never be accepted as a recipient.
    /// </summary>
    HeaderInjection,

    /// <summary>
    /// A syntactically plausible address is not deliverable in this mode: a non-synthetic fixture
    /// in Local, or a reserved/local/single-label domain in Remote.
    /// </summary>
    UnsafeLocalRecipient
}

/// <summary>
/// Result of <see cref="RecipientValidator.Validate"/>. The result is immutable, carries the trimmed
/// recipients only when valid, and never carries a credential, tenant or provider value.
/// </summary>
public sealed record RecipientValidationResult
{
    /// <summary>The validation outcome; only <see cref="RecipientValidationStatus.Valid"/> is usable.</summary>
    public required RecipientValidationStatus Status { get; init; }

    /// <summary>True only when the list is non-empty, within bound and every address is valid.</summary>
    public bool IsValid => Status == RecipientValidationStatus.Valid;

    /// <summary>The trimmed recipients when valid; null for every denial so a denial never carries an accepted set.</summary>
    public IReadOnlyList<string>? Recipients { get; init; }

    /// <summary>Bounded, non-sensitive machine reason for a denial; empty when valid.</summary>
    public string Reason { get; init; } = string.Empty;

    internal static RecipientValidationResult Reject(RecipientValidationStatus status, string reason)
        => new() { Status = status, Reason = reason };

    internal static RecipientValidationResult Accept(IReadOnlyList<string> recipients)
        => new() { Status = RecipientValidationStatus.Valid, Recipients = recipients, Reason = string.Empty };
}

/// <summary>
/// Validates the recipient addresses of an intake request before any persistence, rendering or
/// transport admission. The method is pure: no I/O, no lookup, no logging and no use of a
/// caller-selected tenant, provider or credential. It rejects malformed and injected addresses
/// (including raw MIME blocks), unsafe local/reserved recipients, an empty list and a list that
/// exceeds the per-stream recipient bound.
/// </summary>
public static class RecipientValidator
{
    /// <summary>Initial per-stream intake bound: 10 recipients per request (API_CONTRACT.md proposed conservative default).</summary>
    public const int MaxRecipientsPerRequest = 10;

    /// <summary>Upper bound for one address, including the local part and domain.</summary>
    public const int MaxAddressLength = 254;

    /// <summary>Upper bound for the local part (RFC 5321 path limit).</summary>
    public const int MaxLocalPartLength = 64;

    private const int MaxDomainLabelLength = 63;

    private const int BoundedLength = 120;

    private static readonly string[] SyntheticDomains =
    [
        "example.com",
        "example.net",
        "example.org",
        "example.edu"
    ];

    private static readonly string[] ReservedTlds =
    [
        "invalid",
        "test",
        "example",
        "localhost",
        "local",
        "internal",
        "home.arpa"
    ];

    /// <summary>
    /// Validates a recipient list for the given runtime posture.
    /// </summary>
    /// <param name="recipients">The requested addresses; null or empty is denied.</param>
    /// <param name="mode">The runtime posture that determines which destinations are deliverable.</param>
    /// <param name="maxRecipients">
    /// The per-stream recipient bound for this intake. Defaults to
    /// <see cref="MaxRecipientsPerRequest"/>; a value below 1 is a caller error and throws.
    /// </param>
    /// <returns>
    /// The validation result. When valid, <see cref="RecipientValidationResult.Recipients"/> contains
    /// the trimmed addresses in input order; otherwise it is null and <see cref="Reason"/> is bounded.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxRecipients"/> is below 1.</exception>
    public static RecipientValidationResult Validate(
        IReadOnlyList<string>? recipients,
        RecipientValidationMode mode,
        int maxRecipients = MaxRecipientsPerRequest)
    {
        if (maxRecipients < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxRecipients),
                maxRecipients,
                "The per-stream recipient bound must be at least 1.");
        }

        if (recipients is null || recipients.Count == 0)
        {
            return RecipientValidationResult.Reject(
                RecipientValidationStatus.EmptyRecipients,
                "At least one recipient is required.");
        }

        if (recipients.Count > maxRecipients)
        {
            return RecipientValidationResult.Reject(
                RecipientValidationStatus.TooManyRecipients,
                $"Recipients exceed the {maxRecipients}-recipient bound for this stream (found {recipients.Count}).");
        }

        var validated = new string[recipients.Count];
        for (int index = 0; index < recipients.Count; index++)
        {
            RecipientValidationResult? denial = ValidateAddress(recipients[index], mode, out string trimmed);
            if (denial is not null)
            {
                return denial;
            }

            validated[index] = trimmed;
        }

        return RecipientValidationResult.Accept(validated);
    }

    /// <summary>
    /// Validates one address. Returns null when valid and writes the trimmed value to
    /// <paramref name="trimmed"/>; otherwise returns the denial result.
    /// </summary>
    private static RecipientValidationResult? ValidateAddress(string? raw, RecipientValidationMode mode, out string trimmed)
    {
        trimmed = string.Empty;

        if (raw is null)
        {
            return RecipientValidationResult.Reject(
                RecipientValidationStatus.InvalidAddress,
                "Recipient address must not be null.");
        }

        string address = raw.Trim();

        if (address.Length == 0)
        {
            return RecipientValidationResult.Reject(
                RecipientValidationStatus.InvalidAddress,
                "Recipient address must not be empty.");
        }

        if (address.Length > MaxAddressLength)
        {
            return RecipientValidationResult.Reject(
                RecipientValidationStatus.InvalidAddress,
                $"Recipient address must not exceed {MaxAddressLength} characters.");
        }

        // CR and LF are the header-injection vectors and are checked before address syntax so a
        // raw MIME block is reported as injection, not as a malformed address.
        if (address.Any(c => c is '\r' or '\n'))
        {
            return RecipientValidationResult.Reject(
                RecipientValidationStatus.HeaderInjection,
                $"Recipient address must not contain CR or LF (header injection or raw MIME): '{Bounded(address)}'.");
        }

        if (address.Any(char.IsControl))
        {
            return RecipientValidationResult.Reject(
                RecipientValidationStatus.HeaderInjection,
                $"Recipient address must not contain control characters (header injection or raw MIME): '{Bounded(address)}'.");
        }

        // A list, display name or quoted/local-string syntax is not a single recipient and is a
        // header-injection vector when rendered into a message.
        if (address.Any(c => c is ',' or ';' or '<' or '>' or '"' or '\\'))
        {
            return RecipientValidationResult.Reject(
                RecipientValidationStatus.InvalidAddress,
                $"Recipient address must be a single bare address, not a list or display name: '{Bounded(address)}'.");
        }

        // Internal whitespace is rejected too so a space cannot smuggle a second address or a
        // header into a field that is later parsed without it.
        if (address.Any(char.IsWhiteSpace))
        {
            return RecipientValidationResult.Reject(
                RecipientValidationStatus.HeaderInjection,
                $"Recipient address must not contain internal whitespace (header injection): '{Bounded(address)}'.");
        }

        int at = address.IndexOf('@');
        if (at <= 0 || at != address.LastIndexOf('@'))
        {
            return RecipientValidationResult.Reject(
                RecipientValidationStatus.InvalidAddress,
                $"Recipient address must contain exactly one '@': '{Bounded(address)}'.");
        }

        string localPart = address[..at];
        string domain = address[(at + 1)..];

        if (localPart.Length == 0 || localPart.Length > MaxLocalPartLength)
        {
            return RecipientValidationResult.Reject(
                RecipientValidationStatus.InvalidAddress,
                $"Recipient address has an invalid local part (length): '{Bounded(address)}'.");
        }

        if (localPart[0] == '.' || localPart[^1] == '.' || localPart.Contains(".."))
        {
            return RecipientValidationResult.Reject(
                RecipientValidationStatus.InvalidAddress,
                $"Recipient address has an invalid local part (leading, trailing or consecutive dot): '{Bounded(address)}'.");
        }

        DomainCheck domainCheck = CheckDomain(domain, mode);
        if (domainCheck == DomainCheck.Malformed)
        {
            return RecipientValidationResult.Reject(
                RecipientValidationStatus.InvalidAddress,
                $"Recipient address has an invalid domain: '{Bounded(address)}'.");
        }

        if (domainCheck == DomainCheck.Unsafe)
        {
            return RecipientValidationResult.Reject(
                RecipientValidationStatus.UnsafeLocalRecipient,
                $"Recipient address '{Bounded(address)}' is not deliverable in {mode} mode (reserved, local or non-synthetic domain).");
        }

        trimmed = address;
        return null;
    }

    private static DomainCheck CheckDomain(string domain, RecipientValidationMode mode)
    {
        if (domain.Length == 0)
        {
            return DomainCheck.Malformed;
        }

        string[] labels = domain.Split('.');
        if (labels.Length < 2)
        {
            // A single-label host (localhost, an intranet name or a bare ".local" style target)
            // cannot be routed as an Internet destination.
            return DomainCheck.Unsafe;
        }

        foreach (string label in labels)
        {
            if (!IsValidLabel(label))
            {
                return DomainCheck.Malformed;
            }
        }

        if (mode == RecipientValidationMode.Local)
        {
            return IsSyntheticDomain(domain) ? DomainCheck.Valid : DomainCheck.Unsafe;
        }

        string tld = labels[^1].ToLowerInvariant();
        return ReservedTlds.Contains(tld, StringComparer.Ordinal) ? DomainCheck.Unsafe : DomainCheck.Valid;
    }

    private static bool IsValidLabel(string label)
    {
        if (label.Length == 0 || label.Length > MaxDomainLabelLength)
        {
            return false;
        }

        if (label[0] == '-' || label[^1] == '-')
        {
            return false;
        }

        foreach (char c in label)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '-')
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsSyntheticDomain(string domain)
    {
        string normalized = domain.TrimEnd('.').ToLowerInvariant();

        foreach (string allowed in SyntheticDomains)
        {
            if (string.Equals(normalized, allowed, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return normalized.EndsWith(".invalid", StringComparison.Ordinal)
            || normalized.EndsWith(".localhost", StringComparison.Ordinal)
            || normalized.EndsWith(".example", StringComparison.Ordinal)
            // A two-label .test name is synthetic; a longer name such as example.com.evil.test is
            // not, because the reserved suffix alone must not launder an unregistered parent domain.
            || (normalized.EndsWith(".test", StringComparison.Ordinal) && normalized.Split('.').Length == 2);
    }

    private static string Bounded(string value) =>
        value.Length <= BoundedLength ? value : string.Concat(value.AsSpan(0, BoundedLength), "...");

    private enum DomainCheck
    {
        Valid,
        Malformed,
        Unsafe
    }
}