using System;
using System.Collections.Generic;
using System.Linq;
using Mailer.Domain.Tenancy;

namespace Mailer.Domain.Consent;

/// <summary>
/// The lifecycle state of a recipient's consent record. Default is <see cref="Denied"/> (fail-closed)
/// so an unrecorded or default-initialized consent state never permits delivery.
/// </summary>
public enum ConsentStatus
{
    Denied = 0,
    Granted = 1,
    Withdrawn = 2
}

/// <summary>
/// Provenance of a consent or preference change. Purchased, scraped, and unknown sources are
/// explicitly represented so callers cannot disguise them as valid opt-ins and domain factories
/// can reject them deterministically.
/// </summary>
public enum ConsentSourceKind
{
    Unknown = 0,
    ExplicitOptIn = 1,
    DoubleOptIn = 2,
    PreferenceCenter = 3,
    ApiOptIn = 4,
    PurchasedList = 5,
    ScrapedList = 6
}

/// <summary>
/// Immutable consent record capturing tenancy scope, normalized recipient, purpose, monotonic
/// version, verified opt-in source, and optional withdrawal metadata.
/// Default state is denied: <see cref="IsEffective"/> is true only when status is
/// <see cref="ConsentStatus.Granted"/> with no withdrawal timestamp and a non-default scope.
/// </summary>
public sealed record ConsentRecord
{
    public const int MaxRecipientLength = 254;
    public const int MaxPurposeLength = 100;
    public const int MaxSourceReferenceLength = 200;
    public const int MaxReasonLength = 500;

    public Guid Id { get; }

    public Scope Scope { get; }

    public string Recipient { get; }

    public string Purpose { get; }

    public int Version { get; }

    public ConsentStatus Status { get; }

    public ConsentSourceKind SourceKind { get; }

    public string SourceReference { get; }

    public DateTimeOffset RecordedAt { get; }

    public DateTimeOffset? WithdrawnAt { get; }

    public string? WithdrawalSource { get; }

    public string? WithdrawalReason { get; }

    /// <summary>
    /// True only when consent is explicitly granted, not withdrawn, and bound to a valid scope.
    /// Any default, denied, or withdrawn record returns false.
    /// </summary>
    public bool IsEffective =>
        Scope != default
        && Status == ConsentStatus.Granted
        && WithdrawnAt is null;

    private ConsentRecord(
        Guid id,
        Scope scope,
        string recipient,
        string purpose,
        int version,
        ConsentStatus status,
        ConsentSourceKind sourceKind,
        string sourceReference,
        DateTimeOffset recordedAt,
        DateTimeOffset? withdrawnAt,
        string? withdrawalSource,
        string? withdrawalReason)
    {
        Id = id;
        Scope = scope;
        Recipient = recipient;
        Purpose = purpose;
        Version = version;
        Status = status;
        SourceKind = sourceKind;
        SourceReference = sourceReference;
        RecordedAt = recordedAt;
        WithdrawnAt = withdrawnAt;
        WithdrawalSource = withdrawalSource;
        WithdrawalReason = withdrawalReason;
    }

    /// <summary>
    /// Records an explicit consent grant. Rejects default scopes, malformed recipients,
    /// non-positive versions, and prohibited sources (such as purchased or scraped lists).
    /// </summary>
    public static ConsentRecord Grant(
        Scope scope,
        string recipient,
        string purpose,
        int version,
        ConsentSourceKind sourceKind,
        string sourceReference,
        DateTimeOffset recordedAt)
    {
        ConsentValidation.RequireScope(scope);
        var normalizedRecipient = ConsentValidation.NormalizeRecipient(recipient);
        var normalizedPurpose = ConsentValidation.RequireBoundedText(purpose, MaxPurposeLength, nameof(purpose));
        ConsentValidation.RequirePositiveVersion(version);
        ConsentValidation.RequireAllowedSource(sourceKind, sourceReference);
        ConsentValidation.RequireTimestamp(recordedAt, nameof(recordedAt));

        return new ConsentRecord(
            Guid.NewGuid(),
            scope,
            normalizedRecipient,
            normalizedPurpose,
            version,
            ConsentStatus.Granted,
            sourceKind,
            sourceReference.Trim(),
            recordedAt,
            withdrawnAt: null,
            withdrawalSource: null,
            withdrawalReason: null);
    }

    /// <summary>
    /// Evaluates whether a candidate consent record permits delivery for the given scope.
    /// Fails closed (default denied) when the record is null, belongs to another scope,
    /// or is not in an effective granted state.
    /// </summary>
    public static bool IsDeliveryAllowed(ConsentRecord? record, Scope scope)
    {
        if (record is null || scope == default)
        {
            return false;
        }

        return record.AppliesTo(scope) && record.IsEffective;
    }

