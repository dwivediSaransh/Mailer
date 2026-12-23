using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Clients.DotNet;
using Mailer.Contracts;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for the typed .NET client (MLR-0089) against a local HTTP stub implementing the
/// frozen v1 contract: 202 with the persisted ids, 200 with the scoped per-recipient projection, and
/// typed problem bodies for 401/404/409. The stub is local and fake; no provider, live API or
/// database is involved. Real-host wiring for the same routes is covered by the existing API/intake
/// suites.
/// </summary>
public sealed class DotNetClientTests
{
    private static readonly Guid MessageId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid RecipientId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private const string ApiKey = "test_key_not_a_secret";

    private static MessageIntakeDto Intake() => new()
    {
        SenderIdentityId = MessageId.ToString("D"),
        Recipients = new List<MessageRecipientDto>
        {
            new() { Address = "ada@invalid.test" },
        },
        TemplateId = "welcome",
        TemplateVersion = 1,
        Variables = new Dictionary<string, string> { ["name"] = "Ada" },
    };

    private static string AcceptedJson() =>
        $$"""{"messageId":"{{MessageId}}","status":"queued","recipientIds":["{{RecipientId}}"],"acceptedAt":"2026-12-23T10:00:00Z"}""";

    private static string StatusJson() =>
        $$"""{"messageId":"{{MessageId}}","recipients":[{"recipientId":"{{RecipientId}}","status":"queued","updatedAt":"2026-12-23T10:00:00Z"}]}""";

