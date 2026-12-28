using System;
using System.Security.Cryptography;
using System.Text;
using Mailer.Contracts;
using Mailer.Ports;

namespace Mailer.Transport.Fake;

/// <summary>
/// Immutable capture of one fake handoff: the exact submission, the neutral result the fake
/// answered, the stable handoff id and transport receipt (when accepted), the deterministic
/// retry delay (when transient) and the single normalized delivery event produced for it.
/// Instances are created only by <see cref="FakeFeedback.Capture"/>; the request and result
/// are held by reference and never mutated.
/// </summary>
public sealed record FakeHandoffCapture
{
    public required TransportSubmission Request { get; init; }

    public required SubmissionResult Result { get; init; }

    /// <summary>
    /// Stable identity of the handoff, derived only from immutable correlation fields and the
    /// rendered content: the same envelope always yields the same handoff id, while a
    /// different attempt, recipient, content or route version yields a different one.
    /// </summary>
    public required string HandoffId { get; init; }

    /// <summary>The transport's stable receipt; present only for an accepted handoff.</summary>
    public string? TransportReceiptId { get; init; }

    /// <summary>Recommended retry delay; set only for a proven transient rejection.</summary>
    public TimeSpan? RetryAfter { get; init; }

    public required DateTimeOffset ObservedAt { get; init; }

    /// <summary>The single normalized delivery event for this handoff.</summary>
    public required DeliveryEvent Event { get; init; }
}

/// <summary>
/// Deterministic normalized facts for the local fake handoff.
///
/// A handoff is one immutable (submission, neutral result) pair. Its identity derives only
/// from immutable correlation fields and the rendered content, never from wall-clock time or
/// process lifetime, so re-capturing the same handoff with the same observation time yields
/// the same handoff id, source event id, event and fact id. Observation time is supplied by
/// the caller (the fake's injected clock) and never influences identity.
///
/// Every submission outcome maps to exactly one server-observed fact bound to the attempt:
/// accepted to <see cref="TransportFactKind.AcceptedByTransport"/>, transient to
/// <see cref="TransportFactKind.NotAcceptedTransient"/> (carrying the deterministic retry
/// delay), permanent to <see cref="TransportFactKind.NotAcceptedPermanent"/>, policy block to
/// <see cref="TransportFactKind.PolicyBlocked"/> and ambiguity to
/// <see cref="TransportFactKind.Unknown"/>. The fake never invents inbox delivery, remote
/// provenance or a receipt for an outcome that did not receive one.
/// </summary>
public static class FakeFeedback
{
    /// <summary>Source namespace of every fact this fake emits; never a provider identifier.</summary>
    public const string SourceNamespace = "fake:handoff";

    /// <summary>
    /// Synthetic observation time used when the fake is constructed without an injected clock:
    /// a fixed epoch so captures and facts are reproducible and independent of machine time.
    /// </summary>
    public static readonly DateTimeOffset DefaultObservedAt = DateTimeOffset.UnixEpoch;

    /// <summary>
    /// Recommended retry delay for a fixture transient rejection; identical for every attempt
    /// and every transient handoff.
    /// </summary>
    public static readonly TimeSpan DeterministicDelay = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Stable identity of the handoff: SHA-256 over the immutable correlation fields, the
    /// rendered content and the tenant/message/attempt/route/sender/recipient ids.
    /// </summary>
    public static string HandoffId(TransportSubmission request)
    {
        ArgumentNullException.ThrowIfNull(request);
        TransportSubmission.Invariants.Validate(request);

        string contentHash = Convert.ToHexString(SHA256.HashData(request.RenderedMime)).ToLowerInvariant();

        string canonical = string.Join(
            "\u001f",
            request.TenantId,
            request.MessageId,
            request.AttemptId,
            request.RouteVersionId,
            request.SenderIdentityId,
            request.Recipient.RecipientId,
            request.ContentRef,
            request.ContentHash,
            contentHash);

        return "fake-handoff-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    /// <summary>
    /// Stable source identity of one handoff outcome: the handoff id plus the neutral outcome,
    /// so the same handoff answered differently yields a distinct source event and the same
    /// handoff answered identically yields the same one.
    /// </summary>
    public static string SourceEventId(TransportSubmission request, SubmissionOutcome outcome)
        => "fake-" + HandoffId(request) + "-" + outcome.ToString().ToLowerInvariant();

    /// <summary>
    /// Captures one handoff and builds its single deterministic delivery event. The result is
    /// validated before anything is captured, so a contradictory or malformed result never
    /// produces a fact; a non-accepted result must not claim a receipt and a retry delay must
    /// belong to a transient outcome.
    /// </summary>
    public static FakeHandoffCapture Capture(
        TransportSubmission request,
        SubmissionResult result,
        DateTimeOffset observedAt)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(result);

        TransportSubmission.Invariants.Validate(request);
        SubmissionResult.Invariants.Validate(result);

        string handoffId = HandoffId(request);
        string sourceEventId = SourceEventId(request, result.Outcome);
        // Keep the internal event identity within the persisted 100-character
        // bound while retaining the original source identity for deduplication.
        string eventId = "evt-" + Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(sourceEventId))).ToLowerInvariant();

        var deliveryEvent = new DeliveryEvent
        {
            EventId = eventId,
            TenantId = request.TenantId,
            MessageId = request.MessageId,
            RecipientId = request.Recipient.RecipientId,
            AttemptId = request.AttemptId,
            RouteVersionId = request.RouteVersionId,
            Type = Map(result.Outcome),
            OccurredAt = observedAt,
            ObservedAt = observedAt,
            ProvenanceClass = DeliveryProvenanceClass.ServerObserved,
            SourceNamespace = SourceNamespace,
            SourceEventId = sourceEventId,
            Quarantined = false,
            QuarantineReason = null,
            RawEventRef = null
        };

        DeliveryEventInvariants.Validate(deliveryEvent);

        return new FakeHandoffCapture
        {
            Request = request,
            Result = result,
            HandoffId = handoffId,
            TransportReceiptId = result.TransportReceiptId,
            RetryAfter = result.RetryAfter,
            ObservedAt = observedAt,
            Event = deliveryEvent
        };
    }

    /// <summary>
    /// Builds the normalized, trusted transport fact for a captured handoff. The fact id is
    /// derived by the contract from the correlation key, never supplied by the caller, and
    /// the provider diagnostic is redacted and bounded on the way in.
    /// </summary>
    public static TransportFact Fact(FakeHandoffCapture capture)
    {
        ArgumentNullException.ThrowIfNull(capture);
        return TransportFactFactory.Create(
            capture.Event,
            capture.Result.TransportInstanceId,
            capture.Result.ProviderDiagnostic);
    }

    private static DeliveryEventType Map(SubmissionOutcome outcome) => outcome switch
    {
        SubmissionOutcome.AcceptedByTransport => DeliveryEventType.AcceptedByTransport,
        SubmissionOutcome.NotAcceptedTransient => DeliveryEventType.NotAcceptedTransient,
        SubmissionOutcome.NotAcceptedPermanent => DeliveryEventType.NotAcceptedPermanent,
        SubmissionOutcome.PolicyBlocked => DeliveryEventType.PolicyBlocked,
        SubmissionOutcome.Unknown => DeliveryEventType.Unknown,
        _ => throw new ArgumentOutOfRangeException(
            nameof(outcome),
            outcome,
            "Unknown submission outcome.")
    };
}
