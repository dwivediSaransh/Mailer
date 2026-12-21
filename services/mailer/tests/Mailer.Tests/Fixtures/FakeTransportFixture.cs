using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Ports;
using Mailer.Transport.Fake;

namespace Mailer.Tests.Fixtures;

/// <summary>
/// Shared fake-adapter contract fixture: deterministic single-recipient envelopes and the
/// five typed outcomes, each keyed by a distinct non-routable fixture domain. Local fixture
/// only -- every address ends in .invalid and the fake performs no I/O, so no socket, DNS
/// lookup or provider request can leak from a test that uses this fixture.
/// </summary>
public static class FakeTransportFixture
{
    public const string AcceptedHost = "accepted.invalid";
    public const string ThrottledHost = "throttled.invalid";
    public const string TerminalRejectHost = "terminal-reject.invalid";
    public const string PolicyBlockedHost = "policy-blocked.invalid";
    public const string AmbiguousHost = "ambiguous.invalid";

    private const string ContentHash =
        "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    public static readonly string[] FixtureDomains =
    [
        AcceptedHost,
        ThrottledHost,
        TerminalRejectHost,
        PolicyBlockedHost,
        AmbiguousHost
    ];

    /// <summary>One expected outcome and the exact fixture contract the fake must answer it with.</summary>
    public sealed record FakeOutcomeContract(
        SubmissionOutcome Outcome,
        string RecipientHost,
        string? ProviderDiagnostic,
        string PhaseEvidence,
        bool HasReceipt);

    /// <summary>The five typed outcomes in their fixed contract order.</summary>
    public static IReadOnlyList<FakeOutcomeContract> Outcomes { get; } =
    [
        new(SubmissionOutcome.AcceptedByTransport, AcceptedHost, null, "fake_in_memory_accept", true),
        new(SubmissionOutcome.NotAcceptedTransient, ThrottledHost, "fixture_throttled_delay", "fake_in_memory_delay", false),
        new(SubmissionOutcome.NotAcceptedPermanent, TerminalRejectHost, "fixture_terminal_reject", "fake_in_memory_terminal_reject", false),
        new(SubmissionOutcome.PolicyBlocked, PolicyBlockedHost, "fixture_policy_blocked", "fake_in_memory_policy_blocked", false),
        new(SubmissionOutcome.Unknown, AmbiguousHost, "fixture_ambiguous_timeout", "fake_in_memory_unknown", false)
    ];

    /// <summary>
    /// Builds one canonical single-recipient envelope. The port accepts exactly one
    /// <see cref="TransportRecipient"/>; this helper never constructs a collection of them.
    /// </summary>
    public static TransportSubmission CreateRequest(
        string recipientAddress,
        string recipientId = "recipient_local_fixture") => new()
    {
        TenantId = "tenant_local_fixture",
        MessageId = "message_local_fixture",
        AttemptId = "attempt_local_fixture",
        RouteVersionId = "route_local_v1",
        SenderIdentityId = "sender_local_fixture",
        Recipient = new TransportRecipient
        {
            RecipientId = recipientId,
            Address = recipientAddress
        },
        ContentRef = "content_local_fixture",
        ContentHash = ContentHash,
        RenderedMime = Encoding.UTF8.GetBytes("Subject: fixture contract\r\n\r\nfixture body"),
        ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
        Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [TransportSubmission.TransportMetadataKeys.CorrelationId] = "correlation_local_fixture"
        }
    };

    /// <summary>Submits one envelope and returns the request, the typed result and its capture.</summary>
    public static async Task<(TransportSubmission Request, SubmissionResult Result, FakeHandoffCapture Capture)> SubmitCaptureAsync(
        FakeEmailTransport transport,
        string recipientAddress,
        string recipientId = "recipient_local_fixture",
        CancellationToken cancellationToken = default)
    {
        TransportSubmission request = CreateRequest(recipientAddress, recipientId);
        SubmissionResult result = await transport.SubmitAsync(request, cancellationToken);
        FakeHandoffCapture capture = transport.Captures[^1];
        return (request, result, capture);
    }
}