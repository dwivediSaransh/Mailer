using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Mailer.Contracts;

/// <summary>
/// A normalized, trusted transport fact: one delivery event bound to the transport instance and
/// attempt that produced it, with occurrence/observation times kept separate and diagnostics
/// redacted and bounded. Quarantined facts are retained evidence only and carry no attempt
/// correlation.
/// </summary>
public sealed record TransportFact
{
    public required string FactId { get; init; }

    public required string TenantId { get; init; }

    public required string MessageId { get; init; }

    public required string RecipientId { get; init; }

    /// <summary>
    /// The attempt the fact belongs to. Null for a quarantined (unmatched) fact and for a remote
    /// report not yet bound to an attempt; required for every submission outcome.
    /// </summary>
    public required string? AttemptId { get; init; }

    public required string RouteVersionId { get; init; }

    /// <summary>Trusted transport instance that produced the fact; never a tenant-supplied value.</summary>
    public required string TransportInstanceId { get; init; }

    public required string SourceNamespace { get; init; }

    public required string SourceEventId { get; init; }

    public required TransportFactKind Kind { get; init; }

    public required DateTimeOffset OccurredAt { get; init; }

    public required DateTimeOffset ObservedAt { get; init; }

    public required bool Quarantined { get; init; }

    public string? QuarantineReason { get; init; }

    /// <summary>Redacted, bounded diagnostic text; null when the source supplied none.</summary>
    public string? RedactedDiagnostic { get; init; }

    public override string ToString() =>
        $"TransportFact({FactId} {Kind} quarantined={Quarantined})";
}

/// <summary>
/// Stable dedupe basis of a fact: tenant, message, recipient, attempt (when correlated), immutable
/// route version and the trusted source namespace plus source event identifier.
/// </summary>
public readonly record struct TransportFactKey(
    string TenantId,
    string MessageId,
    string RecipientId,
    string? AttemptId,
    string RouteVersionId,
    string SourceNamespace,
    string SourceEventId);

/// <summary>Deterministic fact ids derived from the correlation key; callers cannot choose them.</summary>
public static class TransportFactId
{
    public static string Create(TransportFactKey key)
    {
        var builder = new StringBuilder(128);
        AppendPart(builder, key.TenantId);
        AppendPart(builder, key.MessageId);
        AppendPart(builder, key.RecipientId);
        AppendPart(builder, key.AttemptId);
        AppendPart(builder, key.RouteVersionId);
        AppendPart(builder, key.SourceNamespace);
        AppendPart(builder, key.SourceEventId);

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void AppendPart(StringBuilder builder, string? value)
    {
        if (value is null)
        {
            builder.Append("-1:");
            return;
        }

        builder.Append(value.Length).Append(':').Append(value);
    }
}

/// <summary>Invariants of a normalized transport fact, including the correlation-key id.</summary>
public static class TransportFactInvariants
{
    public const int MaxDiagnosticLength = TransportFactDiagnostics.MaxDiagnosticLength;

    public static void Validate(TransportFact fact)
    {
        ArgumentNullException.ThrowIfNull(fact);

        RequireValue(fact.FactId, nameof(fact.FactId));
        RequireValue(fact.TenantId, nameof(fact.TenantId));
        RequireValue(fact.MessageId, nameof(fact.MessageId));
        RequireValue(fact.RecipientId, nameof(fact.RecipientId));
        RequireValue(fact.RouteVersionId, nameof(fact.RouteVersionId));
        RequireValue(fact.TransportInstanceId, nameof(fact.TransportInstanceId));
        RequireValue(fact.SourceNamespace, nameof(fact.SourceNamespace));
        RequireValue(fact.SourceEventId, nameof(fact.SourceEventId));

        if (fact.FactId != TransportFactId.Create(KeyOf(fact)))
        {
            throw new ArgumentException(
                "factId must equal the deterministic id of the fact's correlation key.",
                nameof(fact));
        }

        if (fact.ObservedAt < fact.OccurredAt)
        {
            throw new ArgumentException("observedAt cannot be earlier than occurredAt.", nameof(fact));
        }

        if (fact.Quarantined)
        {
            if (string.IsNullOrWhiteSpace(fact.QuarantineReason))
            {
                throw new ArgumentException(
                    "A quarantined fact requires a quarantineReason.",
                    nameof(fact));
            }

            if (fact.AttemptId is not null)
            {
                throw new ArgumentException(
                    "A quarantined fact carries no attempt correlation.",
                    nameof(fact));
            }

            RequireBoundedText(fact.RedactedDiagnostic, nameof(fact.RedactedDiagnostic), MaxDiagnosticLength);
            return;
        }

        if (fact.QuarantineReason is not null)
        {
            throw new ArgumentException(
                "A non-quarantined fact must not carry a quarantineReason.",
                nameof(fact));
        }

        if (TransportFactKinds.IsSubmissionOutcome(fact.Kind) && string.IsNullOrWhiteSpace(fact.AttemptId))
        {
            throw new ArgumentException(
                $"Submission outcome '{fact.Kind}' requires an attemptId.",
                nameof(fact));
        }

        RequireBoundedText(fact.RedactedDiagnostic, nameof(fact.RedactedDiagnostic), MaxDiagnosticLength);
    }

    /// <summary>A quarantined fact is evidence; only an applied fact may drive suppression or state.</summary>
    public static bool IsAppliedFact(TransportFact? fact) => fact is not null && !fact.Quarantined;

    internal static TransportFactKey KeyOf(TransportFact fact) => new(
        fact.TenantId,
        fact.MessageId,
        fact.RecipientId,
        fact.AttemptId,
        fact.RouteVersionId,
        fact.SourceNamespace,
        fact.SourceEventId);

