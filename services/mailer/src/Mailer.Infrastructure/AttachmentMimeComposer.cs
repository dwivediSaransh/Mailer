using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Intake;
using Mailer.Ports;
using MimeKit;

namespace Mailer.Infrastructure;

/// <summary>
/// Input metadata for one private attachment reference to be validated and composed into MIME.
/// Scan and expiry metadata are evaluated through <see cref="AttachmentPolicy"/>.
/// </summary>
public sealed record AttachmentInput
{
    /// <summary>Opaque private content reference evaluated by <see cref="AttachmentPolicy"/>.</summary>
    public required string? Reference { get; init; }

    /// <summary>Declared media type evaluated against <see cref="AttachmentPolicy.AllowedContentTypes"/>.</summary>
    public required string? ContentType { get; init; }

    /// <summary>Declared decoded attachment size in bytes.</summary>
    public required long SizeBytes { get; init; }

    /// <summary>Reference expiry timestamp evaluated against the composer clock.</summary>
    public required DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>Fixture malware/content scan verdict; only <see cref="AttachmentScanVerdict.Clean"/> is admitted.</summary>
    public required AttachmentScanVerdict? ScanVerdict { get; init; }

    /// <summary>Expected lowercase 64-character SHA-256 hex digest of the decoded attachment bytes.</summary>
    public required string ExpectedSha256Hex { get; init; }

    /// <summary>Safe attachment filename for Content-Disposition.</summary>
    public required string FileName { get; init; }

    /// <summary>Projects the scan, expiry, size, reference and media-type fields into an <see cref="AttachmentCandidate"/>.</summary>
    public AttachmentCandidate ToCandidate() =>
        new(Reference, ContentType, SizeBytes, ExpiresAt, ScanVerdict);
}

/// <summary>
/// Request to compose a canonical MIME message with zero or more private bounded attachments.
/// </summary>
public sealed record AttachmentMimeComposerRequest
{
    /// <summary>Base message headers, single recipient, and plain/HTML body.</summary>
    public required MimeComposerRequest Message { get; init; }

    /// <summary>Ordered list of attachment references (at most <see cref="AttachmentMimeComposer.MaxAttachments"/>).</summary>
    public IReadOnlyList<AttachmentInput> Attachments { get; init; } = Array.Empty<AttachmentInput>();
}

/// <summary>
/// Fail-closed outcome classification for <see cref="AttachmentMimeComposer"/>.
/// </summary>
public enum AttachmentCompositionFailure
{
    None = 0,
    TooManyAttachments = 1,
    PolicyDenied = 2,
    InvalidMetadata = 3,
    TotalDecodedSizeExceeded = 4,
    ContentUnavailable = 5,
    ContentTooLarge = 6,
    ContentIntegrityMismatch = 7,
    EncodedMimeTooLarge = 8,
    InvalidMessage = 9
}

/// <summary>
/// Deterministic result of <see cref="AttachmentMimeComposer.ComposeAsync"/>.
/// Only <see cref="IsSuccess"/> carries a non-null <see cref="Mime"/>.
/// </summary>
public sealed record AttachmentCompositionResult(
    bool IsSuccess,
    AttachmentCompositionFailure Failure,
    AttachmentPolicyDenial PolicyDenial,
    string AuditReason,
    ComposedMime? Mime)
{
    /// <summary>Creates a successful composition result.</summary>
    public static AttachmentCompositionResult Success(ComposedMime mime, int attachmentCount, long totalDecodedBytes) =>
        new(
            IsSuccess: true,
            Failure: AttachmentCompositionFailure.None,
            PolicyDenial: AttachmentPolicyDenial.None,
            AuditReason: $"attachment_mime_composed attachments={attachmentCount} decoded_bytes={totalDecodedBytes} encoded_bytes={mime.ByteLength}",
            Mime: mime);

    /// <summary>Creates a fail-closed composition result carrying no MIME output.</summary>
    public static AttachmentCompositionResult Fail(
        AttachmentCompositionFailure failure,
        string auditReason,
        AttachmentPolicyDenial policyDenial = AttachmentPolicyDenial.None) =>
        new(
            IsSuccess: false,
            Failure: failure,
            PolicyDenial: policyDenial,
            AuditReason: auditReason,
            Mime: null);
}

