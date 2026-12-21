using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Mailer.Ports;

/// <summary>
/// Opaque handle to content held outside the core (object store, attachment service, local
/// fixture blob). Only the handle may be persisted, queued or logged; bytes and hashes stay at
/// the access boundary.
/// </summary>
public sealed class ContentReference
{
    /// <summary>Maximum accepted handle length in characters.</summary>
    public const int MaxLength = 512;

    /// <summary>The validated opaque handle text. Never null, empty or padded once created.</summary>
    public string Value { get; }

    private ContentReference(string value) => Value = value;

    /// <summary>
    /// Creates a content handle, rejecting null, empty, whitespace-padded, over-length or
    /// control-containing values.
    /// </summary>
    /// <param name="value">The opaque handle text.</param>
    /// <returns>The validated content handle.</returns>
    /// <exception cref="ArgumentException">The value is null, empty, padded, over-length or malformed.</exception>
    public static ContentReference Create(string? value)
    {
        if (value is null)
        {
            throw new ArgumentNullException(nameof(value));
        }

        if (value.Length == 0)
        {
            throw new ArgumentException("A content handle must not be empty.", nameof(value));
        }

        if (value.Length > MaxLength)
        {
            throw new ArgumentException($"A content handle must not exceed {MaxLength} characters.", nameof(value));
        }

        if (!string.Equals(value, value.Trim(), StringComparison.Ordinal))
        {
            throw new ArgumentException("A content handle must not be whitespace-padded.", nameof(value));
        }

        foreach (char c in value)
        {
            if (char.IsControl(c))
            {
                throw new ArgumentException("A content handle must not contain control characters.", nameof(value));
            }
        }

        return new ContentReference(value);
    }

