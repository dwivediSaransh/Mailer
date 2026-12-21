using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Mailer.Infrastructure;

/// <summary>
/// Opaque reference to a secret held by a host-side secret store (vault, environment provider,
/// local fixture). The reference is the only form that may be persisted, queued or logged: it
/// carries no secret material and is safe to copy. The resolved value is returned only to the
/// caller that holds the reference and must stay at the host boundary.
/// </summary>
public sealed class SecretReference
{
    /// <summary>Maximum accepted reference length in characters.</summary>
    public const int MaxLength = 512;

    /// <summary>The validated opaque reference text. Never null, empty or padded once created.</summary>
    public string Value { get; }

    private SecretReference(string value) => Value = value;

    /// <summary>
    /// Creates a secret reference, rejecting null, empty, whitespace-padded, over-length or
    /// control-containing values.
    /// </summary>
    /// <param name="value">The opaque reference text.</param>
    /// <returns>The validated secret reference.</returns>
    /// <exception cref="ArgumentException">The value is null, empty, padded, over-length or malformed.</exception>
    public static SecretReference Create(string? value)
    {
        if (value is null)
        {
            throw new ArgumentNullException(nameof(value));
        }

        if (value.Length == 0)
        {
            throw new ArgumentException("A secret reference must not be empty.", nameof(value));
        }

        if (value.Length > MaxLength)
        {
            throw new ArgumentException($"A secret reference must not exceed {MaxLength} characters.", nameof(value));
        }

        if (!string.Equals(value, value.Trim(), StringComparison.Ordinal))
        {
            throw new ArgumentException("A secret reference must not be whitespace-padded.", nameof(value));
        }

        foreach (char c in value)
        {
            if (char.IsControl(c))
            {
                throw new ArgumentException("A secret reference must not contain control characters.", nameof(value));
            }
        }

        return new SecretReference(value);
    }

    /// <summary>
    /// Tries to create a secret reference without throwing.
    /// </summary>
    /// <param name="value">The candidate reference text.</param>
    /// <param name="reference">The created reference when valid; otherwise <see langword="null"/>.</param>
    /// <returns>True when <paramref name="value"/> is a valid secret reference.</returns>
    public static bool TryCreate(string? value, out SecretReference? reference)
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

    /// <summary>
    /// Renders only the type and length, never the reference text or any resolved value, so a
    /// captured log line cannot leak the reference or the secret.
    /// </summary>
    public override string ToString() => $"SecretReference(length={Value.Length})";

        /// <summary>
        /// Compares the opaque reference text ordinally so two references to the same secret are
        /// value-equal without exposing the text.
        /// </summary>
        public override bool Equals(object? obj) =>
            obj is SecretReference other && string.Equals(Value, other.Value, StringComparison.Ordinal);

        /// <summary>Returns a hash for the opaque reference text.</summary>
        public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Value);
    }

/// <summary>Outcome of resolving one opaque secret reference.</summary>
public enum SecretResolutionStatus
{
    /// <summary>The reference was resolved and a non-empty value is available.</summary>
    Resolved,

    /// <summary>No secret is stored for the reference; the caller must fail closed.</summary>
    NotFound,

    /// <summary>The host policy refuses the reference (for example a disallowed store); fail closed.</summary>
    Rejected
}

/// <summary>
/// Typed resolution outcome. Only a resolved result carries the secret value; every other result
/// carries null so a caller cannot mistake a failure for an authorized value. The value must not
/// be serialized, logged or retained by domain or application types.
/// </summary>
public sealed class SecretResolution
{
    /// <summary>The reference that was resolved.</summary>
    public SecretReference Reference { get; }

    /// <summary>The outcome status.</summary>
    public SecretResolutionStatus Status { get; }

    /// <summary>The resolved secret value; non-null only for <see cref="SecretResolutionStatus.Resolved"/>.</summary>
    public string? Value { get; }

    /// <summary>True when a secret value is available.</summary>
    public bool IsResolved => Status == SecretResolutionStatus.Resolved;

    private SecretResolution(SecretReference reference, SecretResolutionStatus status, string? value)
    {
        Reference = reference;
        Status = status;
        Value = status == SecretResolutionStatus.Resolved ? value : null;
    }