    /// <summary>
    /// Produces a new immutable withdrawn version from a granted consent record, preserving
    /// the original record in history and recording withdrawal source, reason, and timestamp.
    /// </summary>
    public ConsentRecord Withdraw(
        string withdrawalSource,
        string? withdrawalReason,
        DateTimeOffset withdrawnAt)
    {
        if (Status != ConsentStatus.Granted || WithdrawnAt is not null)
        {
            throw new InvalidOperationException("Only an active granted consent record can be withdrawn.");
        }

        var normalizedSource = ConsentValidation.RequireBoundedText(
            withdrawalSource,
            MaxSourceReferenceLength,
            nameof(withdrawalSource));

        string? normalizedReason = null;
        if (withdrawalReason is not null)
        {
            normalizedReason = ConsentValidation.RequireBoundedText(
                withdrawalReason,
                MaxReasonLength,
                nameof(withdrawalReason));
        }

        ConsentValidation.RequireTimestamp(withdrawnAt, nameof(withdrawnAt));
        if (withdrawnAt < RecordedAt)
        {
            throw new ArgumentException("Withdrawal timestamp cannot precede the consent grant timestamp.", nameof(withdrawnAt));
        }

        return new ConsentRecord(
            Guid.NewGuid(),
            Scope,
            Recipient,
            Purpose,
            checked(Version + 1),
            ConsentStatus.Withdrawn,
            SourceKind,
            SourceReference,
            RecordedAt,
            withdrawnAt,
            normalizedSource,
            normalizedReason);
    }

    /// <summary>
    /// Reports whether this record applies to the exact tenancy scope.
    /// </summary>
    public bool AppliesTo(Scope scope) => scope != default && Scope.Equals(scope);
}

internal static class ConsentValidation
{
    private static readonly string[] ProhibitedSourceTokens =
    {
        "purchased",
        "scraped",
        "bought",
        "harvested"
    };

    public static void RequireScope(Scope scope)
    {
        if (scope == default)
        {
            throw new ArgumentException("A consent or preference record requires a non-default tenancy scope.", nameof(scope));
        }
    }

    public static void RequirePositiveVersion(int version)
    {
        if (version < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(version), version, "Version must be at least 1.");
        }
    }

    public static void RequireTimestamp(DateTimeOffset timestamp, string paramName)
    {
        if (timestamp == default)
        {
            throw new ArgumentException("An explicit timestamp is required.", paramName);
        }
    }

    public static string RequireBoundedText(string? value, int maxLength, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"Value for {paramName} must not be empty.", paramName);
        }

        var trimmed = value.Trim();
        if (trimmed.Length > maxLength)
        {
            throw new ArgumentException($"Value for {paramName} must not exceed {maxLength} characters.", paramName);
        }

        if (trimmed.Any(char.IsControl))
        {
            throw new ArgumentException($"Value for {paramName} must not contain control characters.", paramName);
        }

        return trimmed;
    }

    public static void RequireAllowedSource(ConsentSourceKind sourceKind, string? sourceReference)
    {
        if (!Enum.IsDefined(sourceKind) || sourceKind == ConsentSourceKind.Unknown)
        {
            throw new ArgumentException("A verified consent source is required.", nameof(sourceKind));
        }

        if (sourceKind is ConsentSourceKind.PurchasedList or ConsentSourceKind.ScrapedList)
        {
            throw new ArgumentException($"Consent source '{sourceKind}' is prohibited; purchased or scraped lists are not allowed.", nameof(sourceKind));
        }

        var normalizedRef = RequireBoundedText(sourceReference, ConsentRecord.MaxSourceReferenceLength, nameof(sourceReference));
        foreach (var token in ProhibitedSourceTokens)
        {
            if (normalizedRef.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(
                    $"Consent source reference '{normalizedRef}' indicates a prohibited purchased or scraped list.",
                    nameof(sourceReference));
            }
        }
    }

    public static string NormalizeRecipient(string? recipient)
    {
        if (string.IsNullOrWhiteSpace(recipient))
        {
            throw new ArgumentException("A recipient address is required.", nameof(recipient));
        }

        var normalized = recipient.Trim().ToLowerInvariant();
        if (normalized.Length is 0 or > ConsentRecord.MaxRecipientLength)
        {
            throw new ArgumentException($"A recipient must be between 1 and {ConsentRecord.MaxRecipientLength} characters.", nameof(recipient));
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
}
