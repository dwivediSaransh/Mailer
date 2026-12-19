using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Mailer.Contracts;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Pins the frozen HTTP v1 OpenAPI document against the published contracts DTOs.
/// The live host implements GET /health only, so these assertions verify the frozen
/// contract surface and the DTO serialization it promises, not a live 202 round trip.
/// </summary>
public sealed class ApiContractTests
{
    private static readonly JsonSerializerOptions ApiJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private const string ExampleIdempotencyKey = "idem_01J8Z3K4Q5R6S7T8V9W0X1Y2";
    private const string ExampleMessageId = "msg_01J8Z3K4Q5R6S7T8V9W0X1Y2";
    private const string ExampleRecipientId = "rcp_01J8Z3K4Q5R6S7T8V9W0X1Y2";

    private static readonly string[] TypedErrors =
    [
        "400",
        "401",
        "403",
        "404",
        "409",
        "413",
        "429",
        "503"
    ];

    private static readonly string[] PostResponses = new[] { "202" }.Concat(TypedErrors).ToArray();

    private static readonly string[] GetResponses = ["200", "401", "403", "404", "503"];

    private static readonly IReadOnlyDictionary<string, string> ProblemTypes = new Dictionary<string, string>
    {
        ["400"] = "urn:mailer:problem:validation",
        ["401"] = "urn:mailer:problem:unauthenticated",
        ["403"] = "urn:mailer:problem:forbidden",
        ["404"] = "urn:mailer:problem:not-found",
        ["409"] = "urn:mailer:problem:idempotency-conflict",
        ["413"] = "urn:mailer:problem:payload-too-large",
        ["429"] = "urn:mailer:problem:rate-limited",
        ["503"] = "urn:mailer:problem:service-unavailable"
    };

    private static readonly string[] ForbiddenTokens =
    [
        "provider",
        "receipt",
        "attempt",
        "mailgun",
        "sendgrid",
        "postmark",
        "accesskey",
        "secret",
        "apikey",
        "credential",
        "signature",
        "aws"
    ];

    private static readonly JsonDocument OpenApi = LoadOpenApi();

    private static JsonDocument LoadOpenApi()
    {
        string path = Path.Combine(
            FindRepositoryRoot(),
            "services",
            "mailer",
            "contracts",
            "openapi.v1.json");

        return JsonDocument.Parse(File.ReadAllText(path));
    }

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? directory = new DirectoryInfo(AppContext.BaseDirectory);

        for (int depth = 0; directory is not null && depth < 10; depth++, directory = directory.Parent)
        {
            string candidate = Path.Combine(
                directory.FullName,
                "services",
                "mailer",
                "contracts",
                "openapi.v1.json");

            if (File.Exists(candidate))
            {
                return directory.FullName;
            }
        }