    /// <summary>
    /// Creates a resolved result. The value must be non-empty; callers must not log or serialize it.
    /// </summary>
    /// <param name="reference">The resolved opaque reference.</param>
    /// <param name="value">The resolved secret value.</param>
    /// <returns>The resolved outcome.</returns>
    /// <exception cref="ArgumentException">The value is null or empty.</exception>
    public static SecretResolution Resolved(SecretReference reference, string value)
    {
        ArgumentNullException.ThrowIfNull(reference);

        if (string.IsNullOrEmpty(value))
        {
            throw new ArgumentException("A resolved secret must not be empty.", nameof(value));
        }

        return new SecretResolution(reference, SecretResolutionStatus.Resolved, value);
    }

    /// <summary>Creates a not-found result carrying no value.</summary>
    /// <param name="reference">The unresolved opaque reference.</param>
    /// <returns>The not-found outcome.</returns>
    public static SecretResolution NotFound(SecretReference reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        return new SecretResolution(reference, SecretResolutionStatus.NotFound, null);
    }

    /// <summary>Creates a rejected result carrying no value.</summary>
    /// <param name="reference">The refused opaque reference.</param>
    /// <returns>The rejected outcome.</returns>
    public static SecretResolution Rejected(SecretReference reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        return new SecretResolution(reference, SecretResolutionStatus.Rejected, null);
    }
}

/// <summary>
/// Host-only secret resolution. Implementations consult the configured host secret store and
/// return a typed outcome; they perform no credential caching or logging and never persist the
/// value. Core and application types may carry only <see cref="SecretReference"/>; this seam and
/// every resolved value stay in the host/adapter layer.
/// </summary>
public interface ISecretResolver
{
    /// <summary>
    /// Resolves one opaque reference. Implementations must return
    /// <see cref="SecretResolutionStatus.NotFound"/> for an unknown reference and honor cancellation;
    /// a policy refusal is <see cref="SecretResolutionStatus.Rejected"/>. A resolved value is never
    /// returned for any other status.
    /// </summary>
    /// <param name="reference">The opaque reference to resolve.</param>
    /// <param name="cancellationToken">Cancels the store lookup.</param>
    /// <returns>The typed resolution outcome.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="reference"/> is null.</exception>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    Task<SecretResolution> ResolveAsync(SecretReference reference, CancellationToken cancellationToken);
}

/// <summary>
/// Deterministic local-fixture resolver backed by an in-memory map. It has no vault, blob or
/// network dependency; unknown references resolve to <see cref="SecretResolutionStatus.NotFound"/>
/// and cancellation is honored. The map is local fixture configuration only, never a production
/// secret store.
/// </summary>
public sealed class MockSecretResolver : ISecretResolver
{
    private readonly Dictionary<string, string> _secrets;

    /// <summary>
    /// Creates a resolver from reference/value pairs. Duplicate references and empty values are
    /// rejected so the fixture cannot silently shadow an earlier entry.
    /// </summary>
    /// <param name="secrets">The local fixture secrets keyed by opaque reference.</param>
    /// <exception cref="ArgumentException">A key or value is invalid, empty or duplicated.</exception>
    public MockSecretResolver(IEnumerable<KeyValuePair<string, string>> secrets)
    {
        ArgumentNullException.ThrowIfNull(secrets);

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> secret in secrets)
        {
            SecretReference reference = SecretReference.Create(secret.Key);

            if (string.IsNullOrEmpty(secret.Value))
            {
                throw new ArgumentException("A fixture secret value must not be empty.", nameof(secrets));
            }

            if (!map.TryAdd(reference.Value, secret.Value))
            {
                throw new ArgumentException($"Duplicate secret reference '{reference.Value}'.", nameof(secrets));
            }
        }

        _secrets = map;
    }

    /// <inheritdoc/>
    public Task<SecretResolution> ResolveAsync(SecretReference reference, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reference);
        cancellationToken.ThrowIfCancellationRequested();

        SecretResolution resolution = _secrets.TryGetValue(reference.Value, out string? value) && value is not null
                    ? SecretResolution.Resolved(reference, value)
                    : SecretResolution.NotFound(reference);

        return Task.FromResult(resolution);
    }
}