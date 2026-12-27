using System;
using System.IO;
using System.Security.Cryptography;
using Mailer.Application.Consent;
using Mailer.Domain.Tenancy;
using Mailer.Infrastructure;
using MimeKit;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused tests for MLR-0152: RFC 8058 HTTPS POST unsubscribe header composition
/// in <see cref="UnsubscribeHeaderComposer"/>, ensuring transactional mail is untouched.
/// </summary>
public sealed class UnsubscribeHeaderTests
{
    private static readonly Uri DefaultEndpoint = new("https://api.mailer.invalid/v1/unsubscribe");

    private static MimeMessage CreateSampleMessage()
    {
        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse("sender@example.invalid"));
        message.To.Add(MailboxAddress.Parse("recipient@example.invalid"));
        message.Subject = "Weekly digest";
        message.Body = new TextPart("plain") { Text = "Hello" };
        return message;
    }

    private static string IssueSignedToken()
    {
        var key = new byte[UnsubscribeTokenOptions.RequiredKeySizeBytes];
        RandomNumberGenerator.Fill(key);
        var service = new UnsubscribeTokenService(new UnsubscribeTokenOptions(key));
        var scope = Scope.Create(
            TenantId.Create("acme"),
            AppId.Create("marketing"),
            StreamId.Create("promotional"));

        var issued = service.Issue(new UnsubscribeTokenRequest(
            scope,
            "recipient@example.invalid",
            "newsletter",
            UnsubscribeTokenAction.OneClickUnsubscribe));
        return issued.Token;
    }

    [Fact]
    public void Compose_For_Marketing_Emits_Rfc8058_Https_And_OneClick_Post_Headers()
    {
        var composer = new UnsubscribeHeaderComposer();
        string token = IssueSignedToken();

        ComposedUnsubscribeHeaders result = composer.Compose(new UnsubscribeHeaderRequest
        {
            MailClass = UnsubscribeMailClass.Marketing,
            EndpointUri = DefaultEndpoint,
            SignedToken = token
        });

        Assert.True(result.IsIncluded);
        Assert.Equal("List-Unsubscribe=One-Click", result.ListUnsubscribePost);
        Assert.NotNull(result.UnsubscribeUri);
        Assert.Equal(Uri.UriSchemeHttps, result.UnsubscribeUri!.Scheme);
        Assert.Equal($"<https://api.mailer.invalid/v1/unsubscribe?token={Uri.EscapeDataString(token)}>", result.ListUnsubscribe);
        Assert.Equal($"<{result.UnsubscribeUri.AbsoluteUri}>", result.ListUnsubscribe);
    }

    [Fact]
    public void ApplyTo_Marketing_MimeMessage_Writes_Rfc8058_Headers_And_Replaces_Duplicates()
    {
        var composer = new UnsubscribeHeaderComposer();
        string token = IssueSignedToken();
        using MimeMessage message = CreateSampleMessage();
        message.Headers.Add(HeaderId.ListUnsubscribe, "<https://stale.invalid/unsub>");
        message.Headers.Add(HeaderId.ListUnsubscribePost, "List-Unsubscribe=One-Click");

        ComposedUnsubscribeHeaders applied = composer.ApplyTo(message, new UnsubscribeHeaderRequest
        {
            MailClass = UnsubscribeMailClass.Marketing,
            EndpointUri = new Uri("https://api.mailer.invalid/v1/unsubscribe?channel=email"),
            SignedToken = token
        });

        Assert.True(applied.IsIncluded);
        Assert.Single(message.Headers, h => h.Id == HeaderId.ListUnsubscribe);
        Assert.Single(message.Headers, h => h.Id == HeaderId.ListUnsubscribePost);
        Assert.Equal(
            $"<https://api.mailer.invalid/v1/unsubscribe?channel=email&token={Uri.EscapeDataString(token)}>",
            message.Headers[HeaderId.ListUnsubscribe]);
        Assert.Equal("List-Unsubscribe=One-Click", message.Headers[HeaderId.ListUnsubscribePost]);

        using var buffer = new MemoryStream();
        message.WriteTo(buffer);
        buffer.Position = 0;
        using MimeMessage reparsed = MimeMessage.Load(buffer);
        Assert.Equal(applied.ListUnsubscribe, reparsed.Headers[HeaderId.ListUnsubscribe]);
        Assert.Equal("List-Unsubscribe=One-Click", reparsed.Headers[HeaderId.ListUnsubscribePost]);
    }

    [Fact]
    public void Transactional_Mail_Never_Emits_Or_Modifies_Unsubscribe_Headers()
    {
        var composer = new UnsubscribeHeaderComposer();
        using MimeMessage message = CreateSampleMessage();
        int initialHeaderCount = message.Headers.Count;

        ComposedUnsubscribeHeaders composed = composer.Compose(new UnsubscribeHeaderRequest
        {
            MailClass = UnsubscribeMailClass.Transactional,
            EndpointUri = DefaultEndpoint,
            SignedToken = "ignored-token"
        });

        Assert.False(composed.IsIncluded);
        Assert.Null(composed.ListUnsubscribe);
        Assert.Null(composed.ListUnsubscribePost);
        Assert.Null(composed.UnsubscribeUri);

        ComposedUnsubscribeHeaders applied = composer.ApplyTo(message, new UnsubscribeHeaderRequest
        {
            MailClass = UnsubscribeMailClass.Transactional
        });

        Assert.False(applied.IsIncluded);
        Assert.Equal(initialHeaderCount, message.Headers.Count);
        Assert.False(message.Headers.Contains(HeaderId.ListUnsubscribe));
        Assert.False(message.Headers.Contains(HeaderId.ListUnsubscribePost));
    }

    [Theory]
    [InlineData("http://api.mailer.invalid/v1/unsubscribe")]
    [InlineData("mailto:unsubscribe@mailer.invalid")]
    [InlineData("https://user:pass@api.mailer.invalid/v1/unsubscribe")]
    [InlineData("https://api.mailer.invalid/v1/unsubscribe#frag")]
    [InlineData("https://api.mailer.invalid/v1/unsubscribe?token=preexisting")]
    public void Marketing_Rejects_NonHttps_Or_Unsafe_Endpoint_Uris(string uriText)
    {
        var composer = new UnsubscribeHeaderComposer();
        var request = new UnsubscribeHeaderRequest
        {
            MailClass = UnsubscribeMailClass.Marketing,
            EndpointUri = new Uri(uriText),
            SignedToken = "valid-opaque-token"
        };

        Assert.Throws<ArgumentException>(() => composer.Compose(request));
    }

    [Fact]
    public void Marketing_Rejects_Relative_Or_Missing_Endpoint_Uri()
    {
        var composer = new UnsubscribeHeaderComposer();

        Assert.Throws<ArgumentException>(() => composer.Compose(new UnsubscribeHeaderRequest
        {
            MailClass = UnsubscribeMailClass.Marketing,
            EndpointUri = null,
            SignedToken = "valid-opaque-token"
        }));

        Assert.Throws<ArgumentException>(() => composer.Compose(new UnsubscribeHeaderRequest
        {
            MailClass = UnsubscribeMailClass.Marketing,
            EndpointUri = new Uri("/v1/unsubscribe", UriKind.Relative),
            SignedToken = "valid-opaque-token"
        }));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("bad\r\ntoken")]
    [InlineData("bad token")]
    [InlineData("bad<token>")]
    public void Marketing_Rejects_Missing_Or_Unsafe_Signed_Tokens(string? token)
    {
        var composer = new UnsubscribeHeaderComposer();
        var request = new UnsubscribeHeaderRequest
        {
            MailClass = UnsubscribeMailClass.Marketing,
            EndpointUri = DefaultEndpoint,
            SignedToken = token
        };

        Assert.Throws<ArgumentException>(() => composer.Compose(request));
    }
}
