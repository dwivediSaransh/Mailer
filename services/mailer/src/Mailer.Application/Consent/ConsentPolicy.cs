using System;
using System.Collections.Generic;
using System.Linq;
using Mailer.Domain.Consent;
using Mailer.Domain.Tenancy;

namespace Mailer.Application.Consent;

/// <summary>
/// Outcome of one pre-send marketing consent evaluation.
/// </summary>
public enum ConsentPolicyOutcome
{
    /// <summary>Explicit, active, non-withdrawn consent permits delivery at this scope.</summary>
    Allowed = 0,

    /// <summary>Consent is missing, denied, or withdrawn; delivery is blocked.</summary>
    Blocked = 1
}

/// <summary>
/// Pure, route-independent admission decision for one recipient, purpose, and tenancy scope.
/// </summary>
public sealed record ConsentPolicyDecision(
    ConsentPolicyOutcome Outcome,
    string Recipient,
    string Purpose,
    string ScopeDescription,
    ConsentRecord? LatestConsent,
    PreferenceVersion? LatestPreference,
    string AuditReason)
{
    public bool IsAllowed => Outcome == ConsentPolicyOutcome.Allowed;

    public bool IsBlocked => Outcome == ConsentPolicyOutcome.Blocked;
}

/// <summary>
/// Pre-send consent policy for marketing and preference-gated deliveries.
/// Evaluation is a pure function of (scope, recipient, purpose, consent history, preference history)
/// with no route, transport, or attempt parameter, so a withdrawal blocks marketing regardless of
/// which candidate route is evaluated. Missing, denied, or withdrawn consent always fails closed.
/// </summary>
public static class ConsentPolicy
{
    public const string AuditConsentGranted = "consent_granted";
    public const string AuditNoConsentRecord = "no_consent_record";
    public const string AuditConsentWithdrawn = "consent_withdrawn";
    public const string AuditConsentDenied = "consent_denied";
    public const string AuditPreferenceWithdrawn = "preference_withdrawn";
    public const string AuditPreferenceCategoryDenied = "preference_category_denied";