        throw new FileNotFoundException(
            "Could not locate services/mailer/contracts/openapi.v1.json from the test output.");
    }

    private static JsonElement Root => OpenApi.RootElement;

    private static JsonElement Paths => Root.GetProperty("paths");

    private static JsonElement PostOperation => Paths.GetProperty("/v1/messages").GetProperty("post");

    private static JsonElement GetOperation => Paths.GetProperty("/v1/messages/{messageId}").GetProperty("get");

    private static JsonElement Responses(JsonElement operation) => operation.GetProperty("responses");

    private static JsonElement ComponentSchema(string name) =>
        Root.GetProperty("components").GetProperty("schemas").GetProperty(name);

    private static JsonElement Require(JsonElement parent, string propertyName, string context)
    {
        Assert.True(
            parent.TryGetProperty(propertyName, out JsonElement value),
            $"Missing '{propertyName}' in {context}.");

        return value;
    }

    private static JsonElement Example(JsonElement problemResponse)
    {
        JsonElement content = Require(problemResponse, "content", "response");
        JsonElement media = Require(content, "application/problem+json", "response content");
        JsonElement examples = Require(media, "examples", "response content");

        Assert.True(
            examples.EnumerateObject().Any(),
            "Expected at least one concrete problem example.");

        return examples.EnumerateObject().First().Value.GetProperty("value");
    }

    private static JsonElement MediaType(JsonElement response, string mediaType)
    {
        JsonElement content = Require(response, "content", "response");
        return Require(content, mediaType, "response content");
    }

    private static JsonElement SchemaRef(JsonElement mediaType, string expectedRef, string context)
    {
        JsonElement schema = Require(mediaType, "schema", context);
        string? reference = schema.TryGetProperty("$ref", out JsonElement referenced) ? referenced.GetString() : null;

        Assert.Equal(expectedRef, reference);
        return schema;
    }

    private static HashSet<string> DocumentedProperties(JsonElement schema, string context)
    {
        JsonElement properties = Require(schema, "properties", context);
        return properties.EnumerateObject().Select(property => property.Name).ToHashSet();
    }

    private static HashSet<string> SerializedProperties(object value)
    {
        using JsonDocument document = JsonDocument.Parse(JsonSerializer.Serialize(value, ApiJson));

        return document.RootElement.EnumerateObject().Select(property => property.Name).ToHashSet();
    }

    private static void AssertSameProperties(
        IEnumerable<string> expected,
        IEnumerable<string> actual,
        string context)
    {
        Assert.True(
            expected.ToHashSet().SetEquals(actual),
            $"{context} property mismatch. Expected [{string.Join(", ", expected.OrderBy(x => x))}] " +
            $"but found [{string.Join(", ", actual.OrderBy(x => x))}].");
    }

    private static string[] ResponseCodes(JsonElement operation) =>
        Responses(operation).EnumerateObject()
            .Select(property => property.Name)
            .OrderBy(code => code, StringComparer.Ordinal)
            .ToArray();

    private static void AssertNoVendorFields(JsonElement element, string path)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    AssertNoForbiddenName(property.Name, path);
                    AssertNoVendorFields(property.Value, $"{path}.{property.Name}");
                }

                break;

            case JsonValueKind.Array:
                int index = 0;
                foreach (JsonElement item in element.EnumerateArray())
                {
                    AssertNoVendorFields(item, $"{path}[{index}]");
                    index++;
                }

                break;
        }
    }

    private static void AssertNoForbiddenName(string name, string path)
    {
        string lowered = name.ToLowerInvariant();

        foreach (string forbidden in ForbiddenTokens)
        {
            Assert.False(
                lowered.Contains(forbidden, StringComparison.Ordinal),
                $"Forbidden vendor/transport field name '{name}' at {path} (matched '{forbidden}').");
        }
    }

    private static MessageAcceptedDto AcceptedFixture() => new()
    {
        MessageId = ExampleMessageId,
        Status = "queued",
        RecipientIds = [ExampleRecipientId],
        AcceptedAt = DateTimeOffset.Parse(
            "2026-12-19T16:05:00Z",
            null,
            System.Globalization.DateTimeStyles.RoundtripKind)
    };

    private static MessageStatusDto StatusFixture() => new()
    {
        MessageId = ExampleMessageId,
        Status = "queued",
        TemplateId = "account-notice",
        TemplateVersion = 3,
        ExpiresAt = DateTimeOffset.Parse(
            "2027-01-15T09:30:00Z",
            null,
            System.Globalization.DateTimeStyles.RoundtripKind),
        Recipients =
        [
            new RecipientStatusDto
            {
                RecipientId = ExampleRecipientId,
                Status = "queued",
                UpdatedAt = DateTimeOffset.Parse(
                    "2026-12-19T16:04:00Z",
                    null,
                    System.Globalization.DateTimeStyles.RoundtripKind)
            }
        ]
    };

    [Fact]
    public void Document_is_openapi_31_and_declares_the_intake_and_status_operations()
    {
        Assert.Equal("3.1.0", Root.GetProperty("openapi").GetString());
        Assert.True(Paths.TryGetProperty("/v1/messages", out JsonElement messagesPath));
        Assert.True(Paths.TryGetProperty("/v1/messages/{messageId}", out JsonElement messagePath));
        Assert.True(messagesPath.TryGetProperty("post", out JsonElement post));
        Assert.True(messagePath.TryGetProperty("get", out JsonElement get));

        Assert.Equal("AcceptMessage", Require(post, "operationId", "POST /v1/messages").GetString());
        Assert.Equal("GetMessageStatus", Require(get, "operationId", "GET /v1/messages/{messageId}").GetString());

        string acceptedDescription = Require(Responses(post), "202", "POST /v1/messages")
            .GetProperty("description")
            .GetString() ?? string.Empty;

        Assert.Contains("durable", acceptedDescription, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Never returned before commit", acceptedDescription, StringComparison.Ordinal);
    }

    [Fact]
    public void Post_messages_202_is_durable_intake_with_the_published_accepted_shape()
    {
        JsonElement response = Require(Responses(PostOperation), "202", "POST /v1/messages");
        SchemaRef(
            MediaType(response, "application/json"),
            "#/components/schemas/MessageAcceptedDto",
            "202 schema");

        JsonElement example = Require(
            MediaType(response, "application/json").GetProperty("examples"),
            "durable_intake",
            "202 examples")
            .GetProperty("value");

        MessageAcceptedDto accepted = JsonSerializer.Deserialize<MessageAcceptedDto>(example.GetRawText(), ApiJson)!;

        Assert.Equal(ExampleMessageId, accepted.MessageId);
        Assert.Equal("queued", accepted.Status);
        Assert.Equal(new[] { ExampleRecipientId }, accepted.RecipientIds);
        Assert.False(Guid.TryParse(accepted.MessageId, out _));
        Assert.Equal(
            DateTimeOffset.Parse("2026-12-19T16:05:00Z", null, System.Globalization.DateTimeStyles.RoundtripKind),
            accepted.AcceptedAt);

        AssertSameProperties(
            DocumentedProperties(ComponentSchema("MessageAcceptedDto"), "MessageAcceptedDto"),
            SerializedProperties(accepted),
            "202 MessageAcceptedDto");
    }

    [Fact]
    public void Post_messages_declares_every_typed_error_with_a_problem_example_and_no_default()
    {
        Assert.Equal(
            PostResponses.OrderBy(code => code, StringComparer.Ordinal).ToArray(),
            ResponseCodes(PostOperation));

        JsonElement responses = Responses(PostOperation);
        Assert.False(
            responses.TryGetProperty("default", out _),
            "POST /v1/messages must not hide errors behind a default response.");

        foreach (string code in TypedErrors)
        {
            JsonElement response = Require(responses, code, $"POST /v1/messages {code}");
            JsonElement media = MediaType(response, "application/problem+json");
            SchemaRef(media, "#/components/schemas/ProblemDetails", $"{code} schema");

            JsonElement problem = Example(response);
            string? type = Require(problem, "type", $"{code} example").GetString();
            string? title = Require(problem, "title", $"{code} example").GetString();
            int status = Require(problem, "status", $"{code} example").GetInt32();
            string? detail = Require(problem, "detail", $"{code} example").GetString();
            string? timestamp = Require(problem, "timestamp", $"{code} example").GetString();

            Assert.Equal(ProblemTypes[code], type);
            Assert.Equal(int.Parse(code), status);
            Assert.False(string.IsNullOrWhiteSpace(title));
            Assert.False(string.IsNullOrWhiteSpace(detail));
            Assert.True(
                DateTimeOffset.TryParse(timestamp, null, System.Globalization.DateTimeStyles.RoundtripKind, out _));

            ProblemDetails parsed = JsonSerializer.Deserialize<ProblemDetails>(problem.GetRawText(), ApiJson)!;
            Assert.Equal(ProblemTypes[code], parsed.Type);
            Assert.Equal(int.Parse(code), parsed.Status);

            if (code == "400")
            {
                JsonElement errors = Require(problem, "errors", "400 example");
                Assert.True(errors.EnumerateArray().Any(), "The 400 validation example must carry field-level errors.");
            }
        }
    }

    [Fact]
    public void Idempotency_key_examples_are_identical_across_request_and_responses()
    {
        JsonElement parameters = Require(PostOperation, "parameters", "POST /v1/messages");
        JsonElement parameter = parameters.EnumerateArray().First();

        Assert.Equal("Idempotency-Key", parameter.GetProperty("name").GetString());
        Assert.Equal("header", parameter.GetProperty("in").GetString());
        Assert.True(parameter.GetProperty("required").GetBoolean());
        Assert.Equal(ExampleIdempotencyKey, Require(parameter, "example", "Idempotency-Key parameter").GetString());

        JsonElement responses = Responses(PostOperation);
        Assert.Equal(
            ExampleIdempotencyKey,
            Require(Require(responses, "202", "202 response"), "x-example-idempotency-key", "202 response").GetString());
        Assert.Equal(
            ExampleIdempotencyKey,
            Require(Require(responses, "409", "409 response"), "x-example-idempotency-key", "409 response").GetString());

        string conflictDetail = Require(
            Example(Require(responses, "409", "409 response")),
            "detail",
            "409 example")
            .GetString() ?? string.Empty;

        Assert.Contains(ExampleIdempotencyKey, conflictDetail);

        JsonElement intake = Require(
            Require(
                Require(Require(PostOperation, "requestBody", "POST /v1/messages"), "content", "requestBody")
                    .GetProperty("application/json"),
                "examples",
                "requestBody examples"),
            "canonical_intake",
            "requestBody examples")
            .GetProperty("value");

        MessageIntakeDto intakeDto = JsonSerializer.Deserialize<MessageIntakeDto>(intake.GetRawText(), ApiJson)!;
        Assert.Equal("synthetic-sender", intakeDto.SenderIdentityId);
        Assert.Single(intakeDto.Recipients);
        Assert.Equal("dev-recipient@example.invalid", intakeDto.Recipients[0].Address);
        Assert.Equal(3, intakeDto.TemplateVersion);
        Assert.Equal("event-test-001", intakeDto.CorrelationId);
    }

    [Fact]
    public void Get_message_200_matches_the_status_contract_and_foreign_404_is_typed()
    {
        JsonElement response = Require(Responses(GetOperation), "200", "GET /v1/messages/{messageId}");
        SchemaRef(
            MediaType(response, "application/json"),
            "#/components/schemas/MessageStatusDto",
            "200 schema");

        JsonElement example = Require(
            MediaType(response, "application/json").GetProperty("examples"),
            "queued_aggregate",
            "200 examples")
            .GetProperty("value");

        MessageStatusDto status = JsonSerializer.Deserialize<MessageStatusDto>(example.GetRawText(), ApiJson)!;
        Assert.Equal(ExampleMessageId, status.MessageId);
        Assert.Equal("queued", status.Status);
        Assert.Equal("account-notice", status.TemplateId);
        Assert.Equal(3, status.TemplateVersion);
        Assert.Single(status.Recipients);
        Assert.Equal(ExampleRecipientId, status.Recipients[0].RecipientId);
        Assert.NotNull(status.Recipients[0].UpdatedAt);

        AssertSameProperties(
            DocumentedProperties(ComponentSchema("MessageStatusDto"), "MessageStatusDto"),
            SerializedProperties(status),
            "GET 200 MessageStatusDto");

        JsonElement notFound = Require(Responses(GetOperation), "404", "GET 404");
        JsonElement problem = Example(notFound);
        Assert.Equal("urn:mailer:problem:not-found", problem.GetProperty("type").GetString());
        Assert.Equal(404, problem.GetProperty("status").GetInt32());
        Assert.Contains(ExampleMessageId, problem.GetProperty("instance").GetString());
    }

    [Fact]
    public void Get_message_declares_only_the_scoped_error_set()
    {
        Assert.Equal(GetResponses.OrderBy(code => code, StringComparer.Ordinal).ToArray(), ResponseCodes(GetOperation));
        Assert.False(Responses(GetOperation).TryGetProperty("default", out _));

        JsonElement responses = Responses(GetOperation);

        JsonElement get503 = Require(responses, "503", "GET 503 response");
        Assert.Equal(
            "5",
            Require(get503, "headers", "GET 503 headers")
                .GetProperty("Retry-After")
                .GetProperty("example")
                .GetRawText());

        JsonElement post429 = Require(Responses(PostOperation), "429", "POST 429 response");
        Assert.Equal(
            "30",
            Require(post429, "headers", "POST 429 headers")
                .GetProperty("Retry-After")
                .GetProperty("example")
                .GetRawText());
    }

    [Fact]
    public void Status_dto_and_recipient_dto_match_the_documented_schemas_without_vendor_fields()
    {
        MessageStatusDto status = StatusFixture();
        RecipientStatusDto recipient = status.Recipients[0];

        AssertSameProperties(
            DocumentedProperties(ComponentSchema("MessageStatusDto"), "MessageStatusDto"),
            SerializedProperties(status),
            "MessageStatusDto");

        AssertSameProperties(
            DocumentedProperties(ComponentSchema("RecipientStatusDto"), "RecipientStatusDto"),
            SerializedProperties(recipient),
            "RecipientStatusDto");

        using JsonDocument statusDocument = JsonDocument.Parse(JsonSerializer.Serialize(status, ApiJson));
        using JsonDocument recipientDocument = JsonDocument.Parse(JsonSerializer.Serialize(recipient, ApiJson));

        AssertNoVendorFields(statusDocument.RootElement, "MessageStatusDto");
        AssertNoVendorFields(recipientDocument.RootElement, "RecipientStatusDto");
    }

    [Fact]
    public void Accepted_dto_matches_the_documented_schema_and_rejects_a_malformed_202()
    {
        AssertSameProperties(
            DocumentedProperties(ComponentSchema("MessageAcceptedDto"), "MessageAcceptedDto"),
            SerializedProperties(AcceptedFixture()),
            "MessageAcceptedDto");

        const string missingAcceptedAt =
            """{"messageId":"msg_01J8Z3K4Q5R6S7T8V9W0X1Y2","status":"queued","recipientIds":["rcp_01J8Z3K4Q5R6S7T8V9W0X1Y2"]}""";

        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<MessageAcceptedDto>(missingAcceptedAt, ApiJson));
    }

    [Fact]
    public void Document_schemas_and_examples_contain_no_vendor_or_transport_fields()
    {
        AssertNoVendorFields(Root, "openapi");

        JsonElement parameter = Require(PostOperation, "parameters", "POST /v1/messages")
            .EnumerateArray()
            .First();
        Assert.Equal(ExampleIdempotencyKey, parameter.GetProperty("example").GetString());

        JsonElement intakeSchema = ComponentSchema("MessageIntakeDto");
        AssertSameProperties(
            [
                "senderIdentityId",
                "replyTo",
                "recipients",
                "templateId",
                "templateVersion",
                "variables",
                "expiresAt",
                "correlationId"
            ],
            DocumentedProperties(intakeSchema, "MessageIntakeDto"),
            "MessageIntakeDto");

        AssertNoVendorFields(Require(PostOperation, "requestBody", "requestBody"), "requestBody");
    }

    [Fact]
    public void Problem_details_examples_are_rfc9457_shaped_and_typed()
    {
        foreach (string code in TypedErrors)
        {
            JsonElement problem = Example(Require(Responses(PostOperation), code, $"{code} response"));

            ProblemDetails parsed = JsonSerializer.Deserialize<ProblemDetails>(problem.GetRawText(), ApiJson)!;
            Assert.StartsWith("urn:mailer:problem:", parsed.Type, StringComparison.Ordinal);
            Assert.Equal(parsed.Status, int.Parse(code));
            Assert.Equal(parsed.Status, problem.GetProperty("status").GetInt32());
            Assert.False(string.IsNullOrWhiteSpace(parsed.Detail));
            Assert.False(string.IsNullOrWhiteSpace(parsed.Title));
        }
    }

    private sealed record ProblemDetails(string Type, string Title, int Status, string Detail, string Timestamp);
}