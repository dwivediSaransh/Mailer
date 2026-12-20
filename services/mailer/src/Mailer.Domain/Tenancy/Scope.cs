using System;

namespace Mailer.Domain.Tenancy;

/// <summary>
/// A bounded tenancy scope: one tenant, one app and one stream. Created only through
/// <see cref="Create"/> and immutable, so the app and stream cannot be re-pointed at the tenant after
/// construction. Equality is structural over all three components, which is what keeps scopes scoped.
/// </summary>
public readonly struct Scope : IEquatable<Scope>
{
    /// <summary>
    /// The tenant that owns the scope.
    /// </summary>
    public TenantId Tenant { get; }

    /// <summary>
    /// The application within the tenant. Not caller-overridable after creation.
    /// </summary>
    public AppId App { get; }

    /// <summary>
    /// The stream within the application. Not caller-overridable after creation.
    /// </summary>
    public StreamId Stream { get; }

    private Scope(TenantId tenant, AppId app, StreamId stream)
    {
        Tenant = tenant;
        App = app;
        Stream = stream;
    }

    /// <summary>
    /// Creates a scope from its fully qualified parts. There is no constructor or mutator that accepts a
    /// tenant together with a different app or stream, so the triple cannot be partially overridden.
    /// Every component is validated before construction, so a default or malformed component cannot
    /// produce a scope with an empty tenant, app or stream.
    /// </summary>
    /// <param name="tenant">The owning tenant.</param>
    /// <param name="app">The application within the tenant.</param>
    /// <param name="stream">The stream within the application.</param>
    /// <returns>The immutable scope.</returns>
    /// <exception cref="ArgumentException">A component is default (null text) or malformed.</exception>
    public static Scope Create(TenantId tenant, AppId app, StreamId stream)
    {
        IdentifierRules.RequireValid(tenant.Value, nameof(TenantId));
        IdentifierRules.RequireValid(app.Value, nameof(AppId));
        IdentifierRules.RequireValid(stream.Value, nameof(StreamId));
        return new Scope(tenant, app, stream);
    }

    /// <summary>
    /// Structural equality: scopes are equal only when tenant, app and stream all match.
    /// </summary>
    public bool Equals(Scope other) =>
        Tenant.Equals(other.Tenant) && App.Equals(other.App) && Stream.Equals(other.Stream);

    /// <summary>
    /// Structural equality against any object; non-scope values are never equal.
    /// </summary>
    public override bool Equals(object? obj) => obj is Scope other && Equals(other);

    /// <summary>
    /// Hash code over all three components so equal scopes hash equally in sets and dictionaries.
    /// </summary>
    public override int GetHashCode() => HashCode.Combine(Tenant, App, Stream);

    /// <summary>
    /// Compares two scopes by all three components.
    /// </summary>
    public static bool operator ==(Scope left, Scope right) => left.Equals(right);

    /// <summary>
    /// Compares two scopes by all three components.
    /// </summary>
    public static bool operator !=(Scope left, Scope right) => !left.Equals(right);

    /// <summary>
    /// Returns the tenant, app and stream text in canonical form.
    /// </summary>
    public override string ToString() => $"{Tenant.Value}/{App.Value}/{Stream.Value}";
}