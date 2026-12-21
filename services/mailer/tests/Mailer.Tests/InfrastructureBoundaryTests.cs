using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Infrastructure;
using Mailer.Ports;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// MLR-0054: host-only secret and content boundaries. Focused positive and negative assertions:
/// references are validated and redacted, the mock resolver resolves exact fixture values without
/// a vault and fails closed for unknown, canceled and null references, and the content store
/// returns bounded bytes with a verified SHA-256 while refusing unknown handles, oversized
/// content, hash mismatches and policy rejection. Local fake/mock only; no real vault, blob,
/// network, provider or recipient.
/// </summary>
public sealed class InfrastructureBoundaryTests
{
    private const string FixtureSecret = "fixture-secret-value-do-not-log";

    private const string ContentText = "fixture content: bounded stream and hash";

    private const string ContentHash = "6c69e6def5fffde6d7db7b98a6d1e041bc08c0fffb7a00b413a94ab55c095c05";

    [Fact]
    public void Secret_references_are_validated_and_never_render_their_text()
    {
        const string referenceText = "vault:local/mailer/fixture";
        SecretReference reference = SecretReference.Create(referenceText);

        Assert.Equal(referenceText, reference.Value);
        Assert.False(reference.ToString().Contains(referenceText, StringComparison.Ordinal));
        Assert.Contains("SecretReference", reference.ToString());
        Assert.Equal(reference, SecretReference.Create(referenceText));

        Assert.Throws<ArgumentNullException>(() => SecretReference.Create(null));
        Assert.Throws<ArgumentException>(() => SecretReference.Create(string.Empty));
        Assert.Throws<ArgumentException>(() => SecretReference.Create("  padded  "));
        Assert.Throws<ArgumentException>(() => SecretReference.Create("line\nbreak"));
        Assert.Throws<ArgumentException>(() => SecretReference.Create(new string('a', SecretReference.MaxLength + 1)));

        Assert.True(SecretReference.TryCreate(referenceText, out SecretReference? valid));
        Assert.NotNull(valid);
        Assert.Equal(referenceText, valid!.Value);
        Assert.False(SecretReference.TryCreate("  padded  ", out SecretReference? invalid));
        Assert.Null(invalid);
    }

    [Fact]
    public void Content_handles_are_validated_and_render_as_their_key()
    {
        const string handleText = "blob:local/fixture";
        ContentReference handle = ContentReference.Create(handleText);

        Assert.Equal(handleText, handle.Value);
        Assert.Equal(handleText, handle.ToString());
        Assert.Equal(handle, ContentReference.Create(handleText));

        Assert.Throws<ArgumentNullException>(() => ContentReference.Create(null));
        Assert.Throws<ArgumentException>(() => ContentReference.Create(string.Empty));
        Assert.Throws<ArgumentException>(() => ContentReference.Create("  padded  "));
        Assert.Throws<ArgumentException>(() => ContentReference.Create("line\nbreak"));
        Assert.Throws<ArgumentException>(() => ContentReference.Create(new string('a', ContentReference.MaxLength + 1)));

        Assert.True(ContentReference.TryCreate(handleText, out ContentReference? valid));
        Assert.NotNull(valid);
        Assert.Equal(handleText, valid!.Value);
        Assert.False(ContentReference.TryCreate("  padded  ", out ContentReference? invalid));
        Assert.Null(invalid);
    }

    [Fact]
    public void Boundary_types_live_in_the_host_and_ports_not_core()
    {
        Assert.Equal("Mailer.Infrastructure", typeof(SecretReference).Assembly.GetName().Name);
        Assert.Equal("Mailer.Infrastructure", typeof(ISecretResolver).Assembly.GetName().Name);
        Assert.Equal("Mailer.Ports", typeof(IContentStore).Assembly.GetName().Name);
        Assert.Equal("Mailer.Ports", typeof(ContentSizeLimit).Assembly.GetName().Name);
    }