    /// <summary>
    /// Evaluates whether delivery is permitted for the given scope, recipient, and purpose
    /// using the supplied consent history and optional preference version history.
    /// </summary>
    public static ConsentPolicyDecision Evaluate(
        Scope scope,
        string recipient,
        string purpose,
        IEnumerable<ConsentRecord> consentRecords,
        IEnumerable<PreferenceVersion>? preferenceVersions = null)
    {
        if (scope == default)
        {
            throw new ArgumentException("A consent policy evaluation requires a non-default tenancy scope.", nameof(scope));
        }

        if (consentRecords is null)
        {
            throw new ArgumentNullException(nameof(consentRecords));
        }

        var normalizedRecipient = NormalizeRecipient(recipient);
        var normalizedPurpose = NormalizePurpose(purpose);
        var scopeDescription = DescribeScope(scope);

        var latestConsent = consentRecords
            .Where(record => record is not null
                && record.AppliesTo(scope)
                && string.Equals(record.Recipient, normalizedRecipient, StringComparison.Ordinal)
                && string.Equals(record.Purpose, normalizedPurpose, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(record => record.Version)
            .ThenByDescending(record => record.WithdrawnAt ?? record.RecordedAt)
            .ThenByDescending(record => record.Id)
            .FirstOrDefault();

        var latestPreference = preferenceVersions?
            .Where(pref => pref is not null
                && pref.Scope.Equals(scope)
                && string.Equals(pref.Recipient, normalizedRecipient, StringComparison.Ordinal))
            .OrderByDescending(pref => pref.Version)
            .ThenByDescending(pref => pref.EffectiveTimestamp)
            .ThenByDescending(pref => pref.Id)
            .FirstOrDefault();

        if (latestConsent is null)
        {
            return new ConsentPolicyDecision(
                ConsentPolicyOutcome.Blocked,
                normalizedRecipient,
                normalizedPurpose,
                scopeDescription,
                null,
                latestPreference,
                $"{AuditNoConsentRecord}: scope={scopeDescription}, purpose={normalizedPurpose}");
        }

        if (latestConsent.Status == ConsentStatus.Withdrawn || latestConsent.WithdrawnAt is not null)
        {
            return new ConsentPolicyDecision(
                ConsentPolicyOutcome.Blocked,
                normalizedRecipient,
                normalizedPurpose,
                scopeDescription,
                latestConsent,
                latestPreference,
                $"{AuditConsentWithdrawn}: version={latestConsent.Version}, source={latestConsent.WithdrawalSource ?? "unknown"}, scope={scopeDescription}");
        }

        if (!latestConsent.IsEffective)
        {
            return new ConsentPolicyDecision(
                ConsentPolicyOutcome.Blocked,
                normalizedRecipient,
                normalizedPurpose,
                scopeDescription,
                latestConsent,
                latestPreference,
                $"{AuditConsentDenied}: version={latestConsent.Version}, status={latestConsent.Status}, scope={scopeDescription}");
        }

        if (latestPreference is not null)
        {
            if (latestPreference.IsWithdrawn)
            {
                return new ConsentPolicyDecision(
                    ConsentPolicyOutcome.Blocked,
                    normalizedRecipient,
                    normalizedPurpose,
                    scopeDescription,
                    latestConsent,
                    latestPreference,
                    $"{AuditPreferenceWithdrawn}: version={latestPreference.Version}, source={latestPreference.WithdrawalSource ?? "unknown"}, scope={scopeDescription}");
            }

            if (!latestPreference.IsCategoryAllowed(scope, normalizedPurpose))
            {
                return new ConsentPolicyDecision(
                    ConsentPolicyOutcome.Blocked,
                    normalizedRecipient,
                    normalizedPurpose,
                    scopeDescription,
                    latestConsent,
                    latestPreference,
                    $"{AuditPreferenceCategoryDenied}: version={latestPreference.Version}, purpose={normalizedPurpose}, scope={scopeDescription}");
            }
        }

        return new ConsentPolicyDecision(
            ConsentPolicyOutcome.Allowed,
            normalizedRecipient,
            normalizedPurpose,
            scopeDescription,
            latestConsent,
            latestPreference,
            $"{AuditConsentGranted}: version={latestConsent.Version}, source={latestConsent.SourceKind}, scope={scopeDescription}");
    }

    private static string NormalizeRecipient(string recipient)
    {
        if (string.IsNullOrWhiteSpace(recipient))
        {
            throw new ArgumentException("A recipient address is required.", nameof(recipient));
        }

        var normalized = recipient.Trim().ToLowerInvariant();
        if (normalized.Length is 0 or > ConsentRecord.MaxRecipientLength)
        {
            throw new ArgumentException(
                $"A recipient must be between 1 and {ConsentRecord.MaxRecipientLength} characters.",
                nameof(recipient));
        }

        if (normalized.Any(char.IsWhiteSpace) || normalized.Any(char.IsControl) || !normalized.Contains('@'))
        {
            throw new ArgumentException("A recipient must be a valid address without whitespace or control characters.", nameof(recipient));
        }

        return normalized;
    }

    private static string NormalizePurpose(string purpose)
    {
        if (string.IsNullOrWhiteSpace(purpose))
        {
            throw new ArgumentException("A consent purpose is required.", nameof(purpose));
        }

        var trimmed = purpose.Trim();
        if (trimmed.Length > ConsentRecord.MaxPurposeLength || trimmed.Any(char.IsControl))
        {
            throw new ArgumentException(
                $"A consent purpose must be between 1 and {ConsentRecord.MaxPurposeLength} characters without control characters.",
                nameof(purpose));
        }

        return trimmed;
    }

    private static string DescribeScope(Scope scope) =>
        $"{scope.Tenant.Value}/{scope.App.Value}/{scope.Stream.Value}";
}
