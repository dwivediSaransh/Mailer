using System;
using Mailer.Domain.Tenancy;

namespace Mailer.Application.Security;

/// <summary>
/// The server-side request context derived from a validated API credential. It carries exactly
/// the tenancy grant the credential was issued for and exposes tenant, app and stream as typed
/// components so callers cannot accidentally treat them as interchangeable strings.
///
/// The grant is server-derived and immutable: there is no constructor or factory that accepts
/// tenant/app/stream identifiers from a request, route, query string or header. Attempting to
/// build one that way throws rather than silently ignoring or favouring the caller's values, so
/// a future endpoint cannot inherit an override by accident.
/// </summary>
public sealed class RequestScope
{
    private RequestScope(Scope scope) => Scope = scope;

    /// <summary>
    /// The server-issued grant this request is authorized for. Never default once created
    /// through <see cref="FromServerGrant"/>.
    /// </summary>
    public Scope Scope { get; }

    /// <summary>The tenant component of the server grant.</summary>
    public TenantId Tenant => Scope.Tenant;

    /// <summary>The application component of the server grant.</summary>
    public AppId App => Scope.App;

    /// <summary>The stream component of the server grant.</summary>
    public StreamId Stream => Scope.Stream;

    /// <summary>
    /// Builds the request context from the credential's server-side grant. The grant is not
    /// consulted, modified or re-read from anything the caller supplied.
    /// </summary>
    /// <param name="scope">The grant carried by the verified credential.</param>
    /// <returns>The immutable request context.</returns>
    /// <exception cref="ArgumentException"><paramref name="scope"/> is default.</exception>
    public static RequestScope FromServerGrant(Scope scope)
    {
        if (scope == default)
        {
            throw new ArgumentException(
                "A request context requires a non-default tenancy grant from the credential.",
                nameof(scope));
        }

        return new RequestScope(scope);
    }

    /// <summary>
    /// Intentionally unavailable for deriving a request context from client input. Any call is a
    /// bug: tenant, app and stream must come only from the server-issued credential grant.
    /// </summary>
    /// <param name="tenantId">A tenant identifier that may have come from a request.</param>
    /// <param name="appId">An app identifier that may have come from a request.</param>
    /// <param name="streamId">A stream identifier that may have come from a request.</param>
    /// <returns>Never returns.</returns>
    /// <exception cref="InvalidOperationException">Always thrown.</exception>
    public static RequestScope FromRequestIdentifiers(
        string? tenantId,
        string? appId,
        string? streamId)
    {
        throw new InvalidOperationException(
            "Tenant/app/stream must be derived from the verified credential grant, not from request identifiers.");
    }

    /// <summary>
    /// Reports whether this request context is authorized for an endpoint that requires exactly
    /// <paramref name="required"/>. Scopes are exact triples: a valid credential for a different
    /// app, stream or tenant is insufficient and must yield 403, never a widened grant.
    /// </summary>
    /// <param name="required">The endpoint's server-defined required scope.</param>
    /// <returns>True only when all three components match.</returns>
    public bool Allows(Scope required) => Scope.Equals(required);

    /// <summary>
    /// Returns the grant in canonical text for logging and diagnostics. Contains no credential or
    /// key material.
    /// </summary>
    public override string ToString() => Scope.ToString();
}