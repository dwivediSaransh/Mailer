using System;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Domain.Consent;
using Mailer.Domain.Tenancy;

namespace Mailer.Application.Consent;

/// <summary>
/// Action authorized by an opaque unsubscribe token.
/// </summary>
public enum UnsubscribeTokenAction
{
    /// <summary>RFC 8058 one-click unsubscribe POST request.</summary>
    OneClickUnsubscribe = 0,

    /// <summary>Manual preference center update or opt-out.</summary>
    PreferenceCenter = 1
}

/// <summary>
/// Configuration for <see cref="UnsubscribeTokenService"/>.
/// </summary>
public sealed record UnsubscribeTokenOptions
{
    public const int RequiredKeySizeBytes = 32;
    public const int DefaultMaxTokenLength = 1024;
    public const int MinAllowedMaxTokenLength = 128;
    public const int MaxAllowedMaxTokenLength = 4096;

    public static readonly TimeSpan DefaultTokenLifetime = TimeSpan.FromDays(30);
    public static readonly TimeSpan DefaultMaxTokenLifetime = TimeSpan.FromDays(90);

    public byte[] PrimaryKey { get; }

    public IReadOnlyList<byte[]> PreviousKeys { get; }

    public TimeSpan DefaultLifetime { get; }

    public TimeSpan MaxLifetime { get; }

    public int MaxTokenLength { get; }

    public UnsubscribeTokenOptions(
        byte[] primaryKey,
        IReadOnlyList<byte[]>? previousKeys = null,
        TimeSpan? defaultLifetime = null,
        TimeSpan? maxLifetime = null,
        int maxTokenLength = DefaultMaxTokenLength)
    {
        if (primaryKey is null || primaryKey.Length != RequiredKeySizeBytes)
        {
            throw new ArgumentException(
                $"Primary key must be exactly {RequiredKeySizeBytes} bytes (256 bits).",
                nameof(primaryKey));
        }

        var maxLife = maxLifetime ?? DefaultMaxTokenLifetime;
        if (maxLife <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxLifetime), "Max lifetime must be positive.");
        }

        var defaultLife = defaultLifetime ?? DefaultTokenLifetime;
        if (defaultLife <= TimeSpan.Zero || defaultLife > maxLife)
        {
            throw new ArgumentOutOfRangeException(
                nameof(defaultLifetime),
                "Default lifetime must be positive and not exceed max lifetime.");
        }

        if (maxTokenLength is < MinAllowedMaxTokenLength or > MaxAllowedMaxTokenLength)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxTokenLength),
                $"Max token length must be between {MinAllowedMaxTokenLength} and {MaxAllowedMaxTokenLength}.");
        }

        var validatedPrevious = new List<byte[]>();
        if (previousKeys is not null)
        {
            foreach (var key in previousKeys)
            {
                if (key is null || key.Length != RequiredKeySizeBytes)
                {
                    throw new ArgumentException(
                        $"Each previous key must be exactly {RequiredKeySizeBytes} bytes (256 bits).",
                        nameof(previousKeys));
                }

                validatedPrevious.Add((byte[])key.Clone());
            }
        }

        PrimaryKey = (byte[])primaryKey.Clone();
        PreviousKeys = validatedPrevious.AsReadOnly();
        DefaultLifetime = defaultLife;
        MaxLifetime = maxLife;
        MaxTokenLength = maxTokenLength;
    }
}

/// <summary>
/// Input parameters for issuing a signed, bounded, opaque unsubscribe token.
/// </summary>
public sealed record UnsubscribeTokenRequest(
    Scope Scope,
    string Recipient,
    string Purpose,
    UnsubscribeTokenAction Action = UnsubscribeTokenAction.OneClickUnsubscribe,
    TimeSpan? Lifetime = null);

/// <summary>
/// Decrypted, authenticated claims carried inside an opaque unsubscribe token.
/// </summary>
public sealed record UnsubscribeTokenPayload(
    Guid TokenId,
    Scope Scope,
    string Recipient,
    string Purpose,
    UnsubscribeTokenAction Action,
    DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt);

/// <summary>
/// Result of issuing an opaque unsubscribe token.
/// </summary>
public sealed record UnsubscribeTokenIssueResult(
    string Token,
    Guid TokenId,
    DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt);

/// <summary>
/// Verification status for an incoming unsubscribe token.
/// </summary>
public enum UnsubscribeTokenVerificationStatus
{
    Valid = 0,
    Malformed = 1,
    Tampered = 2,
    Expired = 3,
    TooLong = 4
}

