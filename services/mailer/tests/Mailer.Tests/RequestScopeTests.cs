using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Mailer.Api.Security;
using Mailer.Application.Security;
using Mailer.Domain.Security;
using Mailer.Domain.Tenancy;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for the API key authentication handler and the request context it derives:
/// 401 for missing/invalid/expired/revoked keys, denial when the server grant does not cover the
/// required scope (the 403 case), and tenant/app/stream taken from the server grant rather than
/// any request value.
/// </summary>
public sealed class RequestScopeTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.FromHours(5));

    private static Scope CreateScope(
        string tenant = "acme",
        string app = "billing",
        string stream = "transactional")
        => Scope.Create(
            TenantId.Create(tenant),
            AppId.Create(app),
            StreamId.Create(stream));

    private static ApiCredential CreateCredential(
        string rawKey,
        Scope? scope = null,
        DateTimeOffset? expiresAt = null,
        DateTimeOffset? revokedAt = null)
        => ApiCredential.Create(
            Guid.NewGuid(),
            scope ?? CreateScope(),
            rawKey,
            expiresAt,
            revokedAt);

    private static StubCredentialLookup LookupFor(ApiCredential credential) => new(credential);

    private static TestableApiKeyAuthenticationHandler CreateHandler(
        IApiCredentialLookup lookup,
        Func<DateTimeOffset>? clock = null)
        => new(
            new FixedOptionsMonitor<ApiKeyAuthenticationOptions>(new ApiKeyAuthenticationOptions()),
            NullLoggerFactory.Instance,
            UrlEncoder.Default,
            lookup,
            clock ?? (() => Now));

    private static (TestableApiKeyAuthenticationHandler Handler, DefaultHttpContext Context) CreateContext(
        IApiCredentialLookup lookup,
        string? apiKey = null)
    {
        DefaultHttpContext context = new();
        if (apiKey is not null)
        {
            context.Request.Headers[ApiKeyAuthenticationOptions.DefaultHeaderName] = apiKey;
        }

        TestableApiKeyAuthenticationHandler handler = CreateHandler(lookup);
        handler.InitializeAsync(
                new AuthenticationScheme(
                    ApiKeyAuthenticationOptions.DefaultSchemeName,
                    "ApiKey",
                    typeof(ApiKeyAuthenticationHandler)),
                context)
            .GetAwaiter()
            .GetResult();

        return (handler, context);
    }

    private static async Task<AuthenticateResult> AuthenticateAsync(
        IApiCredentialLookup lookup,
        string? apiKey)
    {
        (TestableApiKeyAuthenticationHandler handler, DefaultHttpContext context) = CreateContext(lookup, apiKey);
        AuthenticateResult result = await handler.AuthenticateCoreAsync();
        return result;
    }

    private static async Task<int> StatusCodeAsync(IApiCredentialLookup lookup, string? apiKey)
    {
        (TestableApiKeyAuthenticationHandler handler, DefaultHttpContext context) = CreateContext(lookup, apiKey);
        await handler.AuthenticateCoreAsync();
        return context.Response.StatusCode;
    }

    [Fact]
    public async Task Authenticate_AcceptsValidKeyAndBindsServerGrant()
    {
        const string rawKey = "test-key-0001";
        Scope grant = CreateScope();
        ApiCredential credential = CreateCredential(rawKey, grant);

        AuthenticateResult result = await AuthenticateAsync(LookupFor(credential), rawKey);

        Assert.True(result.Succeeded);
        Assert.NotNull(result.Ticket);

        ClaimsPrincipal principal = result.Ticket!.Principal;
        Assert.Equal(grant.Tenant.Value, principal.FindFirstValue(ApiKeyAuthenticationHandler.TenantClaimType));
        Assert.Equal(grant.App.Value, principal.FindFirstValue(ApiKeyAuthenticationHandler.AppClaimType));
        Assert.Equal(grant.Stream.Value, principal.FindFirstValue(ApiKeyAuthenticationHandler.StreamClaimType));
        Assert.Equal(grant.ToString(), principal.FindFirstValue(ApiKeyAuthenticationHandler.ScopeClaimType));
        Assert.Equal(grant.ToString(), principal.FindFirstValue(ApiKeyAuthenticationHandler.RequestScopeClaimType));
    }

    [Fact]
    public async Task Authenticate_MissingHeaderIs401()
    {
        ApiCredential credential = CreateCredential("test-key-0001");

        AuthenticateResult result = await AuthenticateAsync(LookupFor(credential), null);

        Assert.False(result.Succeeded);
        Assert.Equal("missing_api_key", result.Failure?.Message);
        Assert.Equal(401, await StatusCodeAsync(LookupFor(credential), null));
    }

    [Fact]
    public async Task Authenticate_EmptyAndWhitespaceKeysAre401()
    {
        ApiCredential credential = CreateCredential("test-key-0001");

        foreach (string? key in new[] { string.Empty, "   ", "\t" })
        {
            AuthenticateResult result = await AuthenticateAsync(LookupFor(credential), key);
            Assert.False(result.Succeeded);
            Assert.Equal("missing_api_key", result.Failure?.Message);
            Assert.Equal(401, await StatusCodeAsync(LookupFor(credential), key));
        }
    }

    [Fact]
    public async Task Authenticate_UnknownKeyIs401WithoutCredential()
    {
        ApiCredential credential = CreateCredential("test-key-0001");

        AuthenticateResult result = await AuthenticateAsync(LookupFor(credential), "test-key-9999");

        Assert.False(result.Succeeded);
        Assert.Equal("invalid", result.Failure?.Message);
        Assert.Equal(401, await StatusCodeAsync(LookupFor(credential), "test-key-9999"));
    }

    [Fact]
    public async Task Authenticate_ExpiredKeyIs401OnlyWhenKeyMatches()
    {
        ApiCredential credential = CreateCredential("test-key-0001", expiresAt: Now.AddSeconds(-1));

        AuthenticateResult valid = await AuthenticateAsync(LookupFor(credential), "test-key-0001");
        Assert.False(valid.Succeeded);
        Assert.Equal("expired", valid.Failure?.Message);
        Assert.Equal(401, await StatusCodeAsync(LookupFor(credential), "test-key-0001"));

        // A wrong key must not be reported as expired: no lifecycle disclosure.
        AuthenticateResult wrong = await AuthenticateAsync(LookupFor(credential), "test-key-0002");
        Assert.False(wrong.Succeeded);
        Assert.Equal("invalid", wrong.Failure?.Message);
    }

    [Fact]
    public async Task Authenticate_RevokedKeyIs401OnlyWhenKeyMatches()
    {
        ApiCredential credential = CreateCredential("test-key-0001", revokedAt: Now.AddSeconds(-1));

        AuthenticateResult valid = await AuthenticateAsync(LookupFor(credential), "test-key-0001");
        Assert.False(valid.Succeeded);
        Assert.Equal("revoked", valid.Failure?.Message);
        Assert.Equal(401, await StatusCodeAsync(LookupFor(credential), "test-key-0001"));

        AuthenticateResult wrong = await AuthenticateAsync(LookupFor(credential), "test-key-0002");
        Assert.False(wrong.Succeeded);
        Assert.Equal("invalid", wrong.Failure?.Message);
    }

    [Fact]
    public async Task Authenticate_ExactlyAtExpiryIsExpired()
    {
        ApiCredential credential = CreateCredential("test-key-0001", expiresAt: Now);

        AuthenticateResult result = await AuthenticateAsync(LookupFor(credential), "test-key-0001");

        Assert.False(result.Succeeded);
        Assert.Equal("expired", result.Failure?.Message);
    }

    [Fact]
    public async Task Authenticate_MultiValueHeaderIsRejectedAs401()
    {
        ApiCredential credential = CreateCredential("test-key-0001");
        (TestableApiKeyAuthenticationHandler handler, DefaultHttpContext context) = CreateContext(lookup: LookupFor(credential));
        context.Request.Headers[ApiKeyAuthenticationOptions.DefaultHeaderName] = new[]
        {
            "test-key-0001",
            "test-key-0002"
        };

        AuthenticateResult result = await handler.AuthenticateCoreAsync();

        Assert.False(result.Succeeded);
        Assert.Equal("missing_api_key", result.Failure?.Message);
        Assert.Equal(401, context.Response.StatusCode);
    }

    [Fact]
    public async Task Authenticate_DoesNotTrustRequestTenantAppOrStreamOverrides()
    {
        const string rawKey = "test-key-0001";
        Scope grant = CreateScope("acme", "billing", "transactional");
        ApiCredential credential = CreateCredential(rawKey, grant);
        (TestableApiKeyAuthenticationHandler handler, DefaultHttpContext context) =
            CreateContext(lookup: LookupFor(credential), apiKey: rawKey);

        // Client-supplied overrides that conflict with the server grant must be ignored entirely.
        context.Request.Headers["X-Tenant-Id"] = "globex";
        context.Request.Headers["X-App-Id"] = "support";
        context.Request.Headers["X-Stream-Id"] = "marketing";
        context.Request.QueryString = new QueryString("?tenant=globex&app=support");

        AuthenticateResult result = await handler.AuthenticateCoreAsync();

        Assert.True(result.Succeeded);
        ClaimsPrincipal principal = result.Ticket!.Principal;
        Assert.Equal(grant.Tenant.Value, principal.FindFirstValue(ApiKeyAuthenticationHandler.TenantClaimType));
        Assert.Equal(grant.App.Value, principal.FindFirstValue(ApiKeyAuthenticationHandler.AppClaimType));
        Assert.Equal(grant.Stream.Value, principal.FindFirstValue(ApiKeyAuthenticationHandler.StreamClaimType));
        Assert.NotEqual("globex", principal.FindFirstValue(ApiKeyAuthenticationHandler.TenantClaimType));
        Assert.NotEqual("support", principal.FindFirstValue(ApiKeyAuthenticationHandler.AppClaimType));
        Assert.NotEqual("marketing", principal.FindFirstValue(ApiKeyAuthenticationHandler.StreamClaimType));
    }

    [Fact]
    public async Task Authenticate_KeyNeverAppearsInContext()
    {
        const string rawKey = "test-key-0001";
        ApiCredential credential = CreateCredential(rawKey);

        AuthenticateResult result = await AuthenticateAsync(LookupFor(credential), rawKey);

        Assert.True(result.Succeeded);
        Assert.DoesNotContain(rawKey, result.Ticket!.Principal.ToString());
        Assert.DoesNotContain(
            rawKey,
            result.Ticket!.Principal.FindFirstValue(ApiKeyAuthenticationHandler.ScopeClaimType) ?? string.Empty);
    }

    [Fact]
    public void RequestScope_FromServerGrant_PreservesEveryComponent()
    {
        Scope grant = CreateScope("acme", "billing", "transactional");

        RequestScope requestScope = RequestScope.FromServerGrant(grant);

        Assert.Equal(grant, requestScope.Scope);
        Assert.Equal("acme", requestScope.Tenant.Value);
        Assert.Equal("billing", requestScope.App.Value);
        Assert.Equal("transactional", requestScope.Stream.Value);
        Assert.Equal("acme/billing/transactional", requestScope.ToString());
    }

    [Fact]
    public void RequestScope_FromServerGrant_RejectsDefault()
    {
        Assert.ThrowsAny<ArgumentException>(() => RequestScope.FromServerGrant(default));
    }

    [Fact]
    public void RequestScope_FromRequestIdentifiers_IsAlwaysRejected()
    {
        Assert.Throws<InvalidOperationException>(
            () => RequestScope.FromRequestIdentifiers("globex", "support", "marketing"));
        Assert.Throws<InvalidOperationException>(
            () => RequestScope.FromRequestIdentifiers(null, null, null));
    }

    [Fact]
    public void RequestScope_Allows_ExactScope()
    {
        RequestScope requestScope = RequestScope.FromServerGrant(CreateScope("acme", "billing", "transactional"));

        Assert.True(requestScope.Allows(CreateScope("acme", "billing", "transactional")));
    }

    [Fact]
    public void RequestScope_DeniesInsufficientScope_WhichMapsTo403()
    {
        RequestScope requestScope = RequestScope.FromServerGrant(CreateScope("acme", "billing", "transactional"));

        // Different app: insufficient scope.
        Assert.False(requestScope.Allows(CreateScope("acme", "support", "transactional")));
        // Different stream: insufficient scope.
        Assert.False(requestScope.Allows(CreateScope("acme", "billing", "marketing")));
        // Different tenant: insufficient scope.
        Assert.False(requestScope.Allows(CreateScope("globex", "billing", "transactional")));
        // Same text in another component is still not the same scope.
        Assert.False(requestScope.Allows(CreateScope("billing", "acme", "billing")));
        // Stream identifiers are case-sensitive and not interchangeable.
        Assert.False(requestScope.Allows(CreateScope("acme", "billing", "Transactional")));
        // A scope differing in exactly one component is not equal.
        Assert.False(requestScope.Allows(CreateScope("acme", "billing", "transactional-other")));
    }

    [Fact]
    public void RequestScope_DeniesDefaultGrant()
    {
        RequestScope requestScope = RequestScope.FromServerGrant(CreateScope());

        Assert.False(requestScope.Allows(default));
    }

    private sealed class TestableApiKeyAuthenticationHandler : ApiKeyAuthenticationHandler
    {
        public TestableApiKeyAuthenticationHandler(
            IOptionsMonitor<ApiKeyAuthenticationOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder,
            IApiCredentialLookup lookup,
            Func<DateTimeOffset> clock)
            : base(options, logger, encoder, lookup, clock)
        {
        }

        public Task<AuthenticateResult> AuthenticateCoreAsync() => base.HandleAuthenticateAsync();
    }

    private sealed class StubCredentialLookup : IApiCredentialLookup
    {
        private readonly ApiCredential? _credential;

        public StubCredentialLookup(ApiCredential? credential) => _credential = credential;

        public ApiCredential? FindByPresentedKey(string? presentedKey) =>
            _credential is not null && _credential.MatchesKey(presentedKey) ? _credential : null;
    }

    private sealed class FixedOptionsMonitor<T> : IOptionsMonitor<T>
    {
        public FixedOptionsMonitor(T value) => CurrentValue = value;

        public T CurrentValue { get; }

        public T Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<T, string?> listener) => NullDisposable.Instance;

        private sealed class NullDisposable : IDisposable
        {
            public static readonly NullDisposable Instance = new();

            public void Dispose()
            {
            }
        }
    }
}