/// <summary>
/// Isolated infrastructure composer that validates private attachment references via
/// <see cref="AttachmentPolicy"/>, performs bounded integrity-verified reads via
/// <see cref="IContentStore"/>, and renders deterministic MIME using MimeKit.
/// </summary>
public sealed class AttachmentMimeComposer
{
    /// <summary>Maximum number of attachments per composed message.</summary>
    public const int MaxAttachments = 3;

    /// <summary>Maximum total decoded attachment bytes per message: 3 MiB.</summary>
    public const int MaxTotalDecodedBytes = 3 * 1024 * 1024;

    /// <summary>Maximum complete encoded MIME size: 5 MiB.</summary>
    public const int MaxEncodedMimeBytes = 5 * 1024 * 1024;

    private const int MaxFileNameLength = 128;

    private readonly IContentStore _contentStore;
    private readonly TimeProvider _clock;
    private readonly MimeComposer _baseComposer;

    /// <summary>
    /// Creates an attachment MIME composer backed by <paramref name="contentStore"/>.
    /// </summary>
    public AttachmentMimeComposer(IContentStore contentStore, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(contentStore);
        _contentStore = contentStore;
        _clock = clock ?? TimeProvider.System;
        _baseComposer = new MimeComposer(MaxEncodedMimeBytes);
    }

    /// <summary>
    /// Validates all attachment policies, reads bounded verified content from <see cref="IContentStore"/>,
    /// and composes a deterministic MIME message within all decoded and encoded bounds.
    /// </summary>
    public async Task<AttachmentCompositionResult> ComposeAsync(
        AttachmentMimeComposerRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Message);
        cancellationToken.ThrowIfCancellationRequested();

        IReadOnlyList<AttachmentInput> attachments = request.Attachments ?? Array.Empty<AttachmentInput>();
        if (attachments.Count > MaxAttachments)
        {
            return AttachmentCompositionResult.Fail(
                AttachmentCompositionFailure.TooManyAttachments,
                $"attachment_count_exceeds_limit count={attachments.Count} max={MaxAttachments}");
        }

        ComposedMime baseMime;
        try
        {
            baseMime = _baseComposer.Compose(request.Message);
        }
        catch (ArgumentException ex)
        {
            return AttachmentCompositionResult.Fail(
                AttachmentCompositionFailure.InvalidMessage,
                $"attachment_base_message_invalid detail={ex.Message}");
        }

        if (attachments.Count == 0)
        {
            return AttachmentCompositionResult.Success(baseMime, 0, 0);
        }

        var loadedAttachments = new List<LoadedAttachment>(attachments.Count);
        long totalDecodedBytes = 0;

