using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Ports;
using Mailer.Transport.Ses;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused tests for the SES email transport: exactly one submission per call, the seam's
/// typed receipt mapped to an accepted handoff, ambiguous network errors quarantined as
/// Unknown without a retry, redacted and bounded diagnostics (no credentials, bearer tokens or
/// provider key ids), validation before any handoff, and zero automatic SDK retries. Local
/// fixture only; the seam is a fake, so no real SES, DNS or network.
/// </summary>
public sealed class SesSubmitTests
{
    private const string TransportInstanceId = "ses_fixture_transport";

    private const string ReceiptId = "ses-fixture-message-id";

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
        Metadata = new System.Collections.Generic.Dictionary<string, string>(System.StringComparer.Ordinal)
        {
            [TransportSubmission.TransportMetadataKeys.CorrelationId] = "correlation_local_fixture",
        },
    };

    private static SesEmailTransport CreateTransport(ISesSubmitClient seam, string transportInstanceId = TransportInstanceId) =>
        new(seam, transportInstanceId);

    [Fact]
    public async Task Successful_handoff_maps_to_accepted_by_transport_with_the_receipt()
    {
        var seam = new FakeSubmitClient((request, _) => Task.FromResult(new SesSubmitReceipt
        {
            TransportInstanceId = TransportInstanceId,
            ReceiptId = ReceiptId,
            AcceptedAt = DateTimeOffset.UtcNow,
        }));

        SubmissionResult result = await CreateTransport(seam).SubmitAsync(
            CreateRequest("recipient@example.invalid"),
            CancellationToken.None);

        Assert.Equal(SubmissionOutcome.AcceptedByTransport, result.Outcome);
        Assert.Equal(TransportInstanceId, result.TransportInstanceId);
        Assert.Equal(ReceiptId, result.TransportReceiptId);
        Assert.Equal(SesEmailTransport.AcceptedPhaseEvidence, result.PhaseEvidence);
        Assert.Null(result.ProviderDiagnostic);
        Assert.Null(result.RetryAfter);
        SubmissionResult.Invariants.Validate(result);

        Assert.Equal(1, seam.CallCount);
        Assert.IsType<TransportSubmission>(seam.LastRequest);
        Assert.Equal("recipient@example.invalid", seam.LastRequest!.Recipient.Address);
    }

    [Fact]
    public async Task Ambiguous_network_error_is_unknown_and_submitted_exactly_once()
    {
        var seam = new FakeSubmitClient((_, _) => throw new IOException("connection reset after the request was sent"));

        SubmissionResult result = await CreateTransport(seam).SubmitAsync(
            CreateRequest("recipient@example.invalid"),
            CancellationToken.None);

        Assert.Equal(SubmissionOutcome.Unknown, result.Outcome);
        Assert.Equal(TransportInstanceId, result.TransportInstanceId);
        Assert.Null(result.TransportReceiptId);
        Assert.Null(result.RetryAfter);
        Assert.Equal(SesEmailTransport.UnexpectedPhaseEvidence, result.PhaseEvidence);
        Assert.False(string.IsNullOrWhiteSpace(result.ProviderDiagnostic));
        Assert.True(result.ProviderDiagnostic!.Length <= SubmissionResult.Invariants.MaxDiagnosticLength);
        SubmissionResult.Invariants.Validate(result);

        // The whole point of the non-retry seam: one call, no blind resend.
        Assert.Equal(1, seam.CallCount);
    }

    [Fact]
    public async Task Seam_rejection_is_not_retried_and_the_diagnostic_is_redacted_and_bounded()
    {
        const string keyId = "AKIAABCDEFGHIJKLMNOP";
        const string secret = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY";
        string longTail = new string('x', 900);
        string diagnostic =
            $"{keyId} password={secret} token=abcdef Authorization: Bearer abc123 {longTail}";

        var seam = new FakeSubmitClient((_, _) => Task.FromException<SesSubmitReceipt>(
            new SesSubmitFailedException(new SubmissionResult
            {
                Outcome = SubmissionOutcome.NotAcceptedTransient,
                TransportInstanceId = TransportInstanceId,
                ProviderDiagnostic = diagnostic,
                PhaseEvidence = "provider rejection; not accepted",
                RetryAfter = TimeSpan.FromSeconds(30),
            })));

        SubmissionResult result = await CreateTransport(seam).SubmitAsync(
            CreateRequest("recipient@example.invalid"),
            CancellationToken.None);

        Assert.Equal(SubmissionOutcome.NotAcceptedTransient, result.Outcome);
        Assert.Equal(TransportInstanceId, result.TransportInstanceId);
        Assert.Null(result.TransportReceiptId);
        Assert.Equal(TimeSpan.FromSeconds(30), result.RetryAfter);
        Assert.Equal(SesEmailTransport.RejectedPhaseEvidence, result.PhaseEvidence);
        Assert.False(result.ProviderDiagnostic!.Contains(keyId, StringComparison.Ordinal));
        Assert.False(result.ProviderDiagnostic.Contains(secret, StringComparison.Ordinal));
        Assert.False(result.ProviderDiagnostic.Contains("abc123", StringComparison.Ordinal));
        Assert.Contains("password=[redacted]", result.ProviderDiagnostic, StringComparison.Ordinal);
        Assert.True(result.ProviderDiagnostic.Length <= SubmissionResult.Invariants.MaxDiagnosticLength);
        SubmissionResult.Invariants.Validate(result);

        Assert.Equal(1, seam.CallCount);
    }

    [Fact]
    public async Task Invalid_envelope_is_refused_before_the_seam_is_called()
    {
        var seam = new FakeSubmitClient((_, _) => Task.FromResult(new SesSubmitReceipt
        {
            TransportInstanceId = TransportInstanceId,
            ReceiptId = ReceiptId,
            AcceptedAt = DateTimeOffset.UtcNow,
        }));

        await Assert.ThrowsAsync<ArgumentException>(() => CreateTransport(seam).SubmitAsync(
            CreateRequest("recipient@example.invalid") with { TenantId = " " },
            CancellationToken.None));

        Assert.Equal(0, seam.CallCount);
        Assert.Null(seam.LastRequest);
    }

    [Fact]
    public async Task Cancellation_before_the_seam_does_not_capture_or_submit()
    {
        var seam = new FakeSubmitClient((_, _) => Task.FromResult(new SesSubmitReceipt
        {
            TransportInstanceId = TransportInstanceId,
            ReceiptId = ReceiptId,
            AcceptedAt = DateTimeOffset.UtcNow,
        }));
        using CancellationTokenSource source = new();
        source.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateTransport(seam).SubmitAsync(
            CreateRequest("recipient@example.invalid"),
            source.Token));

        Assert.Equal(0, seam.CallCount);
        Assert.Null(seam.LastRequest);
    }

    [Fact]
    public async Task Receipt_from_another_transport_instance_is_not_acceptance()
    {
        var seam = new FakeSubmitClient((_, _) => Task.FromResult(new SesSubmitReceipt
        {
            TransportInstanceId = "some_other_seam_instance",
            ReceiptId = ReceiptId,
            AcceptedAt = DateTimeOffset.UtcNow,
        }));

        SubmissionResult result = await CreateTransport(seam).SubmitAsync(
            CreateRequest("recipient@example.invalid"),
            CancellationToken.None);

        Assert.Equal(SubmissionOutcome.Unknown, result.Outcome);
        Assert.Null(result.TransportReceiptId);
        Assert.Equal(SesEmailTransport.UnexpectedPhaseEvidence, result.PhaseEvidence);
        Assert.Equal(1, seam.CallCount);
    }

    [Fact]
    public void Sdk_client_configuration_disables_automatic_retries()
    {
        Assert.Equal(0, AwsSesSubmitClient.MaxAutomaticRetries);

        Amazon.SimpleEmailV2.AmazonSimpleEmailServiceV2Config config = AwsSesSubmitClient.CreateClientConfig(
            SesClientOptions.Create(SesRuntimeMode.Remote, "us-east-1"));

        Assert.Equal(0, config.MaxErrorRetry);
    }

    private sealed class FakeSubmitClient : ISesSubmitClient
    {
        private readonly Func<TransportSubmission, CancellationToken, Task<SesSubmitReceipt>> _handler;

        private int _callCount;

        public FakeSubmitClient(Func<TransportSubmission, CancellationToken, Task<SesSubmitReceipt>> handler) =>
            _handler = handler;

        public int CallCount => Volatile.Read(ref _callCount);

        public TransportSubmission? LastRequest { get; private set; }

        public CancellationToken LastToken { get; private set; }

        public Task<SesSubmitReceipt> SubmitAsync(
            TransportSubmission request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);
            LastRequest = request;
            LastToken = cancellationToken;
            return _handler(request, cancellationToken);
        }
    }
}