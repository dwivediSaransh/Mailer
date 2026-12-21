using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Contracts;
using Mailer.Ports;
using Mailer.Tests.Fixtures;
using Mailer.Transport.Fake;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Contract tests for the fake adapter: every one of the five typed outcomes with its exact
/// receipt/retry/diagnostic shape, exactly one recipient and one recorded request per call,
/// deterministic accepted receipts, and no network client or socket in the fake. Local
/// fixture only; all addresses are non-routable .invalid names.
/// </summary>
public sealed class FakeContractTests
{
    private static readonly DateTimeOffset ObservedAt = DateTimeOffset.UnixEpoch;

    [Fact]
    public async Task All_five_typed_outcomes_are_returned_with_their_contract_shape()
    {
        FakeEmailTransport transport = new(clock: () => ObservedAt);

        foreach (FakeTransportFixture.FakeOutcomeContract expected in FakeTransportFixture.Outcomes)
        {
            (TransportSubmission request, SubmissionResult result, FakeHandoffCapture capture) =
                await FakeTransportFixture.SubmitCaptureAsync(transport, "recipient@" + expected.RecipientHost);

            Assert.Equal(expected.Outcome, result.Outcome);
            Assert.Equal(transport.TransportInstanceId, result.TransportInstanceId);
            Assert.Equal(expected.PhaseEvidence, result.PhaseEvidence);
            Assert.Equal(expected.ProviderDiagnostic, result.ProviderDiagnostic);

            DeliveryEventType expectedEventType = MapOutcome(expected.Outcome);

            if (expected.HasReceipt)
            {
                Assert.False(string.IsNullOrWhiteSpace(result.TransportReceiptId));
                Assert.StartsWith("fake-receipt-", result.TransportReceiptId!);
                Assert.Null(result.RetryAfter);
                Assert.Equal(result.TransportReceiptId, capture.TransportReceiptId);
                Assert.Null(capture.RetryAfter);
                Assert.Equal(request.Recipient.RecipientId, capture.Request.Recipient.RecipientId);
                Assert.Equal(TransportFactKind.AcceptedByTransport, FakeFeedback.Fact(capture).Kind);
            }
            else
            {
                Assert.Null(result.TransportReceiptId);
                Assert.Null(capture.TransportReceiptId);
                Assert.Equal(TransportFactKinds.FromEvent(expectedEventType), FakeFeedback.Fact(capture).Kind);
                TimeSpan? expectedRetryAfter =
                    expected.Outcome == SubmissionOutcome.NotAcceptedTransient ? FakeFeedback.DeterministicDelay : null;
                Assert.Equal(expectedRetryAfter, result.RetryAfter);
                Assert.Equal(expectedRetryAfter, capture.RetryAfter);
            }

            Assert.Equal(expectedEventType, capture.Event.Type);
            Assert.Equal(DeliveryProvenanceClass.ServerObserved, capture.Event.ProvenanceClass);
            Assert.False(capture.Event.Quarantined);
            Assert.False(FakeFeedback.Fact(capture).Quarantined);
        }

        Assert.Equal(FakeTransportFixture.Outcomes.Count, transport.ReceivedRequests.Count);
        Assert.Equal(FakeTransportFixture.Outcomes.Count, transport.Captures.Count);
    }

    [Fact]
    public async Task Each_call_records_exactly_one_recipient_and_one_request()
    {
        FakeEmailTransport transport = new(clock: () => ObservedAt);
        string[] hosts =
        [
            FakeTransportFixture.AcceptedHost,
            FakeTransportFixture.ThrottledHost,
            FakeTransportFixture.AmbiguousHost
        ];

        for (int i = 0; i < hosts.Length; i++)
        {
            string recipientId = "recipient_call_" + i;
            (TransportSubmission request, SubmissionResult result, FakeHandoffCapture capture) =
                await FakeTransportFixture.SubmitCaptureAsync(transport, "recipient@" + hosts[i], recipientId);

            Assert.Equal(i + 1, transport.ReceivedRequests.Count);
            Assert.Equal(i + 1, transport.Captures.Count);
            Assert.Same(request, transport.ReceivedRequests[^1]);
            Assert.Same(request, capture.Request);
            Assert.Equal(recipientId, request.Recipient.RecipientId);
            Assert.Equal("recipient@" + hosts[i], request.Recipient.Address);
            Assert.Equal(result, capture.Result);
        }
    }

