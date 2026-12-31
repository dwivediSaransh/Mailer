using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Domain.Tenancy;
using Mailer.Ports;
using Mailer.Tests.Fixtures.Incumbent;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// MLR-0183: Focused tests for the local SendGrid mock adapter (<see cref="SendGridEmailTransport"/>)
/// running against an in-process <see cref="HttpMessageHandler"/>. Proves success mapping,
/// definite refusal, unknown after possible handoff with no blind retry, and isolation in the
/// test assembly. Local fixture only; no real SendGrid account, credentials, network, or live email.
/// </summary>
public sealed class IncumbentAdapterTests
{
    private const string TransportInstanceId = "sendgrid-local-fixture";
    private const string FromEmail = "no-reply@mail.invalid";

    private static Scope CreateScope() => Scope.Create(
        TenantId.Create("tenant_local_fixture"),
        AppId.Create("app_local_fixture"),
        StreamId.Create("transactional"));

    private static TransportSubmission CreateRequest(
        string recipientAddress = "user@accepted.invalid",
        DateTimeOffset? expiresAt = null) => new()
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
        ContentHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
        RenderedMime = Encoding.UTF8.GetBytes("Subject: fixture\r\n\r\nfixture body"),
        ExpiresAt = expiresAt ?? DateTimeOffset.UtcNow.AddHours(1),
        Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [TransportSubmission.TransportMetadataKeys.CorrelationId] = "corr_local_fixture",
            [TransportSubmission.TransportMetadataKeys.TemplateId] = "d-fixture-transactional-01"
        }
    };

    private static SendGridEmailTransport CreateAdapter(HttpMessageHandler handler) =>
        new(handler, CreateScope(), FromEmail, TransportInstanceId);

    [Fact]
    public async Task Success_202_with_message_id_maps_to_accepted_and_submits_once()
    {
        var handler = new RecordingHttpHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Accepted);
            response.Headers.Add("X-Message-Id", "sg_msg_local_fixture_001");
            return Task.FromResult(response);
        });

        using SendGridEmailTransport adapter = CreateAdapter(handler);
        SubmissionResult result = await adapter.SubmitAsync(
            CreateRequest("user@accepted.invalid"),
            CancellationToken.None);

        Assert.Equal(1, handler.CallCount);
        Assert.Equal(HttpMethod.Post, handler.LastMethod);
        Assert.Equal("/v3/mail/send", handler.LastRequestUri?.AbsolutePath);

        using JsonDocument payload = JsonDocument.Parse(handler.LastRequestBody!);
        Assert.Equal(FromEmail, payload.RootElement.GetProperty("from").GetProperty("email").GetString());
        Assert.Equal("d-fixture-transactional-01", payload.RootElement.GetProperty("template_id").GetString());

        JsonElement personalization = payload.RootElement.GetProperty("personalizations")[0];
        Assert.Single(personalization.GetProperty("to").EnumerateArray());
        Assert.Equal("user@accepted.invalid", personalization.GetProperty("to")[0].GetProperty("email").GetString());
        Assert.Equal("attempt_local_fixture", personalization.GetProperty("custom_args").GetProperty("attempt_id").GetString());

        Assert.Equal(SubmissionOutcome.AcceptedByTransport, result.Outcome);
        Assert.Equal(TransportInstanceId, result.TransportInstanceId);
        Assert.Equal("sg_msg_local_fixture_001", result.TransportReceiptId);
        Assert.Equal("sendgrid_v3_202_accepted", result.PhaseEvidence);
        SubmissionResult.Invariants.Validate(result);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, SubmissionOutcome.NotAcceptedPermanent)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, SubmissionOutcome.NotAcceptedPermanent)]
    [InlineData(HttpStatusCode.UnprocessableEntity, SubmissionOutcome.NotAcceptedPermanent)]
    [InlineData(HttpStatusCode.Unauthorized, SubmissionOutcome.PolicyBlocked)]
    [InlineData(HttpStatusCode.Forbidden, SubmissionOutcome.PolicyBlocked)]
    public async Task Definite_refusal_maps_without_receipt_and_without_retry(
        HttpStatusCode statusCode,
        SubmissionOutcome expectedOutcome)
    {
        var handler = new RecordingHttpHandler((_, _) =>
        {
            var response = new HttpResponseMessage(statusCode)
            {
                Content = new StringContent("{\"errors\":[{\"message\":\"synthetic refusal\"}]}", Encoding.UTF8, "application/json")
            };
            return Task.FromResult(response);
        });

        using SendGridEmailTransport adapter = CreateAdapter(handler);
        SubmissionResult result = await adapter.SubmitAsync(
            CreateRequest("user@terminal-reject.invalid"),
            CancellationToken.None);

        Assert.Equal(1, handler.CallCount);
        Assert.Equal(expectedOutcome, result.Outcome);
        Assert.Null(result.TransportReceiptId);
        Assert.Null(result.RetryAfter);
        SubmissionResult.Invariants.Validate(result);
    }

    [Fact]
    public async Task Rate_limit_429_maps_to_transient_with_retry_after_and_no_blind_retry()
    {
        var handler = new RecordingHttpHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("rate limited", Encoding.UTF8, "text/plain")
            };
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(15));
            return Task.FromResult(response);
        });

        using SendGridEmailTransport adapter = CreateAdapter(handler);
        SubmissionResult result = await adapter.SubmitAsync(
            CreateRequest("user@throttled.invalid"),
            CancellationToken.None);

        Assert.Equal(1, handler.CallCount);
        Assert.Equal(SubmissionOutcome.NotAcceptedTransient, result.Outcome);
        Assert.Null(result.TransportReceiptId);
        Assert.Equal(TimeSpan.FromSeconds(15), result.RetryAfter);
        SubmissionResult.Invariants.Validate(result);
    }

    [Theory]
    [InlineData(HttpStatusCode.Accepted)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    public async Task Ambiguous_http_responses_map_to_unknown_without_receipt_or_retry(HttpStatusCode statusCode)
    {
        var handler = new RecordingHttpHandler((_, _) =>
        {
            // Even 202 without X-Message-Id must be treated as Unknown.
            var response = new HttpResponseMessage(statusCode);
            return Task.FromResult(response);
        });

        using SendGridEmailTransport adapter = CreateAdapter(handler);
        SubmissionResult result = await adapter.SubmitAsync(
            CreateRequest("user@ambiguous.invalid"),
            CancellationToken.None);

        Assert.Equal(1, handler.CallCount);
        Assert.Equal(SubmissionOutcome.Unknown, result.Outcome);
        Assert.Null(result.TransportReceiptId);
        SubmissionResult.Invariants.Validate(result);
    }

    [Fact]
    public async Task Timeout_after_write_maps_to_unknown_with_no_blind_retry()
    {
        var handler = new RecordingHttpHandler((_, _) =>
            throw new TaskCanceledException("Simulated HTTP client timeout after request write."));

        using SendGridEmailTransport adapter = CreateAdapter(handler);
        SubmissionResult result = await adapter.SubmitAsync(
            CreateRequest("user@ambiguous.invalid"),
            CancellationToken.None);

        Assert.Equal(1, handler.CallCount);
        Assert.Equal(SubmissionOutcome.Unknown, result.Outcome);
        Assert.Null(result.TransportReceiptId);
        Assert.Equal("sendgrid_v3_ambiguous_after_write", result.PhaseEvidence);
        SubmissionResult.Invariants.Validate(result);
    }

    [Fact]
    public async Task Transport_exception_after_possible_handoff_maps_to_unknown_with_no_blind_retry()
    {
        var handler = new RecordingHttpHandler((_, _) =>
            throw new HttpRequestException("Simulated connection reset after request write."));

        using SendGridEmailTransport adapter = CreateAdapter(handler);
        SubmissionResult result = await adapter.SubmitAsync(
            CreateRequest("user@ambiguous.invalid"),
            CancellationToken.None);

        Assert.Equal(1, handler.CallCount);
        Assert.Equal(SubmissionOutcome.Unknown, result.Outcome);
        Assert.Null(result.TransportReceiptId);
        Assert.Equal("sendgrid_v3_ambiguous_after_write", result.PhaseEvidence);
        SubmissionResult.Invariants.Validate(result);
    }

    [Fact]
    public async Task Caller_cancellation_propagates_without_retry()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var handler = new RecordingHttpHandler((_, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted));
        });

        using SendGridEmailTransport adapter = CreateAdapter(handler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => adapter.SubmitAsync(CreateRequest(), cts.Token));

        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task Invalid_submission_fails_before_invoking_handler()
    {
        var handler = new RecordingHttpHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted)));

        using SendGridEmailTransport adapter = CreateAdapter(handler);
        TransportSubmission expired = CreateRequest(expiresAt: DateTimeOffset.UtcNow.AddMinutes(-5));

        await Assert.ThrowsAsync<ArgumentException>(
            () => adapter.SubmitAsync(expired, CancellationToken.None));

        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public void Adapter_remains_isolated_in_test_assembly()
    {
        Assert.Equal(typeof(IncumbentAdapterTests).Assembly, typeof(SendGridEmailTransport).Assembly);
        Assert.NotEqual(typeof(IEmailTransport).Assembly, typeof(SendGridEmailTransport).Assembly);
    }

    private sealed class RecordingHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;

        public RecordingHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        {
            _responder = responder;
        }

        public int CallCount { get; private set; }

        public HttpMethod? LastMethod { get; private set; }

        public Uri? LastRequestUri { get; private set; }

        public string? LastRequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            CallCount++;
            LastMethod = request.Method;
            LastRequestUri = request.RequestUri;
            LastRequestBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            return await _responder(request, cancellationToken).ConfigureAwait(false);
        }
    }
}