    /// <summary>
    /// Tries to create a content handle without throwing.
    /// </summary>
    /// <param name="value">The candidate handle text.</param>
    /// <param name="reference">The created handle when valid; otherwise <see langword="null"/>.</param>
    /// <returns>True when <paramref name="value"/> is a valid content handle.</returns>
    public static bool TryCreate(string? value, out ContentReference? reference)
    {
        reference = null;
        try
        {
            reference = Create(value);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Returns the handle text; it is an object key, not a secret.</summary>
        public override string ToString() => Value;

        /// <summary>
        /// Compares the handle text ordinally so two handles to the same content are value-equal.
        /// </summary>
        public override bool Equals(object? obj) =>
            obj is ContentReference other && string.Equals(Value, other.Value, StringComparison.Ordinal);

        /// <summary>Returns a hash for the handle text.</summary>
        public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Value);
    }

/// <summary>
/// Bounded read limit. There is deliberately no unlimited value: every read must state a ceiling
/// so a blob or adapter cannot exhaust host memory.
/// </summary>
public readonly record struct ContentSizeLimit
{
    /// <summary>Maximum accepted content size in bytes.</summary>
    public const int MaxAllowedBytes = 64 * 1024 * 1024;

    /// <summary>Default ceiling: 1 MiB.</summary>
    public const int DefaultMaxBytes = 1024 * 1024;

    /// <summary>The configured ceiling in bytes; <c>default</c> is not a valid limit.</summary>
    public int MaxBytes { get; }

    private ContentSizeLimit(int maxBytes) => MaxBytes = maxBytes;

    /// <summary>
    /// Creates a limit between 1 and <see cref="MaxAllowedBytes"/>; null uses the default 1 MiB.
    /// </summary>
    /// <param name="maxBytes">The requested ceiling in bytes, or null for the default.</param>
    /// <returns>The validated read limit.</returns>
    /// <exception cref="ArgumentException">The value is outside the allowed range.</exception>
    public static ContentSizeLimit Create(int? maxBytes = null)
    {
        int value = maxBytes ?? DefaultMaxBytes;

        if (value <= 0 || value > MaxAllowedBytes)
        {
            throw new ArgumentException(
                $"A content limit must be between 1 and {MaxAllowedBytes} bytes.",
                nameof(maxBytes));
        }

        return new ContentSizeLimit(value);
    }

    /// <summary>Tries to create a limit without throwing.</summary>
    /// <param name="maxBytes">The requested ceiling in bytes, or null for the default.</param>
    /// <param name="limit">The created limit when valid; otherwise <c>default</c>.</param>
    /// <returns>True when <paramref name="maxBytes"/> is a valid limit.</returns>
    public static bool TryCreate(int? maxBytes, out ContentSizeLimit limit)
    {
        limit = default;
        try
        {
            limit = Create(maxBytes);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}

/// <summary>Outcome of one bounded content read.</summary>
public enum ContentReadStatus
{
    /// <summary>The handle was read; the result carries the bounded content and its SHA-256 hash.</summary>
    Read,

    /// <summary>No content is stored for the handle; fail closed.</summary>
    NotFound,

    /// <summary>The content exceeds the requested limit; no content is returned.</summary>
    TooLarge,

    /// <summary>The content bytes do not match the expected SHA-256 hash; no content is returned.</summary>
    HashMismatch,

    /// <summary>The host policy refuses the handle; fail closed.</summary>
    Rejected
}

/// <summary>
/// Typed bounded read outcome. A read result carries the content stream (positioned at zero,
/// owned by the caller and disposed by it), the exact byte length and the lowercase SHA-256 hex
/// digest of exactly those bytes. Every other result carries no content, length zero and an
/// empty hash.
/// </summary>
public sealed class ContentReadResult
{
    /// <summary>The outcome status.</summary>
    public ContentReadStatus Status { get; }

    /// <summary>The number of content bytes in <see cref="Content"/>; zero for every non-read result.</summary>
    public int Length { get; }

    /// <summary>Lowercase SHA-256 hex of the content; empty for every non-read result.</summary>
    public string ContentHash { get; }

    /// <summary>The content stream, non-null only for <see cref="ContentReadStatus.Read"/>.</summary>
    public Stream? Content { get; }

    /// <summary>True when content is available and the caller must dispose it.</summary>
    public bool IsRead => Status == ContentReadStatus.Read;

    private ContentReadResult(
        ContentReadStatus status,
        int length,
        string contentHash,
        Stream? content)
    {
        Status = status;
        Length = status == ContentReadStatus.Read ? length : 0;
        ContentHash = status == ContentReadStatus.Read ? contentHash : string.Empty;
        Content = status == ContentReadStatus.Read ? content : null;
    }

    /// <summary>
    /// Creates a read result. The stream must be readable, positioned at zero, and must contain
    /// exactly <paramref name="length"/> bytes whose SHA-256 is <paramref name="contentHash"/>.
    /// </summary>
    /// <param name="reference">The handle that was read.</param>
    /// <param name="content">The content stream, owned by the caller after the call.</param>
    /// <param name="length">The exact content length in bytes.</param>
    /// <param name="contentHash">The lowercase SHA-256 hex of exactly those bytes.</param>
    /// <returns>The read outcome.</returns>
    /// <exception cref="ArgumentException">
    /// The hash is not a 64-character lowercase SHA-256 hex string, the length is negative or a
    /// seekable stream's length differs from the reported length.
    /// </exception>
    public static ContentReadResult Read(
        ContentReference reference,
        Stream content,
        int length,
        string contentHash)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(content);

        if (length < 0)
        {
            throw new ArgumentException("A content length must not be negative.", nameof(length));
        }

        if (!IsSha256Hex(contentHash))
        {
            throw new ArgumentException(
                "A content hash must be a 64-character lowercase SHA-256 hex string.",
                nameof(contentHash));
        }

        if (content.CanSeek && content.Length != length)
        {
            throw new ArgumentException(
                "The content stream length does not match the reported length.",
                nameof(content));
        }

        return new ContentReadResult(ContentReadStatus.Read, length, contentHash, content);
    }

    /// <summary>Creates a not-found result carrying no content, length or hash.</summary>
    /// <returns>The not-found outcome.</returns>
    public static ContentReadResult NotFound() =>
        new(ContentReadStatus.NotFound, 0, string.Empty, null);

    /// <summary>Creates an over-limit result carrying no content, length or hash.</summary>
    /// <returns>The over-limit outcome.</returns>
    public static ContentReadResult TooLarge() =>
        new(ContentReadStatus.TooLarge, 0, string.Empty, null);

    /// <summary>Creates a hash-mismatch result carrying no content, length or hash.</summary>
    /// <returns>The hash-mismatch outcome.</returns>
    public static ContentReadResult HashMismatch() =>
        new(ContentReadStatus.HashMismatch, 0, string.Empty, null);

    /// <summary>Creates a rejected result carrying no content, length or hash.</summary>
    /// <returns>The rejected outcome.</returns>
    public static ContentReadResult Rejected() =>
        new(ContentReadStatus.Rejected, 0, string.Empty, null);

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
}

/// <summary>
/// Neutral object-access boundary for content held outside the core. Implementations must:
/// <list type="number">
/// <item>return <see cref="ContentReadStatus.NotFound"/> for an unknown handle;</item>
/// <item>abort and return <see cref="ContentReadStatus.TooLarge"/> before yielding content beyond
/// the requested <see cref="ContentSizeLimit.MaxBytes"/>;</item>
/// <item>compute SHA-256 over exactly the returned bytes, compare it with
/// <paramref name="expectedSha256Hex"/> and return <see cref="ContentReadStatus.HashMismatch"/>
/// without content on mismatch;</item>
/// <item>return a readable stream positioned at zero for the caller to dispose;</item>
/// <item>honor cancellation and never persist, log or retain the content or its secret material.</item>
/// </list>
/// </summary>
public interface IContentStore
{
    /// <summary>
    /// Reads one bounded content handle and verifies its SHA-256 digest. The returned stream,
    /// when present, is owned by the caller and must be disposed.
    /// </summary>
    /// <param name="reference">The opaque content handle.</param>
    /// <param name="limit">The maximum number of bytes the caller accepts.</param>
    /// <param name="expectedSha256Hex">The lowercase SHA-256 hex the content must match.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The typed read outcome; only <see cref="ContentReadStatus.Read"/> carries content.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="reference"/> or <paramref name="expectedSha256Hex"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="expectedSha256Hex"/> is not a 64-character lowercase SHA-256 hex string.
    /// </exception>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    Task<ContentReadResult> ReadAsync(
        ContentReference reference,
        ContentSizeLimit limit,
        string expectedSha256Hex,
        CancellationToken cancellationToken);
}