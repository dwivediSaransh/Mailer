using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Mailer.Domain.Tenancy;

namespace Mailer.Domain.Consent;

/// <summary>
/// Immutable, append-only version of a recipient's communication preferences within a tenancy scope.
/// Every change creates a new version linked to <see cref="PreviousVersionId"/>. Unlisted categories
/// and withdrawn versions always fail closed (default denied).
/// </summary>
public sealed record PreferenceVersion
{
    public const int MaxCategoryLength = 64;

    public Guid Id { get; }

    public Guid? PreviousVersionId { get; }

    public Scope Scope { get; }

    public string Recipient { get; }

    public int Version { get; }

    public ConsentSourceKind SourceKind { get; }

    public string SourceReference { get; }

    public IReadOnlyDictionary<string, bool> Categories { get; }

    public DateTimeOffset RecordedAt { get; }

    public DateTimeOffset? WithdrawnAt { get; }

    public string? WithdrawalSource { get; }

    public string? WithdrawalReason { get; }

    public bool IsWithdrawn => WithdrawnAt is not null;

    /// <summary>
    /// The effective timestamp of this version: <see cref="WithdrawnAt"/> when withdrawn,
    /// otherwise <see cref="RecordedAt"/>.
    /// </summary>
    public DateTimeOffset EffectiveTimestamp => WithdrawnAt ?? RecordedAt;

    private PreferenceVersion(
        Guid id,
        Guid? previousVersionId,
        Scope scope,
        string recipient,
        int version,
        ConsentSourceKind sourceKind,
        string sourceReference,
        IReadOnlyDictionary<string, bool> categories,
        DateTimeOffset recordedAt,
        DateTimeOffset? withdrawnAt,
        string? withdrawalSource,
        string? withdrawalReason)
    {
        Id = id;
        PreviousVersionId = previousVersionId;
        Scope = scope;
        Recipient = recipient;
        Version = version;
        SourceKind = sourceKind;
        SourceReference = sourceReference;
        Categories = categories;
        RecordedAt = recordedAt;
        WithdrawnAt = withdrawnAt;
        WithdrawalSource = withdrawalSource;
        WithdrawalReason = withdrawalReason;
    }

    /// <summary>
    /// Creates version 1 of a recipient's preference history. Any category not explicitly set to
    /// true defaults to denied. Prohibited sources (purchased/scraped lists) are rejected.
    /// </summary>
    public static PreferenceVersion CreateInitial(
        Scope scope,
        string recipient,
        ConsentSourceKind sourceKind,
        string sourceReference,
        IReadOnlyDictionary<string, bool>? categories,
        DateTimeOffset recordedAt)
    {
        ConsentValidation.RequireScope(scope);
        var normalizedRecipient = ConsentValidation.NormalizeRecipient(recipient);
        ConsentValidation.RequireAllowedSource(sourceKind, sourceReference);
        ConsentValidation.RequireTimestamp(recordedAt, nameof(recordedAt));

        return new PreferenceVersion(
            Guid.NewGuid(),
            previousVersionId: null,
            scope,
            normalizedRecipient,
            version: 1,
            sourceKind,
            sourceReference.Trim(),
            NormalizeCategories(categories),
            recordedAt,
            withdrawnAt: null,
            withdrawalSource: null,
            withdrawalReason: null);
    }

    /// <summary>
    /// Appends a new immutable preference version linked to this version, incrementing
    /// <see cref="Version"/> while leaving the prior version untouched.
    /// </summary>
    public PreferenceVersion Update(
        ConsentSourceKind sourceKind,
        string sourceReference,
        IReadOnlyDictionary<string, bool>? categories,
        DateTimeOffset recordedAt)
    {
        ConsentValidation.RequireAllowedSource(sourceKind, sourceReference);
        ConsentValidation.RequireTimestamp(recordedAt, nameof(recordedAt));
        if (IsWithdrawn && recordedAt <= WithdrawnAt!.Value)
        {
            throw new ArgumentException(
                "Preference update timestamp must be after the latest withdrawal timestamp.",
                nameof(recordedAt));
        }

        if (recordedAt < RecordedAt)
        {
            throw new ArgumentException("Preference update timestamp cannot precede the previous version.", nameof(recordedAt));
        }

        return new PreferenceVersion(
            Guid.NewGuid(),
            previousVersionId: Id,
            Scope,
            Recipient,
            checked(Version + 1),
            sourceKind,
            sourceReference.Trim(),
            NormalizeCategories(categories),
            recordedAt,
            withdrawnAt: null,
            withdrawalSource: null,
            withdrawalReason: null);
    }

