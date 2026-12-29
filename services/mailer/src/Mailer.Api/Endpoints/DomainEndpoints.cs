using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Api.Security;
using Mailer.Application.Domains;
using Mailer.Domain.Tenancy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Mailer.Api.Endpoints;

/// <summary>
/// Maps the scoped domain onboarding and DNS TXT verification endpoints:
/// <list type="bullet">
/// <item><description><c>POST /v1/domains</c> — issues a scoped pending domain challenge and returns required DNS TXT records.</description></item>
/// <item><description><c>POST /v1/domains/{id}/verify</c> — evaluates the challenge against the injected <see cref="IDnsTxtResolver"/> (read-only; never writes DNS).</description></item>
/// <item><description><c>GET /v1/domains/{id}</c> — returns the scoped domain challenge state without revealing foreign-scope records.</description></item>
/// </list>
/// Caller scope is derived strictly from authenticated API credential claims; cross-scope overrides
/// and foreign token ownership claims are denied with 403.
/// </summary>
public static class DomainEndpoints
{
    public const string BasePath = "/v1/domains";

    public const string ForbiddenScopeProblemType = "urn:mailer:problem:forbidden-scope";
    public const string OwnershipConflictProblemType = "urn:mailer:problem:domain-ownership-conflict";
    public const string NotFoundProblemType = "urn:mailer:problem:not-found";

    private const int MaxRequestBytes = 16 * 1024;
    private static readonly JsonSerializerOptions RequestJson = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Persistence-independent port for scoped <see cref="DomainChallenge"/> storage and
    /// cross-scope token ownership lookup.
    /// </summary>
    public interface IDomainChallengePort
    {
        Task<DomainChallenge> CreateChallengeAsync(
            DomainChallenge challenge,
            CancellationToken cancellationToken = default);

        Task<DomainChallenge?> GetChallengeAsync(
            Scope scope,
            Guid challengeId,
            CancellationToken cancellationToken = default);

        Task<DomainChallenge?> FindByTokenAsync(
            string verificationToken,
            CancellationToken cancellationToken = default);

        Task<DomainChallenge> SaveVerificationAsync(
            DomainChallenge challenge,
            CancellationToken cancellationToken = default);
    }

    /// <summary>Request payload for <c>POST /v1/domains</c>.</summary>
    public sealed record CreateDomainRequest(
        string? Domain,
        string? VerificationToken = null,
        string? TenantId = null,
        string? AppId = null,
        string? StreamId = null);

    /// <summary>Required DNS record instruction returned for domain onboarding.</summary>
    public sealed record RequiredDnsRecordDto(
        string Type,
        string Name,
        string Value);

    /// <summary>Scoped domain onboarding and verification response DTO.</summary>
    public sealed record DomainChallengeResponse(
        Guid Id,
        string TenantId,
        string AppId,
        string StreamId,
        string Domain,
        string Status,
        IReadOnlyList<RequiredDnsRecordDto> RequiredRecords,
        DateTimeOffset CreatedAt,
        DateTimeOffset? LastCheckedAt,
        DateTimeOffset? VerifiedAt,
        string? FailureReason,
        bool DriftDetected,
        bool RouteDisabled);

    /// <summary>
    /// Maps <c>POST /v1/domains</c>, <c>POST /v1/domains/{id}/verify</c>, and
    /// <c>GET /v1/domains/{id}</c> behind API key authorization.
    /// </summary>
    public static IEndpointRouteBuilder MapDomainEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var group = endpoints
            .MapGroup(BasePath)
            .RequireAuthorization();

        group.MapPost(string.Empty, CreateDomainAsync).WithName("CreateDomainChallenge");
        group.MapPost("/{id}/verify", VerifyDomainAsync).WithName("VerifyDomainChallenge");
        group.MapGet("/{id}", GetDomainAsync).WithName("GetDomainChallenge");

