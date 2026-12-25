using System;
using System.Collections.Generic;
using Mailer.Contracts;

namespace Mailer.Infrastructure.Feedback;

/// <summary>
/// Trusted identities for synthetic SNS/SQS source fixtures. The policy is immutable and binds the
/// source to one AWS account, region, topic, queue and feedback namespace.
/// </summary>
/// <param name="ExpectedAccountId">AWS account id that is allowed to publish the fixture.</param>
/// <param name="ExpectedRegion">AWS region that is allowed to publish the fixture.</param>
/// <param name="ExpectedTopicArn">SNS topic ARN that is allowed to publish the fixture.</param>
/// <param name="ExpectedQueueArn">SQS queue ARN that is allowed to publish the fixture.</param>
/// <param name="SourceNamespace">Scoped ledger namespace owned by the trusted source.</param>
public sealed record TrustedSesSourcePolicy(
    string ExpectedAccountId,
    string ExpectedRegion,
    string ExpectedTopicArn,
    string ExpectedQueueArn,
    string SourceNamespace);

/// <summary>
/// One synthetic SNS/SQS source fixture. The signature fixture is an opaque local test token, not a
/// live AWS signature or credential; this type performs no I/O and never calls a cloud service.
/// </summary>
/// <param name="AccountId">Account id carried by the fixture.</param>
/// <param name="Region">Region carried by the fixture.</param>
/// <param name="TopicArn">Topic ARN carried by the fixture.</param>
/// <param name="QueueArn">Queue ARN carried by the fixture.</param>
/// <param name="SourceEventId">Provider source event identifier used for replay detection.</param>
/// <param name="SignatureFixture">Opaque authenticated-fixture token.</param>
/// <param name="IsAuthenticatedFixture">Whether the fixture carries a valid authenticated marker.</param>
public sealed record SyntheticSnsSqsEnvelope(
    string AccountId,
    string Region,
    string TopicArn,
    string QueueArn,
    string SourceEventId,
    string SignatureFixture,
    bool IsAuthenticatedFixture);

/// <summary>
/// Outcome of authenticating one synthetic source fixture. A rejected fixture is never an accepted
/// fact; its quarantine reason is the stable contract value used by the feedback lane.
/// </summary>
/// <param name="IsTrusted">True only for a fresh, fully trusted synthetic fixture.</param>
/// <param name="QuarantineReason">Contract quarantine reason when rejected; otherwise null.</param>
/// <param name="SourceNamespace">Trusted namespace when accepted or replayed; otherwise null.</param>
/// <param name="Diagnostic">Safe, non-secret diagnostic for operators; otherwise null.</param>
public sealed record SourceAuthResult(
    bool IsTrusted,
    string? QuarantineReason,
    string? SourceNamespace,
    string? Diagnostic);

/// <summary>
/// Replay guard for synthetic source events. A source identity is the trusted namespace plus the
/// provider source event id, so a replay can never be ingested twice.
/// </summary>
public interface ISyntheticReplayGuard
{
    /// <summary>
    /// Tries to mark a source identity as seen. Returns false when the identity was already present
    /// or when either key is blank.
    /// </summary>
    bool TryMarkSeen(string sourceNamespace, string sourceEventId);
}

/// <summary>
/// In-memory, thread-safe replay guard for local synthetic fixtures. Keys are compared ordinally.
/// </summary>
public sealed class InMemorySyntheticReplayGuard : ISyntheticReplayGuard
{
    private readonly object _gate = new();

    private readonly HashSet<(string SourceNamespace, string SourceEventId)> _seen = new();

    /// <inheritdoc/>
    public bool TryMarkSeen(string sourceNamespace, string sourceEventId)
    {
        if (string.IsNullOrWhiteSpace(sourceNamespace) || string.IsNullOrWhiteSpace(sourceEventId))
        {
            return false;
        }

        lock (_gate)
        {
            return _seen.Add((sourceNamespace, sourceEventId));
        }
    }
}