    [Fact]
    public async Task Mock_resolver_returns_the_exact_fixture_value_without_a_vault()
    {
        const string referenceText = "vault:local/mailer/fixture";
        var resolver = new MockSecretResolver(new Dictionary<string, string>
        {
            [referenceText] = FixtureSecret
        });

        SecretResolution resolution = await resolver.ResolveAsync(
            SecretReference.Create(referenceText),
            CancellationToken.None);

        Assert.True(resolution.IsResolved);
        Assert.Equal(SecretResolutionStatus.Resolved, resolution.Status);
        Assert.Equal(FixtureSecret, resolution.Value);
        Assert.Equal(referenceText, resolution.Reference.Value);
    }

    [Fact]
    public async Task Mock_resolver_fails_closed_for_unknown_cancelled_and_null_references()
    {
        var resolver = new MockSecretResolver(new Dictionary<string, string>
        {
            ["known"] = FixtureSecret
        });

        SecretResolution missing = await resolver.ResolveAsync(
            SecretReference.Create("unknown"),
            CancellationToken.None);

        Assert.False(missing.IsResolved);
        Assert.Equal(SecretResolutionStatus.NotFound, missing.Status);
        Assert.Null(missing.Value);

        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            resolver.ResolveAsync(SecretReference.Create("known"), cancellation.Token));

        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            resolver.ResolveAsync(null!, CancellationToken.None));
    }

    [Fact]
    public void Mock_resolver_rejects_empty_or_duplicate_fixture_entries()
    {
        Assert.Throws<ArgumentException>(() =>
            new MockSecretResolver(new Dictionary<string, string>
            {
                ["empty"] = string.Empty
            }));

        Assert.Throws<ArgumentException>(() =>
            new MockSecretResolver(new[]
            {
                new KeyValuePair<string, string>("duplicate", "one"),
                new KeyValuePair<string, string>("duplicate", "two")
            }));
    }

    private sealed class RejectingSecretResolver : ISecretResolver
    {
        public Task<SecretResolution> ResolveAsync(SecretReference reference, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(reference);
            cancellationToken.ThrowIfCancellationRequested();

            return Task.FromResult(SecretResolution.Rejected(reference));
        }
    }

    [Fact]
    public async Task A_rejecting_secret_resolver_reports_rejected_without_a_value()
    {
        SecretResolution resolution = await new RejectingSecretResolver().ResolveAsync(
            SecretReference.Create("policy:denied"),
            CancellationToken.None);

        Assert.False(resolution.IsResolved);
        Assert.Equal(SecretResolutionStatus.Rejected, resolution.Status);
        Assert.Null(resolution.Value);
    }

    [Fact]
    public async Task Content_store_reads_bounded_bytes_and_returns_the_verified_hash()
    {
        byte[] content = Encoding.UTF8.GetBytes(ContentText);
        var store = new MockContentStore().Add(ContentReference.Create("blob:local/fixture"), content);

        ContentReadResult result = await store.ReadAsync(
            ContentReference.Create("blob:local/fixture"),
            ContentSizeLimit.Create(content.Length),
            ContentHash,
            CancellationToken.None);

        Assert.True(result.IsRead);
        Assert.Equal(ContentReadStatus.Read, result.Status);
        Assert.Equal(content.Length, result.Length);
        Assert.Equal(ContentHash, result.ContentHash);

        using Stream stream = result.Content ?? throw new InvalidOperationException("A read result must carry content.");
        byte[] read = new byte[content.Length];
        int offset = 0;
        while (offset < read.Length)
        {
            int count = await stream.ReadAsync(read.AsMemory(offset), CancellationToken.None);
            if (count == 0)
            {
                break;
            }

            offset += count;
        }

        Assert.Equal(content.Length, offset);
        Assert.Equal(content, read);
    }

    [Fact]
    public async Task Content_store_returns_not_found_for_an_unknown_handle()
    {
        var store = new MockContentStore();

        ContentReadResult result = await store.ReadAsync(
            ContentReference.Create("blob:missing"),
            ContentSizeLimit.Create(),
            ContentHash,
            CancellationToken.None);

        Assert.Equal(ContentReadStatus.NotFound, result.Status);
        Assert.False(result.IsRead);
        Assert.Null(result.Content);
        Assert.Equal(0, result.Length);
        Assert.Equal(string.Empty, result.ContentHash);
    }

    [Fact]
    public async Task Content_store_refuses_oversized_content_at_the_limit_boundary()
    {
        byte[] content = new byte[100];
        Array.Fill(content, (byte)'x');
        var store = new MockContentStore().Add(ContentReference.Create("blob:large"), content);
        string hash = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

        ContentReadResult tooLarge = await store.ReadAsync(
            ContentReference.Create("blob:large"),
            ContentSizeLimit.Create(content.Length - 1),
            hash,
            CancellationToken.None);

        Assert.Equal(ContentReadStatus.TooLarge, tooLarge.Status);
        Assert.Null(tooLarge.Content);
        Assert.Equal(0, tooLarge.Length);
        Assert.Equal(string.Empty, tooLarge.ContentHash);

        ContentReadResult exact = await store.ReadAsync(
            ContentReference.Create("blob:large"),
            ContentSizeLimit.Create(content.Length),
            hash,
            CancellationToken.None);

        Assert.True(exact.IsRead);
        Assert.Equal(content.Length, exact.Length);
        Assert.Equal(hash, exact.ContentHash);
    }

    [Fact]
    public async Task Content_store_refuses_a_hash_mismatch_without_content()
    {
        byte[] content = Encoding.UTF8.GetBytes(ContentText);
        var store = new MockContentStore().Add(ContentReference.Create("blob:hash"), content);

        ContentReadResult result = await store.ReadAsync(
            ContentReference.Create("blob:hash"),
            ContentSizeLimit.Create(),
            new string('0', 64),
            CancellationToken.None);

        Assert.Equal(ContentReadStatus.HashMismatch, result.Status);
        Assert.Null(result.Content);
        Assert.Equal(0, result.Length);
        Assert.Equal(string.Empty, result.ContentHash);
    }

    [Fact]
    public async Task Content_store_refuses_policy_rejected_handles_and_cancellation()
    {
        var store = new MockContentStore()
            .Add(ContentReference.Create("blob:ok"), Encoding.UTF8.GetBytes(ContentText))
            .Reject(ContentReference.Create("blob:denied"));

        ContentReadResult rejected = await store.ReadAsync(
            ContentReference.Create("blob:denied"),
            ContentSizeLimit.Create(),
            ContentHash,
            CancellationToken.None);

        Assert.Equal(ContentReadStatus.Rejected, rejected.Status);
        Assert.Null(rejected.Content);

        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.ReadAsync(ContentReference.Create("blob:ok"), ContentSizeLimit.Create(), ContentHash, cancellation.Token));
    }

    [Fact]
    public void Content_size_limits_are_bounded_and_default_to_one_mebibyte()
    {
        Assert.Equal(ContentSizeLimit.DefaultMaxBytes, ContentSizeLimit.Create().MaxBytes);
        Assert.Equal(ContentSizeLimit.MaxAllowedBytes, ContentSizeLimit.Create(ContentSizeLimit.MaxAllowedBytes).MaxBytes);

        Assert.True(ContentSizeLimit.TryCreate(1, out ContentSizeLimit one));
        Assert.Equal(1, one.MaxBytes);
        Assert.False(ContentSizeLimit.TryCreate(0, out ContentSizeLimit invalid));
        Assert.Equal(0, invalid.MaxBytes);
        Assert.False(ContentSizeLimit.TryCreate(-1, out _));
        Assert.False(ContentSizeLimit.TryCreate(ContentSizeLimit.MaxAllowedBytes + 1, out _));

        Assert.Throws<ArgumentException>(() => ContentSizeLimit.Create(0));
        Assert.Throws<ArgumentException>(() => ContentSizeLimit.Create(ContentSizeLimit.MaxAllowedBytes + 1));
    }

    [Fact]
    public void Content_read_results_reject_malformed_hashes_and_length_mismatches()
    {
        byte[] content = Encoding.UTF8.GetBytes(ContentText);
        ContentReference reference = ContentReference.Create("blob:validate");

        Assert.Throws<ArgumentException>(() => ContentReadResult.Read(
            reference,
            new MemoryStream(content),
            content.Length,
            new string('0', 63)));

        Assert.Throws<ArgumentException>(() => ContentReadResult.Read(
            reference,
            new MemoryStream(content),
            content.Length,
            new string('0', 65)));

        Assert.Throws<ArgumentException>(() => ContentReadResult.Read(
            reference,
            new MemoryStream(content),
            content.Length,
            new string('A', 64)));

        Assert.Throws<ArgumentException>(() => ContentReadResult.Read(
            reference,
            new MemoryStream(content),
            content.Length + 1,
            ContentHash));

        Assert.Throws<ArgumentNullException>(() => ContentReadResult.Read(
            reference,
            null!,
            content.Length,
            ContentHash));
    }

    [Fact]
    public void Non_read_content_results_carry_no_content_length_or_hash()
    {
        ContentReadResult[] results =
        [
            ContentReadResult.NotFound(),
            ContentReadResult.TooLarge(),
            ContentReadResult.HashMismatch(),
            ContentReadResult.Rejected()
        ];

        foreach (ContentReadResult result in results)
        {
            Assert.False(result.IsRead);
            Assert.Null(result.Content);
            Assert.Equal(0, result.Length);
            Assert.Equal(string.Empty, result.ContentHash);
        }
    }

    private sealed class MockContentStore : IContentStore
    {
        private readonly Dictionary<string, byte[]> _content = new(StringComparer.Ordinal);

        private readonly HashSet<string> _rejected = new(StringComparer.Ordinal);

        public MockContentStore Add(ContentReference reference, byte[] content)
        {
            ArgumentNullException.ThrowIfNull(reference);
            ArgumentNullException.ThrowIfNull(content);
            _content[reference.Value] = content.ToArray();
            return this;
        }

        public MockContentStore Reject(ContentReference reference)
        {
            ArgumentNullException.ThrowIfNull(reference);
            _rejected.Add(reference.Value);
            return this;
        }

        public Task<ContentReadResult> ReadAsync(
            ContentReference reference,
            ContentSizeLimit limit,
            string expectedSha256Hex,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(reference);
            ArgumentNullException.ThrowIfNull(expectedSha256Hex);

            if (!IsSha256Hex(expectedSha256Hex))
            {
                throw new ArgumentException(
                    "The expected hash must be a 64-character lowercase SHA-256 hex string.",
                    nameof(expectedSha256Hex));
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (_rejected.Contains(reference.Value))
            {
                return Task.FromResult(ContentReadResult.Rejected());
            }

            if (!_content.TryGetValue(reference.Value, out byte[]? content) || content is null)
                        {
                            return Task.FromResult(ContentReadResult.NotFound());
                        }

            if (content.Length > limit.MaxBytes)
            {
                return Task.FromResult(ContentReadResult.TooLarge());
            }

            string hash = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
            if (!string.Equals(hash, expectedSha256Hex, StringComparison.Ordinal))
            {
                return Task.FromResult(ContentReadResult.HashMismatch());
            }

            return Task.FromResult(
                ContentReadResult.Read(reference, new MemoryStream(content, writable: false), content.Length, hash));
        }

        private static bool IsSha256Hex(string value)
        {
            if (value.Length != 64)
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
}