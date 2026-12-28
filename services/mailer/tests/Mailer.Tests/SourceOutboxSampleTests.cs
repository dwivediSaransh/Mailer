using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Clients.DotNet;
using Mailer.Samples.DotNet;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused verification for the .NET source-outbox sample (MLR-0256) using synthetic data and
/// an injected fake HTTP handler.
/// </summary>
public sealed class SourceOutboxSampleTests
{
    private static readonly Guid MessageId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid RecipientId = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private const string ServerInjectedKey = "server_injected_test_key";

    private static SourceOutboxEvent SampleEvent(
        string eventId = "evt-001",
        string sourceSystem = "billing",
        string eventType = "invoice.issued") =>
        new(
            SourceSystem: sourceSystem,
            EventType: eventType,
            EventId: eventId,
            SenderIdentityId: MessageId.ToString("D"),
            RecipientAddress: "outbox@invalid.test",
            TemplateId: "invoice-notice",
            TemplateVersion: 1,
            Variables: new Dictionary<string, string> { ["invoice"] = "INV-100" },
            CorrelationId: "corr-001");

    private static string AcceptedJson(Guid? messageId = null)
    {
        Guid id = messageId ?? MessageId;
        return $$"""{"messageId":"{{id}}","status":"queued","recipientIds":["{{RecipientId}}"],"acceptedAt":"2026-12-27T12:00:00Z"}""";
    }