        for (int i = 0; i < attachments.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            AttachmentInput? item = attachments[i];
            if (item is null)
            {
                return AttachmentCompositionResult.Fail(
                    AttachmentCompositionFailure.InvalidMetadata,
                    $"attachment_metadata_null index={i}");
            }

            if (!IsValidFileName(item.FileName))
            {
                return AttachmentCompositionResult.Fail(
                    AttachmentCompositionFailure.InvalidMetadata,
                    $"attachment_filename_invalid index={i}");
            }

            if (!IsSha256Hex(item.ExpectedSha256Hex))
            {
                return AttachmentCompositionResult.Fail(
                    AttachmentCompositionFailure.InvalidMetadata,
                    $"attachment_expected_hash_invalid index={i}");
            }

            AttachmentPolicyDecision decision = AttachmentPolicy.Evaluate(item.ToCandidate(), _clock);
            if (decision.IsDenied)
            {
                return AttachmentCompositionResult.Fail(
                    AttachmentCompositionFailure.PolicyDenied,
                    $"attachment_policy_denied index={i} reason={decision.AuditReason}",
                    decision.Denial);
            }

            long declaredSize = decision.ValidatedSizeBytes!.Value;
            if (totalDecodedBytes + declaredSize > MaxTotalDecodedBytes)
            {
                return AttachmentCompositionResult.Fail(
                    AttachmentCompositionFailure.TotalDecodedSizeExceeded,
                    $"attachment_total_decoded_exceeds_limit total={totalDecodedBytes + declaredSize} max={MaxTotalDecodedBytes}");
            }

            ContentSizeLimit readLimit = ContentSizeLimit.Create(checked((int)declaredSize));
            ContentReadResult readResult = await _contentStore
                .ReadAsync(decision.ValidatedReference!, readLimit, item.ExpectedSha256Hex, cancellationToken)
                .ConfigureAwait(false);

            using Stream? contentStream = readResult.Content;

            if (!readResult.IsRead)
            {
                return MapStoreFailure(i, readResult.Status);
            }

            if (contentStream is null || readResult.Length != declaredSize)
            {
                return AttachmentCompositionResult.Fail(
                    AttachmentCompositionFailure.ContentIntegrityMismatch,
                    $"attachment_read_length_mismatch index={i} expected={declaredSize} actual={readResult.Length}");
            }

            byte[]? decodedBytes = await ReadBoundedExactAsync(contentStream, readLimit.MaxBytes, cancellationToken)
                .ConfigureAwait(false);
            if (decodedBytes is null)
            {
                return AttachmentCompositionResult.Fail(
                    AttachmentCompositionFailure.ContentTooLarge,
                    $"attachment_stream_exceeds_limit index={i} max={readLimit.MaxBytes}");
            }

            if (decodedBytes.Length != declaredSize)
            {
                return AttachmentCompositionResult.Fail(
                    AttachmentCompositionFailure.ContentIntegrityMismatch,
                    $"attachment_stream_length_mismatch index={i} expected={declaredSize} actual={decodedBytes.Length}");
            }

            string actualHash = Convert.ToHexString(SHA256.HashData(decodedBytes)).ToLowerInvariant();
            if (!string.Equals(actualHash, item.ExpectedSha256Hex, StringComparison.Ordinal) ||
                !string.Equals(actualHash, readResult.ContentHash, StringComparison.Ordinal))
            {
                return AttachmentCompositionResult.Fail(
                    AttachmentCompositionFailure.ContentIntegrityMismatch,
                    $"attachment_hash_mismatch index={i}");
            }

            totalDecodedBytes += decodedBytes.Length;
            if (totalDecodedBytes > MaxTotalDecodedBytes)
            {
                return AttachmentCompositionResult.Fail(
                    AttachmentCompositionFailure.TotalDecodedSizeExceeded,
                    $"attachment_total_decoded_exceeds_limit total={totalDecodedBytes} max={MaxTotalDecodedBytes}");
            }

            loadedAttachments.Add(new LoadedAttachment(
                item.FileName,
                decision.NormalizedContentType!,
                actualHash,
                decodedBytes));
        }

        byte[] composedBytes = RenderWithAttachments(baseMime, loadedAttachments);
        if (composedBytes.Length > MaxEncodedMimeBytes)
        {
            return AttachmentCompositionResult.Fail(
                AttachmentCompositionFailure.EncodedMimeTooLarge,
                $"attachment_encoded_mime_exceeds_limit size={composedBytes.Length} max={MaxEncodedMimeBytes}");
        }

        var composedMime = new ComposedMime
        {
            Bytes = composedBytes,
            ContentHash = Convert.ToHexString(SHA256.HashData(composedBytes)).ToLowerInvariant(),
            EnvelopeFrom = baseMime.EnvelopeFrom,
        };

