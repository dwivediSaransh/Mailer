using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Mailer.Ports;
using MimeKit;

namespace Mailer.Infrastructure;

/// <summary>
/// Stable inputs for <see cref="MimeComposer"/>. The logical sender and the route-specific
/// envelope sender are separate fields: <see cref="From"/>/<see cref="ReplyTo"/> become message
/// headers while <see cref="EnvelopeFrom"/> is recorded on the result and never written into the
/// message. One recipient is the whole contract; a list, display name or BCC is rejected.
/// </summary>
public sealed record MimeComposerRequest
{
    /// <summary>Logical sender address placed in the From header; must be one bare address.</summary>
    public required string From { get; init; }

    /// <summary>Optional logical reply-to address placed in the Reply-To header.</summary>
    public string? ReplyTo { get; init; }

    /// <summary>Route-specific MAIL FROM path. It is envelope metadata and never a message header.</summary>
    public required string EnvelopeFrom { get; init; }

    /// <summary>Single recipient address placed in the To header.</summary>
    public required string To { get; init; }

    /// <summary>Approved subject; CR/LF and other controls are rejected to prevent header injection.</summary>
    public required string Subject { get; init; }

    /// <summary>Plain-text body. At least one of <see cref="PlainText"/>/<see cref="HtmlText"/> must be non-blank.</summary>
    public required string PlainText { get; init; }

    /// <summary>HTML body. At least one of <see cref="PlainText"/>/<see cref="HtmlText"/> must be non-blank.</summary>
    public required string HtmlText { get; init; }

    /// <summary>Stable message timestamp supplied by the caller; required so the renderer never stamps wall-clock time.</summary>
    public required DateTimeOffset Date { get; init; }

    /// <summary>Stable server-owned Message-ID value (without angle brackets) supplied by the caller.</summary>
    public required string MessageId { get; init; }

    /// <summary>
    /// BCC recipients. The canonical envelope has exactly one recipient, so any BCC is rejected
    /// rather than silently dropped; the composer never emits a Bcc header.
    /// </summary>
    public IReadOnlyList<string> Bcc { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Optional RFC 8058 unsubscribe classification and endpoint/token inputs.
    /// When null or <see cref="UnsubscribeMailClass.Transactional"/>, no unsubscribe headers are emitted.
    /// </summary>
    public UnsubscribeHeaderRequest? Unsubscribe { get; init; }
}

/// <summary>
/// The rendered immutable MIME message and its stable digest. <see cref="Bytes"/> is the exact
/// byte sequence handed to a transport adapter; <see cref="ContentHash"/> is lowercase hexadecimal
/// SHA-256 over those bytes and is stable for identical inputs.
/// </summary>
public sealed record ComposedMime
{
    /// <summary>The exact MIME octets to submit; never null and never empty.</summary>
    public required byte[] Bytes { get; init; }

    /// <summary>Lowercase hexadecimal SHA-256 of <see cref="Bytes"/>.</summary>
    public required string ContentHash { get; init; }

    /// <summary>The route-specific envelope sender from the request, for adapter/evidence use.</summary>
    public required string EnvelopeFrom { get; init; }

    /// <summary>Number of rendered MIME bytes.</summary>
    public int ByteLength => Bytes.Length;
}

/// <summary>
/// Composes one canonical MIME message with MimeKit in the infrastructure layer.
///
/// Rules:
/// - Exactly one To and one logical From; an optional Reply-To; no Cc/Bcc headers are ever emitted.
/// - BCC input is rejected outright (never dropped silently) because the envelope is single-recipient.
/// - CR, LF and other control characters in every header are rejected, so a value cannot inject a
///   header or split the address; addresses must be one bare address (no list/display syntax).
/// - Both body forms are emitted as a deterministic multipart/alternative (text/plain first,
///   text/html second) with a content-derived boundary. The caller supplies the stable Date and
///   Message-ID; MimeKit's automatic wall-clock Date and machine-derived Message-ID are never used,
///   so identical inputs produce identical bytes and the same SHA-256 hash.
/// - Body line endings are normalized to CRLF; the total rendered size is bounded by the transport
///   submission bound (default 25 MiB) before and after composition.
/// - MimeKit is the only MIME implementation; this class performs no I/O, DNS or provider calls.
/// </summary>
public sealed class MimeComposer
{
    /// <summary>Upper bound for rendered MIME bytes; shared with <see cref="TransportSubmission"/>.</summary>
    public const int MaxMimeBytes = TransportSubmission.MaxMimeBytes;