    /// <summary>
    /// Appends a new immutable version that withdraws all preferences and records the
    /// withdrawal source, optional reason, and timestamp.
    /// </summary>
    public PreferenceVersion WithdrawAll(
        string withdrawalSource,
        string? withdrawalReason,
        DateTimeOffset withdrawnAt)
    {
        if (IsWithdrawn)
        {
            throw new InvalidOperationException("This preference version is already withdrawn.");
        }

        var normalizedSource = ConsentValidation.RequireBoundedText(
            withdrawalSource,
            ConsentRecord.MaxSourceReferenceLength,
            nameof(withdrawalSource));

        string? normalizedReason = null;
        if (withdrawalReason is not null)
        {
            normalizedReason = ConsentValidation.RequireBoundedText(
                withdrawalReason,
                ConsentRecord.MaxReasonLength,
                nameof(withdrawalReason));
        }

        ConsentValidation.RequireTimestamp(withdrawnAt, nameof(withdrawnAt));
        if (withdrawnAt < RecordedAt)
        {
            throw new ArgumentException("Withdrawal timestamp cannot precede the preference version timestamp.", nameof(withdrawnAt));
        }

        var deniedCategories = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in Categories.Keys)
        {
            deniedCategories[key] = false;
        }

        return new PreferenceVersion(
            Guid.NewGuid(),
            previousVersionId: Id,
            Scope,
            Recipient,
            checked(Version + 1),
            SourceKind,
            SourceReference,
            new ReadOnlyDictionary<string, bool>(deniedCategories),
            RecordedAt,
            withdrawnAt,
            normalizedSource,
            normalizedReason);
    }

    /// <summary>
    /// Returns true only when this version is not withdrawn, applies to the requested scope,
    /// and explicitly allows the requested category. Unlisted categories default to denied.
    /// </summary>
    public bool IsCategoryAllowed(Scope scope, string? category)
    {
        if (IsWithdrawn || scope == default || !Scope.Equals(scope) || string.IsNullOrWhiteSpace(category))
        {
            return false;
        }

        return Categories.TryGetValue(category.Trim(), out var allowed) && allowed;
    }

    /// <summary>
    /// Verifies that an ordered history chain has contiguous versions starting at 1,
    /// consistent scope and recipient, and intact <see cref="PreviousVersionId"/> links.
    /// </summary>
    public static bool IsValidHistoryChain(IReadOnlyList<PreferenceVersion>? history)
    {
        if (history is null || history.Count == 0)
        {
            return false;
        }

        var first = history[0];
        if (first.Version != 1 || first.PreviousVersionId is not null || first.Scope == default)
        {
            return false;
        }

        for (var i = 1; i < history.Count; i++)
        {
            var prev = history[i - 1];
            var curr = history[i];
            if (curr.Version != prev.Version + 1
                || curr.PreviousVersionId != prev.Id
                || !curr.Scope.Equals(prev.Scope)
                || !string.Equals(curr.Recipient, prev.Recipient, StringComparison.Ordinal))
            {
                return false;
            }

            if (curr.IsWithdrawn && curr.WithdrawnAt!.Value < curr.RecordedAt)
            {
                return false;
            }

            var prevEffective = prev.EffectiveTimestamp;
            var currEffective = curr.EffectiveTimestamp;
            if (currEffective < prevEffective)
            {
                return false;
            }

            if (prev.IsWithdrawn && !curr.IsWithdrawn && curr.RecordedAt <= prev.WithdrawnAt!.Value)
            {
                return false;
            }
        }

        return true;
    }

    private static IReadOnlyDictionary<string, bool> NormalizeCategories(IReadOnlyDictionary<string, bool>? categories)
    {
        var copy = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (categories is not null)
        {
            foreach (var kvp in categories)
            {
                var key = ConsentValidation.RequireBoundedText(kvp.Key, MaxCategoryLength, nameof(categories));
                if (!copy.TryAdd(key, kvp.Value))
                {
                    throw new ArgumentException($"Duplicate preference category '{key}'.", nameof(categories));
                }
            }
        }

        return new ReadOnlyDictionary<string, bool>(copy);
    }
}
