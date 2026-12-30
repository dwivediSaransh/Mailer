using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Domain.Tenancy;

namespace Mailer.Application.Intake;

/// <summary>
/// Outcome of validating the logical sender of an intake request against the request scope.
/// Only <see cref="SenderAuthorizationStatus.Authorized"/> carries a non-null <see cref="Sender"/>,
/// so a caller cannot treat a denial as an authorized sender.
/// </summary>
public enum SenderAuthorizationStatus
{
    /// <summary>The sender identity is verified and owned by the request scope.</summary>
    Authorized,

    /// <summary>No sender identity with the supplied identifier exists.</summary>
    UnknownSender,

    /// <summary>The sender identity exists but was never verified.</summary>
    UnverifiedSender,

    /// <summary>The sender identity is verified but belongs to a different tenant/app/stream than the request scope.</summary>
    ForeignSender,

    /// <summary>The sender identifier or a supplied message header is malformed (blank, CRLF/control characters, or over the bound).</summary>
    InvalidHeader
}

/// <summary>
/// Result of <see cref="SenderAuthorization.Authorize"/>. The result is immutable and does not
/// contain the credential, the presented key or any header payload beyond a bounded reason.
/// </summary>
public sealed record SenderAuthorizationResult
{
    public required SenderAuthorizationStatus Status { get; init; }

    /// <summary>True only when the sender is verified and owned by the request scope.</summary>
    public bool IsAuthorized => Status == SenderAuthorizationStatus.Authorized;

    /// <summary>The validated sender identity; null unless <see cref="Status"/> is <see cref="SenderAuthorizationStatus.Authorized"/>.</summary>
    public SenderIdentity? Sender { get; init; }

    /// <summary>Bounded, non-sensitive machine reason for a denial; empty when authorized.</summary>
    public string Reason { get; init; } = string.Empty;

    internal static SenderAuthorizationResult Authorize(
        SenderAuthorizationStatus status,
        SenderIdentity? sender,
        string reason)
        => new() { Status = status, Sender = sender, Reason = reason };
}

/// <summary>
/// Read-only resolution of a logical sender identity by its opaque request identifier. The port
/// exists so the intake path stays free of persistence details; implementations must return
/// <see cref="SenderIdentity"/> values only and must never fabricate or default an identity.
/// </summary>
public interface ISenderIdentityLookup
{
    /// <summary>
    /// Resolves a sender identity identifier to the stored identity, or false when unknown.
    /// </summary>
    /// <param name="senderIdentityId">The opaque identifier from the intake request.</param>
    /// <param name="identity">The stored identity when found; otherwise default.</param>
    /// <returns>True when the identifier resolves to a stored identity.</returns>
    bool TryGet(string? senderIdentityId, out SenderIdentity identity);
}

/// <summary>Reads a verified sender inside the server-issued scope.</summary>
public interface IScopedSenderIdentityReader
{
    Task<SenderIdentity?> FindVerifiedAsync(
        Scope scope, string senderIdentityId, CancellationToken cancellationToken);
}

/// <summary>
/// Validates the logical sender of an intake request. The sender must be a verified identity owned
/// by exactly the server-issued request scope, and every supplied message header must be free of
/// CRLF (and other control) characters so a header cannot be injected or smuggled past the check.
///
/// The method is pure: it performs no I/O, no lookup beyond <see cref="ISenderIdentityLookup"/> and
/// no logging, and it fails closed with a typed, non-leaking result.
/// </summary>
public static class SenderAuthorization
{
    /// <summary>Upper bound for one message header value, including a display name and address.</summary>
    public const int MaxHeaderValueLength = 254;