/// <summary>
/// Outcome of verifying an unsubscribe token without requiring caller authentication.
/// </summary>
public sealed record UnsubscribeTokenVerificationResult(
    UnsubscribeTokenVerificationStatus Status,
    UnsubscribeTokenPayload? Payload,
    string Reason)
{
    public bool IsValid => Status == UnsubscribeTokenVerificationStatus.Valid && Payload is not null;
}

/// <summary>
/// Outcome status of redeeming an unsubscribe token.
/// </summary>
public enum UnsubscribeRedemptionStatus
{
    Redeemed = 0,
    AlreadyRedeemed = 1,
    Invalid = 2,
    Expired = 3
}

/// <summary>
/// Result of redeeming an unsubscribe token, supporting idempotent replays.
/// </summary>
public sealed record UnsubscribeRedemptionResult(
    UnsubscribeRedemptionStatus Status,
    UnsubscribeTokenPayload? Payload,
    string Reason)
{
    public bool IsSuccess => Status is UnsubscribeRedemptionStatus.Redeemed or UnsubscribeRedemptionStatus.AlreadyRedeemed;

    public bool IsIdempotentReplay => Status == UnsubscribeRedemptionStatus.AlreadyRedeemed;
}

/// <summary>
/// Tracks redeemed unsubscribe token IDs so replays are idempotent.
/// </summary>
public interface IUnsubscribeTokenReplayStore
{
    ValueTask<bool> TryMarkRedeemedAsync(
        Guid tokenId,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default);

    ValueTask<bool> IsRedeemedAsync(
        Guid tokenId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Thread-safe in-memory replay store bounded by token expiration.
/// </summary>
public sealed class InMemoryUnsubscribeTokenReplayStore : IUnsubscribeTokenReplayStore
{
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _redeemed = new();
    private readonly TimeProvider _clock;

    public InMemoryUnsubscribeTokenReplayStore(TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
    }

    public ValueTask<bool> TryMarkRedeemedAsync(
        Guid tokenId,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        PruneExpired();
        var added = _redeemed.TryAdd(tokenId, expiresAt);
        return ValueTask.FromResult(added);
    }

    public ValueTask<bool> IsRedeemedAsync(
        Guid tokenId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_redeemed.ContainsKey(tokenId));
    }

    private void PruneExpired()
    {
        var now = _clock.GetUtcNow();
        foreach (var entry in _redeemed)
        {
            if (entry.Value <= now)
            {
                _redeemed.TryRemove(entry.Key, out _);
            }
        }
    }
}

/// <summary>
/// Issues, verifies, and idempotently redeems signed, bounded, opaque unsubscribe tokens
/// using AES-256-GCM authenticated encryption so no PII (recipient address, tenant, or purpose)
/// is exposed in the token and no caller authentication is required to verify or redeem it.
/// </summary>
public sealed class UnsubscribeTokenService
{
    private const byte TokenVersion = 0x01;
    private const int NonceSizeBytes = 12;
    private const int TagSizeBytes = 16;
    private const int HeaderSizeBytes = 1 + NonceSizeBytes + TagSizeBytes;
    private const int MinPlaintextBytes = 16 + 8 + 8 + 1 + (5 * 2);

    private static readonly byte[] AssociatedData = [TokenVersion];

    private readonly UnsubscribeTokenOptions _options;
    private readonly TimeProvider _clock;
    private readonly IUnsubscribeTokenReplayStore _replayStore;

    public UnsubscribeTokenService(
        UnsubscribeTokenOptions options,
        TimeProvider? clock = null,
        IUnsubscribeTokenReplayStore? replayStore = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _clock = clock ?? TimeProvider.System;
        _replayStore = replayStore ?? new InMemoryUnsubscribeTokenReplayStore(_clock);
    }

    /// <summary>
    /// Issues a signed, bounded, opaque unsubscribe token containing no plaintext PII.
    /// </summary>
    public UnsubscribeTokenIssueResult Issue(UnsubscribeTokenRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Scope == default)
        {
            throw new ArgumentException("A non-default tenancy scope is required.", nameof(request));
        }

        if (!Enum.IsDefined(request.Action))
        {
            throw new ArgumentOutOfRangeException(nameof(request), "Unsupported unsubscribe token action.");
        }

        var normalizedRecipient = NormalizeRecipient(request.Recipient);
        var normalizedPurpose = NormalizePurpose(request.Purpose);