    private static void RequireValue(string? value, string propertyName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"{propertyName} is required.", propertyName);
        }
    }

    private static void RequireBoundedText(string? value, string propertyName, int maxLength)
    {
        if (value is not null && value.Length > maxLength)
        {
            throw new ArgumentException($"{propertyName} must be at most {maxLength} characters.", propertyName);
        }
    }
}

/// <summary>
/// Redaction for untrusted diagnostic text. Adapters already emit redacted diagnostics; this is
/// defense in depth so a raw provider string cannot enter a fact or a log through it.
/// </summary>
public static class TransportFactDiagnostics
{
    public const int MaxDiagnosticLength = 512;

    private const string TruncationMarker = " [truncated]";

    private static readonly Regex BearerPattern = new(
        @"(?i)\bbearer\s+[a-z0-9\-._~+/]+=*",
        RegexOptions.Compiled);

    private static readonly Regex CredentialPattern = new(
        @"(?i)\b(password|passwd|secret|token|client[_-]?secret|api[_-]?key|access[_-]?token|refresh[_-]?token|authorization)\b\s*[=:]\s*\S+",
        RegexOptions.Compiled);

    /// <summary>
    /// Strips control characters, replaces bearer credentials and credential assignments with a
    /// redaction marker, drops blank input and bounds the result to
    /// <see cref="MaxDiagnosticLength"/> characters.
    /// </summary>
    public static string? Redact(string? rawDiagnostic)
    {
        if (rawDiagnostic is null)
        {
            return null;
        }

        var builder = new StringBuilder(rawDiagnostic.Length);
        foreach (char character in rawDiagnostic)
        {
            builder.Append(char.IsControl(character) && character != '\t' ? ' ' : character);
        }

        string text = BearerPattern.Replace(builder.ToString(), "Bearer [redacted]");
        text = CredentialPattern.Replace(text, "$1=[redacted]");

        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (text.Length > MaxDiagnosticLength)
        {
            int keep = MaxDiagnosticLength - TruncationMarker.Length;
            text = text[..keep] + TruncationMarker;
        }

        return text;
    }
}

/// <summary>
/// Builds a fact from an accepted delivery event and a trusted transport instance. Queue
/// lifecycle states are rejected, a remote kind must come from a remote source and a submission
/// outcome must come from a local observation, and the fact id is derived from the correlation
/// key rather than supplied by the caller.
/// </summary>
public static class TransportFactFactory
{
    public static TransportFact Create(
        DeliveryEvent deliveryEvent,
        string transportInstanceId,
        string? rawDiagnostic = null)
    {
        ArgumentNullException.ThrowIfNull(deliveryEvent);
        DeliveryEventInvariants.Validate(deliveryEvent);
        RequireValue(transportInstanceId, nameof(transportInstanceId));

        TransportFactKind? mapped = TransportFactKinds.FromEvent(deliveryEvent.Type);
        if (mapped is null)
        {
            throw new ArgumentException(
                $"Delivery event type '{deliveryEvent.Type}' is queue lifecycle work and is not a transport fact.",
                nameof(deliveryEvent));
        }

        bool isRemote = TransportFactKinds.IsRemoteFact(mapped.Value);
        bool remoteProvenance = deliveryEvent.ProvenanceClass == DeliveryProvenanceClass.TransportRemote;

        if (isRemote != remoteProvenance)
        {
            throw new ArgumentException(
                $"Fact kind '{mapped.Value}' requires provenanceClass '{(isRemote ? "transportRemote" : "serverObserved")}'.",
                nameof(deliveryEvent));
        }

        bool quarantined = deliveryEvent.Quarantined;
        string? attemptId = quarantined ? null : deliveryEvent.AttemptId;

        var fact = new TransportFact
        {
            FactId = TransportFactId.Create(new TransportFactKey(
                deliveryEvent.TenantId,
                deliveryEvent.MessageId,
                deliveryEvent.RecipientId,
                attemptId,
                deliveryEvent.RouteVersionId,
                deliveryEvent.SourceNamespace,
                deliveryEvent.SourceEventId)),
            TenantId = deliveryEvent.TenantId,
            MessageId = deliveryEvent.MessageId,
            RecipientId = deliveryEvent.RecipientId,
            AttemptId = attemptId,
            RouteVersionId = deliveryEvent.RouteVersionId,
            TransportInstanceId = transportInstanceId,
            SourceNamespace = deliveryEvent.SourceNamespace,
            SourceEventId = deliveryEvent.SourceEventId,
            Kind = mapped.Value,
            OccurredAt = deliveryEvent.OccurredAt,
            ObservedAt = deliveryEvent.ObservedAt,
            Quarantined = quarantined,
            QuarantineReason = quarantined ? deliveryEvent.QuarantineReason : null,
            RedactedDiagnostic = TransportFactDiagnostics.Redact(rawDiagnostic)
        };

        TransportFactInvariants.Validate(fact);
        return fact;
    }

    private static void RequireValue(string? value, string propertyName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"{propertyName} is required.", propertyName);
        }
    }
}

/// <summary>
/// At-least-once safe in-memory dedupe for facts. A quarantined fact carries no attempt
/// correlation, so it keys on its source identity alone; it is evidence and never suppresses an
/// applied fact for the same source event.
/// </summary>
public sealed class TransportFactDeduplicator
{
    private readonly HashSet<TransportFactKey> _keys = new();

    public int Count => _keys.Count;

    public bool TryAdd(TransportFact fact)
    {
        ArgumentNullException.ThrowIfNull(fact);
        TransportFactInvariants.Validate(fact);

        return _keys.Add(TransportFactInvariants.KeyOf(fact));
    }
}