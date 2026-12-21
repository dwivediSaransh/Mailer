using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using Mailer.Application.Intake;
using Mailer.Domain.Messages;
using Mailer.Domain.Tenancy;
using Mailer.Ports;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for the canonical one-recipient envelope: internal ids, logical From/Reply-To
/// separated from the route-specific return path, exactly one recipient per envelope, header
/// injection/list rejection, content identity bounds, allowlisted metadata and projection to the
/// existing provider-neutral submission port. Synthetic .invalid/.example addresses only.
/// </summary>
public sealed class CanonicalEnvelopeTests
{
    private const string ContentRef = "content_ref_fixture";

    private const string ContentHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private static readonly DateTimeOffset CreatedAt = Now.AddMinutes(-5);

    private static readonly DateTimeOffset ExpiresAt = Now.AddHours(1);

    private static Scope CreateScope() => Scope.Create(
        TenantId.Create("acme"),
        AppId.Create("billing"),
        StreamId.Create("transactional"));

    private static SenderIdentity CreateSender(bool verified) => SenderIdentity.Create(
        CreateScope(),
        verified ? SenderVerificationStatus.Verified : SenderVerificationStatus.Unverified,
        "dns.dkim");

    private static Message CreateMessage(params string[] addresses) =>
        CreateMessageCore(verifiedSender: true, addresses);

    private static Message CreateMessageUnverified(params string[] addresses) =>
        CreateMessageCore(verifiedSender: false, addresses);

    private static Message CreateMessageCore(bool verifiedSender, string[] addresses) =>
        Message.Create(
            CreateScope(),
            CreateSender(verifiedSender),
            "welcome",
            1,
            null,
            addresses.Select((address, index) => Recipient.Create(address, index, CreatedAt)).ToList(),
            ExpiresAt,
            CreatedAt);

    private static CanonicalEnvelopeRequest CreateRequest(
        Message message,
        Guid recipientId,
        string? logicalFrom = "team@example.com",
        string? logicalReplyTo = "support@example.net",
        string routeReturnPath = "bounce@example.org",
        string? correlationId = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        Guid? attemptId = null) => new()
    {
        Message = message,
        AttemptId = attemptId ?? Guid.NewGuid(),
        SenderIdentityId = Guid.NewGuid(),
        RecipientId = recipientId,
        LogicalFrom = logicalFrom,
        LogicalReplyTo = logicalReplyTo,
        RouteReturnPath = routeReturnPath,
        RouteVersionId = "route-1",
        ContentRef = ContentRef,
        ContentHash = ContentHash,
        Mode = RecipientValidationMode.Local,
        Metadata = metadata ?? (correlationId is null
            ? null
            : new Dictionary<string, string>(StringComparer.Ordinal)
              {
                  [TransportSubmission.TransportMetadataKeys.CorrelationId] = correlationId
              })
    };

    [Fact]
    public void Build_ProducesOneRecipientEnvelopeWithInternalIdsAndSeparatedHeaders()
    {
        Message message = CreateMessage("first@example.invalid", "second@example.invalid");
        Recipient recipient = message.Recipients[1];

        CanonicalEnvelope envelope = CanonicalEnvelopeFactory.Build(CreateRequest(message, recipient.Id));

        Assert.Equal(message.Scope.Tenant.Value, envelope.TenantId);
        Assert.Equal(message.Id, envelope.MessageId);
        Assert.NotEqual(Guid.Empty, envelope.SenderIdentityId);
        Assert.NotEqual(Guid.Empty, envelope.AttemptId);
        Assert.Equal(recipient.Id, envelope.RecipientId);
        Assert.Equal(recipient.Address, envelope.RecipientAddress);
        Assert.Equal("team@example.com", envelope.LogicalFrom);
        Assert.Equal("support@example.net", envelope.LogicalReplyTo);
        Assert.Equal("bounce@example.org", envelope.RouteReturnPath);
        Assert.Equal("route-1", envelope.RouteVersionId);
        Assert.Equal("welcome", envelope.TemplateId);
        Assert.Equal(1, envelope.TemplateVersion);
        Assert.Equal(ContentRef, envelope.ContentRef);
        Assert.Equal(ContentHash, envelope.ContentHash);
        Assert.Equal(ExpiresAt, envelope.ExpiresAt);
        Assert.Equal(
            $"{message.Id:N}:{envelope.AttemptId:N}:{recipient.Id:N}",
            envelope.AttemptRecipientKey);
    }

    [Fact]
    public void Build_SeparatesLogicalHeadersFromRouteReturnPath()
    {
        Message message = CreateMessage("recipient@example.invalid");
        CanonicalEnvelope envelope = CanonicalEnvelopeFactory.Build(CreateRequest(message, message.Recipients[0].Id));

        CanonicalEnvelope differentRoute = envelope with
        {
            RouteReturnPath = "different-bounce@example.org"
        };

        Assert.Equal("team@example.com", differentRoute.LogicalFrom);
        Assert.Equal("support@example.net", differentRoute.LogicalReplyTo);
        Assert.Equal("different-bounce@example.org", differentRoute.RouteReturnPath);

        CanonicalEnvelope differentFrom = envelope with
        {
            LogicalFrom = "other@example.com"
        };

        Assert.Equal("other@example.com", differentFrom.LogicalFrom);
        Assert.Equal("support@example.net", differentFrom.LogicalReplyTo);
        Assert.Equal("bounce@example.org", differentFrom.RouteReturnPath);
    }