        var lifetime = request.Lifetime ?? _options.DefaultLifetime;
        if (lifetime <= TimeSpan.Zero || lifetime > _options.MaxLifetime)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                $"Token lifetime must be positive and at most {_options.MaxLifetime}.");
        }

        var tokenId = Guid.NewGuid();
        var issuedAt = _clock.GetUtcNow();
        var expiresAt = issuedAt.Add(lifetime);

        var plaintext = SerializePayload(
            tokenId,
            request.Scope,
            normalizedRecipient,
            normalizedPurpose,
            request.Action,
            issuedAt,
            expiresAt);

        var wireBytes = new byte[HeaderSizeBytes + plaintext.Length];
        wireBytes[0] = TokenVersion;

        var nonceSpan = wireBytes.AsSpan(1, NonceSizeBytes);
        RandomNumberGenerator.Fill(nonceSpan);

        var tagSpan = wireBytes.AsSpan(1 + NonceSizeBytes, TagSizeBytes);
        var ciphertextSpan = wireBytes.AsSpan(HeaderSizeBytes, plaintext.Length);

        using (var aes = new AesGcm(_options.PrimaryKey, TagSizeBytes))
        {
            aes.Encrypt(nonceSpan, plaintext, ciphertextSpan, tagSpan, AssociatedData);
        }

        var token = Base64Url.EncodeToString(wireBytes);
        if (token.Length > _options.MaxTokenLength)
        {
            throw new ArgumentException(
                $"Encoded token length ({token.Length}) exceeds configured maximum ({_options.MaxTokenLength}).",
                nameof(request));
        }

        return new UnsubscribeTokenIssueResult(token, tokenId, issuedAt, expiresAt);
    }

    /// <summary>
    /// Verifies an opaque unsubscribe token without requiring caller authentication.
    /// Returns no payload when verification fails so invalid or tampered tokens never leak data.
    /// </summary>
    public UnsubscribeTokenVerificationResult Verify(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return new UnsubscribeTokenVerificationResult(
                UnsubscribeTokenVerificationStatus.Malformed,
                null,
                "Token is missing or empty.");
        }

        if (token.Length > _options.MaxTokenLength)
        {
            return new UnsubscribeTokenVerificationResult(
                UnsubscribeTokenVerificationStatus.TooLong,
                null,
                $"Token exceeds maximum allowed length of {_options.MaxTokenLength} characters.");
        }

        byte[] wireBytes;
        try
        {
            wireBytes = Base64Url.DecodeFromChars(token.AsSpan());
        }
        catch (FormatException)
        {
            return new UnsubscribeTokenVerificationResult(
                UnsubscribeTokenVerificationStatus.Malformed,
                null,
                "Token is not valid Base64Url.");
        }

        if (wireBytes.Length < HeaderSizeBytes + MinPlaintextBytes)
        {
            return new UnsubscribeTokenVerificationResult(
                UnsubscribeTokenVerificationStatus.Malformed,
                null,
                "Token payload is shorter than minimum valid length.");
        }

        if (wireBytes[0] != TokenVersion)
        {
            return new UnsubscribeTokenVerificationResult(
                UnsubscribeTokenVerificationStatus.Malformed,
                null,
                $"Unsupported token version 0x{wireBytes[0]:X2}.");
        }

        var nonceSpan = wireBytes.AsSpan(1, NonceSizeBytes);
        var tagSpan = wireBytes.AsSpan(1 + NonceSizeBytes, TagSizeBytes);
        var ciphertextSpan = wireBytes.AsSpan(HeaderSizeBytes);
        var plaintext = new byte[ciphertextSpan.Length];

        if (!TryDecryptWithKeys(nonceSpan, ciphertextSpan, tagSpan, plaintext))
        {
            return new UnsubscribeTokenVerificationResult(
                UnsubscribeTokenVerificationStatus.Tampered,
                null,
                "Token signature verification failed.");
        }

        if (!TryDeserializePayload(plaintext, out var payload))
        {
            return new UnsubscribeTokenVerificationResult(
                UnsubscribeTokenVerificationStatus.Malformed,
                null,
                "Token payload could not be parsed or violated field bounds.");
        }

        var lifetime = payload!.ExpiresAt - payload.IssuedAt;
        if (lifetime <= TimeSpan.Zero || lifetime > _options.MaxLifetime)
        {
            return new UnsubscribeTokenVerificationResult(
                UnsubscribeTokenVerificationStatus.Malformed,
                null,
                "Token lifetime is outside allowed bounds.");
        }

        if (_clock.GetUtcNow() >= payload.ExpiresAt)
        {
            return new UnsubscribeTokenVerificationResult(
                UnsubscribeTokenVerificationStatus.Expired,
                null,
                "Token has expired.");
        }

        return new UnsubscribeTokenVerificationResult(
            UnsubscribeTokenVerificationStatus.Valid,
            payload,
            "Token verified.");
    }

    /// <summary>
    /// Verifies and redeems an unsubscribe token idempotently without requiring authentication.
    /// Repeated submissions of the same valid token return <see cref="UnsubscribeRedemptionStatus.AlreadyRedeemed"/>
    /// with <see cref="UnsubscribeRedemptionResult.IsSuccess"/> set to true and do not re-invoke <paramref name="onUnsubscribe"/>.
    /// </summary>
    public async ValueTask<UnsubscribeRedemptionResult> RedeemAsync(
        string? token,
        Func<UnsubscribeTokenPayload, CancellationToken, ValueTask>? onUnsubscribe = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var verification = Verify(token);
        if (verification.Status == UnsubscribeTokenVerificationStatus.Expired)
        {
            return new UnsubscribeRedemptionResult(
                UnsubscribeRedemptionStatus.Expired,
                null,
                verification.Reason);
        }

        if (!verification.IsValid)
        {
            return new UnsubscribeRedemptionResult(
                UnsubscribeRedemptionStatus.Invalid,
                null,
                verification.Reason);
        }

        var payload = verification.Payload!;
        if (await _replayStore.IsRedeemedAsync(payload.TokenId, cancellationToken).ConfigureAwait(false))
        {
            return new UnsubscribeRedemptionResult(
                UnsubscribeRedemptionStatus.AlreadyRedeemed,
                payload,
                "Token already redeemed (idempotent replay).");
        }

        if (onUnsubscribe is not null)
        {
            await onUnsubscribe(payload, cancellationToken).ConfigureAwait(false);
        }

        var marked = await _replayStore
            .TryMarkRedeemedAsync(payload.TokenId, payload.ExpiresAt, cancellationToken)
            .ConfigureAwait(false);

        return marked
            ? new UnsubscribeRedemptionResult(
                UnsubscribeRedemptionStatus.Redeemed,
                payload,
                "Token redeemed.")
            : new UnsubscribeRedemptionResult(
                UnsubscribeRedemptionStatus.AlreadyRedeemed,
                payload,
                "Token already redeemed (idempotent replay).");
    }

    private bool TryDecryptWithKeys(
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> ciphertext,
        ReadOnlySpan<byte> tag,
        Span<byte> plaintext)
    {
        if (TryDecrypt(_options.PrimaryKey, nonce, ciphertext, tag, plaintext))
        {
            return true;
        }

        foreach (var previousKey in _options.PreviousKeys)
        {
            if (TryDecrypt(previousKey, nonce, ciphertext, tag, plaintext))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryDecrypt(
        byte[] key,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> ciphertext,
        ReadOnlySpan<byte> tag,
        Span<byte> plaintext)
    {
        try
        {
            using var aes = new AesGcm(key, TagSizeBytes);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, AssociatedData);
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static byte[] SerializePayload(
        Guid tokenId,
        Scope scope,
        string recipient,
        string purpose,
        UnsubscribeTokenAction action,
        DateTimeOffset issuedAt,
        DateTimeOffset expiresAt)
    {
        var tenantBytes = Encoding.UTF8.GetBytes(scope.Tenant.Value);
        var appBytes = Encoding.UTF8.GetBytes(scope.App.Value);
        var streamBytes = Encoding.UTF8.GetBytes(scope.Stream.Value);
        var purposeBytes = Encoding.UTF8.GetBytes(purpose);
        var recipientBytes = Encoding.UTF8.GetBytes(recipient);

        var totalLength =
            16 + // TokenId
            8 +  // IssuedAt ticks
            8 +  // ExpiresAt ticks
            1 +  // Action
            2 + tenantBytes.Length +
            2 + appBytes.Length +
            2 + streamBytes.Length +
            2 + purposeBytes.Length +
            2 + recipientBytes.Length;

        var buffer = new byte[totalLength];
        var span = buffer.AsSpan();
        var offset = 0;

        tokenId.TryWriteBytes(span.Slice(offset, 16));
        offset += 16;

        BinaryPrimitives.WriteInt64BigEndian(span.Slice(offset, 8), issuedAt.UtcTicks);
        offset += 8;

        BinaryPrimitives.WriteInt64BigEndian(span.Slice(offset, 8), expiresAt.UtcTicks);
        offset += 8;

        span[offset++] = (byte)action;

        offset += WriteLengthPrefixed(span.Slice(offset), tenantBytes);
        offset += WriteLengthPrefixed(span.Slice(offset), appBytes);
        offset += WriteLengthPrefixed(span.Slice(offset), streamBytes);
        offset += WriteLengthPrefixed(span.Slice(offset), purposeBytes);
        WriteLengthPrefixed(span.Slice(offset), recipientBytes);

        return buffer;
    }

    private static int WriteLengthPrefixed(Span<byte> destination, ReadOnlySpan<byte> value)
    {
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(0, 2), checked((ushort)value.Length));
        value.CopyTo(destination.Slice(2));
        return 2 + value.Length;
    }

    private static bool TryDeserializePayload(ReadOnlySpan<byte> plaintext, out UnsubscribeTokenPayload? payload)
    {
        payload = null;
        if (plaintext.Length < MinPlaintextBytes)
        {
            return false;
        }

        var offset = 0;
        var tokenId = new Guid(plaintext.Slice(offset, 16));
        offset += 16;

        if (tokenId == Guid.Empty)
        {
            return false;
        }

        var issuedTicks = BinaryPrimitives.ReadInt64BigEndian(plaintext.Slice(offset, 8));
        offset += 8;

        var expiresTicks = BinaryPrimitives.ReadInt64BigEndian(plaintext.Slice(offset, 8));
        offset += 8;

        if (issuedTicks < DateTimeOffset.MinValue.UtcTicks || issuedTicks > DateTimeOffset.MaxValue.UtcTicks ||
            expiresTicks < DateTimeOffset.MinValue.UtcTicks || expiresTicks > DateTimeOffset.MaxValue.UtcTicks)
        {
            return false;
        }

        var issuedAt = new DateTimeOffset(issuedTicks, TimeSpan.Zero);
        var expiresAt = new DateTimeOffset(expiresTicks, TimeSpan.Zero);

        var action = (UnsubscribeTokenAction)plaintext[offset++];
        if (!Enum.IsDefined(action))
        {
            return false;
        }

        if (!TryReadString(plaintext, ref offset, out var tenant) ||
            !TryReadString(plaintext, ref offset, out var app) ||
            !TryReadString(plaintext, ref offset, out var stream) ||
            !TryReadString(plaintext, ref offset, out var purpose) ||
            !TryReadString(plaintext, ref offset, out var recipient))
        {
            return false;
        }

        if (offset != plaintext.Length)
        {
            return false;
        }

        try
        {
            var scope = Scope.Create(TenantId.Create(tenant), AppId.Create(app), StreamId.Create(stream));
            var normalizedRecipient = NormalizeRecipient(recipient);
            var normalizedPurpose = NormalizePurpose(purpose);

            payload = new UnsubscribeTokenPayload(
                tokenId,
                scope,
                normalizedRecipient,
                normalizedPurpose,
                action,
                issuedAt,
                expiresAt);

            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool TryReadString(ReadOnlySpan<byte> source, ref int offset, out string value)
    {
        value = string.Empty;
        if (offset + 2 > source.Length)
        {
            return false;
        }

        var length = BinaryPrimitives.ReadUInt16BigEndian(source.Slice(offset, 2));
        offset += 2;

        if (offset + length > source.Length)
        {
            return false;
        }

        value = Encoding.UTF8.GetString(source.Slice(offset, length));
        offset += length;
        return true;
    }

    private static string NormalizeRecipient(string recipient)
    {
        if (string.IsNullOrWhiteSpace(recipient))
        {
            throw new ArgumentException("A recipient address is required.", nameof(recipient));
        }

        var normalized = recipient.Trim().ToLowerInvariant();
        if (normalized.Length is 0 or > ConsentRecord.MaxRecipientLength)
        {
            throw new ArgumentException(
                $"A recipient must be between 1 and {ConsentRecord.MaxRecipientLength} characters.",
                nameof(recipient));
        }

        if (normalized.Any(char.IsWhiteSpace) || normalized.Any(char.IsControl) || !normalized.Contains('@'))
        {
            throw new ArgumentException(
                "A recipient must be a valid address without whitespace or control characters.",
                nameof(recipient));
        }

        return normalized;
    }

    private static string NormalizePurpose(string purpose)
    {
        if (string.IsNullOrWhiteSpace(purpose))
        {
            throw new ArgumentException("A consent purpose is required.", nameof(purpose));
        }

        var trimmed = purpose.Trim();
        if (trimmed.Length > ConsentRecord.MaxPurposeLength)
        {
            throw new ArgumentException(
                $"A consent purpose must not exceed {ConsentRecord.MaxPurposeLength} characters.",
                nameof(purpose));
        }

        return trimmed;
    }
}
