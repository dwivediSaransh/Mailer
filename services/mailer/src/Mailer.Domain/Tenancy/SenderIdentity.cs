using System;

namespace Mailer.Domain.Tenancy;

/// <summary>
/// The explicit verification state of a sender identity. There is no implicit "verified"
/// state: a caller must state whether the identity is verified and by which method.
/// </summary>
public enum SenderVerificationStatus
{
    /// <summary>The sender identity has not been verified.</summary>
    Unverified,

    /// <summary>The sender identity has been verified by the recorded method.</summary>
    Verified
}

/// <summary>
/// A sender identity bound to exactly one tenancy scope (tenant/app/stream) and carrying an
/// explicit verification state and method. It is immutable, value-equal, and cannot be produced
/// with a default scope, an unknown verification state or an empty method, so a default or
/// placeholder identity can never be mistaken for a real one.
/// </summary>
public readonly record struct SenderIdentity
{
    /// <summary>
    /// Maximum accepted verification method length in characters.
    /// </summary>
    public const int MaxVerificationMethodLength = 64;

    /// <summary>
    /// The tenancy scope that owns the identity. Never default once created through
    /// <see cref="Create"/>.
    /// </summary>
    public Scope Scope { get; }

    /// <summary>
    /// The explicit verification state. Never unknown once created through <see cref="Create"/>.
    /// </summary>
    public SenderVerificationStatus Verification { get; }

    /// <summary>
    /// The recorded verification method, for example a DNS-based DKIM check or a manual
    /// review. Never null, empty or whitespace-padded once created through <see cref="Create"/>.
    /// </summary>
    public string VerificationMethod { get; }

    private SenderIdentity(Scope scope, SenderVerificationStatus verification, string verificationMethod)
    {
        Scope = scope;
        Verification = verification;
        VerificationMethod = verificationMethod;
    }

    /// <summary>
    /// Creates a sender identity from its owning scope and its explicit verification state and
    /// method. Every part must be supplied; there is no overload or factory that invents a
    /// verification state or a default identity.
    /// </summary>
    /// <param name="scope">The tenant/app/stream scope that owns the identity.</param>
    /// <param name="verification">The explicit verification state.</param>
    /// <param name="verificationMethod">The recorded verification method.</param>
    /// <returns>The immutable sender identity.</returns>
    /// <exception cref="ArgumentException">The scope is default, the verification state is unknown, or the method is null, empty or malformed.</exception>
    public static SenderIdentity Create(Scope scope, SenderVerificationStatus verification, string? verificationMethod)
    {
        if (scope.Equals(default(Scope)))
        {
            throw new ArgumentException(
                "A sender identity requires a valid tenancy scope; the default scope is not allowed.",
                nameof(scope));
        }

        if (!Enum.IsDefined(verification))
        {
            throw new ArgumentOutOfRangeException(
                nameof(verification),
                verification,
                "Unknown verification state.");
        }

        var method = RequireVerificationMethod(verificationMethod);
        return new SenderIdentity(scope, verification, method);
    }

    /// <summary>
    /// Tries to create a sender identity without throwing.
    /// </summary>
    /// <param name="scope">The tenant/app/stream scope that owns the identity.</param>
    /// <param name="verification">The explicit verification state.</param>
    /// <param name="verificationMethod">The recorded verification method.</param>
    /// <param name="identity">The created identity when valid; otherwise <see cref="default"/>.</param>
    /// <returns>True when all parts are valid.</returns>
    public static bool TryCreate(
        Scope scope,
        SenderVerificationStatus verification,
        string? verificationMethod,
        out SenderIdentity identity)
    {
        identity = default;
        try
        {
            identity = Create(scope, verification, verificationMethod);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// True when the identity carries the explicit verified state; false for unverified.
    /// </summary>
    public bool IsVerified => Verification == SenderVerificationStatus.Verified;

    /// <summary>
    /// Returns the owning scope and the recorded verification state and method in canonical form.
    /// </summary>
    public override string ToString() => $"{Scope} ({Verification}/{VerificationMethod})";

    private static string RequireVerificationMethod(string? verificationMethod)
    {
        if (verificationMethod is null)
        {
            throw new ArgumentNullException(nameof(verificationMethod));
        }

        if (verificationMethod.Length == 0)
        {
            throw new ArgumentException("Verification method must not be empty.", nameof(verificationMethod));
        }

        if (verificationMethod.Length > MaxVerificationMethodLength)
        {
            throw new ArgumentException(
                $"Verification method must not exceed {MaxVerificationMethodLength} characters.",
                nameof(verificationMethod));
        }

        foreach (char c in verificationMethod)
        {
            // Reuse of IdentifierRules is not possible: it is internal to TenantId.cs and this
            // story may not widen that file. The rules are the same and applied per character.
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-'))
            {
                throw new ArgumentException(
                    "Verification method must contain only ASCII letters, digits, '.', '_' and '-'.",
                    nameof(verificationMethod));
            }
        }

        if (!char.IsAsciiLetterOrDigit(verificationMethod[0]))
        {
            throw new ArgumentException(
                "Verification method must start with an ASCII letter or digit.",
                nameof(verificationMethod));
        }

        return verificationMethod;
    }
}