        return endpoints;
    }

    private static async Task<IResult> CreateDomainAsync(
        ClaimsPrincipal principal,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        if (!TryResolveScope(principal, out var scope))
        {
            return ApiProblem.Problem(
                StatusCodes.Status401Unauthorized,
                ApiProblem.Unauthenticated,
                "Unauthorized",
                "A valid scoped credential is required.",
                BasePath,
                context);
        }

        var parseResult = await TryReadRequestAsync(context, cancellationToken).ConfigureAwait(false);

        if (parseResult.Error is not null)
        {
            return parseResult.Error;
        }

        var request = parseResult.Request!;
        if (!ValidateScopeMatch(scope, request, BasePath, context, out var scopeError))
        {
            return scopeError!;
        }

        var port = context.RequestServices.GetService<IDomainChallengePort>();
        if (port is null)
        {
            return ApiProblem.Problem(
                StatusCodes.Status503ServiceUnavailable,
                ApiProblem.PrecommitUnavailable,
                "Service unavailable",
                "Domain challenge store is not configured.",
                BasePath,
                context);
        }

        var clock = context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
        var token = string.IsNullOrWhiteSpace(request.VerificationToken)
            ? $"mailer-verify-{Guid.NewGuid():N}"
            : request.VerificationToken.Trim();

        DomainChallenge pending;
        try
        {
            pending = DomainChallenge.CreatePending(
                Guid.NewGuid(),
                scope,
                request.Domain,
                token,
                clock.GetUtcNow());
        }
        catch (ArgumentException ex)
        {
            return ApiProblem.Problem(
                StatusCodes.Status400BadRequest,
                ApiProblem.InvalidRequest,
                "Validation failed",
                ex.Message,
                BasePath,
                context);
        }

        try
        {
            var existingOwner = await port.FindByTokenAsync(pending.VerificationToken, cancellationToken)
                .ConfigureAwait(false);
            if (existingOwner is not null
                && (existingOwner.Scope != pending.Scope
                    || !string.Equals(existingOwner.Domain, pending.Domain, StringComparison.Ordinal)))
            {
                return ApiProblem.Problem(
                    StatusCodes.Status403Forbidden,
                    OwnershipConflictProblemType,
                    "Forbidden",
                    "Verification token is owned by another scope or domain.",
                    BasePath,
                    context);
            }

            var created = await port.CreateChallengeAsync(pending, cancellationToken).ConfigureAwait(false);
            var response = ToResponse(created, driftDetected: false, routeDisabled: false);
            return Results.Created($"{BasePath}/{created.Id}", response);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("not configured", StringComparison.OrdinalIgnoreCase))
        {
            return ApiProblem.Problem(
                StatusCodes.Status503ServiceUnavailable,
                ApiProblem.PrecommitUnavailable,
                "Service unavailable",
                "Domain challenge store is not configured.",
                BasePath,
                context);
        }
        catch (InvalidOperationException)
        {
            return ApiProblem.Problem(
                StatusCodes.Status403Forbidden,
                OwnershipConflictProblemType,
                "Forbidden",
                "Verification token is owned by another scope or domain.",
                BasePath,
                context);
        }
    }

    private static async Task<IResult> VerifyDomainAsync(
        string id,
        ClaimsPrincipal principal,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var instance = $"{BasePath}/{id}/verify";

        if (!TryResolveScope(principal, out var scope))
        {
            return ApiProblem.Problem(
                StatusCodes.Status401Unauthorized,
                ApiProblem.Unauthenticated,
                "Unauthorized",
                "A valid scoped credential is required.",
                instance,
                context);
        }

        if (!Guid.TryParse(id, out var challengeId) || challengeId == Guid.Empty)
        {
            return ApiProblem.Problem(
                StatusCodes.Status400BadRequest,
                ApiProblem.InvalidRequest,
                "Validation failed",
                "A valid non-empty domain challenge ID is required.",
                instance,
                context);
        }

        var port = context.RequestServices.GetService<IDomainChallengePort>();
        var dnsResolver = context.RequestServices.GetService<IDnsTxtResolver>();
        if (port is null || dnsResolver is null)
        {
            return ApiProblem.Problem(
                StatusCodes.Status503ServiceUnavailable,
                ApiProblem.PrecommitUnavailable,
                "Service unavailable",
                "Domain verification dependencies are not configured.",
                instance,
                context);
        }

        var clock = context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;

        try
        {
            var challenge = await port.GetChallengeAsync(scope, challengeId, cancellationToken).ConfigureAwait(false);
            if (challenge is null)
            {
                return ApiProblem.Problem(
                    StatusCodes.Status404NotFound,
                    NotFoundProblemType,
                    "Not found",
                    "The domain challenge was not found.",
                    instance,
                    context);
            }

            var tokenOwner = await port.FindByTokenAsync(challenge.VerificationToken, cancellationToken)
                .ConfigureAwait(false);
            if (tokenOwner is not null
                && (tokenOwner.Scope != challenge.Scope
                    || !string.Equals(tokenOwner.Domain, challenge.Domain, StringComparison.Ordinal)))
            {
                var failed = challenge.MarkFailed(clock.GetUtcNow(), "token_ownership_conflict");
                await port.SaveVerificationAsync(failed, cancellationToken).ConfigureAwait(false);
                return ApiProblem.Problem(
                    StatusCodes.Status403Forbidden,
                    OwnershipConflictProblemType,
                    "Forbidden",
                    "Verification token is owned by another scope or domain.",
                    instance,
                    context);
            }

            var verifier = new DomainVerificationService(dnsResolver, clock);
            var outcome = await verifier.VerifyAsync(challenge, route: null, cancellationToken).ConfigureAwait(false);
            var saved = await port.SaveVerificationAsync(outcome.Challenge, cancellationToken).ConfigureAwait(false);

            return Results.Ok(ToResponse(saved, outcome.DriftDetected, outcome.RouteDisabled));
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("not configured", StringComparison.OrdinalIgnoreCase))
        {
            return ApiProblem.Problem(
                StatusCodes.Status503ServiceUnavailable,
                ApiProblem.PrecommitUnavailable,
                "Service unavailable",
                "Domain verification dependencies are not configured.",
                instance,
                context);
        }
    }

    private static async Task<IResult> GetDomainAsync(
        string id,
        ClaimsPrincipal principal,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var instance = $"{BasePath}/{id}";

        if (!TryResolveScope(principal, out var scope))
        {
            return ApiProblem.Problem(
                StatusCodes.Status401Unauthorized,
                ApiProblem.Unauthenticated,
                "Unauthorized",
                "A valid scoped credential is required.",
                instance,
                context);
        }

        if (!Guid.TryParse(id, out var challengeId) || challengeId == Guid.Empty)
        {
            return ApiProblem.Problem(
                StatusCodes.Status400BadRequest,
                ApiProblem.InvalidRequest,
                "Validation failed",
                "A valid non-empty domain challenge ID is required.",
                instance,
                context);
        }

        var port = context.RequestServices.GetService<IDomainChallengePort>();
        if (port is null)
        {
            return ApiProblem.Problem(
                StatusCodes.Status503ServiceUnavailable,
                ApiProblem.PrecommitUnavailable,
                "Service unavailable",
                "Domain challenge store is not configured.",
                instance,
                context);
        }

        try
        {
            var challenge = await port.GetChallengeAsync(scope, challengeId, cancellationToken).ConfigureAwait(false);
            if (challenge is null)
            {
                return ApiProblem.Problem(
                    StatusCodes.Status404NotFound,
                    NotFoundProblemType,
                    "Not found",
                    "The domain challenge was not found.",
                    instance,
                    context);
            }

            return Results.Ok(ToResponse(challenge, driftDetected: false, routeDisabled: false));
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("not configured", StringComparison.OrdinalIgnoreCase))
        {
            return ApiProblem.Problem(
                StatusCodes.Status503ServiceUnavailable,
                ApiProblem.PrecommitUnavailable,
                "Service unavailable",
                "Domain challenge store is not configured.",
                instance,
                context);
        }
    }

    private static async Task<(CreateDomainRequest? Request, IResult? Error)> TryReadRequestAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        if (context.Request.ContentLength is > MaxRequestBytes)
        {
            return (null, ApiProblem.Problem(
                StatusCodes.Status413PayloadTooLarge,
                ApiProblem.PayloadTooLarge,
                "Payload too large",
                $"Request body exceeds {MaxRequestBytes} bytes.",
                BasePath,
                context));
        }

        using var reader = new StreamReader(context.Request.Body);
        var raw = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (null, ApiProblem.Problem(
                StatusCodes.Status400BadRequest,
                ApiProblem.InvalidRequest,
                "Validation failed",
                "A JSON request body with a domain is required.",
                BasePath,
                context));
        }

        if (raw.Length > MaxRequestBytes)
        {
            return (null, ApiProblem.Problem(
                StatusCodes.Status413PayloadTooLarge,
                ApiProblem.PayloadTooLarge,
                "Payload too large",
                $"Request body exceeds {MaxRequestBytes} bytes.",
                BasePath,
                context));
        }

        try
        {
            var request = JsonSerializer.Deserialize<CreateDomainRequest>(raw, RequestJson);
            if (request is null)
            {
                return (null, ApiProblem.Problem(
                    StatusCodes.Status400BadRequest,
                    ApiProblem.InvalidRequest,
                    "Validation failed",
                    "A JSON request body with a domain is required.",
                    BasePath,
                    context));
            }

            return (request, null);
        }
        catch (JsonException)
        {
            return (null, ApiProblem.Problem(
                StatusCodes.Status400BadRequest,
                ApiProblem.InvalidRequest,
                "Validation failed",
                "The request body is not valid JSON.",
                BasePath,
                context));
        }
    }

    private static bool ValidateScopeMatch(
        Scope callerScope,
        CreateDomainRequest request,
        string instance,
        HttpContext context,
        out IResult? errorResult)
    {
        errorResult = null;

        if ((!string.IsNullOrWhiteSpace(request.TenantId)
                && !string.Equals(request.TenantId.Trim(), callerScope.Tenant.Value, StringComparison.Ordinal))
            || (!string.IsNullOrWhiteSpace(request.AppId)
                && !string.Equals(request.AppId.Trim(), callerScope.App.Value, StringComparison.Ordinal))
            || (!string.IsNullOrWhiteSpace(request.StreamId)
                && !string.Equals(request.StreamId.Trim(), callerScope.Stream.Value, StringComparison.Ordinal)))
        {
            errorResult = ApiProblem.Problem(
                StatusCodes.Status403Forbidden,
                ForbiddenScopeProblemType,
                "Forbidden",
                "Requested scope does not match credential scope.",
                instance,
                context);
            return false;
        }

        return true;
    }

    private static DomainChallengeResponse ToResponse(
        DomainChallenge challenge,
        bool driftDetected,
        bool routeDisabled) =>
        new(
            challenge.Id,
            challenge.Scope.Tenant.Value,
            challenge.Scope.App.Value,
            challenge.Scope.Stream.Value,
            challenge.Domain,
            challenge.Status switch
            {
                DomainVerificationStatus.Pending => "pending",
                DomainVerificationStatus.Verified => "verified",
                DomainVerificationStatus.Failed => "failed",
                _ => "unknown"
            },
            new[]
            {
                new RequiredDnsRecordDto("TXT", challenge.ChallengeRecordName, challenge.VerificationToken)
            },
            challenge.CreatedAt,
            challenge.LastCheckedAt,
            challenge.VerifiedAt,
            challenge.FailureReason,
            driftDetected,
            routeDisabled);

    private static bool TryResolveScope(ClaimsPrincipal principal, out Scope scope)
    {
        scope = default;
        var tenant = principal.FindFirst(ApiKeyAuthenticationHandler.TenantClaimType)?.Value;
        var app = principal.FindFirst(ApiKeyAuthenticationHandler.AppClaimType)?.Value;
        var stream = principal.FindFirst(ApiKeyAuthenticationHandler.StreamClaimType)?.Value;

        if (string.IsNullOrWhiteSpace(tenant)
            || string.IsNullOrWhiteSpace(app)
            || string.IsNullOrWhiteSpace(stream))
        {
            return false;
        }

        try
        {
            scope = Scope.Create(
                TenantId.Create(tenant),
                AppId.Create(app),
                StreamId.Create(stream));
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
