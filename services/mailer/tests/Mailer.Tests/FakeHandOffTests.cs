using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Mailer.Ports;
using Mailer.Transport.Fake;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused tests for the isolated fake handoff: one synthetic envelope accepted with a
/// deterministic receipt, a fixture terminal reject and a fixture ambiguous outcome, with
/// no network and no real recipient. Local fixture only.
/// </summary>
public sealed class FakeHandOffTests
{
    private const string ReceiptPrefix = "fake-receipt-";

    private static readonly string ContentHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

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
    public async Task Accepted_synthetic_envelope_returns_deterministic_receipt()
    {
        FakeEmailTransport transport = new();
        TransportSubmission request = CreateRequest("recipient@example.invalid");

        SubmissionResult result = await transport.SubmitAsync(request, CancellationToken.None);

        Assert.Equal(SubmissionOutcome.AcceptedByTransport, result.Outcome);
        Assert.False(string.IsNullOrWhiteSpace(result.TransportReceiptId));
        Assert.Equal(ExpectedReceipt(transport, request), result.TransportReceiptId);
        Assert.Equal(transport.TransportInstanceId, result.TransportInstanceId);
        Assert.Null(result.RetryAfter);
        Assert.Equal("fake_in_memory_accept", result.PhaseEvidence);
        Assert.Single(transport.ReceivedRequests);
        Assert.Same(request, transport.ReceivedRequests[0]);
    }

    [Fact]
    public async Task Same_envelope_twice_yields_the_same_receipt_and_keeps_both_requests()
    {
        FakeEmailTransport transport = new();
        TransportSubmission request = CreateRequest("recipient@example.invalid");

        SubmissionResult first = await transport.SubmitAsync(request, CancellationToken.None);
        SubmissionResult second = await transport.SubmitAsync(request, CancellationToken.None);

        Assert.Equal(first.TransportReceiptId, second.TransportReceiptId);
        Assert.Equal(2, transport.ReceivedRequests.Count);
        Assert.Equal(request, transport.ReceivedRequests[1]);
    }

    [Fact]
    public async Task Distinct_attempt_or_content_yields_a_distinct_receipt()
    {
        FakeEmailTransport transport = new();
        TransportSubmission baseRequest = CreateRequest("recipient@example.invalid");

        SubmissionResult first = await transport.SubmitAsync(baseRequest, CancellationToken.None);
        SubmissionResult otherAttempt = await transport.SubmitAsync(
            baseRequest with { AttemptId = "attempt_local_fixture_second" },
            CancellationToken.None);
        SubmissionResult otherContent = await transport.SubmitAsync(
            baseRequest with { ContentHash = "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff" },
            CancellationToken.None);

        Assert.NotEqual(first.TransportReceiptId, otherAttempt.TransportReceiptId);
        Assert.NotEqual(first.TransportReceiptId, otherContent.TransportReceiptId);
    }

    [Fact]
    public async Task Terminal_reject_fixture_returns_permanent_without_receipt_or_retry()
    {
        FakeEmailTransport transport = new();
        TransportSubmission request = CreateRequest("recipient@terminal-reject.invalid");

        SubmissionResult result = await transport.SubmitAsync(request, CancellationToken.None);

        Assert.Equal(SubmissionOutcome.NotAcceptedPermanent, result.Outcome);
        Assert.Null(result.TransportReceiptId);
        Assert.Null(result.RetryAfter);
        Assert.Equal("fixture_terminal_reject", result.ProviderDiagnostic);
        Assert.Equal("fake_in_memory_terminal_reject", result.PhaseEvidence);
        Assert.Single(transport.ReceivedRequests);
    }

    [Fact]
    public async Task Ambiguous_fixture_returns_unknown_without_receipt_or_retry()
    {
        FakeEmailTransport transport = new();
        TransportSubmission request = CreateRequest("recipient@ambiguous.invalid");

        SubmissionResult result = await transport.SubmitAsync(request, CancellationToken.None);

        Assert.Equal(SubmissionOutcome.Unknown, result.Outcome);
        Assert.Null(result.TransportReceiptId);
        Assert.Null(result.RetryAfter);
        Assert.Equal("fixture_ambiguous_timeout", result.ProviderDiagnostic);
        Assert.Equal("fake_in_memory_unknown", result.PhaseEvidence);
        Assert.Single(transport.ReceivedRequests);
    }

    [Fact]
    public async Task Invalid_envelope_is_rejected_before_any_record()
    {
        FakeEmailTransport transport = new();

        await Assert.ThrowsAsync<ArgumentException>(
            () => transport.SubmitAsync(CreateRequest("recipient@example.invalid") with { TenantId = " " }, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => transport.SubmitAsync(CreateRequest("recipient@example.invalid") with { ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1) }, CancellationToken.None));

        Assert.Empty(transport.ReceivedRequests);
    }

    [Fact]
    public async Task Non_fixture_address_is_refused_by_default_but_accepted_when_opted_in()
    {
        FakeEmailTransport isolated = new();
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => isolated.SubmitAsync(CreateRequest("recipient@example.com"), CancellationToken.None));
        Assert.Empty(isolated.ReceivedRequests);

        FakeEmailTransport permissive = new(allowNonFixtureAddresses: true);
        SubmissionResult result = await permissive.SubmitAsync(CreateRequest("recipient@example.com"), CancellationToken.None);

        Assert.Equal(SubmissionOutcome.AcceptedByTransport, result.Outcome);
        Assert.Single(permissive.ReceivedRequests);
    }

    [Fact]
    public void Handoff_is_in_memory_and_holds_no_network_client()
    {
        Type[] networkTypes =
        [
            typeof(System.Net.Http.HttpClient),
            typeof(System.Net.Sockets.TcpClient),
            typeof(System.Net.Sockets.Socket),
            typeof(System.Uri)
        ];

        BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        foreach (FieldInfo field in typeof(FakeEmailTransport).GetFields(flags))
        {
            Assert.DoesNotContain(networkTypes, network => network.IsAssignableFrom(field.FieldType));
        }

        foreach (PropertyInfo property in typeof(FakeEmailTransport).GetProperties(flags))
        {
            Assert.DoesNotContain(networkTypes, network => network.IsAssignableFrom(property.PropertyType));
        }
    }
}