    [Fact]
    public void Build_SelectsExactlyOneRecipientFromMultiRecipientMessage()
    {
        Message message = CreateMessage("first@example.invalid", "second@example.invalid");
        Guid attempt = Guid.NewGuid();

        CanonicalEnvelope first = CanonicalEnvelopeFactory.Build(
            CreateRequest(message, message.Recipients[0].Id, attemptId: attempt));
        CanonicalEnvelope second = CanonicalEnvelopeFactory.Build(
            CreateRequest(message, message.Recipients[1].Id, attemptId: attempt));

        Assert.Equal("first@example.invalid", first.RecipientAddress);
        Assert.Equal("second@example.invalid", second.RecipientAddress);
        Assert.NotEqual(first.RecipientId, second.RecipientId);
        Assert.NotEqual(first.RecipientAddress, second.RecipientAddress);
        Assert.Equal(first.AttemptId, second.AttemptId);
        Assert.Equal(first.MessageId, second.MessageId);
        Assert.NotEqual(first.AttemptRecipientKey, second.AttemptRecipientKey);
    }

    [Fact]
    public void Build_UnknownRecipientId_IsRejected()
    {
        Message message = CreateMessage("recipient@example.invalid");

        ArgumentException exception = Assert.Throws<ArgumentException>(
            () => CanonicalEnvelopeFactory.Build(CreateRequest(message, Guid.NewGuid())));

        Assert.Contains("selected recipient", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Build_UnverifiedSender_IsRejected()
    {
        Message message = CreateMessageUnverified("recipient@example.invalid");

        Assert.Throws<InvalidOperationException>(
            () => CanonicalEnvelopeFactory.Build(CreateRequest(message, message.Recipients[0].Id)));
    }

    [Theory]
    [InlineData("a@example.com\r\nB: evil@example.com", null, "bounce@example.org")]
    [InlineData("Support <support@example.net>", null, "bounce@example.org")]
    [InlineData("a@example.com b@example.com", null, "bounce@example.org")]
    [InlineData("a@@example.com", null, "bounce@example.org")]
    [InlineData("team@example.com", "a@example.net,b@example.net", "bounce@example.org")]
    [InlineData("team@example.com", "Support <support@example.net>", "bounce@example.org")]
    [InlineData("team@example.com", "bounce@example.org\nReceived: evil", "bounce@example.org")]
    [InlineData("team@example.com", null, "bounce@-example.org")]
    [InlineData("team@example.com", null, "bounce@example..org")]
    public void Build_RejectsHeaderInjectionListsMalformedOrUnsafeAddresses(
        string? logicalFrom,
        string? logicalReplyTo,
        string routeReturnPath)
    {
        Message message = CreateMessage("recipient@example.invalid");

        Assert.Throws<ArgumentException>(() => CanonicalEnvelopeFactory.Build(
            CreateRequest(
                message,
                message.Recipients[0].Id,
                logicalFrom: logicalFrom,
                logicalReplyTo: logicalReplyTo,
                routeReturnPath: routeReturnPath)));
    }

    [Theory]
    [InlineData("ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcde")]
    [InlineData("")]
    public void Build_RejectsMalformedContentHash(string contentHash)
    {
        Message message = CreateMessage("recipient@example.invalid");

        CanonicalEnvelopeRequest request = CreateRequest(message, message.Recipients[0].Id) with
        {
            ContentHash = contentHash
        };

        Assert.Throws<ArgumentException>(() => CanonicalEnvelopeFactory.Build(request));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Build_RejectsBlankContentRef(string contentRef)
    {
        Message message = CreateMessage("recipient@example.invalid");

        CanonicalEnvelopeRequest request = CreateRequest(message, message.Recipients[0].Id) with
        {
            ContentRef = contentRef
        };

        Assert.Throws<ArgumentException>(() => CanonicalEnvelopeFactory.Build(request));
    }

    [Fact]
    public void Build_RejectsOverlongContentRef()
    {
        Message message = CreateMessage("recipient@example.invalid");

        CanonicalEnvelopeRequest request = CreateRequest(message, message.Recipients[0].Id) with
        {
            ContentRef = new string('x', CanonicalEnvelopeFactory.MaxIdOrRefLength + 1)
        };

        Assert.Throws<ArgumentException>(() => CanonicalEnvelopeFactory.Build(request));
    }

    [Theory]
    [InlineData("provider_template_id")]
    [InlineData("template_id")]
    [InlineData("template_version")]
    [InlineData("unknown_key")]
    public void Build_RejectsNonAllowlistedOrOverridableMetadata(string key)
    {
        Message message = CreateMessage("recipient@example.invalid");

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [key] = "value"
        };

        CanonicalEnvelopeRequest request = CreateRequest(
            message,
            message.Recipients[0].Id,
            metadata: metadata);

        Assert.Throws<ArgumentException>(() => CanonicalEnvelopeFactory.Build(request));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Build_RejectsBlankAllowlistedMetadataValue(string value)
    {
        Message message = CreateMessage("recipient@example.invalid");

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [TransportSubmission.TransportMetadataKeys.CorrelationId] = value
        };

        CanonicalEnvelopeRequest request = CreateRequest(
            message,
            message.Recipients[0].Id,
            metadata: metadata);

        Assert.Throws<ArgumentException>(() => CanonicalEnvelopeFactory.Build(request));
    }

    [Fact]
    public void Build_AddsAllowlistedMetadataAndNeverLetsCallerOverrideTemplateIdentity()
    {
        Message message = CreateMessage("recipient@example.invalid");

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [TransportSubmission.TransportMetadataKeys.CorrelationId] = "correlation_fixture",
            [TransportSubmission.TransportMetadataKeys.Locale] = "en-US"
        };

        CanonicalEnvelope envelope = CanonicalEnvelopeFactory.Build(
            CreateRequest(message, message.Recipients[0].Id, metadata: metadata));

        Assert.Equal("welcome", envelope.Metadata[TransportSubmission.TransportMetadataKeys.TemplateId]);
        Assert.Equal("1", envelope.Metadata[TransportSubmission.TransportMetadataKeys.TemplateVersion]);
        Assert.Equal("correlation_fixture", envelope.Metadata[TransportSubmission.TransportMetadataKeys.CorrelationId]);
        Assert.Equal("en-US", envelope.Metadata[TransportSubmission.TransportMetadataKeys.Locale]);
        Assert.Equal(4, envelope.Metadata.Count);
    }

    [Fact]
    public void Build_TrimsSurroundingWhitespaceInAddresses()
    {
        Message message = CreateMessage("recipient@example.invalid");

        CanonicalEnvelope envelope = CanonicalEnvelopeFactory.Build(CreateRequest(
            message,
            message.Recipients[0].Id,
            logicalFrom: " team@example.com ",
            logicalReplyTo: " support@example.net ",
            routeReturnPath: " bounce@example.org "));

        Assert.Equal("team@example.com", envelope.LogicalFrom);
        Assert.Equal("support@example.net", envelope.LogicalReplyTo);
        Assert.Equal("bounce@example.org", envelope.RouteReturnPath);
    }

    [Fact]
    public void Envelope_HasNoMultiRecipientOrBccSurface()
    {
        Type type = typeof(CanonicalEnvelope);

        Assert.Null(type.GetProperty("Recipients"));
        Assert.Null(type.GetProperty("Cc"));
        Assert.Null(type.GetProperty("Bcc"));
        Assert.Equal(typeof(string), type.GetProperty(nameof(CanonicalEnvelope.RecipientAddress))!.PropertyType);
    }

    [Fact]
    public void Envelope_ProjectsToExactlyOneTransportSubmission()
    {
        Message message = CreateMessage("first@example.invalid", "second@example.invalid");
        Recipient recipient = message.Recipients[1];

        CanonicalEnvelope envelope = CanonicalEnvelopeFactory.Build(
            CreateRequest(message, recipient.Id, correlationId: "correlation_projection"));

        TransportSubmission submission = new()
        {
            TenantId = envelope.TenantId,
            MessageId = envelope.MessageId.ToString("D"),
            AttemptId = envelope.AttemptId.ToString("D"),
            RouteVersionId = envelope.RouteVersionId,
            SenderIdentityId = envelope.SenderIdentityId.ToString("D"),
            Recipient = new TransportRecipient
            {
                RecipientId = envelope.RecipientId.ToString("D"),
                Address = envelope.RecipientAddress
            },
            ContentRef = envelope.ContentRef,
            ContentHash = envelope.ContentHash,
            RenderedMime = Encoding.UTF8.GetBytes("Subject: fixture\r\n\r\nfixture body"),
            ExpiresAt = envelope.ExpiresAt,
            Metadata = new Dictionary<string, string>(envelope.Metadata, StringComparer.Ordinal)
        };

        TransportSubmission.Invariants.Validate(submission);

        Assert.Equal(envelope.RecipientAddress, submission.Recipient.Address);
        Assert.Equal(envelope.RecipientId.ToString("D"), submission.Recipient.RecipientId);
        Assert.Equal(envelope.ContentRef, submission.ContentRef);
        Assert.Equal(envelope.ContentHash, submission.ContentHash);
        Assert.Equal(
            "welcome",
            submission.Metadata[TransportSubmission.TransportMetadataKeys.TemplateId]);
        Assert.Equal(
            "1",
            submission.Metadata[TransportSubmission.TransportMetadataKeys.TemplateVersion]);
        Assert.Equal(
            "correlation_projection",
            submission.Metadata[TransportSubmission.TransportMetadataKeys.CorrelationId]);
    }
}