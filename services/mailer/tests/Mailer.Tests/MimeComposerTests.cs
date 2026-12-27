using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Mailer.Infrastructure;
using Mailer.Ports;
using MimeKit;
using Xunit;

namespace Mailer.Tests;

public sealed class MimeComposerTests
{
    private const string From = "sender@example.com";
    private const string To = "recipient@example.com";
    private const string EnvelopeFrom = "bounce@route.example";
    private const string FixedMessageId = "msg-1@example.com";
    private static readonly DateTimeOffset FixedDate = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    private static MimeComposerRequest Request(
        string? replyTo = null,
        string? messageId = null,
        IEnumerable<string>? bcc = null,
        string subject = "Hello",
        string plain = "Plain body",
        string html = "<p>Html body</p>",
        string from = From,
        string to = To,
        string envelopeFrom = EnvelopeFrom,
        DateTimeOffset? date = null,
        UnsubscribeHeaderRequest? unsubscribe = null) =>
        new()
        {
            From = from,
            ReplyTo = replyTo,
            EnvelopeFrom = envelopeFrom,
            To = to,
            Subject = subject,
            PlainText = plain,
            HtmlText = html,
            MessageId = messageId ?? FixedMessageId,
            Date = date ?? FixedDate,
            Bcc = bcc is null ? Array.Empty<string>() : bcc.ToArray(),
            Unsubscribe = unsubscribe,
        };

    private static ComposedMime Compose(
        string? replyTo = null,
        string? messageId = null,
        IEnumerable<string>? bcc = null,
        string subject = "Hello",
        string plain = "Plain body",
        string html = "<p>Html body</p>",
        string from = From,
        string to = To,
        string envelopeFrom = EnvelopeFrom,
        DateTimeOffset? date = null,
        UnsubscribeHeaderRequest? unsubscribe = null) =>
        new MimeComposer().Compose(
            Request(replyTo, messageId, bcc, subject, plain, html, from, to, envelopeFrom, date, unsubscribe));

    private static MimeMessage Parse(ComposedMime mime)
    {
        using var stream = new System.IO.MemoryStream(mime.Bytes);
        return MimeMessage.Load(stream)
            ?? throw new InvalidOperationException("MIME parsing returned no message.");
    }

    private static Multipart Alternative(MimeMessage message)
    {
        Multipart? multipart = message.Body as Multipart;
        Assert.NotNull(multipart);
        return multipart;
    }