    [Fact]
    public void The_submission_port_exposes_exactly_one_recipient_slot_and_no_collection()
    {
        PropertyInfo[] recipientProperties = typeof(TransportSubmission)
            .GetProperties()
            .Where(property => property.Name.Contains("recipient", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.Single(recipientProperties);
        Assert.Equal(typeof(TransportRecipient), recipientProperties[0].PropertyType);
        Assert.DoesNotContain(
            recipientProperties,
            property => typeof(System.Collections.IEnumerable).IsAssignableFrom(property.PropertyType));

        Assert.DoesNotContain(
            typeof(TransportRecipient).GetProperties(),
            property => property.PropertyType != typeof(string)
                && typeof(System.Collections.IEnumerable).IsAssignableFrom(property.PropertyType));
    }

    [Fact]
    public void The_fake_holds_no_network_client_and_opens_no_socket()
    {
        Type[] forbidden =
        [
            typeof(System.Net.Http.HttpClient),
            typeof(System.Net.Http.HttpMessageHandler),
            typeof(System.Net.Sockets.Socket),
            typeof(System.Net.Sockets.TcpClient),
            typeof(System.Net.Sockets.UdpClient)
        ];

        BindingFlags flags = BindingFlags.Instance | BindingFlags.Static
            | BindingFlags.Public | BindingFlags.NonPublic;

        foreach (Type type in new[] { typeof(FakeEmailTransport), typeof(FakeHandoffCapture) })
        {
            foreach (FieldInfo field in type.GetFields(flags))
            {
                Assert.DoesNotContain(forbidden, candidate => candidate.IsAssignableFrom(field.FieldType));
            }

            foreach (PropertyInfo property in type.GetProperties(flags))
            {
                Assert.DoesNotContain(forbidden, candidate => candidate.IsAssignableFrom(property.PropertyType));
            }
        }
    }

    [Fact]
    public async Task Rejected_and_non_fixture_envelopes_are_not_handoffs()
    {
        FakeEmailTransport transport = new(clock: () => ObservedAt);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            transport.SubmitAsync(
                FakeTransportFixture.CreateRequest("recipient@example.invalid") with { TenantId = " " },
                CancellationToken.None));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            transport.SubmitAsync(
                FakeTransportFixture.CreateRequest("recipient@example.com"),
                CancellationToken.None));

        Assert.Empty(transport.ReceivedRequests);
        Assert.Empty(transport.Captures);
    }

    [Fact]
    public async Task Accepted_handoff_is_deterministic_and_bound_to_the_envelope()
    {
        FakeEmailTransport transport = new(clock: () => ObservedAt);
        TransportSubmission request = FakeTransportFixture.CreateRequest("recipient@" + FakeTransportFixture.AcceptedHost);

        SubmissionResult first = await transport.SubmitAsync(request, CancellationToken.None);
        SubmissionResult second = await transport.SubmitAsync(request, CancellationToken.None);
        SubmissionResult otherAttempt = await transport.SubmitAsync(
            request with { AttemptId = "attempt_local_fixture_second" },
            CancellationToken.None);

        Assert.Equal(first.TransportReceiptId, second.TransportReceiptId);
        Assert.NotEqual(first.TransportReceiptId, otherAttempt.TransportReceiptId);
        Assert.Equal(3, transport.ReceivedRequests.Count);
        Assert.Equal(3, transport.Captures.Count);
    }

    [Fact]
    public void Fixture_domains_are_distinct_and_non_routable()
    {
        Assert.Equal(5, FakeTransportFixture.FixtureDomains.Length);
        Assert.Equal(5, FakeTransportFixture.FixtureDomains.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(
            FakeTransportFixture.FixtureDomains,
            domain => Assert.EndsWith(".invalid", domain, StringComparison.OrdinalIgnoreCase));
    }

    private static DeliveryEventType MapOutcome(SubmissionOutcome outcome) => outcome switch
    {
        SubmissionOutcome.AcceptedByTransport => DeliveryEventType.AcceptedByTransport,
        SubmissionOutcome.NotAcceptedTransient => DeliveryEventType.NotAcceptedTransient,
        SubmissionOutcome.NotAcceptedPermanent => DeliveryEventType.NotAcceptedPermanent,
        SubmissionOutcome.PolicyBlocked => DeliveryEventType.PolicyBlocked,
        SubmissionOutcome.Unknown => DeliveryEventType.Unknown,
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "Unknown submission outcome.")
    };
}