        return AttachmentCompositionResult.Success(composedMime, loadedAttachments.Count, totalDecodedBytes);
    }

    private static AttachmentCompositionResult MapStoreFailure(int index, ContentReadStatus status) =>
        status switch
        {
            ContentReadStatus.NotFound or ContentReadStatus.Rejected =>
                AttachmentCompositionResult.Fail(
                    AttachmentCompositionFailure.ContentUnavailable,
                    $"attachment_content_unavailable index={index} status={status}"),
            ContentReadStatus.TooLarge =>
                AttachmentCompositionResult.Fail(
                    AttachmentCompositionFailure.ContentTooLarge,
                    $"attachment_content_too_large index={index}"),
            ContentReadStatus.HashMismatch =>
                AttachmentCompositionResult.Fail(
                    AttachmentCompositionFailure.ContentIntegrityMismatch,
                    $"attachment_content_hash_mismatch index={index}"),
            _ =>
                AttachmentCompositionResult.Fail(
                    AttachmentCompositionFailure.ContentUnavailable,
                    $"attachment_content_failed index={index} status={status}")
        };

    private static async Task<byte[]?> ReadBoundedExactAsync(
        Stream stream,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream(Math.Min(maxBytes, 65536));
        byte[] chunk = new byte[Math.Min(8192, maxBytes + 1)];
        int totalRead = 0;

        while (true)
        {
            int toRead = Math.Min(chunk.Length, (maxBytes + 1) - totalRead);
            if (toRead <= 0)
            {
                return null;
            }

            int read = await stream.ReadAsync(chunk.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
            if (totalRead > maxBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static byte[] RenderWithAttachments(
        ComposedMime baseMime,
        IReadOnlyList<LoadedAttachment> attachments)
    {
        using var sourceStream = new MemoryStream(baseMime.Bytes, writable: false);
        using MimeMessage message = MimeMessage.Load(sourceStream);

        var mixed = new Multipart("mixed")
        {
            Boundary = CreateMixedBoundary(baseMime.ContentHash, attachments)
        };

        if (message.Body is not null)
        {
            mixed.Add(message.Body);
        }

        foreach (LoadedAttachment attachment in attachments)
        {
            ContentType mediaType = ContentType.Parse(attachment.ContentType);
            var part = new MimePart(mediaType)
            {
                Content = new MimeContent(new MemoryStream(attachment.Bytes, writable: false), ContentEncoding.Default),
                ContentDisposition = new ContentDisposition(ContentDisposition.Attachment)
                {
                    FileName = attachment.FileName
                },
                ContentTransferEncoding = ContentEncoding.Base64,
                FileName = attachment.FileName
            };
            mixed.Add(part);
        }

        message.Body = mixed;

        using var output = new MemoryStream();
        FormatOptions formatOptions = FormatOptions.Default.Clone();
        formatOptions.NewLineFormat = NewLineFormat.Dos;
        message.WriteTo(formatOptions, output);
        return output.ToArray();
    }

    private static string CreateMixedBoundary(
        string baseContentHash,
        IReadOnlyList<LoadedAttachment> attachments)
    {
        var payload = new StringBuilder();
        payload.Append(baseContentHash).Append(';');
        foreach (LoadedAttachment attachment in attachments)
        {
            payload
                .Append(attachment.FileName.Length).Append(':').Append(attachment.FileName).Append(';')
                .Append(attachment.ContentType).Append(';')
                .Append(attachment.Sha256Hex).Append(';')
                .Append(attachment.Bytes.Length.ToString(CultureInfo.InvariantCulture)).Append(';');
        }

        string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload.ToString())));
        return "mlr-mix-" + digest[..28].ToLowerInvariant();
    }

    private static bool IsValidFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) ||
            fileName.Length > MaxFileNameLength ||
            !string.Equals(fileName, fileName.Trim(), StringComparison.Ordinal))
        {
            return false;
        }

        if (fileName.Contains('/') ||
            fileName.Contains('\\') ||
            fileName.Contains("..", StringComparison.Ordinal) ||
            fileName.Contains('"') ||
            fileName.Contains(';'))
        {
            return false;
        }

        foreach (char c in fileName)
        {
            if (char.IsControl(c))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsSha256Hex(string? value)
    {
        if (value is null || value.Length != 64)
        {
            return false;
        }

        foreach (char c in value)
        {
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
            {
                return false;
            }
        }

        return true;
    }

    private sealed record LoadedAttachment(
        string FileName,
        string ContentType,
        string Sha256Hex,
        byte[] Bytes);
}
