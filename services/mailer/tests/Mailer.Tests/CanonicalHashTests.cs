using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Mailer.Application.Intake;
using Mailer.Contracts;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for the canonical request hash: stable property/recipient ordering, digest
/// determinism, sensitivity to every semantic content field, exclusion of routing/metadata, and
/// the negative cases that must not silently produce a digest.
/// </summary>
public sealed class CanonicalHashTests
{
    private static readonly DateTimeOffset CreatedAt = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);

    private static MessageIntakeDto CreateRequest(
        string senderId = "synthetic-sender",
        string[]? addresses = null,
        string templateId = "account-notice",
        int templateVersion = 1,
        IReadOnlyDictionary<string, string>? variables = null,
        DateTimeOffset? expiresAt = null,
        string? correlationId = null)
    {
        addresses ??= new[] { "dev-recipient@example.invalid" };
        variables ??= new Dictionary<string, string>(StringComparer.Ordinal);

        return new MessageIntakeDto
        {
            SenderIdentityId = senderId,
            Recipients = addresses
                .Select(address => new MessageRecipientDto { Address = address })
                .ToList(),
            TemplateId = templateId,
            TemplateVersion = templateVersion,
            Variables = variables,
            ExpiresAt = expiresAt,
            CorrelationId = correlationId,
        };
    }

    private static Dictionary<string, string> Variables(params (string Key, string Value)[] pairs)
    {
        var variables = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach ((string key, string value) in pairs)
        {
            variables[key] = value;
        }

        return variables;
    }

    [Fact]
    public void Hash_IsDeterministicAndLowercaseSha256Hex()
    {
        string first = CanonicalRequestHasher.Hash(CreateRequest());
        string second = CanonicalRequestHasher.Hash(CreateRequest());

        Assert.Equal(first, second);
        Assert.Equal(64, first.Length);
        Assert.Matches("^[0-9a-f]{64}$", first);
    }

    [Fact]
    public void Hash_IsStableWhenRecipientOrderAndVariableInsertionOrderChange()
    {
        MessageIntakeDto original = CreateRequest(
            addresses: new[] { "b@example.invalid", "a@example.invalid", "c@example.invalid" },
            variables: Variables(("first", "1"), ("second", "2")));

        MessageIntakeDto reordered = CreateRequest(
            addresses: new[] { "c@example.invalid", "a@example.invalid", "b@example.invalid" },
            variables: Variables(("second", "2"), ("first", "1")));

        Assert.Equal(CanonicalRequestHasher.Hash(original), CanonicalRequestHasher.Hash(reordered));
    }

    [Fact]
    public void Hash_ChangesWhenSemanticContentChanges()
    {
        string baseline = CanonicalRequestHasher.Hash(CreateRequest());

        string changedSender = CanonicalRequestHasher.Hash(CreateRequest(senderId: "other-sender"));
        string changedTemplate = CanonicalRequestHasher.Hash(CreateRequest(templateId: "other-template"));
        string changedVersion = CanonicalRequestHasher.Hash(CreateRequest(templateVersion: 2));
        string changedVariable = CanonicalRequestHasher.Hash(
            CreateRequest(variables: Variables(("name", "Grace"))));
        string changedRecipient = CanonicalRequestHasher.Hash(
            CreateRequest(addresses: new[] { "dev-recipient@example.invalid", "second@example.invalid" }));

        Assert.NotEqual(baseline, changedSender);
        Assert.NotEqual(baseline, changedTemplate);
        Assert.NotEqual(baseline, changedVersion);
        Assert.NotEqual(baseline, changedVariable);
        Assert.NotEqual(baseline, changedRecipient);
    }

    [Fact]
    public void Hash_ChangesWhenExpiryChangesButIgnoresClientCorrelation()
    {
        DateTimeOffset expiresAt = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
        string withExpiry = CanonicalRequestHasher.Hash(CreateRequest(expiresAt: expiresAt));

        Assert.NotEqual(CanonicalRequestHasher.Hash(CreateRequest()), withExpiry);
        Assert.NotEqual(
            withExpiry,
            CanonicalRequestHasher.Hash(CreateRequest(expiresAt: expiresAt.AddSeconds(1))));

        // correlationId is client tracing metadata, not message content; refreshing it must not
        // turn an otherwise identical request into a different canonical payload.
        Assert.Equal(
            CanonicalRequestHasher.Hash(CreateRequest(correlationId: "event-001")),
            CanonicalRequestHasher.Hash(CreateRequest(correlationId: "event-002")));
    }

    [Fact]
    public void Hash_NormalizesExpiryToUtcInstant()
    {
        DateTimeOffset local = new(2027, 1, 1, 0, 0, 0, TimeSpan.FromHours(5));
        DateTimeOffset utc = local.UtcDateTime;

        Assert.Equal(
            CanonicalRequestHasher.Hash(CreateRequest(expiresAt: local)),
            CanonicalRequestHasher.Hash(CreateRequest(expiresAt: utc)));
    }

    [Fact]
    public void Hash_NormalizesRecipientWhitespaceAndEscapesValuesDeterministically()
    {
        MessageIntakeDto padded = CreateRequest(
            addresses: new[] { "  b@example.invalid\t", "a@example.invalid" },
            variables: Variables(
                ("quote", "a\"b\\c"),
                ("multiline", "line1\nline2"),
                ("unicode", "héllo 😀")));

        MessageIntakeDto clean = CreateRequest(
            addresses: new[] { "a@example.invalid", "b@example.invalid" },
            variables: Variables(
                ("unicode", "héllo 😀"),
                ("multiline", "line1\nline2"),
                ("quote", "a\"b\\c")));

        Assert.Equal(CanonicalRequestHasher.Hash(padded), CanonicalRequestHasher.Hash(clean));
    }

    [Fact]
    public void BuildCanonicalJson_HasFixedPropertyOrderSortedRecipientsAndSortedVariables()
    {
        string json = CanonicalRequestHasher.BuildCanonicalJson(CreateRequest(
            addresses: new[] { "b@example.invalid", "a@example.invalid" },
            variables: Variables(("z", "last"), ("a", "first"))));

        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;

        Assert.Equal(
            new[] { "canonicalVersion", "senderIdentityId", "recipients", "templateId", "templateVersion", "variables" },
            root.EnumerateObject().Select(property => property.Name).ToArray());

        Assert.Equal(
            new[] { "a@example.invalid", "b@example.invalid" },
            root.GetProperty("recipients").EnumerateArray().Select(element => element.GetString()).ToArray());

        Assert.Equal(
            new[] { "a", "z" },
            root.GetProperty("variables").EnumerateObject().Select(property => property.Name).ToArray());
        Assert.Equal("first", root.GetProperty("variables").GetProperty("a").GetString());
        Assert.Equal("last", root.GetProperty("variables").GetProperty("z").GetString());
    }

    [Fact]
    public void BuildCanonicalJson_OmitsAbsentExpiryAndAddsOnlyExpiryWhenPresent()
    {
        using JsonDocument withoutExpiry = JsonDocument.Parse(CanonicalRequestHasher.BuildCanonicalJson(CreateRequest()));
        Assert.False(withoutExpiry.RootElement.TryGetProperty("expiresAt", out _));

        using JsonDocument withExpiry = JsonDocument.Parse(
            CanonicalRequestHasher.BuildCanonicalJson(CreateRequest(expiresAt: CreatedAt.AddHours(1))));

        Assert.Equal(
            CreatedAt.AddHours(1).UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            withExpiry.RootElement.GetProperty("expiresAt").GetString());
    }

    [Fact]
    public void BuildCanonicalJson_ContainsNoRoutingOrExtraRequestProperties()
    {
        string[] allowed =
        [
            "canonicalVersion",
            "senderIdentityId",
            "recipients",
            "templateId",
            "templateVersion",
            "variables",
            "expiresAt",
        ];

        using JsonDocument document = JsonDocument.Parse(CanonicalRequestHasher.BuildCanonicalJson(CreateRequest()));
        var actual = document.RootElement.EnumerateObject().Select(property => property.Name).ToArray();

        Assert.All(actual, name => Assert.Contains(name, allowed));
        Assert.DoesNotContain(actual, name => name.Contains("route", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(actual, name => name.Contains("provider", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(actual, name => name.Contains("transport", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Hash_RejectsEmptyOrNullRecipientLists()
    {
        Assert.Throws<ArgumentException>(() => CanonicalRequestHasher.Hash(CreateRequest(addresses: Array.Empty<string>())));

        var request = new MessageIntakeDto
        {
            SenderIdentityId = "synthetic-sender",
            Recipients = new List<MessageRecipientDto>
            {
                new() { Address = "a@example.invalid" },
                null!,
            },
            TemplateId = "account-notice",
            TemplateVersion = 1,
        };

        Assert.Throws<ArgumentException>(() => CanonicalRequestHasher.Hash(request));
    }

    [Fact]
    public void Hash_RejectsNullRequest()
    {
        Assert.Throws<ArgumentNullException>(() => CanonicalRequestHasher.Hash(null!));
    }
}