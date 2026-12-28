using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Intake;
using Mailer.Infrastructure;
using Mailer.Ports;
using MimeKit;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused tests for <see cref="AttachmentMimeComposer"/>: private encrypted references via a
/// fixture-backed <see cref="IContentStore"/>, clean fixture scan evidence, 3-attachment /
/// 3 MiB decoded / 5 MiB encoded bounds, deterministic MIME composition, and fail-closed behavior
/// for expired, oversized, unavailable, or invalid metadata.
/// </summary>
public sealed class AttachmentComposerTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 27, 18, 0, 0, TimeSpan.Zero);

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    /// <summary>
    /// Fixture-backed <see cref="IContentStore"/> that stores encrypted blobs keyed by private
    /// opaque references and decrypts them on bounded read.
    /// </summary>
    private sealed class FixtureEncryptedContentStore : IContentStore
    {
        private readonly byte[] _fixtureKey = SHA256.HashData("mlr-0189-fixture-key"u8);
        private readonly Dictionary<string, EncryptedBlob> _blobs = new(StringComparer.Ordinal);
        private readonly HashSet<string> _rejected = new(StringComparer.Ordinal);

        public string AddEncrypted(string reference, byte[] plaintext)
        {
            byte[] nonce = new byte[12];
            byte[] ciphertext = new byte[plaintext.Length];
            byte[] tag = new byte[16];

            // Deterministic fixture nonce derived from reference so test runs are reproducible.
            byte[] refHash = SHA256.HashData(Encoding.UTF8.GetBytes(reference));
            Array.Copy(refHash, 0, nonce, 0, nonce.Length);

            using (var aes = new AesGcm(_fixtureKey, tag.Length))
            {
                aes.Encrypt(nonce, plaintext, ciphertext, tag);
            }

            _blobs[reference] = new EncryptedBlob(nonce, ciphertext, tag);
            return Convert.ToHexString(SHA256.HashData(plaintext)).ToLowerInvariant();
        }

        public void Reject(string reference) => _rejected.Add(reference);

        public Task<ContentReadResult> ReadAsync(
            ContentReference reference,
            ContentSizeLimit limit,
            string expectedSha256Hex,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(reference);
            ArgumentNullException.ThrowIfNull(expectedSha256Hex);
            cancellationToken.ThrowIfCancellationRequested();

            if (_rejected.Contains(reference.Value))
            {
                return Task.FromResult(ContentReadResult.Rejected());
            }

            if (!_blobs.TryGetValue(reference.Value, out EncryptedBlob? blob))
            {
                return Task.FromResult(ContentReadResult.NotFound());
            }

            if (blob.Ciphertext.Length > limit.MaxBytes)
            {
                return Task.FromResult(ContentReadResult.TooLarge());
            }

            byte[] plaintext = new byte[blob.Ciphertext.Length];
            using (var aes = new AesGcm(_fixtureKey, blob.Tag.Length))
            {
                aes.Decrypt(blob.Nonce, blob.Ciphertext, blob.Tag, plaintext);
            }

            string actualHash = Convert.ToHexString(SHA256.HashData(plaintext)).ToLowerInvariant();
            if (!string.Equals(actualHash, expectedSha256Hex, StringComparison.Ordinal))
            {
                return Task.FromResult(ContentReadResult.HashMismatch());
            }

            return Task.FromResult(
                ContentReadResult.Read(reference, new MemoryStream(plaintext, writable: false), plaintext.Length, actualHash));
        }

        private sealed record EncryptedBlob(byte[] Nonce, byte[] Ciphertext, byte[] Tag);
    }

    private static MimeComposerRequest BaseMessage(
        string plainText = "Hello plain body",
        string htmlText = "<p>Hello html body</p>") =>
        new()
        {
            From = "sender@example.com",
            EnvelopeFrom = "bounce@route.example",
            To = "recipient@example.com",
            Subject = "Private attachment fixture",
            PlainText = plainText,
            HtmlText = htmlText,
            Date = FixedNow,
            MessageId = "mlr-0189-msg-1@example.com",
        };

    private static AttachmentInput ValidAttachment(
        string reference,
        string fileName,
        string contentType,
        byte[] content,
        string sha256Hex,
        DateTimeOffset? expiresAt = null,
        AttachmentScanVerdict? scanVerdict = AttachmentScanVerdict.Clean) =>
        new()
        {
            Reference = reference,
            ContentType = contentType,
            SizeBytes = content.Length,
            ExpiresAt = expiresAt ?? FixedNow.AddMinutes(30),
            ScanVerdict = scanVerdict,
            ExpectedSha256Hex = sha256Hex,
            FileName = fileName,
        };

    [Fact]
    public async Task ComposeAsync_WithThreePrivateEncryptedCleanAttachments_SucceedsDeterministically()
    {
        var store = new FixtureEncryptedContentStore();
        byte[] pdfBytes = "%PDF-1.4\n1 0 obj\n<<>>\nendobj\n"u8.ToArray();
        byte[] pngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00];
        byte[] pdf2Bytes = "%PDF-1.4\n2 0 obj\n<<>>\nendobj\n"u8.ToArray();

        string ref1 = "private:enc:v1:tenant-a/invoice-01.pdf";
        string ref2 = "private:enc:v1:tenant-a/receipt-02.png";
        string ref3 = "private:enc:v1:tenant-a/summary-03.pdf";

        string hash1 = store.AddEncrypted(ref1, pdfBytes);
        string hash2 = store.AddEncrypted(ref2, pngBytes);
        string hash3 = store.AddEncrypted(ref3, pdf2Bytes);

        var composer = new AttachmentMimeComposer(store, new FixedTimeProvider(FixedNow));
        var request = new AttachmentMimeComposerRequest
        {
            Message = BaseMessage(),
            Attachments =
            [
                ValidAttachment(ref1, "invoice-01.pdf", "Application/PDF", pdfBytes, hash1),
                ValidAttachment(ref2, "receipt-02.png", "image/png", pngBytes, hash2),
                ValidAttachment(ref3, "summary-03.pdf", "application/pdf", pdf2Bytes, hash3),
            ],
        };

        AttachmentCompositionResult first = await composer.ComposeAsync(request);
        AttachmentCompositionResult second = await composer.ComposeAsync(request);

        Assert.True(first.IsSuccess);
        Assert.Equal(AttachmentCompositionFailure.None, first.Failure);
        Assert.NotNull(first.Mime);
        Assert.True(second.IsSuccess);
        Assert.NotNull(second.Mime);
        Assert.Equal(first.Mime!.ContentHash, second.Mime!.ContentHash);
        Assert.Equal(first.Mime.Bytes, second.Mime.Bytes);

        using var parsedStream = new MemoryStream(first.Mime.Bytes, writable: false);
        using MimeMessage message = MimeMessage.Load(parsedStream);
        var mixed = Assert.IsType<Multipart>(message.Body);
        Assert.Equal("multipart/mixed", mixed.ContentType.MimeType);
        Assert.Equal(4, mixed.Count);

        var alternative = Assert.IsAssignableFrom<Multipart>(mixed[0]);
        Assert.Equal("multipart/alternative", alternative.ContentType.MimeType);

        var part1 = Assert.IsType<MimePart>(mixed[1]);
        var part2 = Assert.IsType<MimePart>(mixed[2]);
        var part3 = Assert.IsType<MimePart>(mixed[3]);

        Assert.Equal("application/pdf", part1.ContentType.MimeType);
        Assert.Equal("invoice-01.pdf", part1.FileName);
        Assert.Equal("image/png", part2.ContentType.MimeType);
        Assert.Equal("receipt-02.png", part2.FileName);
        Assert.Equal("application/pdf", part3.ContentType.MimeType);
        Assert.Equal("summary-03.pdf", part3.FileName);
    }

    [Fact]
    public async Task ComposeAsync_ThreeOneMibAttachments_WithinDecodedAndEncodedLimits_Succeeds()
    {
        var store = new FixtureEncryptedContentStore();
        var attachments = new List<AttachmentInput>(3);

        // 3 * 1 MiB = 3 MiB decoded; Base64 encoded is ~4.0 MiB (< 5 MiB encoded limit).
        for (int i = 0; i < AttachmentMimeComposer.MaxAttachments; i++)
        {
            byte[] data = new byte[AttachmentPolicy.MaxAttachmentBytes];
            RandomNumberGenerator.Fill(data);
            string reference = $"private:enc:v1:max-fixture/part-{i}.pdf";
            string hash = store.AddEncrypted(reference, data);
            attachments.Add(ValidAttachment(reference, $"part-{i}.pdf", "application/pdf", data, hash));
        }

        var composer = new AttachmentMimeComposer(store, new FixedTimeProvider(FixedNow));
        AttachmentCompositionResult result = await composer.ComposeAsync(new AttachmentMimeComposerRequest
        {
            Message = BaseMessage(),
            Attachments = attachments,
        });

        Assert.True(result.IsSuccess);
        Assert.NotNull(result.Mime);
        Assert.True(result.Mime!.ByteLength <= AttachmentMimeComposer.MaxEncodedMimeBytes);
    }

    [Fact]
    public async Task ComposeAsync_MoreThanThreeAttachments_FailsClosed()
    {
        var store = new FixtureEncryptedContentStore();
        var attachments = new List<AttachmentInput>(4);
        byte[] small = "pdf"u8.ToArray();

        for (int i = 0; i < 4; i++)
        {
            string reference = $"private:enc:v1:extra-{i}";
            string hash = store.AddEncrypted(reference, small);
            attachments.Add(ValidAttachment(reference, $"file-{i}.pdf", "application/pdf", small, hash));
        }

        var composer = new AttachmentMimeComposer(store, new FixedTimeProvider(FixedNow));
        AttachmentCompositionResult result = await composer.ComposeAsync(new AttachmentMimeComposerRequest
        {
            Message = BaseMessage(),
            Attachments = attachments,
        });

        Assert.False(result.IsSuccess);
        Assert.Null(result.Mime);
        Assert.Equal(AttachmentCompositionFailure.TooManyAttachments, result.Failure);
    }

    [Fact]
    public async Task ComposeAsync_EncodedMimeExceedingFiveMib_FailsClosed()
    {
        var store = new FixtureEncryptedContentStore();
        var attachments = new List<AttachmentInput>(3);

        // 3 * 1 MiB decoded (~4.0 MiB base64) + 1.5 MiB body pushes encoded MIME > 5 MiB.
        for (int i = 0; i < 3; i++)
        {
            byte[] data = new byte[AttachmentPolicy.MaxAttachmentBytes];
            RandomNumberGenerator.Fill(data);
            string reference = $"private:enc:v1:encoded-bound-{i}";
            string hash = store.AddEncrypted(reference, data);
            attachments.Add(ValidAttachment(reference, $"part-{i}.pdf", "application/pdf", data, hash));
        }

        string largePlainBody = new('A', 1_500_000);
        var composer = new AttachmentMimeComposer(store, new FixedTimeProvider(FixedNow));
        AttachmentCompositionResult result = await composer.ComposeAsync(new AttachmentMimeComposerRequest
        {
            Message = BaseMessage(plainText: largePlainBody, htmlText: "<p>small</p>"),
            Attachments = attachments,
        });

        Assert.False(result.IsSuccess);
        Assert.Null(result.Mime);
        Assert.Equal(AttachmentCompositionFailure.EncodedMimeTooLarge, result.Failure);
    }

    [Fact]
    public async Task ComposeAsync_ExpiredOrNonCleanScan_FailsClosed()
    {
        var store = new FixtureEncryptedContentStore();
        byte[] data = "%PDF-1.4\n"u8.ToArray();
        string reference = "private:enc:v1:expired-or-infected";
        string hash = store.AddEncrypted(reference, data);

        var composer = new AttachmentMimeComposer(store, new FixedTimeProvider(FixedNow));

        AttachmentCompositionResult expired = await composer.ComposeAsync(new AttachmentMimeComposerRequest
        {
            Message = BaseMessage(),
            Attachments = [ValidAttachment(reference, "doc.pdf", "application/pdf", data, hash, expiresAt: FixedNow)],
        });

        Assert.False(expired.IsSuccess);
        Assert.Null(expired.Mime);
        Assert.Equal(AttachmentCompositionFailure.PolicyDenied, expired.Failure);
        Assert.Equal(AttachmentPolicyDenial.ExpiredReference, expired.PolicyDenial);

        AttachmentCompositionResult infected = await composer.ComposeAsync(new AttachmentMimeComposerRequest
        {
            Message = BaseMessage(),
            Attachments = [ValidAttachment(reference, "doc.pdf", "application/pdf", data, hash, scanVerdict: AttachmentScanVerdict.Infected)],
        });

        Assert.False(infected.IsSuccess);
        Assert.Null(infected.Mime);
        Assert.Equal(AttachmentCompositionFailure.PolicyDenied, infected.Failure);
        Assert.Equal(AttachmentPolicyDenial.NonCleanScanVerdict, infected.PolicyDenial);
    }

    [Fact]
    public async Task ComposeAsync_UnavailableOrRejectedContent_FailsClosed()
    {
        var store = new FixtureEncryptedContentStore();
        byte[] data = "%PDF-1.4\n"u8.ToArray();
        string missingRef = "private:enc:v1:missing-blob";
        string rejectedRef = "private:enc:v1:rejected-blob";
        string hash = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        store.AddEncrypted(rejectedRef, data);
        store.Reject(rejectedRef);

        var composer = new AttachmentMimeComposer(store, new FixedTimeProvider(FixedNow));

        AttachmentCompositionResult notFound = await composer.ComposeAsync(new AttachmentMimeComposerRequest
        {
            Message = BaseMessage(),
            Attachments = [ValidAttachment(missingRef, "missing.pdf", "application/pdf", data, hash)],
        });

        Assert.False(notFound.IsSuccess);
        Assert.Null(notFound.Mime);
        Assert.Equal(AttachmentCompositionFailure.ContentUnavailable, notFound.Failure);

        AttachmentCompositionResult rejected = await composer.ComposeAsync(new AttachmentMimeComposerRequest
        {
            Message = BaseMessage(),
            Attachments = [ValidAttachment(rejectedRef, "rejected.pdf", "application/pdf", data, hash)],
        });

        Assert.False(rejected.IsSuccess);
        Assert.Null(rejected.Mime);
        Assert.Equal(AttachmentCompositionFailure.ContentUnavailable, rejected.Failure);
    }

    [Fact]
    public async Task ComposeAsync_OversizedStoredContentOrHashMismatch_FailsClosed()
    {
        var store = new FixtureEncryptedContentStore();
        byte[] actualData = new byte[2048];
        RandomNumberGenerator.Fill(actualData);
        string reference = "private:enc:v1:tampered-blob";
        string actualHash = store.AddEncrypted(reference, actualData);

        var composer = new AttachmentMimeComposer(store, new FixedTimeProvider(FixedNow));

        // Stored blob (2048 bytes) exceeds declared SizeBytes (1024 bytes) -> TooLarge from bounded IContentStore.
        AttachmentCompositionResult tooLarge = await composer.ComposeAsync(new AttachmentMimeComposerRequest
        {
            Message = BaseMessage(),
            Attachments =
            [
                new AttachmentInput
                {
                    Reference = reference,
                    ContentType = "application/pdf",
                    SizeBytes = 1024,
                    ExpiresAt = FixedNow.AddMinutes(10),
                    ScanVerdict = AttachmentScanVerdict.Clean,
                    ExpectedSha256Hex = actualHash,
                    FileName = "tampered.pdf",
                }
            ],
        });

        Assert.False(tooLarge.IsSuccess);
        Assert.Null(tooLarge.Mime);
        Assert.Equal(AttachmentCompositionFailure.ContentTooLarge, tooLarge.Failure);

        // Wrong expected SHA-256 -> HashMismatch from IContentStore.
        string wrongHash = new('0', 64);
        AttachmentCompositionResult hashMismatch = await composer.ComposeAsync(new AttachmentMimeComposerRequest
        {
            Message = BaseMessage(),
            Attachments = [ValidAttachment(reference, "tampered.pdf", "application/pdf", actualData, wrongHash)],
        });

        Assert.False(hashMismatch.IsSuccess);
        Assert.Null(hashMismatch.Mime);
        Assert.Equal(AttachmentCompositionFailure.ContentIntegrityMismatch, hashMismatch.Failure);
    }

    [Theory]
    [InlineData("", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("../escape.pdf", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("bad/name.pdf", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("bad\r\nname.pdf", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("valid.pdf", "not-a-sha256-hex")]
    public async Task ComposeAsync_InvalidMetadata_FailsClosed(string fileName, string expectedHash)
    {
        var store = new FixtureEncryptedContentStore();
        byte[] data = "%PDF-1.4\n"u8.ToArray();
        string reference = "private:enc:v1:invalid-meta";
        store.AddEncrypted(reference, data);

        var composer = new AttachmentMimeComposer(store, new FixedTimeProvider(FixedNow));
        AttachmentCompositionResult result = await composer.ComposeAsync(new AttachmentMimeComposerRequest
        {
            Message = BaseMessage(),
            Attachments = [ValidAttachment(reference, fileName, "application/pdf", data, expectedHash)],
        });

        Assert.False(result.IsSuccess);
        Assert.Null(result.Mime);
        Assert.Equal(AttachmentCompositionFailure.InvalidMetadata, result.Failure);
    }
}