/// <summary>
/// Authenticates synthetic SNS/SQS source fixtures against a trusted account/topic/region/queue
/// policy and enforces source-level replay protection. The component is deterministic, performs no
/// cloud call and has no AWS SDK dependency; real signature verification and provider polling are
/// outside this local-fixture boundary.
/// </summary>
public sealed class TrustedSesSource
{
    private readonly TrustedSesSourcePolicy _policy;

    private readonly ISyntheticReplayGuard _replayGuard;

    /// <summary>
    /// Creates a trusted source gate.
    /// </summary>
    /// <param name="policy">Trusted source identities; all values must be non-blank.</param>
    /// <param name="replayGuard">Replay guard used for source identity dedupe.</param>
    /// <exception cref="ArgumentNullException"><paramref name="policy"/> or <paramref name="replayGuard"/> is null.</exception>
    /// <exception cref="ArgumentException">A policy value is blank.</exception>
    public TrustedSesSource(TrustedSesSourcePolicy policy, ISyntheticReplayGuard replayGuard)
    {
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _replayGuard = replayGuard ?? throw new ArgumentNullException(nameof(replayGuard));
        ValidatePolicy(policy);
    }

    /// <summary>
    /// Authenticates one synthetic fixture. Checks run in fail-closed order: envelope presence,
    /// authentication marker, trusted source identity, source event presence, then replay status.
    /// A rejected forged or replayed fixture is never marked as seen.
    /// </summary>
    /// <param name="envelope">Synthetic fixture to authenticate; may be null.</param>
    /// <returns>The authentication outcome and, when accepted, the trusted source namespace.</returns>
    public SourceAuthResult Authenticate(SyntheticSnsSqsEnvelope envelope)
    {
        if (envelope is null)
        {
            return new SourceAuthResult(
                false,
                DeliveryQuarantineReasons.MalformedEvent,
                null,
                "null envelope");
        }

        if (!envelope.IsAuthenticatedFixture || string.IsNullOrWhiteSpace(envelope.SignatureFixture))
        {
            return new SourceAuthResult(
                false,
                DeliveryQuarantineReasons.UnknownSourceNamespace,
                null,
                "unauthenticated fixture");
        }

        if (!string.Equals(envelope.AccountId, _policy.ExpectedAccountId, StringComparison.Ordinal) ||
            !string.Equals(envelope.Region, _policy.ExpectedRegion, StringComparison.Ordinal) ||
            !string.Equals(envelope.TopicArn, _policy.ExpectedTopicArn, StringComparison.Ordinal) ||
            !string.Equals(envelope.QueueArn, _policy.ExpectedQueueArn, StringComparison.Ordinal))
        {
            return new SourceAuthResult(
                false,
                DeliveryQuarantineReasons.UnknownSourceNamespace,
                null,
                "source identity mismatch");
        }

        if (string.IsNullOrWhiteSpace(envelope.SourceEventId))
        {
            return new SourceAuthResult(
                false,
                DeliveryQuarantineReasons.MalformedEvent,
                null,
                "missing source event id");
        }

        if (!_replayGuard.TryMarkSeen(_policy.SourceNamespace, envelope.SourceEventId))
        {
            return new SourceAuthResult(
                false,
                DeliveryQuarantineReasons.DuplicateRejection,
                _policy.SourceNamespace,
                "replay detected");
        }

        return new SourceAuthResult(true, null, _policy.SourceNamespace, null);
    }

    private static void ValidatePolicy(TrustedSesSourcePolicy policy)
    {
        if (string.IsNullOrWhiteSpace(policy.ExpectedAccountId) ||
            string.IsNullOrWhiteSpace(policy.ExpectedRegion) ||
            string.IsNullOrWhiteSpace(policy.ExpectedTopicArn) ||
            string.IsNullOrWhiteSpace(policy.ExpectedQueueArn) ||
            string.IsNullOrWhiteSpace(policy.SourceNamespace))
        {
            throw new ArgumentException(
                "TrustedSesSourcePolicy requires non-empty account, region, topic, queue and source namespace.",
                nameof(policy));
        }
    }
}