    [Fact]
    public async Task Post_Then_Get_Returns_Typed_Acknowledgment_And_Scoped_Status()
    {
        var handler = new StubMailerHandler(async (request, _) =>
            request.Method == HttpMethod.Post
                ? StubMailerHandler.Json(HttpStatusCode.Accepted, AcceptedJson())
                : StubMailerHandler.Json(HttpStatusCode.OK, StatusJson()));

        using MailerClient client = new(handler, "http://localhost:5080", ApiKey);

        MessageAcceptedDto accepted = await client.SubmitAsync(Intake(), "idem-key-1");

        Assert.Equal(MessageId, Guid.Parse(accepted.MessageId));
        Assert.Equal("queued", accepted.Status);
        Assert.Equal(RecipientId, Guid.Parse(accepted.RecipientIds[0]));
        Assert.NotEqual(default, accepted.AcceptedAt);

        MessageStatusResponse status = await client.GetStatusAsync(MessageId);

        Assert.Equal(MessageId.ToString("D"), status.MessageId);
        RecipientStatusDto recipient = Assert.Single(status.Recipients);
        Assert.Equal(RecipientId, Guid.Parse(recipient.RecipientId));
        Assert.Equal("queued", recipient.Status);

        RecordedRequest post = Assert.Single(handler.Requests, request => request.Method == HttpMethod.Post);
        Assert.Equal("/v1/messages", post.RequestUri.AbsolutePath);
        Assert.Equal("idem-key-1", post.Header("Idempotency-Key"));
        Assert.Equal(ApiKey, post.Header("X-Api-Key"));
        Assert.Empty(post.RequestUri.Query);
        Assert.Contains("ada@invalid.test", post.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("provider", post.Body, StringComparison.OrdinalIgnoreCase);

        RecordedRequest get = Assert.Single(handler.Requests, request => request.Method == HttpMethod.Get);
        Assert.Equal($"/v1/messages/{MessageId:D}", get.RequestUri.AbsolutePath);
        Assert.Null(get.Header("Idempotency-Key"));
        Assert.Equal(ApiKey, get.Header("X-Api-Key"));
    }

    [Fact]
    public async Task Same_Idempotency_Key_Replay_Returns_The_Same_Message_Id_And_Does_Not_Create_A_Second()
    {
        var handler = new StubMailerHandler((_, _) => Task.FromResult(StubMailerHandler.Json(HttpStatusCode.Accepted, AcceptedJson())));

        using MailerClient client = new(handler, "http://localhost:5080", ApiKey);

        MessageAcceptedDto first = await client.SubmitAsync(Intake(), "idem-stable");
        MessageAcceptedDto replay = await client.SubmitAsync(Intake(), "idem-stable");

        Assert.Equal(first.MessageId, replay.MessageId);
        Assert.Equal(2, handler.Requests.Count(request => request.Method == HttpMethod.Post));
        Assert.All(handler.Requests.Where(request => request.Method == HttpMethod.Post), request =>
            Assert.Equal("idem-stable", request.Header("Idempotency-Key")));
    }

    [Fact]
    public async Task Missing_Api_Key_Surfaces_401_Problem_Without_Leaking_The_Key()
    {
        const string problem =
            """{"type":"urn:mailer:problem:unauthenticated","title":"Unauthorized","status":401,"detail":"A valid scoped credential is required.","instance":"/v1/messages","timestamp":"2026-12-23T10:00:00Z"}""";

        var handler = new StubMailerHandler((_, _) => Task.FromResult(StubMailerHandler.Json(HttpStatusCode.Unauthorized, problem)));

        using MailerClient client = new(handler, "http://localhost:5080", ApiKey);

        MailerClientException exception = await Assert.ThrowsAsync<MailerClientException>(
            () => client.SubmitAsync(Intake(), "idem-401"));

        Assert.Equal(HttpStatusCode.Unauthorized, exception.StatusCode);
        Assert.Equal("urn:mailer:problem:unauthenticated", exception.ProblemType);
        Assert.DoesNotContain(ApiKey, exception.Message, StringComparison.Ordinal);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Foreign_Or_Missing_Message_Surfaces_404_Problem_Without_Recipient_Data()
    {
        const string problem =
            """{"type":"urn:mailer:problem:not-found","title":"Not found","status":404,"detail":"The message does not exist or is not visible to this credential.","instance":"/v1/messages/11111111-1111-1111-1111-111111111111","timestamp":"2026-12-23T10:00:00Z"}""";

        var handler = new StubMailerHandler((_, _) => Task.FromResult(StubMailerHandler.Json(HttpStatusCode.NotFound, problem)));

        using MailerClient client = new(handler, "http://localhost:5080", ApiKey);

        MailerClientException exception = await Assert.ThrowsAsync<MailerClientException>(
            () => client.GetStatusAsync(MessageId));

        Assert.Equal(HttpStatusCode.NotFound, exception.StatusCode);
        Assert.Equal("urn:mailer:problem:not-found", exception.ProblemType);
        Assert.DoesNotContain(RecipientId.ToString("D"), exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ada@invalid.test", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Same_Key_With_Different_Payload_Surfaces_409_And_Is_Not_Retryed_Automatically()
    {
        const string problem =
            """{"type":"urn:mailer:problem:idempotency-conflict","title":"Idempotency conflict","status":409,"detail":"The Idempotency-Key was used with a different payload.","instance":"/v1/messages","timestamp":"2026-12-23T10:00:00Z"}""";

        var handler = new StubMailerHandler((_, _) => Task.FromResult(StubMailerHandler.Json(HttpStatusCode.Conflict, problem)));

        using MailerClient client = new(handler, "http://localhost:5080", ApiKey);

        MailerClientException exception = await Assert.ThrowsAsync<MailerClientException>(
            () => client.SubmitAsync(Intake(), "idem-conflict"));

        Assert.Equal(HttpStatusCode.Conflict, exception.StatusCode);
        Assert.Equal("urn:mailer:problem:idempotency-conflict", exception.ProblemType);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Timeout_Then_Retry_With_Same_Key_Resolves_To_The_Same_Message_Id()
    {
        int attempts = 0;
        var handler = new StubMailerHandler(async (request, cancellationToken) =>
        {
            string key = request.Headers.TryGetValues("Idempotency-Key", out IEnumerable<string>? values)
                ? values.First()
                : string.Empty;

            if (key == "idem-timeout" && Interlocked.Increment(ref attempts) == 1)
            {
                // First attempt never completes inside the client's 250 ms timeout; the outcome is
                // unknown, so the caller retries with the same key and the server replays the commit.
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            }

            return StubMailerHandler.Json(HttpStatusCode.Accepted, AcceptedJson());
        });

        using MailerClient client = new(handler, "http://localhost:5080", ApiKey, TimeSpan.FromMilliseconds(250));

        MailerClientException first = await Assert.ThrowsAsync<MailerClientException>(
            () => client.SubmitAsync(Intake(), "idem-timeout"));

        Assert.True(first.IsTimeout);
        Assert.Null(first.StatusCode);
        Assert.Contains("same Idempotency-Key", first.Message, StringComparison.Ordinal);

        MessageAcceptedDto retry = await client.SubmitAsync(Intake(), "idem-timeout");

        Assert.Equal(MessageId, Guid.Parse(retry.MessageId));
        Assert.Equal(2, handler.Requests.Count(request => request.Method == HttpMethod.Post));
        Assert.All(handler.Requests.Where(request => request.Method == HttpMethod.Post), request =>
            Assert.Equal("idem-timeout", request.Header("Idempotency-Key")));
    }

    [Fact]
    public async Task Empty_Idempotency_Key_Is_Rejected_Before_Sending()
    {
        var handler = new StubMailerHandler((_, _) => Task.FromResult(StubMailerHandler.Json(HttpStatusCode.Accepted, AcceptedJson())));

        using MailerClient client = new(handler, "http://localhost:5080", ApiKey);

        await Assert.ThrowsAsync<ArgumentException>(() => client.SubmitAsync(Intake(), "   "));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Client_Assembly_Never_References_A_Provider_SDK()
    {
        string[] referenced = typeof(MailerClient).Assembly.GetReferencedAssemblies()
            .Select(assembly => assembly.Name ?? string.Empty)
            .ToArray();

        Assert.DoesNotContain(referenced, name => name.StartsWith("AWSSDK", StringComparison.Ordinal));
        Assert.DoesNotContain(referenced, name => name is "Mailer.Transport.Ses" or "Mailer.Transport.Fake");
        Assert.DoesNotContain(referenced, name => name.StartsWith("Mailer.Persistence", StringComparison.Ordinal));
    }

    private sealed record RecordedRequest(
        HttpMethod Method,
        Uri RequestUri,
        HttpRequestHeaders Headers,
        string Body)
    {
        public string? Header(string name) =>
            Headers.TryGetValues(name, out IEnumerable<string>? values) ? string.Join(",", values) : null;
    }

    private sealed class StubMailerHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _respond;

        public StubMailerHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) => _respond = respond;

        public List<RecordedRequest> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            string body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            Requests.Add(new RecordedRequest(request.Method, request.RequestUri!, request.Headers, body));

            return await _respond(request, cancellationToken).ConfigureAwait(false);
        }

        public static HttpResponseMessage Json(HttpStatusCode status, string json) => new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
    }
}