using System;
using System.Collections.Generic;
using Mailer.Domain.Tenancy;

namespace Mailer.Domain.Routing;

/// <summary>
/// Opaque identifier of an immutable route version. A route version is the pinned, never
/// re-pointed target of an attempt: once created, its text cannot be changed, and two ids are
/// equal only when their text is equal. There is no public constructor or mutator, and no
/// default instance is meaningful.
/// </summary>
public readonly record struct RouteVersionId
{
    /// <summary>Maximum accepted length in characters (ASCII).</summary>
    public const int MaxLength = IdentifierRules.MaxLength;

    /// <summary>The validated identifier text. Never null once created through <see cref="Create"/>.</summary>
    public string Value { get; }

    private RouteVersionId(string value) => Value = value;

    /// <summary>
    /// Creates a route version id, rejecting null, empty, whitespace-padded, over-length or
    /// malformed values.
    /// </summary>
    /// <param name="value">The identifier text; ASCII letters, digits, '.', '_' and '-' only, starting alphanumeric.</param>
    /// <returns>The validated route version id.</returns>
    /// <exception cref="ArgumentException">The value is null or malformed.</exception>
    public static RouteVersionId Create(string? value)
    {
        IdentifierRules.RequireValid(value, nameof(RouteVersionId));

        var text = value!;
        if (text[^1] is '.' or '_' or '-')
        {
            throw new ArgumentException(
                $"{nameof(RouteVersionId)} must not end with '.', '_' or '-'.",
                nameof(value));
        }

        return new RouteVersionId(text);
    }

    /// <summary>
    /// Tries to create a route version id without throwing.
    /// </summary>
    /// <param name="value">The candidate identifier text.</param>
    /// <param name="id">The created id when valid; otherwise <see cref="default"/>.</param>
    /// <returns>True when <paramref name="value"/> is a valid route version id.</returns>
    public static bool TryCreate(string? value, out RouteVersionId id)
    {
        id = default;
        try
        {
            id = Create(value);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Returns the identifier text.</summary>
    public override string ToString() => Value;
}

/// <summary>
/// Per-route dispatch limits. Both values are explicit and positive, so a default or zero limit
/// can never silently become unlimited.
/// </summary>
public readonly record struct RouteLimits
{
    /// <summary>Maximum recipients handled for one dispatch under this route version.</summary>
    public int MaxRecipientsPerDispatch { get; }

    /// <summary>Maximum rendered payload size in bytes for one attempt under this route version.</summary>
    public int MaxPayloadBytes { get; }

    private RouteLimits(int maxRecipientsPerDispatch, int maxPayloadBytes)
    {
        MaxRecipientsPerDispatch = maxRecipientsPerDispatch;
        MaxPayloadBytes = maxPayloadBytes;
    }

    /// <summary>
    /// Creates dispatch limits. A zero or negative limit is rejected because an unlimited or
    /// empty bound must never be inferred from a default.
    /// </summary>
    /// <param name="maxRecipientsPerDispatch">Maximum recipients per dispatch; must be positive.</param>
    /// <param name="maxPayloadBytes">Maximum payload bytes per attempt; must be positive.</param>
    /// <returns>The validated limits.</returns>
    /// <exception cref="ArgumentException">Either bound is zero, negative or over the maximum.</exception>
    public static RouteLimits Create(int maxRecipientsPerDispatch, int maxPayloadBytes)
    {
        if (maxRecipientsPerDispatch <= 0 || maxRecipientsPerDispatch > MaxAllowedRecipients)
        {
            throw new ArgumentException(
                $"Max recipients per dispatch must be between 1 and {MaxAllowedRecipients}.",
                nameof(maxRecipientsPerDispatch));
        }

        if (maxPayloadBytes <= 0 || maxPayloadBytes > MaxAllowedPayloadBytes)
        {
            throw new ArgumentException(
                $"Max payload bytes must be between 1 and {MaxAllowedPayloadBytes}.",
                nameof(maxPayloadBytes));
        }

        return new RouteLimits(maxRecipientsPerDispatch, maxPayloadBytes);
    }

    /// <summary>Maximum accepted recipients per dispatch.</summary>
    public const int MaxAllowedRecipients = 1_000;

    /// <summary>Maximum accepted payload size in bytes (25 MiB).</summary>
    public const int MaxAllowedPayloadBytes = 25 * 1024 * 1024;

    /// <summary>Returns both bounds in canonical form.</summary>
    public override string ToString() => $"{MaxRecipientsPerDispatch} recipients / {MaxPayloadBytes} bytes";
}

/// <summary>
/// The explicit verification state of a route version. There is no implicit "verified" or
/// "enabled" state: a caller must state both, and a route that is not verified cannot be bound
/// to an attempt.
/// </summary>
public enum RouteVerificationState
{
    /// <summary>The route version has not been verified for the transport instance.</summary>
    Unverified,

    /// <summary>The route version was verified against the recorded transport key and instance.</summary>
    Verified,

    /// <summary>The route version is suspended and must not be used until re-verified.</summary>
    Suspended
}

/// <summary>
/// An immutable route version: the pinned version, tenancy scope and sender identity, the
/// transport key and instance that select one adapter, and references (never values) to its
/// options and credentials. It cannot be re-pointed at another scope, identity or instance after
/// construction, and it has no default instance.
/// </summary>
public sealed class RouteVersion
{
    /// <summary>Maximum accepted length in characters for a reference text.</summary>
    public const int MaxReferenceLength = 128;

    /// <summary>The pinned immutable version id. Never default once created through <see cref="Create"/>.</summary>
    public RouteVersionId Id { get; }

    /// <summary>
    /// The pinned tenancy scope (tenant/app/stream). Never default once created through
    /// <see cref="Create"/>.
    /// </summary>
    public Scope Scope { get; }

    /// <summary>
    /// The pinned logical sender identity and its verification state. Never default once created
    /// through <see cref="Create"/>.
    /// </summary>
    public SenderIdentity Identity { get; }

    /// <summary>The neutral transport key that selects the adapter family (for example a SES v2 key).</summary>
    public string TransportKey { get; }

    /// <summary>The transport instance that selects one adapter endpoint or account.</summary>
    public string InstanceId { get; }

    /// <summary>
    /// A reference to the credentials for this route, not a secret value. Never null, empty or
    /// whitespace-padded once created through <see cref="Create"/>.
    /// </summary>
    public string SecretRef { get; }

    /// <summary>A reference to the adapter-specific options for this route, never a secret.</summary>
    public string OptionsRef { get; }

    /// <summary>The validated dispatch limits for this route version.</summary>
    public RouteLimits Limits { get; }

    /// <summary>The explicit verification state; never unknown once created through <see cref="Create"/>.</summary>
    public RouteVerificationState Verification { get; }

    /// <summary>Whether the route may be used for future attempts. Disabled routes are still
    /// representable so a version can be retired or paused without deleting its immutable record.</summary>
    public bool IsEnabled { get; }

    private RouteVersion(
        RouteVersionId id,
        Scope scope,
        SenderIdentity identity,
        string transportKey,
        string instanceId,
        string secretRef,
        string optionsRef,
        RouteLimits limits,
        RouteVerificationState verification,
        bool isEnabled)
    {
        Id = id;
        Scope = scope;
        Identity = identity;
        TransportKey = transportKey;
        InstanceId = instanceId;
        SecretRef = secretRef;
        OptionsRef = optionsRef;
        Limits = limits;
        Verification = verification;
        IsEnabled = isEnabled;
    }

    /// <summary>
    /// Creates an immutable route version from its pinned parts. Every part must be supplied:
    /// there is no overload or factory that invents a scope, identity, instance, key or
    /// reference. The route version is immutable and value-equal to another version with the
    /// same parts.
    /// </summary>
    /// <param name="id">The pinned route version id.</param>
    /// <param name="scope">The pinned tenancy scope (tenant/app/stream).</param>
    /// <param name="identity">The pinned logical sender identity and its verification state.</param>
    /// <param name="transportKey">The neutral transport key selecting the adapter family.</param>
    /// <param name="instanceId">The transport instance selecting one adapter endpoint.</param>
    /// <param name="secretRef">A reference to the credentials, never a secret value.</param>
    /// <param name="optionsRef">A reference to adapter-specific options.</param>
    /// <param name="limits">The validated dispatch limits.</param>
    /// <param name="verification">The explicit verification state.</param>
    /// <param name="isEnabled">Whether the route may be used for future attempts.</param>
    /// <returns>The immutable route version.</returns>
    /// <exception cref="ArgumentException">Any part is default, malformed or a disabled reference.</exception>
    public static RouteVersion Create(
        RouteVersionId id,
        Scope scope,
        SenderIdentity identity,
        string? transportKey,
        string? instanceId,
        string? secretRef,
        string? optionsRef,
        RouteLimits limits,
        RouteVerificationState verification,
        bool isEnabled)
    {
        if (id.Equals(default(RouteVersionId)))
        {
            throw new ArgumentException(
                "A route version requires an explicit route version id; the default id is not allowed.",
                nameof(id));
        }

        if (scope.Equals(default(Scope)))
        {
            throw new ArgumentException(
                "A route version requires a valid tenancy scope; the default scope is not allowed.",
                nameof(scope));
        }

        if (identity.Equals(default(SenderIdentity)))
        {
            throw new ArgumentException(
                "A route version requires an explicit sender identity; the default identity is not allowed.",
                nameof(identity));
        }

        if (!Enum.IsDefined(verification))
        {
            throw new ArgumentOutOfRangeException(
                nameof(verification),
                verification,
                "Unknown route verification state.");
        }

        var key = RequireReference(transportKey, nameof(transportKey));
        var instance = RequireReference(instanceId, nameof(instanceId));
        var secret = RequireReference(secretRef, nameof(secretRef));
        var options = RequireReference(optionsRef, nameof(optionsRef));

        if (string.Equals(secret, options, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "The credential reference must be distinct from the options reference; an options blob cannot stand in for a secret.",
                nameof(secretRef));
        }

        return new RouteVersion(
            id,
            scope,
            identity,
            key,
            instance,
            secret,
            options,
            limits,
            verification,
            isEnabled);
    }

    /// <summary>
    /// Tries to create a route version without throwing.
    /// </summary>
    /// <param name="id">The candidate route version id.</param>
    /// <param name="scope">The candidate tenancy scope.</param>
    /// <param name="identity">The candidate sender identity.</param>
    /// <param name="transportKey">The candidate transport key.</param>
    /// <param name="instanceId">The candidate transport instance.</param>
    /// <param name="secretRef">The candidate credential reference.</param>
    /// <param name="optionsRef">The candidate options reference.</param>
    /// <param name="limits">The candidate limits.</param>
    /// <param name="verification">The candidate verification state.</param>
    /// <param name="isEnabled">Whether the route may be used.</param>
    /// <param name="version">The created version when valid; otherwise <see cref="null"/>.</param>
    /// <returns>True when all parts are valid.</returns>
    public static bool TryCreate(
        RouteVersionId id,
        Scope scope,
        SenderIdentity identity,
        string? transportKey,
        string? instanceId,
        string? secretRef,
        string? optionsRef,
        RouteLimits limits,
        RouteVerificationState verification,
        bool isEnabled,
        out RouteVersion? version)
    {
        version = null;
        try
        {
            version = Create(
                id,
                scope,
                identity,
                transportKey,
                instanceId,
                secretRef,
                optionsRef,
                limits,
                verification,
                isEnabled);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Structural equality: versions are equal only when every pinned part matches, including the
    /// enabled flag. Immutability makes value equality safe for dictionaries and sets.
    /// </summary>
    public bool Equals(RouteVersion? other) =>
        other is not null
        && Id == other.Id
        && Scope == other.Scope
        && EqualityComparer<SenderIdentity>.Default.Equals(Identity, other.Identity)
        && string.Equals(TransportKey, other.TransportKey, StringComparison.Ordinal)
        && string.Equals(InstanceId, other.InstanceId, StringComparison.Ordinal)
        && string.Equals(SecretRef, other.SecretRef, StringComparison.Ordinal)
        && string.Equals(OptionsRef, other.OptionsRef, StringComparison.Ordinal)
        && Limits == other.Limits
        && Verification == other.Verification
        && IsEnabled == other.IsEnabled;

    /// <summary>Structural equality against any object; non-version values are never equal.</summary>
    public override bool Equals(object? obj) => Equals(obj as RouteVersion);

    /// <summary>Hash code over every pinned part so equal versions hash equally.</summary>
    public override int GetHashCode() => HashCode.Combine(
        HashCode.Combine(Id, Scope, Identity, TransportKey, InstanceId, SecretRef),
        HashCode.Combine(OptionsRef, Limits, Verification, IsEnabled));

    /// <summary>Compares two versions by every pinned part.</summary>
    public static bool operator ==(RouteVersion? left, RouteVersion? right) => Equals(left, right);

    /// <summary>Compares two versions by every pinned part.</summary>
    public static bool operator !=(RouteVersion? left, RouteVersion? right) => !Equals(left, right);

    /// <summary>
    /// Canonical log form. Deliberately omits the credential reference: secret references never
    /// appear in route payloads, logs or diagnostic messages.
    /// </summary>
    public override string ToString() =>
        $"{Id} {Scope} {TransportKey}/{InstanceId} ({Verification})";

    private static string RequireReference(string? value, string name)
    {
        if (value is null)
        {
            throw new ArgumentNullException(name);
        }

        if (value.Length == 0)
        {
            throw new ArgumentException($"{name} must not be empty.", name);
        }

        if (value.Length > MaxReferenceLength)
        {
            throw new ArgumentException($"{name} must not exceed {MaxReferenceLength} characters.", name);
        }

        if (!char.IsAsciiLetterOrDigit(value[0]))
        {
            throw new ArgumentException(
                $"{name} must start with an ASCII letter or digit.",
                name);
        }

        foreach (char c in value)
        {
            // References are paths/keys, not secrets: they may contain path separators and
            // colons but never whitespace or control characters.
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-' or '/' or ':'))
            {
                throw new ArgumentException(
                    $"{name} contains an invalid character '{c}'; allowed characters are ASCII letters, digits, '.', '_', '-', '/' and ':'.",
                    name);
            }
        }

        return value;
    }
}