using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Reflection;
using Mailer.Contracts;
using Mailer.Ports;
using Mailer.Transport.Fake;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused tests for deterministic fake handoff facts: one immutable capture per answered
/// submission with a stable transport receipt and a single server-observed delivery event for
/// every typed outcome, including a transient delay with a deterministic retry delay.
/// Local fixture evidence only; no live provider, SES or real recipient is used.
/// </summary>
public sealed class FakeFeedbackTests
{
    private const string ReceiptPrefix = "fake-receipt-";

    private static readonly string ContentHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static readonly DateTimeOffset FixedObservedAt = DateTimeOffset.Parse(
        "2026-12-21T00:00:00Z",
        null,
        System.Globalization.DateTimeStyles.RoundtripKind);

    private static TransportSubmission CreateRequest(string recipientAddress) => new()
    {
        TenantId = "tenant_local_fixture",
        MessageId = "message_local_fixture",
        AttemptId = "attempt_local_fixture",
        RouteVersionId = "route_local_v1",
        SenderIdentityId = "sender_local_fixture",
        Recipient = new TransportRecipient
        {
            RecipientId = "recipient_local_fixture",
            Address = recipientAddress
        },
        ContentRef = "content_local_fixture",
        ContentHash = ContentHash,
        RenderedMime = Encoding.UTF8.GetBytes("Subject: fixture\r\n\r\nfixture body"),
        ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
        Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [TransportSubmission.TransportMetadataKeys.CorrelationId] = "correlation_local_fixture"
        }
    };

    /// <summary>Independent recomputation of the documented canonical envelope, used to check the receipt.</summary>
    private static string ExpectedReceipt(FakeEmailTransport transport, TransportSubmission request)
    {
        string contentHash = Convert.ToHexString(SHA256.HashData(request.RenderedMime)).ToLowerInvariant();

        string metadata = string.Join(
            "\u001e",
            request.Metadata.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => pair.Key + "=" + pair.Value));

        string canonical = string.Join(
            "\u001f",
            transport.TransportInstanceId,
            request.TenantId,
            request.MessageId,
            request.AttemptId,
            request.RouteVersionId,
            request.SenderIdentityId,
            request.Recipient.RecipientId,
            request.ContentRef,
            request.ContentHash,
            contentHash,
            metadata);

        return ReceiptPrefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    [Fact]
    public async Task Throwing_Clock_Does_Not_Leave_Partially_Recorded_Handoff()
    {
        var transport = new FakeEmailTransport(clock: () => throw new InvalidOperationException("fixture clock failed"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            transport.SubmitAsync(CreateRequest("fixture@invalid.test"), CancellationToken.None));
        Assert.Empty(transport.ReceivedRequests);
        Assert.Empty(transport.Captures);
    }

    [Fact]
    public async Task Accepted_handoff_captures_a_stable_receipt_and_one_applied_fact()
    {
        FakeEmailTransport transport = new(clock: () => FixedObservedAt);
        TransportSubmission request = CreateRequest("recipient@example.invalid");

        SubmissionResult result = await transport.SubmitAsync(request, CancellationToken.None);
        FakeHandoffCapture capture = Assert.Single(transport.Captures);

        Assert.Equal(SubmissionOutcome.AcceptedByTransport, result.Outcome);
        Assert.Equal(ExpectedReceipt(transport, request), result.TransportReceiptId);
        Assert.Equal(result.TransportReceiptId, capture.TransportReceiptId);
        Assert.Equal(FixedObservedAt, capture.ObservedAt);
        Assert.Null(capture.RetryAfter);

        Assert.Equal(FakeFeedback.HandoffId(request), capture.HandoffId);
        Assert.Equal(FakeFeedback.SourceEventId(request, SubmissionOutcome.AcceptedByTransport), capture.Event.SourceEventId);
        Assert.Equal("evt-" + Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(capture.Event.SourceEventId))).ToLowerInvariant(), capture.Event.EventId);
        Assert.InRange(capture.Event.EventId.Length, 1, 100);

        Assert.Equal(DeliveryEventType.AcceptedByTransport, capture.Event.Type);
        Assert.Equal(DeliveryProvenanceClass.ServerObserved, capture.Event.ProvenanceClass);
        Assert.Equal(FakeFeedback.SourceNamespace, capture.Event.SourceNamespace);
        Assert.Equal(request.AttemptId, capture.Event.AttemptId);
        Assert.Equal(request.RouteVersionId, capture.Event.RouteVersionId);
        Assert.Equal(FixedObservedAt, capture.Event.OccurredAt);
        Assert.Equal(FixedObservedAt, capture.Event.ObservedAt);
        Assert.False(capture.Event.Quarantined);
        Assert.Null(capture.Event.QuarantineReason);

        TransportFact fact = FakeFeedback.Fact(capture);
        Assert.Equal(TransportFactKind.AcceptedByTransport, fact.Kind);
        Assert.Equal(transport.TransportInstanceId, fact.TransportInstanceId);
        Assert.Equal(request.AttemptId, fact.AttemptId);
        Assert.Equal(request.TenantId, fact.TenantId);
        Assert.Equal(request.MessageId, fact.MessageId);
        Assert.Equal(request.Recipient.RecipientId, fact.RecipientId);
        Assert.Equal(request.RouteVersionId, fact.RouteVersionId);
        Assert.False(fact.Quarantined);
        Assert.True(TransportFactInvariants.IsAppliedFact(fact));
        Assert.Equal(TransportFactId.Create(new TransportFactKey(
            fact.TenantId,
            fact.MessageId,
            fact.RecipientId,
            fact.AttemptId,
            fact.RouteVersionId,
            fact.SourceNamespace,
            fact.SourceEventId)), fact.FactId);
    }

    [Fact]
    public async Task Transient_handoff_carries_the_deterministic_delay_and_a_transient_fact()
    {
        FakeEmailTransport transport = new(clock: () => FixedObservedAt);
        TransportSubmission request = CreateRequest("recipient@throttled.invalid");

        SubmissionResult result = await transport.SubmitAsync(request, CancellationToken.None);
        FakeHandoffCapture capture = Assert.Single(transport.Captures);

        Assert.Equal(SubmissionOutcome.NotAcceptedTransient, result.Outcome);
        Assert.Equal(FakeFeedback.DeterministicDelay, result.RetryAfter);
        Assert.Equal(FakeFeedback.DeterministicDelay, capture.RetryAfter);
        Assert.Equal(TimeSpan.FromSeconds(30), capture.RetryAfter);
        Assert.Null(result.TransportReceiptId);
        Assert.Null(capture.TransportReceiptId);

        Assert.Equal(DeliveryEventType.NotAcceptedTransient, capture.Event.Type);
        Assert.Equal("fake_in_memory_delay", result.PhaseEvidence);
        Assert.Equal("fixture_throttled_delay", result.ProviderDiagnostic);

        TransportFact fact = FakeFeedback.Fact(capture);
        Assert.Equal(TransportFactKind.NotAcceptedTransient, fact.Kind);
        Assert.False(fact.Quarantined);
        Assert.True(TransportFactInvariants.IsAppliedFact(fact));
        Assert.Equal(request.AttemptId, fact.AttemptId);
    }

    [Fact]
    public async Task Permanent_and_policy_blocked_handoffs_are_terminal_without_retry_or_receipt()
    {
        FakeEmailTransport transport = new(clock: () => FixedObservedAt);

        SubmissionResult permanent = await transport.SubmitAsync(
            CreateRequest("recipient@terminal-reject.invalid"),
            CancellationToken.None);
        FakeHandoffCapture permanentCapture = Assert.Single(transport.Captures);

        Assert.Equal(SubmissionOutcome.NotAcceptedPermanent, permanent.Outcome);
        Assert.Null(permanent.RetryAfter);
        Assert.Null(permanent.TransportReceiptId);
        Assert.Equal(DeliveryEventType.NotAcceptedPermanent, permanentCapture.Event.Type);
        Assert.Equal(TransportFactKind.NotAcceptedPermanent, FakeFeedback.Fact(permanentCapture).Kind);
        Assert.Null(permanentCapture.RetryAfter);
        Assert.Null(permanentCapture.TransportReceiptId);

        SubmissionResult blocked = await transport.SubmitAsync(
            CreateRequest("recipient@policy-blocked.invalid"),
            CancellationToken.None);
        FakeHandoffCapture blockedCapture = transport.Captures[1];

        Assert.Equal(SubmissionOutcome.PolicyBlocked, blocked.Outcome);
        Assert.Null(blocked.RetryAfter);
        Assert.Null(blocked.TransportReceiptId);
        Assert.Equal(DeliveryEventType.PolicyBlocked, blockedCapture.Event.Type);
        Assert.Equal(TransportFactKind.PolicyBlocked, FakeFeedback.Fact(blockedCapture).Kind);
        Assert.Null(blockedCapture.RetryAfter);
        Assert.Null(blockedCapture.TransportReceiptId);
        Assert.Equal(2, transport.Captures.Count);
    }

    [Fact]
    public async Task Unknown_handoff_never_claims_a_receipt_or_a_retry()
    {
        FakeEmailTransport transport = new(clock: () => FixedObservedAt);
        TransportSubmission request = CreateRequest("recipient@ambiguous.invalid");

        SubmissionResult result = await transport.SubmitAsync(request, CancellationToken.None);
        FakeHandoffCapture capture = Assert.Single(transport.Captures);

        Assert.Equal(SubmissionOutcome.Unknown, result.Outcome);
        Assert.Null(result.RetryAfter);
        Assert.Null(result.TransportReceiptId);
        Assert.Null(capture.RetryAfter);
        Assert.Null(capture.TransportReceiptId);
        Assert.Equal(DeliveryEventType.Unknown, capture.Event.Type);
        Assert.Equal(TransportFactKind.Unknown, FakeFeedback.Fact(capture).Kind);
        Assert.True(TransportFactInvariants.IsAppliedFact(FakeFeedback.Fact(capture)));
    }

    [Fact]
    public async Task Same_handoff_twice_is_identical_and_a_distinct_attempt_is_not()
    {
        FakeEmailTransport transport = new(clock: () => FixedObservedAt);
        TransportSubmission request = CreateRequest("recipient@example.invalid");

        SubmissionResult first = await transport.SubmitAsync(request, CancellationToken.None);
        SubmissionResult second = await transport.SubmitAsync(request, CancellationToken.None);
        FakeHandoffCapture firstCapture = transport.Captures[0];
        FakeHandoffCapture secondCapture = transport.Captures[1];

        Assert.Equal(first.TransportReceiptId, second.TransportReceiptId);
        Assert.Equal(firstCapture.HandoffId, secondCapture.HandoffId);
        Assert.Equal(firstCapture.Event, secondCapture.Event);
        Assert.Equal(FakeFeedback.Fact(firstCapture).FactId, FakeFeedback.Fact(secondCapture).FactId);
        Assert.NotSame(firstCapture, secondCapture);
        Assert.Same(request, firstCapture.Request);
        Assert.Same(request, secondCapture.Request);
        Assert.Equal(2, transport.Captures.Count);

        FakeHandoffCapture otherAttempt = FakeFeedback.Capture(
            request with { AttemptId = "attempt_local_fixture_second" },
            first,
            FixedObservedAt);

        Assert.NotEqual(firstCapture.HandoffId, otherAttempt.HandoffId);
        Assert.NotEqual(firstCapture.Event.EventId, otherAttempt.Event.EventId);
        Assert.NotEqual(FakeFeedback.Fact(firstCapture).FactId, FakeFeedback.Fact(otherAttempt).FactId);
    }

    [Fact]
    public async Task Different_content_or_route_yields_a_distinct_handoff()
    {
        FakeEmailTransport transport = new(clock: () => FixedObservedAt);
        TransportSubmission request = CreateRequest("recipient@example.invalid");

        SubmissionResult accepted = await transport.SubmitAsync(request, CancellationToken.None);
        FakeHandoffCapture baseCapture = Assert.Single(transport.Captures);

        FakeHandoffCapture otherContent = FakeFeedback.Capture(
            request with
            {
                ContentHash = "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff",
                RenderedMime = Encoding.UTF8.GetBytes("Subject: other\r\n\r\nother body")
            },
            accepted,
            FixedObservedAt);

        FakeHandoffCapture otherRoute = FakeFeedback.Capture(
            request with { RouteVersionId = "route_local_v2" },
            accepted,
            FixedObservedAt);

        Assert.NotEqual(baseCapture.HandoffId, otherContent.HandoffId);
        Assert.NotEqual(baseCapture.HandoffId, otherRoute.HandoffId);
        Assert.Equal(SubmissionOutcome.AcceptedByTransport, otherContent.Result.Outcome);
    }

    [Fact]
    public async Task Capture_rejects_contradictory_or_malformed_input_before_capturing()
    {
        FakeEmailTransport transport = new(clock: () => FixedObservedAt);
        TransportSubmission request = CreateRequest("recipient@example.invalid");

        SubmissionResult unknownWithReceipt = new()
        {
            Outcome = SubmissionOutcome.Unknown,
            TransportInstanceId = transport.TransportInstanceId,
            TransportReceiptId = ReceiptPrefix + new string('a', 64),
            PhaseEvidence = "fake_in_memory_unknown"
        };

        SubmissionResult permanentWithRetry = new()
        {
            Outcome = SubmissionOutcome.NotAcceptedPermanent,
            TransportInstanceId = transport.TransportInstanceId,
            ProviderDiagnostic = "fixture_terminal_reject",
            RetryAfter = FakeFeedback.DeterministicDelay
        };

        Assert.Throws<ArgumentException>(
            () => FakeFeedback.Capture(request, unknownWithReceipt, FixedObservedAt));
        Assert.Throws<ArgumentException>(
            () => FakeFeedback.Capture(request, permanentWithRetry, FixedObservedAt));
        Assert.Throws<ArgumentException>(
            () => FakeFeedback.Capture(request with { TenantId = " " }, acceptedResult(transport), FixedObservedAt));
        Assert.Throws<ArgumentException>(
            () => FakeFeedback.Capture(request, acceptedResult(transport) with { RetryAfter = TimeSpan.FromSeconds(1) }, FixedObservedAt));

        Assert.Empty(transport.Captures);
        Assert.Empty(transport.ReceivedRequests);
    }

    private static SubmissionResult acceptedResult(FakeEmailTransport transport)
    {
        return new SubmissionResult
        {
            Outcome = SubmissionOutcome.AcceptedByTransport,
            TransportInstanceId = transport.TransportInstanceId,
            TransportReceiptId = ReceiptPrefix + new string('b', 64),
            PhaseEvidence = "fake_in_memory_accept"
        };
    }

    [Fact]
    public async Task Invalid_submission_is_not_a_handoff_and_captures_nothing()
    {
        FakeEmailTransport transport = new(clock: () => FixedObservedAt);

        await Assert.ThrowsAsync<ArgumentException>(
            () => transport.SubmitAsync(CreateRequest("recipient@example.invalid") with { TenantId = " " }, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => transport.SubmitAsync(CreateRequest("recipient@example.com"), CancellationToken.None));

        Assert.Empty(transport.Captures);
        Assert.Empty(transport.ReceivedRequests);
    }

    [Fact]
    public void Fake_handoff_and_transport_hold_no_network_client_or_provider_sdk()
    {
        Type[] networkTypes =
        [
            typeof(System.Net.Http.HttpClient),
            typeof(System.Net.Sockets.TcpClient),
            typeof(System.Net.Sockets.Socket),
            typeof(System.Uri)
        ];

        BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        Type[] types = [typeof(FakeEmailTransport), typeof(FakeHandoffCapture), typeof(FakeFeedback)];

        foreach (Type type in types)
        {
            foreach (FieldInfo field in type.GetFields(flags))
            {
                Assert.DoesNotContain(networkTypes, network => network.IsAssignableFrom(field.FieldType));
            }

            foreach (PropertyInfo property in type.GetProperties(flags))
            {
                Assert.DoesNotContain(networkTypes, network => network.IsAssignableFrom(property.PropertyType));
            }
        }

        Assert.DoesNotContain(
            typeof(FakeEmailTransport).Assembly.GetReferencedAssemblies(),
            reference => reference.Name is not null && reference.Name.StartsWith("AWSSDK", StringComparison.Ordinal));
    }
}
