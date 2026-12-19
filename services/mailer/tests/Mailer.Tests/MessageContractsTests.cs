using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using Mailer.Contracts;
using Xunit;

namespace Mailer.Tests;

public sealed class MessageContractsTests
{
    private static readonly JsonSerializerOptions ApiJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly DateTimeOffset FixtureExpiry = DateTimeOffset.Parse(
        "2027-01-15T09:30:00.0000000+00:00",
        CultureInfo.InvariantCulture,
        DateTimeStyles.RoundtripKind);

    private static MessageStatusDto CreateStatusFixture(
        string messageId = "msg_01J8Z3K4Q5R6S7T8V9W0X1Y2",
        string recipientId = "rcp_01J8Z3K4Q5R6S7T8V9W0X1Y2") => new()
    {
        MessageId = messageId,
        Status = "queued",
        TemplateId = "account-notice",
        TemplateVersion = 3,
        ExpiresAt = FixtureExpiry,
        Recipients =
        [
            new RecipientStatusDto
            {
                RecipientId = recipientId,
                Status = "queued",
                UpdatedAt = FixtureExpiry.AddMinutes(-1)
            }
        ]
    };

    [Fact]
    public void Status_fixture_serializes_opaque_ids_template_version_and_expiry_without_provider_fields()
    {
        string json = JsonSerializer.Serialize(CreateStatusFixture(), ApiJson);
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;

        Assert.Equal("msg_01J8Z3K4Q5R6S7T8V9W0X1Y2", root.GetProperty("messageId").GetString());
        Assert.Equal(
            "rcp_01J8Z3K4Q5R6S7T8V9W0X1Y2",
            root.GetProperty("recipients")[0].GetProperty("recipientId").GetString());
        Assert.Equal("account-notice", root.GetProperty("templateId").GetString());
        Assert.Equal(3, root.GetProperty("templateVersion").GetInt32());
        Assert.Equal(FixtureExpiry, root.GetProperty("expiresAt").GetDateTimeOffset());
        AssertNoProviderFields(root);
    }

    [Fact]
    public void Status_round_trip_preserves_opaque_string_ids_and_expiry()
    {
        MessageStatusDto fixture = CreateStatusFixture("msg_opaque-001", "rcp_opaque-002");

        MessageStatusDto restored = JsonSerializer.Deserialize<MessageStatusDto>(
            JsonSerializer.Serialize(fixture, ApiJson),
            ApiJson)!;

        Assert.Equal("msg_opaque-001", restored.MessageId);
        Assert.Equal("rcp_opaque-002", restored.Recipients[0].RecipientId);
        Assert.False(Guid.TryParse(fixture.MessageId, out _));
        Assert.False(Guid.TryParse(fixture.Recipients[0].RecipientId, out _));
        Assert.Equal(fixture.TemplateVersion, restored.TemplateVersion);
        Assert.Equal(fixture.ExpiresAt.UtcDateTime, restored.ExpiresAt.UtcDateTime);
        Assert.Equal(fixture.ExpiresAt.Offset, restored.ExpiresAt.Offset);
        Assert.Equal(fixture.Recipients[0].UpdatedAt, restored.Recipients[0].UpdatedAt);
    }

    [Fact]
    public void Missing_required_template_version_is_rejected()
    {
        const string json =
            """{"messageId":"msg_opaque-001","status":"queued","templateId":"account-notice","expiresAt":"2027-01-15T09:30:00Z","recipients":[]}""";

        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<MessageStatusDto>(json, ApiJson));
    }

    [Fact]
    public void Intake_serializes_template_version_and_expiry_without_provider_fields()
    {
        MessageIntakeDto intake = new()
        {
            SenderIdentityId = "synthetic-sender",
            Recipients = [new MessageRecipientDto { Address = "dev-recipient@example.invalid" }],
            TemplateId = "account-notice",
            TemplateVersion = 3,
            Variables = new Dictionary<string, string> { ["displayName"] = "Test" },
            ExpiresAt = FixtureExpiry,
            CorrelationId = "event-test-001"
        };

        string json = JsonSerializer.Serialize(intake, ApiJson);
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;

        Assert.Equal("synthetic-sender", root.GetProperty("senderIdentityId").GetString());
        Assert.Equal("dev-recipient@example.invalid", root.GetProperty("recipients")[0].GetProperty("address").GetString());
        Assert.Equal(3, root.GetProperty("templateVersion").GetInt32());
        Assert.Equal(FixtureExpiry, root.GetProperty("expiresAt").GetDateTimeOffset());
        AssertNoProviderFields(root);
    }

    [Fact]
    public void Missing_required_recipients_are_rejected()
    {
        const string json =
            """{"senderIdentityId":"synthetic-sender","templateId":"account-notice","templateVersion":3}""";

        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<MessageIntakeDto>(json, ApiJson));
    }

    private static void AssertNoProviderFields(JsonElement element)
    {
        foreach (JsonProperty property in element.EnumerateObject())
        {
            string name = property.Name;
            Assert.False(
                name.Contains("provider", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("receipt", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("attempt", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("mailgun", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("sendgrid", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("postmark", StringComparison.OrdinalIgnoreCase),
                $"Provider/transport field leaked into the public DTO: {name}");

            if (property.Value.ValueKind == JsonValueKind.Object)
            {
                AssertNoProviderFields(property.Value);
            }
            else if (property.Value.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in property.Value.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object)
                    {
                        AssertNoProviderFields(item);
                    }
                }
            }
        }
    }
}