using System;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Amazon.SimpleEmailV2;
using Amazon.SimpleEmailV2.Model;
using Mailer.Ports;
using Mailer.Transport.Ses;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused tests for the real AWS SES v2 adapter: one submission, response and exception
/// mapping through the shared mapper, zero automatic SDK retries, fail-closed local construction,
/// and no SDK network in the test path. The SES client is replaced by a dispatch proxy that
/// answers <c>SendEmailAsync</c> only; every other call is unsupported. Local fixture only:
/// no real SES, DNS, credentials or network.
/// </summary>
public sealed class AwsSesSubmitClientTests
{
    private const string TransportInstanceId = "ses_real_fixture";
    private const string ReceiptId = "ses-message-id-fixture";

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
            Address = recipientAddress,
        },
        ContentRef = "content_local_fixture",
        ContentHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
        RenderedMime = Encoding.UTF8.GetBytes("Subject: fixture\r\n\r\nfixture body"),
        ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
        Metadata = new Dictionary<string, string>(System.StringComparer.Ordinal)
        {
            [TransportSubmission.TransportMetadataKeys.CorrelationId] = "correlation_local_fixture",
        },
    };

    private static SesScopedConfig CreateConfig() => new("news@example.com", "mailer-fixture-config");

    private static AwsSesSubmitClient CreateAdapter(IAmazonSimpleEmailServiceV2 client) =>
        new(SesRuntimeMode.Remote, client, CreateConfig(), TransportInstanceId);

    [Fact]
    public async Task Success_maps_to_a_receipt_and_submits_exactly_once()
    {
        SendEmailRequest? captured = null;
        IAmazonSimpleEmailServiceV2 stub = StubSesClient.Create((request, _) =>
        {
            captured = request;
            return Task.FromResult(new SendEmailResponse
            {
                HttpStatusCode = HttpStatusCode.OK,
                MessageId = ReceiptId,
            });
        });

        SesSubmitReceipt receipt = await CreateAdapter(stub).SubmitAsync(
            CreateRequest("recipient@example.invalid"),
            CancellationToken.None);

        Assert.Equal(TransportInstanceId, receipt.TransportInstanceId);
        Assert.Equal(ReceiptId, receipt.ReceiptId);
        Assert.NotEqual(default, receipt.AcceptedAt);
        SesSubmitReceipt.Invariants.Validate(receipt);

        Assert.Equal(1, StubSesClient.CallCount);
        Assert.NotNull(captured);
        Assert.Equal("news@example.com", captured!.FromEmailAddress);
        Assert.Equal("mailer-fixture-config", captured.ConfigurationSetName);
        Assert.Single(captured.Destination.ToAddresses);
        Assert.Equal("recipient@example.invalid", captured.Destination.ToAddresses[0]);
        Assert.Null(captured.Destination.CcAddresses);
        Assert.Null(captured.Destination.BccAddresses);
        Assert.Equal(Encoding.UTF8.GetBytes("Subject: fixture\r\n\r\nfixture body"), captured.Content.Raw.Data.ToArray());
        var tags = captured.EmailTags;
        Assert.Single(tags);
        MessageTag tag = tags[0];
        Assert.Equal("attempt_id", tag.Name);
        Assert.Equal("attempt_local_fixture", tag.Value);
    }

    [Fact]
    public async Task Success_without_message_id_is_not_an_acceptance()
    {
        IAmazonSimpleEmailServiceV2 stub = StubSesClient.Create((_, _) => Task.FromResult(new SendEmailResponse
        {
            HttpStatusCode = HttpStatusCode.OK,
            MessageId = "   ",
        }));

        SesSubmitFailedException exception = await Assert.ThrowsAsync<SesSubmitFailedException>(
            () => CreateAdapter(stub).SubmitAsync(
                CreateRequest("recipient@example.invalid"),
                CancellationToken.None));

        Assert.Equal(SubmissionOutcome.Unknown, exception.Result.Outcome);
        Assert.Null(exception.Result.TransportReceiptId);
        Assert.Equal(1, StubSesClient.CallCount);
    }

    [Fact]
    public async Task Definite_throttle_is_transient_and_is_not_retried()
    {
        IAmazonSimpleEmailServiceV2 stub = StubSesClient.Create((_, _) =>
            throw new TooManyRequestsException("throttled"));

        SesSubmitFailedException exception = await Assert.ThrowsAsync<SesSubmitFailedException>(
            () => CreateAdapter(stub).SubmitAsync(
                CreateRequest("recipient@example.invalid"),
                CancellationToken.None));

        Assert.Equal(SubmissionOutcome.NotAcceptedTransient, exception.Result.Outcome);
        Assert.Null(exception.Result.TransportReceiptId);
        Assert.Equal(1, StubSesClient.CallCount);
    }

    [Fact]
    public async Task Definite_permanent_rejection_is_terminal_and_is_not_retried()
    {
        IAmazonSimpleEmailServiceV2 stub = StubSesClient.Create((_, _) =>
            throw new MessageRejectedException("rejected"));

        SesSubmitFailedException exception = await Assert.ThrowsAsync<SesSubmitFailedException>(
            () => CreateAdapter(stub).SubmitAsync(
                CreateRequest("recipient@example.invalid"),
                CancellationToken.None));

        Assert.Equal(SubmissionOutcome.NotAcceptedPermanent, exception.Result.Outcome);
        Assert.Null(exception.Result.TransportReceiptId);
        Assert.Equal(1, StubSesClient.CallCount);
    }

    [Fact]
    public async Task Policy_block_is_policy_blocked_and_is_not_retried()
    {
        IAmazonSimpleEmailServiceV2 stub = StubSesClient.Create((_, _) =>
            throw new AccountSuspendedException("suspended"));

        SesSubmitFailedException exception = await Assert.ThrowsAsync<SesSubmitFailedException>(
            () => CreateAdapter(stub).SubmitAsync(
                CreateRequest("recipient@example.invalid"),
                CancellationToken.None));

        Assert.Equal(SubmissionOutcome.PolicyBlocked, exception.Result.Outcome);
        Assert.Null(exception.Result.TransportReceiptId);
        Assert.Equal(1, StubSesClient.CallCount);
    }

    [Fact]
    public async Task Timeout_after_possible_handoff_is_unknown_and_is_not_retried()
    {
        IAmazonSimpleEmailServiceV2 stub = StubSesClient.Create((_, _) =>
            throw new TimeoutException("timed out after sending"));

        SesSubmitFailedException exception = await Assert.ThrowsAsync<SesSubmitFailedException>(
            () => CreateAdapter(stub).SubmitAsync(
                CreateRequest("recipient@example.invalid"),
                CancellationToken.None));

        Assert.Equal(SubmissionOutcome.Unknown, exception.Result.Outcome);
        Assert.Null(exception.Result.TransportReceiptId);
        Assert.Equal(1, StubSesClient.CallCount);
    }

    [Fact]
    public async Task Unclassified_transport_failure_is_unknown()
    {
        IAmazonSimpleEmailServiceV2 stub = StubSesClient.Create((_, _) =>
            throw new InvalidOperationException("socket closed"));

        SesSubmitFailedException exception = await Assert.ThrowsAsync<SesSubmitFailedException>(
            () => CreateAdapter(stub).SubmitAsync(
                CreateRequest("recipient@example.invalid"),
                CancellationToken.None));

        Assert.Equal(SubmissionOutcome.Unknown, exception.Result.Outcome);
        Assert.Null(exception.Result.TransportReceiptId);
        Assert.Equal(1, StubSesClient.CallCount);
    }

    [Fact]
    public async Task Cancellation_propagates_without_a_receipt()
    {
        using CancellationTokenSource source = new();
        source.Cancel();

        IAmazonSimpleEmailServiceV2 stub = StubSesClient.Create((_, _) =>
            throw new OperationCanceledException(source.Token));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CreateAdapter(stub).SubmitAsync(
                CreateRequest("recipient@example.invalid"),
                source.Token));

        Assert.Equal(1, StubSesClient.CallCount);
    }

    [Fact]
    public void Local_mode_fails_closed_for_injected_and_factory_clients()
    {
        IAmazonSimpleEmailServiceV2 stub = StubSesClient.Create((_, _) => Task.FromResult(new SendEmailResponse()));

        Assert.Throws<InvalidOperationException>(
            () => new AwsSesSubmitClient(SesRuntimeMode.Local, stub, CreateConfig(), TransportInstanceId));

        Assert.Throws<InvalidOperationException>(
            () => AwsSesSubmitClient.Create(
                SesRuntimeMode.Local,
                "us-east-1",
                CreateConfig(),
                TransportInstanceId));
    }

    [Fact]
    public void Factory_configuration_disables_automatic_retries_and_applies_service_url()
    {
        SesClientOptions options = SesClientOptions.Create(
            SesRuntimeMode.Remote,
            "us-east-1",
            "https://email.us-east-1.amazonaws.com");

        AmazonSimpleEmailServiceV2Config config = AwsSesSubmitClient.CreateClientConfig(options);

        Assert.Equal(0, config.MaxErrorRetry);
        Assert.Equal("https://email.us-east-1.amazonaws.com/", config.ServiceURL);
        Assert.Null(config.RegionEndpoint);

        SesClientOptions defaultOptions = SesClientOptions.Create(SesRuntimeMode.Remote, "eu-west-1");
        AmazonSimpleEmailServiceV2Config defaultConfig =
            AwsSesSubmitClient.CreateClientConfig(defaultOptions);

        Assert.Equal(0, defaultConfig.MaxErrorRetry);
        Assert.Null(defaultConfig.ServiceURL);
        Assert.Equal("eu-west-1", defaultConfig.RegionEndpoint?.SystemName);
    }

    private class StubSesClient : DispatchProxy
    {
        private static Func<SendEmailRequest, CancellationToken, Task<SendEmailResponse>>? _handler;

        private static int _callCount;

        public static int CallCount => Volatile.Read(ref _callCount);

        public static IAmazonSimpleEmailServiceV2 Create(
            Func<SendEmailRequest, CancellationToken, Task<SendEmailResponse>> handler)
        {
            _handler = handler;
            Volatile.Write(ref _callCount, 0);
            return DispatchProxy.Create<IAmazonSimpleEmailServiceV2, StubSesClient>();
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Interlocked.Increment(ref _callCount);

            if (targetMethod is null || args is null || args.Length < 2)
            {
                throw new NotSupportedException($"Unsupported SES call: {targetMethod?.Name ?? "unknown"}.");
            }

            if (targetMethod.Name != "SendEmailAsync")
            {
                throw new NotSupportedException($"Unsupported SES call: {targetMethod.Name}.");
            }

            SendEmailRequest request = (SendEmailRequest)args[0]!;
            CancellationToken cancellationToken = args[1] is CancellationToken token ? token : default;
            return _handler!(request, cancellationToken);
        }
    }
}