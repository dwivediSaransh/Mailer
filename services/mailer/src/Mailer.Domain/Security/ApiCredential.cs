using System;
using System.Security.Cryptography;
using System.Text;
using Mailer.Domain.Tenancy;

namespace Mailer.Domain.Security;

/// <summary>
/// A scoped server API credential persisted as a SHA-256 hash of the bearer key. The raw key is
/// never retained: creation hashes the supplied key and discards it, and every read path exposes
/// only the digest, the tenant/app/stream grant and the expiry/revocation state. The digest is
/// compared in fixed time by <see cref="MatchesKey"/> so verification does not leak prefix matches.
/// </summary>
public sealed class ApiCredential
{
    /// <summary>Maximum accepted length of a raw API key in characters.</summary>
    public const int MaxRawKeyLength = 512;

    /// <summary>Length of a SHA-256 digest in hexadecimal characters.</summary>
    public const int KeyHashLength = 64;

    /// <summary>Opaque credential identifier. Never empty once created through <see cref="Create"/>.</summary>
    public Guid Id { get; }

    /// <summary>The tenant/app/stream grant derived by the server; callers never supply it.</summary>
    public Scope Scope { get; }

    /// <summary>Lowercase SHA-256 hex digest of the raw key; never the raw key itself.</summary>
    public string KeyHash { get; }

    /// <summary>Optional expiry; null means the credential does not expire.</summary>
    public DateTimeOffset? ExpiresAt { get; }

    /// <summary>When the credential was revoked; null when it is not revoked.</summary>
    public DateTimeOffset? RevokedAt { get; }

    private ApiCredential(Guid id, Scope scope, string keyHash, DateTimeOffset? expiresAt, DateTimeOffset? revokedAt)
    {
        Id = id;
        Scope = scope;
        KeyHash = keyHash;
        ExpiresAt = expiresAt;
        RevokedAt = revokedAt;
    }

    /// <summary>
    /// Creates a credential from its opaque id, tenancy scope, raw bearer key and optional
    /// expiry/revocation timestamps. The raw key is hashed immediately and is not stored. A null
    /// expiry means no expiry; a null revocation means the credential is active.
    /// </summary>
    /// <param name="id">The opaque credential identifier.</param>
    /// <param name="scope">The server-derived tenant/app/stream grant.</param>
    /// <param name="rawApiKey">The bearer key; hashed and discarded.</param>
    /// <param name="expiresAt">Optional explicit expiry; null means the credential does not expire.</param>
    /// <param name="revokedAt">Optional explicit revocation time; null means the credential is active.</param>
    /// <returns>The immutable credential holding only the key digest.</returns>
    /// <exception cref="ArgumentException">The id, scope, key or timestamp is default or malformed.</exception>
    public static ApiCredential Create(
        Guid id,
        Scope scope,
        string rawApiKey,
        DateTimeOffset? expiresAt = null,
        DateTimeOffset? revokedAt = null)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("An API credential requires a non-empty record identifier.", nameof(id));
        }

        if (scope.Equals(default(Scope)))
        {
            throw new ArgumentException("An API credential requires a valid tenancy scope.", nameof(scope));
        }

        if (expiresAt is { } expiry && expiry == default)
        {
            throw new ArgumentException("An API credential expiry must be an explicit timestamp.", nameof(expiresAt));
        }

        if (revokedAt is { } revocation && revocation == default)
        {
            throw new ArgumentException("A revocation timestamp must be an explicit timestamp.", nameof(revokedAt));
        }

        return new ApiCredential(id, scope, ComputeKeyHash(rawApiKey), expiresAt, revokedAt);
    }

    /// <summary>
    /// Computes the stored digest: lowercase SHA-256 over the UTF-8 bytes of the raw key. The key
    /// itself is not returned or retained.
    /// </summary>
    /// <param name="rawApiKey">The bearer key to hash.</param>
    /// <returns>The 64-character lowercase hexadecimal SHA-256 digest.</returns>
    /// <exception cref="ArgumentException">The key is empty or exceeds <see cref="MaxRawKeyLength"/>.</exception>
    public static string ComputeKeyHash(string rawApiKey)
    {
        if (string.IsNullOrEmpty(rawApiKey))
        {
            throw new ArgumentException("An API key must not be empty.", nameof(rawApiKey));
        }

        if (rawApiKey.Length > MaxRawKeyLength)
        {
            throw new ArgumentException($"An API key must not exceed {MaxRawKeyLength} characters.", nameof(rawApiKey));
        }

        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(rawApiKey));
        return Convert.ToHexString(digest).ToLowerInvariant();
    }

    /// <summary>
    /// Compares a presented key with the stored digest in fixed time. Null and empty inputs are
    /// hashed like any other value so the comparison path does not depend on key content.
    /// </summary>
    /// <param name="presentedKey">The bearer key presented by the caller, or null.</param>
    /// <returns>True when the digest matches; false otherwise.</returns>
    public bool MatchesKey(string? presentedKey)
    {
        byte[] expected = Convert.FromHexString(KeyHash);
        byte[] actual = SHA256.HashData(Encoding.UTF8.GetBytes(presentedKey ?? string.Empty));
        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    /// <summary>
    /// Reports whether the credential has reached or passed its expiry. A null expiry never expires.
    /// </summary>
    /// <param name="now">The explicit evaluation time.</param>
    /// <returns>True when expired; false otherwise.</returns>
    public bool IsExpiredAt(DateTimeOffset now) => ExpiresAt is { } expiresAt && now >= expiresAt;

    /// <summary>
    /// Reports whether the revocation time has been reached. A null revocation never revokes.
    /// </summary>
    /// <param name="now">The explicit evaluation time.</param>
    /// <returns>True when revoked; false otherwise.</returns>
    public bool IsRevokedAt(DateTimeOffset now) => RevokedAt is { } revokedAt && revokedAt <= now;

    /// <summary>Returns the id, scope and lifecycle state without any key material.</summary>
    public override string ToString() =>
        $"{Id}: {Scope} (expires={ExpiresAt?.ToString("O") ?? "never"}, revoked={RevokedAt is not null})";
}