    [Fact]
    public void Compose_Emits_Text_And_Html_Multipart_Alternative_With_Single_Recipient()
    {
        ComposedMime mime = Compose();
        using MimeMessage message = Parse(mime);

        Multipart alternative = Alternative(message);
        Assert.Equal("multipart/alternative", alternative.ContentType.MimeType);
        Assert.Equal(2, alternative.Count);

        var plain = Assert.IsType<TextPart>(alternative[0]);
        var html = Assert.IsType<TextPart>(alternative[1]);
        Assert.Equal("text/plain", plain.ContentType.MimeType);
        Assert.Equal("text/html", html.ContentType.MimeType);
        Assert.Equal("Plain body", plain.Text);
        Assert.Equal("<p>Html body</p>", html.Text);

        Assert.Equal(From, Assert.IsType<MailboxAddress>(message.From[0]).Address);
        Assert.Single(message.To);
        Assert.Equal(To, Assert.IsType<MailboxAddress>(message.To[0]).Address);
        Assert.Empty(message.Cc);
        Assert.Empty(message.Bcc);
        Assert.DoesNotContain(
            message.Headers,
            header => header.Field.Equals("Bcc", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(
            message.Headers,
            header => header.Field.Equals("Cc", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Unicode_Subject_And_Bodies_Round_Trip()
    {
        string subject = "Héllo — 世界 🚀";
        string plain = "Café — naïve 世界 🚀";
        string html = "<p>Héllo <strong>世界</strong> 🚀</p>";

        ComposedMime mime = Compose(subject: subject, plain: plain, html: html);
        using MimeMessage message = Parse(mime);

        Assert.Equal(subject, message.Subject);
        Multipart alternative = Alternative(message);
        Assert.Equal(plain, Assert.IsType<TextPart>(alternative[0]).Text);
        Assert.Equal(html, Assert.IsType<TextPart>(alternative[1]).Text);
    }

    [Fact]
    public void Unicode_Body_Declares_Utf8_Charset()
    {
        ComposedMime mime = Compose(plain: "Café 世界 🚀", html: "<p>Café 世界 🚀</p>");
        using MimeMessage message = Parse(mime);

        var plain = Assert.IsType<TextPart>(Alternative(message)[0]);
        Assert.Equal("utf-8", plain.ContentType.Parameters["charset"]);
        Assert.Contains(Encoding.UTF8.GetBytes("世界"), mime.Bytes);
    }

    [Theory]
    [InlineData("From")]
    [InlineData("To")]
    [InlineData("EnvelopeFrom")]
    [InlineData("ReplyTo")]
    [InlineData("Subject")]
    public void CrLf_In_A_Header_Is_Rejected(string header)
    {
        string injected = "safe@example.com\r\nX-Injected: yes";

        var request = header switch
        {
            "From" => Request(from: injected),
            "To" => Request(to: injected),
            "EnvelopeFrom" => Request(envelopeFrom: injected),
            "ReplyTo" => Request(replyTo: injected),
            _ => Request(subject: injected),
        };

        Assert.Throws<ArgumentException>(() => new MimeComposer().Compose(request));
    }

    [Theory]
    [InlineData("From")]
    [InlineData("To")]
    [InlineData("EnvelopeFrom")]
    [InlineData("ReplyTo")]
    [InlineData("Subject")]
    public void Lone_Lf_Or_Cr_In_A_Header_Is_Rejected(string header)
    {
        string injected = "safe@example.com\nX-Injected: yes";

        var request = header switch
        {
            "From" => Request(from: injected),
            "To" => Request(to: injected),
            "EnvelopeFrom" => Request(envelopeFrom: injected),
            "ReplyTo" => Request(replyTo: injected),
            _ => Request(subject: injected),
        };

        Assert.Throws<ArgumentException>(() => new MimeComposer().Compose(request));
    }

    [Fact]
    public void Header_Injection_Block_Does_Not_Produce_A_Message()
    {
        Assert.Throws<ArgumentException>(() => Compose(subject: "Hello\r\nBcc: victim@example.com"));
        Assert.Throws<ArgumentException>(() => Compose(from: "sender@example.com\r\nBcc: victim@example.com"));
        Assert.Throws<ArgumentException>(() => Compose(to: "recipient@example.com\r\nBcc: victim@example.com"));
    }

    [Theory]
    [InlineData("hidden@example.com")]
    [InlineData("")]
    [InlineData("   ")]
    public void Bcc_Is_Rejected_And_Never_Emitted(string bcc)
    {
        Assert.Throws<ArgumentException>(() => Compose(bcc: new[] { bcc }));

        using MimeMessage message = Parse(Compose());
        Assert.Empty(message.Bcc);
        Assert.DoesNotContain(
            message.Headers,
            header => header.Field.Equals("Bcc", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Identical_Inputs_Produce_Deterministic_Bytes_And_Hash()
    {
        ComposedMime first = Compose();
        ComposedMime second = Compose();

        Assert.Equal(first.Bytes, second.Bytes);
        Assert.Equal(first.ContentHash, second.ContentHash);
        Assert.Equal(first.ByteLength, second.ByteLength);
    }

    [Fact]
    public void ContentHash_Is_Lowercase_Sha256_Of_The_Exact_Bytes()
    {
        ComposedMime mime = Compose();
        string expected = Convert.ToHexString(SHA256.HashData(mime.Bytes)).ToLowerInvariant();

        Assert.Matches("^[0-9a-f]{64}$", mime.ContentHash);
        Assert.Equal(expected, mime.ContentHash);
        Assert.Equal(mime.Bytes.Length, mime.ByteLength);
    }

    [Fact]
    public void Changing_Subject_Changes_Bytes_And_Hash()
    {
        ComposedMime original = Compose();
        ComposedMime changed = Compose(subject: "Hello, changed");

        Assert.NotEqual(original.Bytes, changed.Bytes);
        Assert.NotEqual(original.ContentHash, changed.ContentHash);
    }

    [Fact]
    public void EnvelopeFrom_Stays_Separate_From_The_Logical_Sender()
    {
        ComposedMime routeA = Compose(envelopeFrom: "bounce@route-a.example");
        ComposedMime routeB = Compose(envelopeFrom: "bounce@route-b.example");

        // The route path is envelope metadata only: it must not change the rendered message.
        Assert.Equal(routeA.Bytes, routeB.Bytes);
        Assert.Equal(routeA.ContentHash, routeB.ContentHash);
        Assert.Equal("bounce@route-a.example", routeA.EnvelopeFrom);
        Assert.Equal("bounce@route-b.example", routeB.EnvelopeFrom);

        using MimeMessage message = Parse(routeA);
        Assert.Equal(From, Assert.IsType<MailboxAddress>(message.From[0]).Address);
        Assert.DoesNotContain(
            message.Headers,
            header => header.Value.Contains("route-a", StringComparison.OrdinalIgnoreCase)
                      || header.Value.Contains("route-b", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ReplyTo_Is_Included_When_Provided_And_Omitted_Otherwise()
    {
        using MimeMessage withReply = Parse(Compose(replyTo: "team@example.com"));
        Assert.Single(withReply.ReplyTo);
        Assert.Equal("team@example.com", Assert.IsType<MailboxAddress>(withReply.ReplyTo[0]).Address);

        using MimeMessage withoutReply = Parse(Compose());
        Assert.Empty(withoutReply.ReplyTo);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a b@example.com")]
    [InlineData("a,b@example.com")]
    [InlineData("a;b@example.com")]
    [InlineData("<a@example.com>")]
    [InlineData("a@example.com\r\nX-Injected: yes")]
    [InlineData("a@example.com\nX-Injected: yes")]
    public void Invalid_Addresses_Are_Rejected(string address)
    {
        Assert.Throws<ArgumentException>(() => Compose(from: address));
        Assert.Throws<ArgumentException>(() => Compose(to: address));
        Assert.Throws<ArgumentException>(() => Compose(envelopeFrom: address));
    }

    [Fact]
    public void Blank_Bodies_Are_Rejected()
    {
        Assert.Throws<ArgumentException>(() => Compose(plain: "", html: ""));
        Assert.Throws<ArgumentException>(() => Compose(plain: "   ", html: "\n\t"));
    }

    [Fact]
    public void Rendered_Size_Bound_Is_Enforced()
    {
        Assert.Equal(TransportSubmission.MaxMimeBytes, MimeComposer.MaxMimeBytes);

        var smallBound = new MimeComposer(maxMimeBytes: 16384);
        Assert.NotNull(smallBound.Compose(Request(plain: "small", html: "<p>small</p>")).Bytes);

        var oversized = new string('a', 12000);
        Assert.Throws<ArgumentException>(
            () => new MimeComposer(maxMimeBytes: 16384).Compose(Request(plain: oversized, html: "")));
    }

    [Fact]
    public void Body_Line_Endings_Are_Normalized_To_Crlf()
    {
        ComposedMime mime = Compose(plain: "line1\nline2\r\nline3", html: "<p>line1\nline2</p>");
        string raw = Encoding.UTF8.GetString(mime.Bytes);

        Assert.Contains("line1\r\nline2\r\nline3", raw);
        Assert.DoesNotContain("line1\nline2", raw);
        Assert.DoesNotContain("\n", raw.Replace("\r\n", string.Empty, StringComparison.Ordinal));
    }

    [Fact]
    public void Output_Uses_The_Supplied_Date_And_MessageId()
    {
        using MimeMessage message = Parse(Compose());

        Assert.Equal(FixedDate, message.Date);
        Assert.Contains(
            message.Headers,
            header => header.Field.Equals("Message-ID", StringComparison.OrdinalIgnoreCase)
                      && header.Value.Contains("msg-1@example.com", StringComparison.Ordinal));
        Assert.DoesNotContain(
            message.Headers,
            header => header.Field.Equals("Message-ID", StringComparison.OrdinalIgnoreCase)
                      && header.Value.Contains("desktop-", StringComparison.Ordinal));
    }

    [Fact]
    public void Different_Date_Changes_Bytes_And_Hash()
    {
        ComposedMime earlier = Compose(date: FixedDate.AddDays(-1));
        ComposedMime later = Compose(date: FixedDate);

        Assert.NotEqual(earlier.Bytes, later.Bytes);
        Assert.NotEqual(earlier.ContentHash, later.ContentHash);
    }

    [Fact]
    public void Same_Stables_Produce_Identical_Bytes_And_Boundary()
    {
        ComposedMime first = Compose();
        ComposedMime second = Compose();

        using MimeMessage message = Parse(first);
        Assert.Equal(
            Alternative(message).Boundary,
            Alternative(Parse(second)).Boundary);
        Assert.Equal(first.ContentHash, second.ContentHash);
    }

    [Fact]
    public void Marketing_Unsubscribe_Emits_Serialized_Rfc8058_Header_Pair()
    {
        var unsubscribe = new UnsubscribeHeaderRequest
        {
            MailClass = UnsubscribeMailClass.Marketing,
            EndpointUri = new Uri("https://api.mailer.invalid/v1/unsubscribe?channel=email"),
            SignedToken = "opaque-signed-token.v1",
        };

        ComposedMime mime = Compose(unsubscribe: unsubscribe);
        string raw = Encoding.UTF8.GetString(mime.Bytes);

        // Unfold RFC 5322 continuation lines before checking the serialized header wire format.
        string unfolded = raw.Replace("\r\n\t", string.Empty, StringComparison.Ordinal)
                             .Replace("\r\n ", " ", StringComparison.Ordinal);

        Assert.Contains(
            "List-Unsubscribe: <https://api.mailer.invalid/v1/unsubscribe?channel=email&token=opaque-signed-token.v1>\r\n",
            unfolded,
            StringComparison.Ordinal);
        Assert.Contains(
            "List-Unsubscribe-Post: List-Unsubscribe=One-Click\r\n",
            raw,
            StringComparison.Ordinal);

        using MimeMessage message = Parse(mime);
        Assert.Equal(
            "<https://api.mailer.invalid/v1/unsubscribe?channel=email&token=opaque-signed-token.v1>",
            message.Headers[HeaderId.ListUnsubscribe]);
        Assert.Equal("List-Unsubscribe=One-Click", message.Headers[HeaderId.ListUnsubscribePost]);
    }

    [Fact]
    public void Marketing_Unsubscribe_Produces_Deterministic_Bytes_And_Hash()
    {
        var unsubscribe = new UnsubscribeHeaderRequest
        {
            MailClass = UnsubscribeMailClass.Marketing,
            EndpointUri = new Uri("https://api.mailer.invalid/v1/unsubscribe"),
            SignedToken = "deterministic-token.v1",
        };

        ComposedMime first = Compose(unsubscribe: unsubscribe);
        ComposedMime second = Compose(unsubscribe: unsubscribe);

        Assert.Equal(first.Bytes, second.Bytes);
        Assert.Equal(first.ContentHash, second.ContentHash);
        Assert.Equal(first.ByteLength, second.ByteLength);
    }

    [Fact]
    public void Transactional_Or_Omitted_Unsubscribe_Leaves_Default_Output_Unchanged()
    {
        ComposedMime baseline = Compose();
        ComposedMime transactional = Compose(unsubscribe: new UnsubscribeHeaderRequest
        {
            MailClass = UnsubscribeMailClass.Transactional,
            EndpointUri = new Uri("https://api.mailer.invalid/v1/unsubscribe"),
            SignedToken = "ignored-token",
        });

        Assert.Equal(baseline.Bytes, transactional.Bytes);
        Assert.Equal(baseline.ContentHash, transactional.ContentHash);

        using MimeMessage message = Parse(transactional);
        Assert.False(message.Headers.Contains(HeaderId.ListUnsubscribe));
        Assert.False(message.Headers.Contains(HeaderId.ListUnsubscribePost));
    }

    [Theory]
    [InlineData("http://api.mailer.invalid/v1/unsubscribe", "valid-token")]
    [InlineData("https://api.mailer.invalid/v1/unsubscribe?token=preexisting", "valid-token")]
    [InlineData("https://api.mailer.invalid/v1/unsubscribe#frag", "valid-token")]
    [InlineData("https://api.mailer.invalid/v1/unsubscribe", "bad\r\ntoken")]
    [InlineData("https://api.mailer.invalid/v1/unsubscribe", "bad<token>")]
    [InlineData("https://api.mailer.invalid/v1/unsubscribe", "")]
    [InlineData(null, "valid-token")]
    public void Marketing_Unsubscribe_Rejects_Unsafe_Headers_And_Invalid_Requests(
        string? endpointUri,
        string token)
    {
        var request = Request(unsubscribe: new UnsubscribeHeaderRequest
        {
            MailClass = UnsubscribeMailClass.Marketing,
            EndpointUri = endpointUri is null ? null : new Uri(endpointUri),
            SignedToken = token,
        });

        Assert.Throws<ArgumentException>(() => new MimeComposer().Compose(request));
    }
}