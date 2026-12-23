using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using Mailer.Ports;
using Mailer.Transport.Ses;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused tests for the mock SES request seam: one captured request and one typed
/// receipt, determinism for an identical envelope, refusal of a second submission, refusal
/// of an invalid or canceled submission before capture, and no network or AWS SDK
/// dependency. Local fixture only; no real SES, DNS or network.
/// </summary>
public sealed class MockSesSeamTests
{
    private const string ReceiptPrefix = "ses-fixture-receipt-";

    private const string ContentHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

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

    [Fact]
    public async Task One_request_is_captured_and_returns_a_typed_receipt()
    {
        MockSesSubmitClient client = new();
        TransportSubmission request = CreateRequest("recipient@example.invalid");

        SesSubmitReceipt receipt = await client.SubmitAsync(request, CancellationToken.None);

        Assert.Equal(MockSesSubmitClient.DefaultTransportInstanceId, receipt.TransportInstanceId);
        Assert.Equal(MockSesSubmitClient.DefaultTransportInstanceId, client.TransportInstanceId);
        Assert.False(string.IsNullOrWhiteSpace(receipt.ReceiptId));
        Assert.StartsWith(ReceiptPrefix, receipt.ReceiptId);
        Assert.NotEqual(default, receipt.AcceptedAt);
        SesSubmitReceipt.Invariants.Validate(receipt);

        Assert.Same(request, client.CapturedRequest);
        Assert.Equal(1, client.CaptureCount);
        Assert.True(client.IsConsumed);
    }

    [Fact]
    public async Task Receipt_is_deterministic_for_an_identical_envelope_and_differs_for_a_distinct_attempt()
    {
        TransportSubmission request = CreateRequest("recipient@example.invalid");

        SesSubmitReceipt first = await new MockSesSubmitClient().SubmitAsync(request, CancellationToken.None);
        SesSubmitReceipt second = await new MockSesSubmitClient().SubmitAsync(request, CancellationToken.None);

        Assert.Equal(first.ReceiptId, second.ReceiptId);
        Assert.Equal(first.TransportInstanceId, second.TransportInstanceId);

        SesSubmitReceipt otherAttempt = await new MockSesSubmitClient().SubmitAsync(
            request with { AttemptId = "attempt_local_fixture_second" },
            CancellationToken.None);

        Assert.NotEqual(first.ReceiptId, otherAttempt.ReceiptId);
    }

    [Fact]
    public async Task Second_submission_is_refused_and_keeps_the_first_capture()
    {
        MockSesSubmitClient client = new();
        TransportSubmission first = CreateRequest("recipient@example.invalid");
        await client.SubmitAsync(first, CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.SubmitAsync(CreateRequest("other@example.invalid"), CancellationToken.None));

        Assert.Same(first, client.CapturedRequest);
        Assert.Equal(1, client.CaptureCount);
    }

    [Fact]
    public async Task Invalid_envelope_is_refused_before_any_capture()
    {
        MockSesSubmitClient client = new();

        await Assert.ThrowsAsync<ArgumentException>(
            () => client.SubmitAsync(
                CreateRequest("recipient@example.invalid") with { TenantId = " " },
                CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => client.SubmitAsync(
                CreateRequest("recipient@example.invalid") with { ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1) },
                CancellationToken.None));

        Assert.Equal(0, client.CaptureCount);
        Assert.Null(client.CapturedRequest);
        Assert.False(client.IsConsumed);
    }

    [Fact]
    public async Task Cancellation_before_submission_does_not_capture()
    {
        MockSesSubmitClient client = new();
        using CancellationTokenSource source = new();
        source.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.SubmitAsync(CreateRequest("recipient@example.invalid"), source.Token));

        Assert.Equal(0, client.CaptureCount);
        Assert.Null(client.CapturedRequest);
    }

    [Fact]
    public void Mock_seam_holds_no_network_client_and_no_aws_sdk()
    {
        Type[] networkTypes =
        [
            typeof(System.Net.Http.HttpClient),
            typeof(System.Net.Sockets.TcpClient),
            typeof(System.Net.Sockets.Socket),
            typeof(System.Net.Sockets.UdpClient),
            typeof(System.Uri)
        ];

        BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        foreach (FieldInfo field in typeof(MockSesSubmitClient).GetFields(flags))
        {
            Assert.DoesNotContain(networkTypes, network => network.IsAssignableFrom(field.FieldType));
        }

        foreach (PropertyInfo property in typeof(MockSesSubmitClient).GetProperties(flags))
        {
            Assert.DoesNotContain(networkTypes, network => network.IsAssignableFrom(property.PropertyType));
        }

        // MLR-0076 adds the real SDK adapter in this assembly. Check the mock itself,
        // not unrelated assembly-level references, and retain both type and source boundaries.
        Type mock = typeof(MockSesSubmitClient);
        var exposed = mock.GetFields(flags).Select(field => field.FieldType)
            .Concat(mock.GetProperties(flags).Select(property => property.PropertyType))
            .Concat(mock.GetConstructors(flags).SelectMany(constructor =>
                constructor.GetParameters().Select(parameter => parameter.ParameterType)))
            .Concat(mock.GetMethods(flags).SelectMany(method =>
                method.GetParameters().Select(parameter => parameter.ParameterType).Append(method.ReturnType)));
        foreach (Type type in exposed)
        {
            Assert.False(IsProviderOrNetwork(type), $"MockSesSubmitClient exposes or stores {type}.");
        }

        var directory = new System.IO.DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !System.IO.File.Exists(
            System.IO.Path.Combine(directory.FullName, "Mailer.sln")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        string source = System.IO.File.ReadAllText(System.IO.Path.Combine(
            directory.FullName, "src", "Mailer.Transport.Ses", "MockSesSubmitClient.cs"));
        const string forbiddenDependency = @"\b(?:Amazon\s*\.|AWSSDK\.|AwsSesSubmitClient\b|SesRequestMapper\b|SesOutcomeMapper\b|System\.Net\b|HttpClient\b|TcpClient\b|UdpClient\b|Socket\b)";
        Assert.Matches(forbiddenDependency, "using Amazon.SimpleEmailV2;");
        Assert.Matches(forbiddenDependency, "new HttpClient()");
        Assert.DoesNotMatch(forbiddenDependency, source);

        bool IsProviderOrNetwork(Type type) =>
            networkTypes.Any(network => network.IsAssignableFrom(type)) ||
            (type.Assembly.GetName().Name?.StartsWith("AWSSDK", StringComparison.Ordinal) ?? false) ||
            (type.HasElementType && IsProviderOrNetwork(type.GetElementType()!)) ||
            (type.IsGenericType && type.GetGenericArguments().Any(IsProviderOrNetwork));
    }
}