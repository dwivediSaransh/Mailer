using System;
using Mailer.Domain.Security;
using Mailer.Domain.Tenancy;

namespace Mailer.Application.Security;

/// <summary>Outcome of checking a presented API key against a stored credential.</summary>
public enum ApiCredentialStatus
{
    Valid,
    Invalid,
    Expired,
    Revoked
}

/// <summary>
/// Typed verification result. Only a valid result carries the server-derived scope; every other
/// result carries null so a handler cannot treat a failed check as authorized. The result never
/// contains the presented key or its digest.
/// </summary>
public sealed class ApiCredentialVerification
{
    public ApiCredentialStatus Status { get; }

    public Scope? Scope { get; }

    public bool IsValid => Status == ApiCredentialStatus.Valid;

    private ApiCredentialVerification(ApiCredentialStatus status, Scope? scope)
    {
        Status = status;
        Scope = status == ApiCredentialStatus.Valid ? scope : null;
    }

    internal static ApiCredentialVerification Valid(ApiCredential credential) =>
        new(ApiCredentialStatus.Valid, credential.Scope);

    internal static ApiCredentialVerification Invalid() => new(ApiCredentialStatus.Invalid, null);

    internal static ApiCredentialVerification Expired() => new(ApiCredentialStatus.Expired, null);

    internal static ApiCredentialVerification Revoked() => new(ApiCredentialStatus.Revoked, null);
}

/// <summary>
/// Pure verifier for a stored credential and a presented bearer key. It compares the SHA-256
/// digest in constant time, then applies revocation and expiry only after the key matches, so a
/// wrong key never receives an expired/revoked status. It performs no I/O, lookup or logging;
/// callers resolve the candidate credential first.
/// </summary>
public sealed class ApiCredentialVerifier
{
    /// <summary>
    /// Verifies a presented key against a candidate credential at an explicit time.
    /// </summary>
    /// <param name="credential">The candidate stored credential, or null when no record was found.</param>
    /// <param name="presentedKey">The bearer key presented by the caller, or null.</param>
    /// <param name="now">The explicit evaluation time.</param>
    /// <returns>The verification outcome and the scope only when valid.</returns>
    public ApiCredentialVerification Verify(ApiCredential? credential, string? presentedKey, DateTimeOffset now)
    {
        if (credential is null)
        {
            return ApiCredentialVerification.Invalid();
        }

        // The digest comparison happens before any lifecycle check so the returned status cannot
        // disclose expiry/revocation to a caller that did not present the matching key.
        if (!credential.MatchesKey(presentedKey))
        {
            return ApiCredentialVerification.Invalid();
        }

        if (credential.IsRevokedAt(now))
        {
            return ApiCredentialVerification.Revoked();
        }

        if (credential.IsExpiredAt(now))
        {
            return ApiCredentialVerification.Expired();
        }

        return ApiCredentialVerification.Valid(credential);
    }
}