    /// <summary>Maximum bare address length, matching the domain's canonical recipient bound.</summary>
    private const int MaxAddressLength = 254;

    // Headroom for headers, boundaries and MIME framing around the raw UTF-8 body bytes.
    private const int OverheadAllowance = 8192;

    private static readonly UnsubscribeHeaderComposer UnsubscribeComposer = new();

    private readonly int _maxMimeBytes;

    /// <summary>Creates a composer using the transport submission bound.</summary>
    public MimeComposer()
        : this(MaxMimeBytes)
    {
    }

    /// <summary>
    /// Creates a composer with an explicit rendered-size bound (tests use a small bound).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxMimeBytes"/> is not positive.</exception>
    public MimeComposer(int maxMimeBytes)
    {
        if (maxMimeBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxMimeBytes),
                maxMimeBytes,
                "The rendered MIME bound must be positive.");
        }

        _maxMimeBytes = maxMimeBytes;
    }

    /// <summary>
    /// Composes and bounds one immutable MIME message.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// An address/header is blank, malformed, contains CR/LF/control characters or list/display
    /// syntax; BCC is non-empty; both bodies are blank; or the rendered size exceeds the bound.
    /// </exception>
    public ComposedMime Compose(MimeComposerRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        ValidateAddress("From", request.From);
        ValidateAddress("To", request.To);
        ValidateAddress("EnvelopeFrom", request.EnvelopeFrom);
        if (request.ReplyTo is not null)
        {
            ValidateAddress("ReplyTo", request.ReplyTo);
        }

        ValidateHeader("Subject", request.Subject);
        ValidateHeader("MessageId", request.MessageId);
        if (request.MessageId.Length == 0)
        {
            throw new ArgumentException("MessageId must not be empty.", nameof(request));
        }

        if (request.MessageId.Contains('<') || request.MessageId.Contains('>'))
        {
            throw new ArgumentException("MessageId must not contain angle brackets.", nameof(request));
        }

        if (request.Bcc.Count > 0)
        {
            throw new ArgumentException(
                "BCC recipients are not permitted: the canonical envelope carries exactly one recipient.",
                nameof(request.Bcc));
        }

        if (string.IsNullOrWhiteSpace(request.PlainText) && string.IsNullOrWhiteSpace(request.HtmlText))
        {
            throw new ArgumentException("At least one of PlainText or HtmlText must contain content.", nameof(request));
        }

        // Fail fast before allocating MIME for an oversized body.
        long rawBodyBytes = Encoding.UTF8.GetByteCount(request.PlainText)
            + Encoding.UTF8.GetByteCount(request.HtmlText);
        if (rawBodyBytes + OverheadAllowance > _maxMimeBytes)
        {
            throw new ArgumentException(
                $"Rendered MIME would exceed the {_maxMimeBytes}-byte bound.",
                nameof(request));
        }

        MimeMessage message = Build(request);
        using var buffer = new MemoryStream();
        // MIME wire bytes must use CRLF regardless of the host OS. Clone the
        // options so this operation does not mutate MimeKit's shared defaults.
        var formatOptions = FormatOptions.Default.Clone();
        formatOptions.NewLineFormat = NewLineFormat.Dos;
        message.WriteTo(formatOptions, buffer);
        byte[] bytes = buffer.ToArray();

        if (bytes.Length > _maxMimeBytes)
        {
            throw new ArgumentException(
                $"Rendered MIME is {bytes.Length} bytes, exceeding the {_maxMimeBytes}-byte bound.",
                nameof(request));
        }

        return new ComposedMime
        {
            Bytes = bytes,
            ContentHash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            EnvelopeFrom = request.EnvelopeFrom,
        };
    }

    private static MimeMessage Build(MimeComposerRequest request)
    {
        string boundary = CreateBoundary(request);
        var multipart = new Multipart("alternative")
        {
            Boundary = boundary,
        };
        multipart.Add(new TextPart("plain") { Text = NormalizeLineEndings(request.PlainText) });
        multipart.Add(new TextPart("html") { Text = NormalizeLineEndings(request.HtmlText) });

        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(string.Empty, request.From));
        if (request.ReplyTo is not null)
        {
            message.ReplyTo.Add(new MailboxAddress(string.Empty, request.ReplyTo));
        }

        message.To.Add(new MailboxAddress(string.Empty, request.To));
        message.Subject = request.Subject;
        message.Date = request.Date;
        message.MessageId = request.MessageId;

        if (request.Unsubscribe is not null)
        {
            UnsubscribeComposer.ApplyTo(message, request.Unsubscribe);
        }

        message.Body = multipart;
        return message;
    }

    private static string CreateBoundary(MimeComposerRequest request)
    {
        // The boundary is derived from every input that affects the body, so repeated compositions
        // of the same message are byte-identical and different content cannot reuse a boundary.
        var payload = new StringBuilder();
        AppendField(payload, request.From);
        AppendField(payload, request.ReplyTo ?? string.Empty);
        AppendField(payload, request.To);
        AppendField(payload, request.Subject);
        AppendField(payload, request.MessageId);
        AppendField(payload, request.Date.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        AppendField(payload, request.PlainText);
        AppendField(payload, request.HtmlText);

        string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload.ToString())));
        return "mlr-" + digest[..32].ToLowerInvariant();
    }

    private static void AppendField(StringBuilder builder, string value)
    {
        builder.Append(value.Length).Append(':').Append(value).Append(';');
    }

    private static string NormalizeLineEndings(string value)
    {
        if (value.IndexOfAny(['\r', '\n']) < 0)
        {
            return value;
        }

        return value.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "\r\n");
    }

    private static void ValidateHeader(string name, string value)
    {
        if (value is null)
        {
            throw new ArgumentNullException(name);
        }

        foreach (char character in value)
        {
            if (char.IsControl(character))
            {
                throw new ArgumentException(
                    $"{name} must not contain CR, LF or other control characters (header injection).",
                    name);
            }
        }
    }

    private static void ValidateAddress(string name, string value)
    {
        ValidateHeader(name, value);

        if (string.IsNullOrEmpty(value))
        {
            throw new ArgumentException($"{name} must not be empty.", name);
        }

        if (value.Length > MaxAddressLength)
        {
            throw new ArgumentException($"{name} must not exceed {MaxAddressLength} characters.", name);
        }

        if (value.Any(char.IsWhiteSpace))
        {
            throw new ArgumentException($"{name} must be one bare address without whitespace.", name);
        }

        if (value.Any(c => c is ',' or ';' or '<' or '>' or '"' or '\\'))
        {
            throw new ArgumentException(
                $"{name} must be one bare address, not a list or display name.",
                name);
        }

        int at = value.IndexOf('@');
        if (at <= 0 || at != value.LastIndexOf('@'))
        {
            throw new ArgumentException($"{name} must contain exactly one '@'.", name);
        }

        string localPart = value[..at];
        string domain = value[(at + 1)..];

        if (localPart.Length is 0 or > 64 || localPart[0] == '.' || localPart[^1] == '.' || localPart.Contains(".."))
        {
            throw new ArgumentException($"{name} has an invalid local part.", name);
        }

        if (domain.Length == 0)
        {
            throw new ArgumentException($"{name} has an empty domain.", name);
        }

        foreach (string label in domain.Split('.'))
        {
            if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-' ||
                label.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
            {
                throw new ArgumentException($"{name} has an invalid domain label.", name);
            }
        }
    }
}