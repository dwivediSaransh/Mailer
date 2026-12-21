using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;
using Mailer.Ports;

namespace Mailer.Transport.Fake;

/// <summary>
/// In-memory fixture transport for local handoff tests. It never opens a socket, never
/// resolves DNS and never performs I/O: a submission is recorded in process state and
/// answered from that state alone. The handoff is deterministic -- the transport receipt
/// is a hash of the canonical envelope, so the same envelope always yields the same receipt
/// while distinct envelopes yield distinct receipts, and the derived handoff id, source
/// event id, delivery event and fact id depend only on immutable correlation fields. The
/// fake does not dedupe: retries are visible as additional recorded requests, because dedupe
/// is the caller's job.
///
/// Fixture-isolated by default: recipient addresses outside the fixture namespaces
/// ("*.invalid", "*.test") are refused, so the fake cannot silently stand in for a real
/// recipient. Set <see cref="AllowNonFixtureAddresses"/> for wiring checks that do not send.
///
/// Time-free by default: observation timestamps come from an injected clock that defaults to
/// a fixed synthetic epoch, so captures are reproducible; pass a clock to advance them.
/// Every answered submission is also captured immutably through <see cref="FakeFeedback"/>.
/// </summary>
public sealed class FakeEmailTransport : IEmailTransport
{
    public const string DefaultTransportInstanceId = "fake_transport_local";

    private const string ReceiptPrefix = "fake-receipt-";

    private const string ThrottledHost = "throttled.invalid";

    private const string PolicyBlockedHost = "policy-blocked.invalid";

    private const string TerminalRejectHost = "terminal-reject.invalid";

    private const string AmbiguousHost = "ambiguous.invalid";

    private static readonly string[] FixtureSuffixes = [".invalid", ".test"];

    private readonly object _gate = new();
    private readonly List<TransportSubmission> _received = [];

    private readonly List<FakeHandoffCapture> _captures = [];

    private readonly Func<DateTimeOffset> _clock;

    /// <summary>
    /// Creates a fake transport. The instance id is echoed on every result so a test can
    /// tell the fake apart from a real adapter; it is never a provider identifier. The clock
    /// supplies observation time for captures and defaults to a fixed synthetic epoch so the
    /// default fixture is time-free and reproducible.
    /// </summary>
    public FakeEmailTransport(
        string transportInstanceId = DefaultTransportInstanceId,
        bool allowNonFixtureAddresses = false,
        Func<DateTimeOffset>? clock = null)
    {
        if (string.IsNullOrWhiteSpace(transportInstanceId))
        {
            throw new ArgumentException("TransportInstanceId is required.", nameof(transportInstanceId));
        }

        TransportInstanceId = transportInstanceId;
        AllowNonFixtureAddresses = allowNonFixtureAddresses;
        _clock = clock ?? (() => FakeFeedback.DefaultObservedAt);
    }

    public string TransportInstanceId { get; }

    public bool AllowNonFixtureAddresses { get; }

    /// <summary>Every submission this fake has answered, in arrival order. Never a provider record.</summary>
    public IReadOnlyList<TransportSubmission> ReceivedRequests
    {
        get { lock (_gate) { return _received.ToArray(); } }
    }

    /// <summary>
    /// Every immutable handoff capture this fake has produced, in arrival order. A submission
    /// that fails validation or the fixture-address guard is not a handoff and is not captured.
    /// </summary>
    public IReadOnlyList<FakeHandoffCapture> Captures
    {
        get { lock (_gate) { return _captures.ToArray(); } }
    }

    /// <summary>
    /// Answers one fixture envelope from memory. Validation and the fixture-address guard run
    /// before anything is recorded, so a rejected envelope is not a handoff.
    /// </summary>
    public Task<SubmissionResult> SubmitAsync(TransportSubmission request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TransportSubmission.Invariants.Validate(request);

        if (!AllowNonFixtureAddresses && !IsFixtureAddress(request.Recipient.Address))
        {
            throw new InvalidOperationException(
                $"Fixture transport refuses non-fixture recipient address '{request.Recipient.Address}'. "
                + "Use a *.invalid or *.test address, or construct with allowNonFixtureAddresses: true.");
        }

        SubmissionResult result = BuildResult(request);
        lock (_gate)
        {
            var capture = FakeFeedback.Capture(request, result, _clock());
            _received.Add(request);
            _captures.Add(capture);
        }

        return Task.FromResult(result);
    }