    [Fact]
    public async Task Timeout_Then_Retry_Reuses_Same_Idempotency_Key()
    {
        int attempts = 0;
        var handler = new RecordingFakeHandler(async (_, cancellationToken) =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            }

            return RecordingFakeHandler.Json(HttpStatusCode.Accepted, AcceptedJson());
        });

        var dispatcher = new SourceOutboxDispatcher(new MailerClientOptions
        {
            BaseUrl = "http://localhost:5080",
            ApiKey = ServerInjectedKey,
            Timeout = TimeSpan.FromMilliseconds(200),
            Handler = handler,
        });

        SourceOutboxEvent sourceEvent = SampleEvent();
        OutboxDispatchResult result = await dispatcher.DispatchAsync(sourceEvent, maxAttempts: 2);

        Assert.Equal(2, result.Attempts);
        Assert.Equal(MessageId, Guid.Parse(result.Accepted.MessageId));
        Assert.Equal(SourceOutboxDispatcher.DeriveIdempotencyKey(sourceEvent), result.IdempotencyKey);
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, request =>
        {
            Assert.Equal("/v1/messages", request.Path);
            Assert.Equal(result.IdempotencyKey, request.IdempotencyKey);
            Assert.Equal(ServerInjectedKey, request.ApiKey);
        });
    }

    [Fact]
    public async Task ServiceUnavailable_Then_Retry_Reuses_Same_Idempotency_Key()
    {
        int attempts = 0;
        var handler = new RecordingFakeHandler((_, _) =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                const string problem =
                    """{"type":"urn:mailer:problem:unavailable","title":"Service Unavailable","status":503,"detail":"Temporary outage.","instance":"/v1/messages","timestamp":"2026-12-27T12:00:00Z"}""";
                return Task.FromResult(RecordingFakeHandler.Json(HttpStatusCode.ServiceUnavailable, problem));
            }

            return Task.FromResult(RecordingFakeHandler.Json(HttpStatusCode.Accepted, AcceptedJson()));
        });

        var dispatcher = new SourceOutboxDispatcher(new MailerClientOptions
        {
            BaseUrl = "http://localhost:5080",
            ApiKey = ServerInjectedKey,
            Handler = handler,
        });

        OutboxDispatchResult result = await dispatcher.DispatchAsync(SampleEvent("evt-503"), maxAttempts: 2);

        Assert.Equal(2, result.Attempts);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(handler.Requests[0].IdempotencyKey, handler.Requests[1].IdempotencyKey);
    }

    [Fact]
    public async Task Distinct_Events_Use_Distinct_Idempotency_Keys()
    {
        var handler = new RecordingFakeHandler((_, _) =>
            Task.FromResult(RecordingFakeHandler.Json(HttpStatusCode.Accepted, AcceptedJson())));

        var dispatcher = new SourceOutboxDispatcher(new MailerClientOptions
        {
            BaseUrl = "http://localhost:5080",
            ApiKey = ServerInjectedKey,
            Handler = handler,
        });

        OutboxDispatchResult first = await dispatcher.DispatchAsync(SampleEvent(eventId: "evt-A"));
        OutboxDispatchResult second = await dispatcher.DispatchAsync(SampleEvent(eventId: "evt-B"));
        string boundaryA = SourceOutboxDispatcher.DeriveIdempotencyKey(
            SampleEvent(eventId: "1", sourceSystem: "app|a", eventType: "evt"));
        string boundaryB = SourceOutboxDispatcher.DeriveIdempotencyKey(
            SampleEvent(eventId: "1", sourceSystem: "app", eventType: "a|evt"));

        Assert.NotEqual(first.IdempotencyKey, second.IdempotencyKey);
        Assert.NotEqual(boundaryA, boundaryB);
        Assert.Equal(2, handler.Requests.Count);
        Assert.NotEqual(handler.Requests[0].IdempotencyKey, handler.Requests[1].IdempotencyKey);
    }

    [Fact]
    public async Task Definitive_Conflict_Does_Not_Retry_And_Does_Not_Leak_Api_Key()
    {
        const string problem =
            """{"type":"urn:mailer:problem:idempotency-conflict","title":"Conflict","status":409,"detail":"Payload mismatch.","instance":"/v1/messages","timestamp":"2026-12-27T12:00:00Z"}""";

        var handler = new RecordingFakeHandler((_, _) =>
            Task.FromResult(RecordingFakeHandler.Json(HttpStatusCode.Conflict, problem)));

        var dispatcher = new SourceOutboxDispatcher(new MailerClientOptions
        {
            BaseUrl = "http://localhost:5080",
            ApiKey = ServerInjectedKey,
            Handler = handler,
        });

        MailerClientException ex = await Assert.ThrowsAsync<MailerClientException>(
            () => dispatcher.DispatchAsync(SampleEvent("evt-409"), maxAttempts: 3));

        Assert.Equal(HttpStatusCode.Conflict, ex.StatusCode);
        Assert.DoesNotContain(ServerInjectedKey, ex.Message, StringComparison.Ordinal);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public void Blank_Server_Credentials_Are_Rejected()
    {
        Assert.Throws<ArgumentException>(() => new SourceOutboxDispatcher(new MailerClientOptions
        {
            BaseUrl = "http://localhost:5080",
            ApiKey = " ",
        }));

        Assert.Throws<ArgumentException>(() => new SourceOutboxDispatcher(new MailerClientOptions
        {
            BaseUrl = " ",
            ApiKey = ServerInjectedKey,
        }));
    }

    [Fact]
    public async Task Mutating_Caller_Variables_Between_Retries_Preserves_Original_Payload_And_Accepts_One_Logical_Message()
    {
        var callerVariables = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["invoice"] = "INV-100",
            ["amount"] = "42.00",
        };
        var sourceEvent = new SourceOutboxEvent(
            SourceSystem: "billing",
            EventType: "invoice.issued",
            EventId: "evt-mutate-503",
            SenderIdentityId: MessageId.ToString("D"),
            RecipientAddress: "outbox@invalid.test",
            TemplateId: "invoice-notice",
            TemplateVersion: 1,
            Variables: callerVariables,
            CorrelationId: "corr-mutate-503");

        int attempts = 0;
        var acceptedByKey = new Dictionary<string, (string Payload, Guid MessageId)>(StringComparer.Ordinal);
        RecordingFakeHandler? handler = null;
        handler = new RecordingFakeHandler((_, _) =>
        {
            RecordedCall recorded = handler!.Requests[^1];
            if (Interlocked.Increment(ref attempts) == 1)
            {
                callerVariables["invoice"] = "INV-999-MUTATED";
                callerVariables["extra"] = "unexpected";

                const string problem =
                    """{"type":"urn:mailer:problem:unavailable","title":"Service Unavailable","status":503,"detail":"Temporary outage.","instance":"/v1/messages","timestamp":"2026-12-27T12:00:00Z"}""";
                return Task.FromResult(RecordingFakeHandler.Json(HttpStatusCode.ServiceUnavailable, problem));
            }

            string key = recorded.IdempotencyKey ?? string.Empty;
            if (acceptedByKey.TryGetValue(key, out (string Payload, Guid MessageId) existing))
            {
                if (!string.Equals(existing.Payload, recorded.Body, StringComparison.Ordinal))
                {
                    const string conflict =
                        """{"type":"urn:mailer:problem:idempotency-conflict","title":"Conflict","status":409,"detail":"Payload mismatch.","instance":"/v1/messages","timestamp":"2026-12-27T12:00:00Z"}""";
                    return Task.FromResult(RecordingFakeHandler.Json(HttpStatusCode.Conflict, conflict));
                }

                return Task.FromResult(RecordingFakeHandler.Json(HttpStatusCode.Accepted, AcceptedJson(existing.MessageId)));
            }

            acceptedByKey[key] = (recorded.Body, MessageId);
            return Task.FromResult(RecordingFakeHandler.Json(HttpStatusCode.Accepted, AcceptedJson(MessageId)));
        });

        var dispatcher = new SourceOutboxDispatcher(new MailerClientOptions
        {
            BaseUrl = "http://localhost:5080",
            ApiKey = ServerInjectedKey,
            Handler = handler,
        });

        OutboxDispatchResult result = await dispatcher.DispatchAsync(sourceEvent, maxAttempts: 2);

        Assert.Equal(2, result.Attempts);
        Assert.Equal(MessageId, Guid.Parse(result.Accepted.MessageId));
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(handler.Requests[0].IdempotencyKey, handler.Requests[1].IdempotencyKey);
        Assert.Equal(handler.Requests[0].Body, handler.Requests[1].Body);
        Assert.Contains("INV-100", handler.Requests[1].Body, StringComparison.Ordinal);
        Assert.DoesNotContain("INV-999-MUTATED", handler.Requests[1].Body, StringComparison.Ordinal);
        Assert.DoesNotContain("extra", handler.Requests[1].Body, StringComparison.Ordinal);
        Assert.Single(acceptedByKey);
    }

    private sealed record RecordedCall(string Path, string? IdempotencyKey, string? ApiKey, string Body);

    private sealed class RecordingFakeHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;

        public RecordingFakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        {
            _responder = responder;
        }

        public ConcurrentQueue<RecordedCall> Calls { get; } = new();

        public IReadOnlyList<RecordedCall> Requests => Calls.ToArray();

        public static HttpResponseMessage Json(HttpStatusCode statusCode, string json) =>
            new(statusCode)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? idempotencyKey = request.Headers.TryGetValues("Idempotency-Key", out IEnumerable<string>? idemValues)
                ? idemValues.FirstOrDefault()
                : null;
            string? apiKey = request.Headers.TryGetValues("X-Api-Key", out IEnumerable<string>? keyValues)
                ? keyValues.FirstOrDefault()
                : null;
            string body = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
                : string.Empty;

            Calls.Enqueue(new RecordedCall(request.RequestUri?.AbsolutePath ?? string.Empty, idempotencyKey, apiKey, body));
            return await _responder(request, cancellationToken).ConfigureAwait(false);
        }
    }
}
