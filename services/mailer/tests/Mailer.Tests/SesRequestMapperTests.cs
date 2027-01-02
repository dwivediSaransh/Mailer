using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.IO;
using Amazon.SimpleEmailV2.Model;
using Mailer.Ports;
using Mailer.Domain.Routing;
using Mailer.Domain.Tenancy;
using Mailer.Transport.Ses;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused tests for the SES v2 request mapper: exactly one destination, the rendered MIME
/// bytes submitted verbatim as raw content, the scoped sender/configuration set, one opaque
/// attempt tag and no PII tags; plus rejection of invalid scoped configuration, list/display
/// recipient syntax and invalid envelopes before any provider-shaped object exists.
/// Local fixture only; no real SES, credentials, DNS or network.
/// </summary>
public sealed class SesRequestMapperTests
{
    private static string ContentHashFor(string mime) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(mime))).ToLowerInvariant();

    private const string Mime = "Subject: fixture\r\n\r\nfixture body";

    private static SesScopedConfig CreateConfig() => new(
        "no-reply@mail.invalid",
        "mailer-transactional-fixture");

    private static TransportSubmission CreateRequest(
        string recipientAddress = "recipient@example.invalid",
        string attemptId = "attempt_local_fixture") => new()
    {
        TenantId = "tenant_local_fixture",
        MessageId = "message_local_fixture",
        AttemptId = attemptId,
        RouteVersionId = "route_local_v1",
        SenderIdentityId = "sender_local_fixture",
        Recipient = new TransportRecipient
        {
            RecipientId = "recipient_local_fixture",
            Address = recipientAddress,
        },
        ContentRef = "content_local_fixture",
        ContentHash = ContentHashFor(Mime),
        RenderedMime = Encoding.UTF8.GetBytes(Mime),
        ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
        Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [TransportSubmission.TransportMetadataKeys.TemplateId] = "template_local_fixture",
            [TransportSubmission.TransportMetadataKeys.TemplateVersion] = "1",
            [TransportSubmission.TransportMetadataKeys.CorrelationId] = "correlation_local_fixture",
            [TransportSubmission.TransportMetadataKeys.Locale] = "en",
        },
    };

    [Fact]
    public void Tenant_request_uses_only_the_approved_pinned_route()
    {
        TransportSubmission submission = CreateRequest();
        Scope scope = Scope.Create(TenantId.Create(submission.TenantId), AppId.Create("fixture-app"), StreamId.Create("transactional"));
        var route = RouteVersion.Create(RouteVersionId.Create(submission.RouteVersionId), scope,
            SenderIdentity.Create(scope, SenderVerificationStatus.Verified, "dkim"), "ses-v2", "fixture-instance",
            "fixture-secret-ref", "fixture-options-ref", RouteLimits.Create(1, 4096), RouteVerificationState.Verified, true);
        var config = new SesScopedConfig("no-reply@mail.invalid", "fixture-config", "approved-tenant", route);

        SendEmailRequest request = SesRequestMapper.Map(submission, config);
        Assert.Equal("approved-tenant", request.TenantName);
        Assert.Equal(SesRequestMapper.AttemptTagKey, Assert.Single(request.EmailTags).Name);
        Assert.Throws<ArgumentException>(() => SesRequestMapper.Map(submission with { TenantId = "foreign" }, config));
        Assert.Throws<ArgumentException>(() => SesRequestMapper.Map(submission with { RouteVersionId = "other-version" }, config));
        Assert.Throws<ArgumentException>(() => new SesScopedConfig("no-reply@mail.invalid", "fixture-config", "bad tenant", route));
    }

    private static byte[] ReadRaw(RawMessage raw)
    {
        Assert.NotNull(raw.Data);

        Stream data = raw.Data!;
        data.Position = 0;

        using var buffer = new MemoryStream();
        data.CopyTo(buffer);
        return buffer.ToArray();
    }

    [Fact]
    public void Maps_one_destination_raw_content_scoped_identity_and_one_attempt_tag()
    {
        TransportSubmission request = CreateRequest();
        SesScopedConfig config = CreateConfig();

        SendEmailRequest mapped = SesRequestMapper.Map(request, config);

        // Scoped identity and configuration set come from the scoped config, not the envelope.
        Assert.Equal(config.FromEmailAddress, mapped.FromEmailAddress);
        Assert.Equal(config.ConfigurationSetName, mapped.ConfigurationSetName);

        // Exactly one destination: the submission recipient; no Cc/Bcc.
        Assert.NotNull(mapped.Destination);
        Assert.Single(mapped.Destination!.ToAddresses);
        Assert.Equal(request.Recipient.Address, mapped.Destination.ToAddresses[0]);
        Assert.Null(mapped.Destination.CcAddresses);
        Assert.Null(mapped.Destination.BccAddresses);

        // Raw content: the rendered MIME octets verbatim, not a Simple body.
        Assert.NotNull(mapped.Content);
        Assert.NotNull(mapped.Content!.Raw);
        Assert.Null(mapped.Content.Simple);
        Assert.Equal(Encoding.UTF8.GetBytes(Mime), ReadRaw(mapped.Content.Raw!));
        Assert.Equal(Encoding.UTF8.GetByteCount(Mime), mapped.Content.Raw!.Data!.Length);

        // Exactly one opaque attempt tag.
        Assert.NotNull(mapped.EmailTags);
        Assert.Single(mapped.EmailTags!);
        Assert.Equal(SesRequestMapper.AttemptTagKey, mapped.EmailTags![0].Name);
        Assert.Equal(request.AttemptId, mapped.EmailTags[0].Value);
    }

    [Fact]
    public void Emits_only_the_opaque_attempt_tag_and_never_any_pii_tag()
    {
        // Metadata deliberately carries fixture identifiers and a recipient-shaped value; none
        // of it may become a tag or otherwise widen the request beyond the single destination.
        TransportSubmission request = CreateRequest(
            recipientAddress: "pii.recipient@example.invalid",
            attemptId: "attempt_local_fixture_opaque");

        SendEmailRequest mapped = SesRequestMapper.Map(request, CreateConfig());

        Assert.Single(mapped.EmailTags!);

        string[] forbiddenValues =
        [
            request.Recipient.Address,
            request.TenantId,
            request.MessageId,
            request.ContentRef,
            request.ContentHash,
            request.SenderIdentityId,
            request.RouteVersionId,
        ];

        foreach (MessageTag tag in mapped.EmailTags!)
        {
            Assert.DoesNotContain(forbiddenValues, forbidden =>
                string.Equals(tag.Value, forbidden, StringComparison.Ordinal));
            Assert.DoesNotContain(forbiddenValues, forbidden =>
                forbidden.Contains(tag.Value, StringComparison.Ordinal));
        }

        Assert.Equal(new[] { SesRequestMapper.AttemptTagKey }, mapped.EmailTags!.Select(tag => tag.Name).ToArray());
        Assert.All(mapped.EmailTags, tag =>
            Assert.Equal(request.AttemptId, tag.Value));
    }

    [Fact]
    public void Submits_the_rendered_bytes_byte_for_byte_and_is_deterministic()
    {
        TransportSubmission request = CreateRequest();

        SendEmailRequest first = SesRequestMapper.Map(request, CreateConfig());
        SendEmailRequest second = SesRequestMapper.Map(request, CreateConfig());

        Assert.Equal(ReadRaw(first.Content!.Raw!), ReadRaw(second.Content!.Raw!));
        Assert.Equal(ReadRaw(first.Content.Raw!), Encoding.UTF8.GetBytes(Mime));
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(ReadRaw(first.Content.Raw!))).ToLowerInvariant(),
            request.ContentHash);

        Assert.Equal(first.FromEmailAddress, second.FromEmailAddress);
        Assert.Equal(first.ConfigurationSetName, second.ConfigurationSetName);
        Assert.Equal(first.Destination!.ToAddresses, second.Destination!.ToAddresses);
        Assert.Equal(
            first.EmailTags!.Select(tag => (tag.Name, tag.Value)).ToArray(),
            second.EmailTags!.Select(tag => (tag.Name, tag.Value)).ToArray());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("no-reply@mail.invalid\r\nB: abuse")]
    [InlineData("no-reply@mail.invalid\nB: abuse")]
    [InlineData("a@example.invalid, b@example.invalid")]
    [InlineData("\"Mailer\" <no-reply@mail.invalid>")]
    public void Rejects_an_invalid_scoped_sender(string fromEmailAddress)
    {
        Assert.Throws<ArgumentException>(() => new SesScopedConfig(fromEmailAddress, "mailer-transactional-fixture"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("mailer-transactional-fixture\r\nX: abuse")]
    [InlineData("mailer,transactional")]
    [InlineData("mailer;transactional")]
    [InlineData("mailer<transactional>")]
    public void Rejects_an_invalid_configuration_set_name(string configurationSetName)
    {
        Assert.Throws<ArgumentException>(() => new SesScopedConfig("no-reply@mail.invalid", configurationSetName));
    }

    [Fact]
    public void Rejects_overlong_config_values_and_an_empty_attempt_id()
    {
        Assert.Throws<ArgumentException>(() => new SesScopedConfig(
            new string('a', SesScopedConfig.MaxFromEmailAddressLength + 1) + "@mail.invalid",
            "mailer-transactional-fixture"));

        Assert.Throws<ArgumentException>(() => new SesScopedConfig(
            "no-reply@mail.invalid",
            new string('a', SesScopedConfig.MaxConfigurationSetNameLength + 1)));

        Assert.Throws<ArgumentException>(() => SesRequestMapper.Map(
            CreateRequest(attemptId: " "),
            CreateConfig()));
    }

    [Theory]
    [InlineData("a@example.invalid, b@example.invalid")]
    [InlineData("a@example.invalid;b@example.invalid")]
    [InlineData("\"Mailer\" <recipient@example.invalid>")]
    [InlineData("recipient@example.invalid other@example.invalid")]
    [InlineData("recipient@@example.invalid")]
    [InlineData("@example.invalid")]
    [InlineData("recipient@-bad.example")]
    public void Rejects_a_recipient_that_is_a_list_or_display_name(string recipientAddress)
    {
        Assert.Throws<ArgumentException>(
            () => SesRequestMapper.Map(CreateRequest(recipientAddress), CreateConfig()));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("recipient@example.invalid\r\nB: abuse")]
    public void Rejects_a_recipient_address_with_injection_syntax(string recipientAddress)
    {
        Assert.Throws<ArgumentException>(
            () => SesRequestMapper.Map(CreateRequest(recipientAddress), CreateConfig()));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Rejects_an_empty_or_blank_attempt_id(string attemptId)
    {
        Assert.Throws<ArgumentException>(
            () => SesRequestMapper.Map(CreateRequest(attemptId: attemptId), CreateConfig()));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Rejects_an_empty_or_blank_tenant_id(string tenantId)
    {
        Assert.Throws<ArgumentException>(
            () => SesRequestMapper.Map(CreateRequest() with { TenantId = tenantId }, CreateConfig()));
    }

    [Fact]
    public void Rejects_empty_rendered_mime_and_an_expired_envelope()
    {
        Assert.Throws<ArgumentException>(() => SesRequestMapper.Map(
            CreateRequest() with { RenderedMime = Array.Empty<byte>() },
            CreateConfig()));

        Assert.Throws<ArgumentException>(() => SesRequestMapper.Map(
            CreateRequest() with { ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1) },
            CreateConfig()));
    }
}