using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Clients.DotNet;
using Mailer.Contracts;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Local contract tests for the documented vendor-to-Mailer migration SDK subset (MLR-0216 / MLR-0217).
/// Uses synthetic <c>@invalid.test</c> addresses, fake credentials, and an in-process HTTP stub;
/// never contacts any vendor, live API, DNS, or database.
/// </summary>
public sealed class MigrationSdkTests
{
    private static readonly Guid MessageId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid SenderIdentityId = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid RecipientIdOne = Guid.Parse("55555555-5555-5555-5555-555555555551");
    private static readonly Guid RecipientIdTwo = Guid.Parse("55555555-5555-5555-5555-555555555552");
    private const string SyntheticApiKey = "test_migration_key_not_a_secret";

    private static MessageIntakeDto MigrationIntake() => new()
    {
        SenderIdentityId = SenderIdentityId.ToString("D"),
        Recipients = new List<MessageRecipientDto>
        {
            new() { Address = "ada@invalid.test" },
            new() { Address = "grace@invalid.test" },
        },
        TemplateId = "order-confirmation",
        TemplateVersion = 3,
        Variables = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["orderNumber"] = "ORD-10042",
            ["customerName"] = "Ada",
        },
        ExpiresAt = DateTimeOffset.Parse("2026-12-31T23:59:59Z"),
        CorrelationId = "outbox-evt-0217",
    };

    private static string AcceptedJson() =>
        $$"""{"messageId":"{{MessageId}}","status":"queued","recipientIds":["{{RecipientIdOne}}","{{RecipientIdTwo}}"],"acceptedAt":"2026-12-31T12:00:00Z"}""";

    private static string StatusJson() =>
        $$"""{"messageId":"{{MessageId}}","recipients":[{"recipientId":"{{RecipientIdOne}}","status":"accepted_by_transport","updatedAt":"2026-12-31T12:01:00Z"},{"recipientId":"{{RecipientIdTwo}}","status":"policy_blocked","updatedAt":"2026-12-31T12:01:05Z"}]}""";

    [Fact]
    public async Task Migration_Intake_And_Status_Follow_Frozen_V1_Contract_Without_Vendor_Fields()
    {
        var handler = new StubMailerHandler((request, _) =>
            Task.FromResult(
                request.Method == HttpMethod.Post
                    ? StubMailerHandler.Json(HttpStatusCode.Accepted, AcceptedJson())
                    : StubMailerHandler.Json(HttpStatusCode.OK, StatusJson())));

        using MailerClient client = new(handler, "http://localhost:5080", SyntheticApiKey);

        MessageAcceptedDto accepted = await client.SubmitAsync(MigrationIntake(), "outbox-evt-0217");

        Assert.Equal(MessageId.ToString("D"), accepted.MessageId);
        Assert.Equal("queued", accepted.Status);
        Assert.Equal(2, accepted.RecipientIds.Count);
        Assert.Equal(RecipientIdOne.ToString("D"), accepted.RecipientIds[0]);
        Assert.Equal(RecipientIdTwo.ToString("D"), accepted.RecipientIds[1]);

        RecordedRequest post = Assert.Single(handler.Requests, r => r.Method == HttpMethod.Post);
        Assert.Equal("/v1/messages", post.RequestUri.AbsolutePath);
        Assert.Empty(post.RequestUri.Query);
        Assert.Equal(SyntheticApiKey, post.Header("X-Api-Key"));
        Assert.Equal("outbox-evt-0217", post.Header("Idempotency-Key"));

        using JsonDocument sentJson = JsonDocument.Parse(post.Body);
        JsonElement root = sentJson.RootElement;
        Assert.Equal(SenderIdentityId.ToString("D"), root.GetProperty("senderIdentityId").GetString());
        Assert.Equal("order-confirmation", root.GetProperty("templateId").GetString());
        Assert.Equal(3, root.GetProperty("templateVersion").GetInt32());
        Assert.Equal("outbox-evt-0217", root.GetProperty("correlationId").GetString());
        Assert.Equal("ORD-10042", root.GetProperty("variables").GetProperty("orderNumber").GetString());

        string[] forbiddenWireFields =
        {
            "tenantId", "appId", "streamId", "provider", "providerMessageId",
            "routeId", "from", "html", "text", "attachments", "cc", "bcc",
            "messageStream", "configurationSetName",
        };
        foreach (string forbidden in forbiddenWireFields)
        {
            Assert.False(root.TryGetProperty(forbidden, out _), $"Unexpected wire field '{forbidden}' in intake payload.");
        }

        MessageStatusResponse status = await client.GetStatusAsync(MessageId);
        Assert.Equal(MessageId.ToString("D"), status.MessageId);
        Assert.Equal(2, status.Recipients.Count);
        Assert.Equal("accepted_by_transport", status.Recipients[0].Status);
        Assert.Equal("policy_blocked", status.Recipients[1].Status);

        RecordedRequest get = Assert.Single(handler.Requests, r => r.Method == HttpMethod.Get);
        Assert.Equal($"/v1/messages/{MessageId:D}", get.RequestUri.AbsolutePath);
        Assert.Null(get.Header("Idempotency-Key"));
    }

    [Fact]
    public async Task Precommit_503_Then_Retry_With_Same_Idempotency_Key_Returns_Original_Message_Id()
    {
        int attempts = 0;
        const string problem503 =
            """{"type":"urn:mailer:problem:precommit-unavailable","title":"Service Unavailable","status":503,"detail":"The intake did not complete; the request was not acknowledged.","instance":"/v1/messages","timestamp":"2026-12-31T12:00:00Z"}""";

        var handler = new StubMailerHandler((_, _) =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                return Task.FromResult(StubMailerHandler.Json(HttpStatusCode.ServiceUnavailable, problem503));
            }

            return Task.FromResult(StubMailerHandler.Json(HttpStatusCode.Accepted, AcceptedJson()));
        });

        using MailerClient client = new(handler, "http://localhost:5080", SyntheticApiKey);

        MailerClientException firstError = await Assert.ThrowsAsync<MailerClientException>(
            () => client.SubmitAsync(MigrationIntake(), "idem-503-retry"));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, firstError.StatusCode);
        Assert.Equal("urn:mailer:problem:precommit-unavailable", firstError.ProblemType);
        Assert.False(firstError.IsTimeout);
        Assert.Single(handler.Requests);

        MessageAcceptedDto retryAccepted = await client.SubmitAsync(MigrationIntake(), "idem-503-retry");
        Assert.Equal(MessageId.ToString("D"), retryAccepted.MessageId);
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, r => Assert.Equal("idem-503-retry", r.Header("Idempotency-Key")));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "urn:mailer:problem:invalid-request", "Invalid recipient syntax.")]
    [InlineData(HttpStatusCode.Unauthorized, "urn:mailer:problem:unauthenticated", "A valid scoped credential is required.")]
    [InlineData(HttpStatusCode.Forbidden, "urn:mailer:problem:forbidden-sender", "The sender identity is outside the credential grant.")]
    [InlineData(HttpStatusCode.Conflict, "urn:mailer:problem:idempotency-conflict", "The idempotency key is bound to different content.")]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, "urn:mailer:problem:payload-too-large", "The request body exceeds the configured intake limit.")]
    [InlineData((HttpStatusCode)422, "urn:mailer:problem:template-invalid", "The template version is not published.")]
    [InlineData((HttpStatusCode)429, "urn:mailer:problem:rate-limited", "The scoped quota is exhausted.")]
    public async Task Documented_Error_Responses_Surface_Typed_Problem_Without_Leaking_Secrets_Or_Auto_Retrying(
        HttpStatusCode statusCode,
        string problemType,
        string detail)
    {
        string problemJson =
            $$"""{"type":"{{problemType}}","title":"Problem","status":{{(int)statusCode}},"detail":"{{detail}}","instance":"/v1/messages","timestamp":"2026-12-31T12:00:00Z"}""";

        var handler = new StubMailerHandler((_, _) =>
            Task.FromResult(StubMailerHandler.Json(statusCode, problemJson)));

        using MailerClient client = new(handler, "http://localhost:5080", SyntheticApiKey);

        MailerClientException exception = await Assert.ThrowsAsync<MailerClientException>(
            () => client.SubmitAsync(MigrationIntake(), $"idem-err-{(int)statusCode}"));

        Assert.Equal(statusCode, exception.StatusCode);
        Assert.Equal(problemType, exception.ProblemType);
        Assert.Equal(detail, exception.Detail);
        Assert.Equal("/v1/messages", exception.Instance);
        Assert.False(exception.IsTimeout);

        // Client never performs hidden retries that could mask non-retryable 4xx errors or duplicate sends.
        Assert.Single(handler.Requests);

        // Error surface never leaks credentials or recipient addresses.
        Assert.DoesNotContain(SyntheticApiKey, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("ada@invalid.test", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("grace@invalid.test", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Sdk_Contract_Types_Do_Not_Expose_Tenant_Override_Or_Provider_Leakage_Properties()
    {
        Type[] contractTypes =
        {
            typeof(MessageIntakeDto),
            typeof(MessageAcceptedDto),
            typeof(MessageStatusResponse),
            typeof(RecipientStatusDto),
        };

        string[] forbiddenPropertyNames =
        {
            "TenantId", "AppId", "StreamId", "Provider", "ProviderMessageId",
            "RouteId", "RouteVersionId", "RawHtml", "Attachments", "Cc", "Bcc",
        };

        foreach (Type type in contractTypes)
        {
            HashSet<string> propertyNames = type
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Select(p => p.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (string forbidden in forbiddenPropertyNames)
            {
                Assert.DoesNotContain(forbidden, propertyNames);
            }
        }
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

        public StubMailerHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) =>
            _respond = respond;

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
