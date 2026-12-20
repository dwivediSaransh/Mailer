using System;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Mailer.Application.Security;
using Mailer.Domain.Security;
using Mailer.Domain.Tenancy;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Mailer.Api.Security;

/// <summary>
/// Authentication scheme for requests presenting a scoped server API key. Authentication only:
/// it establishes the principal and the request context derived from the credential grant. It does
/// not decide whether a given endpoint is authorized; that comparison uses
/// <see cref="RequestScope.Allows"/> and yields 403 when the grant is insufficient.
/// </summary>
public class ApiKeyAuthenticationHandler : AuthenticationHandler<ApiKeyAuthenticationOptions>
{
    /// <summary>Claim type carrying the tenant of the server-issued grant.</summary>
    public const string TenantClaimType = "mailer_tenant";

    /// <summary>Claim type carrying the app of the server-issued grant.</summary>
    public const string AppClaimType = "mailer_app";

    /// <summary>Claim type carrying the stream of the server-issued grant.</summary>
    public const string StreamClaimType = "mailer_stream";

    /// <summary>Claim type carrying the canonical tenant/app/stream grant.</summary>
    public const string ScopeClaimType = "mailer_scope";

    /// <summary>Claim type carrying the request context derived from that grant.</summary>
    public const string RequestScopeClaimType = "mailer_request_scope";

    private readonly IApiCredentialLookup _lookup;
    private readonly Func<DateTimeOffset> _clock;

    /// <summary>
    /// Creates the handler for the composition root. The clock is the system clock.
    /// </summary>
    public ApiKeyAuthenticationHandler(
        IOptionsMonitor<ApiKeyAuthenticationOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        IApiCredentialLookup lookup)
        : this(options, logger, encoder, lookup, static () => DateTimeOffset.UtcNow)
    {
    }

    /// <summary>
    /// Creates the handler with an explicit clock so callers can test expiry/revocation boundaries
    /// deterministically.
    /// </summary>
    public ApiKeyAuthenticationHandler(
        IOptionsMonitor<ApiKeyAuthenticationOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        IApiCredentialLookup lookup,
        Func<DateTimeOffset> clock)
        : base(options, logger, encoder)
    {
        _lookup = lookup;
        _clock = clock;
    }

    /// <summary>
    /// Validates the presented key and, when valid, returns a principal whose tenant/app/stream
    /// claims come from the credential grant. Missing, malformed, unknown, expired or revoked
    /// keys are rejected with 401 and never carry a partial context.
    /// </summary>
    /// <returns>The authentication result; failure and challenge both map to 401.</returns>
    protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
        Task.FromResult(AuthenticateCore());

    private AuthenticateResult AuthenticateCore()
    {
        if (!Request.Headers.TryGetValue(Options.HeaderName, out StringValues headerValues))
        {
            return Unauthorized("missing_api_key");
        }

        // An ambiguous header (multiple values) is rejected rather than collapsed: the first value
        // is not authoritative and accepting it would let a request smuggle a second key.
        string? presentedKey = headerValues.Count == 1 ? headerValues[0] : null;

        if (string.IsNullOrWhiteSpace(presentedKey))
        {
            return Unauthorized("missing_api_key");
        }

        ApiCredential? credential = _lookup.FindByPresentedKey(presentedKey);
        ApiCredentialVerification verification = new ApiCredentialVerifier().Verify(
            credential,
            presentedKey,
            _clock());

        if (!verification.IsValid || verification.Scope is not { } scope)
        {
            return Unauthorized(verification.Status.ToString().ToLowerInvariant());
        }

        ClaimsIdentity identity = new(
            [
                new Claim(TenantClaimType, scope.Tenant.Value),
                new Claim(AppClaimType, scope.App.Value),
                new Claim(StreamClaimType, scope.Stream.Value),
                new Claim(ScopeClaimType, scope.ToString())
            ],
            authenticationType: Scheme.Name);

        ClaimsPrincipal principal = new(identity);
        RequestScope requestScope = RequestScope.FromServerGrant(scope);
        identity.AddClaim(new Claim(RequestScopeClaimType, requestScope.ToString()));

        return AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name));
    }

    private AuthenticateResult Unauthorized(string reason)
    {
        // Do not log the presented key or its digest; only a non-sensitive reason code.
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers["WWW-Authenticate"] = "ApiKey realm=\"mailer\"";
        return AuthenticateResult.Fail(reason);
    }
}

/// <summary>
/// Configuration for the API key authentication scheme. The header name is the only configurable
/// input; the grant itself never comes from configuration or the request.
/// </summary>
public sealed class ApiKeyAuthenticationOptions : AuthenticationSchemeOptions
{
    /// <summary>Default scheme name used when registering the handler.</summary>
    public const string DefaultSchemeName = "ApiKey";

    /// <summary>Default header carrying the raw API key.</summary>
    public const string DefaultHeaderName = "X-Api-Key";

    /// <summary>Header that carries the raw API key. Never a query string or body field.</summary>
    public string HeaderName { get; set; } = DefaultHeaderName;
}

/// <summary>
/// Resolves a presented API key to the stored credential it belongs to. Implementations perform
/// the key lookup and must never return or log the raw key; the handler owns every lifecycle and
/// scope decision so the lookup stays a dumb, testable seam.
/// </summary>
public interface IApiCredentialLookup
{
    /// <summary>
    /// Returns the credential whose key digest matches the presented key, or null when none matches.
    /// </summary>
    /// <param name="presentedKey">The raw key from the request header, or null.</param>
    /// <returns>The matching credential, or null.</returns>
    ApiCredential? FindByPresentedKey(string? presentedKey);
}