    private SubmissionResult BuildResult(TransportSubmission request)
    {
        if (IsTerminalReject(request.Recipient.Address))
        {
            return new SubmissionResult
            {
                Outcome = SubmissionOutcome.NotAcceptedPermanent,
                TransportInstanceId = TransportInstanceId,
                ProviderDiagnostic = "fixture_terminal_reject",
                PhaseEvidence = "fake_in_memory_terminal_reject"
            };
        }

        if (IsThrottled(request.Recipient.Address))
        {
            return new SubmissionResult
            {
                Outcome = SubmissionOutcome.NotAcceptedTransient,
                TransportInstanceId = TransportInstanceId,
                ProviderDiagnostic = "fixture_throttled_delay",
                PhaseEvidence = "fake_in_memory_delay",
                RetryAfter = FakeFeedback.DeterministicDelay
            };
        }

        if (IsPolicyBlocked(request.Recipient.Address))
        {
            return new SubmissionResult
            {
                Outcome = SubmissionOutcome.PolicyBlocked,
                TransportInstanceId = TransportInstanceId,
                ProviderDiagnostic = "fixture_policy_blocked",
                PhaseEvidence = "fake_in_memory_policy_blocked"
            };
        }

        if (IsAmbiguous(request.Recipient.Address))
        {
            return new SubmissionResult
            {
                Outcome = SubmissionOutcome.Unknown,
                TransportInstanceId = TransportInstanceId,
                ProviderDiagnostic = "fixture_ambiguous_timeout",
                PhaseEvidence = "fake_in_memory_unknown"
            };
        }

        return new SubmissionResult
        {
            Outcome = SubmissionOutcome.AcceptedByTransport,
            TransportInstanceId = TransportInstanceId,
            TransportReceiptId = BuildReceipt(request),
            PhaseEvidence = "fake_in_memory_accept"
        };
    }

    private static bool IsTerminalReject(string address) =>
        address.EndsWith("@" + TerminalRejectHost, StringComparison.OrdinalIgnoreCase);

    private static bool IsThrottled(string address) =>
        address.EndsWith("@" + ThrottledHost, StringComparison.OrdinalIgnoreCase);

    private static bool IsPolicyBlocked(string address) =>
        address.EndsWith("@" + PolicyBlockedHost, StringComparison.OrdinalIgnoreCase);

    private static bool IsAmbiguous(string address) =>
        address.EndsWith("@" + AmbiguousHost, StringComparison.OrdinalIgnoreCase);

    private static bool IsFixtureAddress(string address)
    {
        foreach (string suffix in FixtureSuffixes)
        {
            if (address.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Deterministic receipt: SHA-256 over the canonical envelope, prefixed so a fixture
    /// receipt can never be mistaken for a provider one. Same canonical input, same receipt.
    /// </summary>
    private string BuildReceipt(TransportSubmission request)
    {
        string contentHash = Convert.ToHexString(SHA256.HashData(request.RenderedMime)).ToLowerInvariant();

        var metadata = new List<string>(request.Metadata.Count);
        foreach (KeyValuePair<string, string> entry in request.Metadata.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            metadata.Add(entry.Key + "=" + entry.Value);
        }

        string canonical = string.Join(
            "\u001f",
            TransportInstanceId,
            request.TenantId,
            request.MessageId,
            request.AttemptId,
            request.RouteVersionId,
            request.SenderIdentityId,
            request.Recipient.RecipientId,
            request.ContentRef,
            request.ContentHash,
            contentHash,
            string.Join("\u001e", metadata));

        string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();

        return ReceiptPrefix + digest;
    }
}