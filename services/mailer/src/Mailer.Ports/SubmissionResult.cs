using System;

namespace Mailer.Ports;

/// <summary>
/// Typed transport submission outcome. Exactly five values: accepted, the two proven
/// non-acceptance classes, a policy block, and Unknown for any ambiguous state. There is
/// deliberately no <c>bool Success</c> and no vendor SDK type.
/// </summary>
public enum SubmissionOutcome
{
    AcceptedByTransport,
    NotAcceptedTransient,
    NotAcceptedPermanent,
    PolicyBlocked,
    Unknown
}

/// <summary>
/// Result of one submission attempt. A transport receipt id, when present, is an opaque
/// transport-issued correlation string and never a provider object; only an accepted
/// handoff carries one. Unknown never claims acceptance and must be quarantined for
/// reconciliation rather than retried blindly.
/// </summary>
public sealed record SubmissionResult
{
    public required SubmissionOutcome Outcome { get; init; }

    public required string TransportInstanceId { get; init; }

    /// <summary>Opaque transport receipt for an accepted handoff; absent for every other outcome.</summary>
    public string? TransportReceiptId { get; init; }

    /// <summary>Redacted, bounded provider diagnostic text; never credentials, tokens or a provider type.</summary>
    public string? ProviderDiagnostic { get; init; }

    /// <summary>Which phase reached the transport, for evidence only.</summary>
    public string? PhaseEvidence { get; init; }

    /// <summary>Recommended retry delay; only for proven preacceptance transient failures.</summary>
    public TimeSpan? RetryAfter { get; init; }

    /// <summary>
    /// Applies the result invariants. Accepted requires an opaque receipt; every other
    /// outcome must be receipt-free; RetryAfter is only valid for transient preacceptance
    /// failures.
    /// </summary>
    public static class Invariants
    {
        public const int MaxDiagnosticLength = 512;

        public const int MaxPhaseEvidenceLength = 512;

        public static void Validate(SubmissionResult result)
        {
            ArgumentNullException.ThrowIfNull(result);

            RequireValue(result.TransportInstanceId, nameof(result.TransportInstanceId));

            switch (result.Outcome)
            {
                case SubmissionOutcome.AcceptedByTransport:
                    if (string.IsNullOrWhiteSpace(result.TransportReceiptId))
                    {
                        throw new ArgumentException(
                            "AcceptedByTransport requires an opaque transport receipt id.",
                            nameof(result));
                    }

                    break;

                case SubmissionOutcome.NotAcceptedTransient:
                case SubmissionOutcome.NotAcceptedPermanent:
                case SubmissionOutcome.PolicyBlocked:
                case SubmissionOutcome.Unknown:
                    if (result.TransportReceiptId is not null)
                    {
                        throw new ArgumentException(
                            $"{result.Outcome} must not claim a transport receipt id.",
                            nameof(result));
                    }

                    break;
            }

            if (result.RetryAfter is not null && result.Outcome != SubmissionOutcome.NotAcceptedTransient)
            {
                throw new ArgumentException(
                    "RetryAfter is only allowed for NotAcceptedTransient.",
                    nameof(result));
            }

            RequireBoundedText(result.ProviderDiagnostic, nameof(result.ProviderDiagnostic), MaxDiagnosticLength);
            RequireBoundedText(result.PhaseEvidence, nameof(result.PhaseEvidence), MaxPhaseEvidenceLength);
        }

        private static void RequireBoundedText(string? value, string propertyName, int maxLength)
        {
            if (value is not null && value.Length > maxLength)
            {
                throw new ArgumentException(
                    $"{propertyName} must be at most {maxLength} characters.",
                    propertyName);
            }
        }

        private static void RequireValue(string? value, string propertyName)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException($"{propertyName} is required.", propertyName);
            }
        }
    }
}