    /// <summary>
    /// Validates a sender identifier, the resolved identity and optional From/Reply-To header values.
    /// </summary>
    /// <param name="senderIdentityId">The opaque sender identity identifier from the intake request.</param>
    /// <param name="requestScope">The server-issued tenant/app/stream grant of the request.</param>
    /// <param name="lookup">The identity resolver supplied by the composition root.</param>
    /// <param name="fromHeader">Optional raw From header value; absent means the header is not supplied.</param>
    /// <param name="replyToHeader">Optional raw Reply-To header value; absent means the header is not supplied.</param>
    /// <returns>The authorization result; <see cref="SenderAuthorizationResult.Sender"/> is populated only when authorized.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="lookup"/> is null.</exception>
    public static SenderAuthorizationResult Authorize(
        string? senderIdentityId,
        Scope requestScope,
        ISenderIdentityLookup lookup,
        string? fromHeader = null,
        string? replyToHeader = null)
    {
        ArgumentNullException.ThrowIfNull(lookup);

        if (string.IsNullOrWhiteSpace(senderIdentityId))
        {
            return MissingSenderId();
        }

        if (!TryValidateHeader(fromHeader, "From", out string? fromReason))
        {
            return SenderAuthorizationResult.Authorize(
                SenderAuthorizationStatus.InvalidHeader,
                null,
                fromReason ?? "From header is malformed.");
        }

        if (!TryValidateHeader(replyToHeader, "Reply-To", out string? replyToReason))
        {
            return SenderAuthorizationResult.Authorize(
                SenderAuthorizationStatus.InvalidHeader,
                null,
                replyToReason ?? "Reply-To header is malformed.");
        }

        return AuthorizeResolved(requestScope,
            lookup.TryGet(senderIdentityId.Trim(), out SenderIdentity identity) ? identity : default);
    }

    internal static async Task<SenderAuthorizationResult> AuthorizeScopedAsync(
        string? senderIdentityId, Scope requestScope, IScopedSenderIdentityReader reader,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(senderIdentityId))
        {
            return MissingSenderId();
        }

        SenderIdentity? identity = await reader.FindVerifiedAsync(requestScope, senderIdentityId.Trim(), cancellationToken)
            .ConfigureAwait(false);
        return AuthorizeResolved(requestScope, identity ?? default);
    }

    private static SenderAuthorizationResult MissingSenderId() =>
        SenderAuthorizationResult.Authorize(SenderAuthorizationStatus.InvalidHeader, null, "sender identity id is required.");

    private static SenderAuthorizationResult AuthorizeResolved(Scope requestScope, SenderIdentity identity)
    {
        if (identity == default)
        {
            return SenderAuthorizationResult.Authorize(
                SenderAuthorizationStatus.UnknownSender,
                null,
                "sender identity is unknown.");
        }

        if (!identity.IsVerified)
        {
            return SenderAuthorizationResult.Authorize(
                SenderAuthorizationStatus.UnverifiedSender,
                null,
                "sender identity is not verified.");
        }

        if (!identity.Scope.Equals(requestScope))
        {
            return SenderAuthorizationResult.Authorize(
                SenderAuthorizationStatus.ForeignSender,
                null,
                "sender identity is not owned by the request scope.");
        }

        return SenderAuthorizationResult.Authorize(
            SenderAuthorizationStatus.Authorized,
            identity,
            string.Empty);
    }

    private static bool TryValidateHeader(string? header, string label, out string? reason)
    {
        reason = null;
        if (header is null)
        {
            return true;
        }

        string value = header.Trim();

        if (value.Length == 0)
        {
            reason = $"{label} header must not be empty.";
            return false;
        }

        if (value.Length > MaxHeaderValueLength)
        {
            reason = $"{label} header must not exceed {MaxHeaderValueLength} characters.";
            return false;
        }

        if (value.Any(char.IsControl))
        {
            // \r and \n are the header-injection vectors; any other control character is rejected too
            // so a NUL or ESC cannot split or corrupt a later header in the same field.
            reason = $"{label} header must not contain control characters (CRLF or injection).";
            return false;
        }

        return true;
    }
}
