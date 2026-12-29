using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Api.Security;
using Mailer.Application.Status;
using Mailer.Domain.Tenancy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Mailer.Api.Endpoints;

/// <summary>
/// Maps the scoped cursor-paginated delivery event query endpoint: <c>GET /v1/events</c>.
///
/// The caller's tenant and application scope are derived strictly from the authenticated API
/// credential claims. Explicit <c>tenantId</c>, <c>appId</c>, or <c>streamId</c> query filters that
/// differ from the credential scope are rejected with 403, foreign message/recipient IDs yield an
/// empty page without revealing existence, and quarantined or provider/recipient-sensitive fields
/// are never returned.
/// </summary>
public static class EventQueryEndpoints
{
    public const string BasePath = "/v1/events";

    public const string ForbiddenScopeProblemType = "urn:mailer:problem:forbidden-scope";

    /// <summary>Default page size when no limit query parameter is supplied.</summary>
    public const int DefaultPageSize = EventPageCursor.DefaultPageSize;

    /// <summary>Maximum allowed page size for a single event query request.</summary>
    public const int MaxPageSize = EventPageCursor.MaxPageSize;

    /// <summary>Validated request passed to <see cref="IEventQueryReader"/>.</summary>
    public sealed record EventQueryRequest(
        TenantId Tenant,
        AppId App,
        Guid? MessageId,
        Guid? RecipientId,
        string? Cursor,
        int Limit);

    /// <summary>Masked, tenant/app-scoped delivery event item.</summary>
    public sealed record EventQueryItemDto(
        string EventId,
        Guid MessageId,
        Guid RecipientId,
        Guid? AttemptId,
        string Type,
        DateTimeOffset OccurredAt,
        DateTimeOffset ObservedAt,
        string ProvenanceClass,
        string StreamId);

    /// <summary>Cursor-paginated response for <c>GET /v1/events</c>.</summary>
    public sealed record EventQueryResponse(
        IReadOnlyList<EventQueryItemDto> Items,
        string? NextCursor,
        bool HasMore,
        int Limit);

    /// <summary>
    /// Persistence-independent port for reading scoped, masked, cursor-paginated delivery events.
    /// </summary>
    public interface IEventQueryReader
    {
        Task<EventQueryResponse> ReadAsync(
            EventQueryRequest query,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Maps <c>GET /v1/events</c> behind API key authorization.
    /// </summary>
    public static IEndpointRouteBuilder MapEventQueryEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints
            .MapGet(BasePath, QueryEventsAsync)
            .RequireAuthorization()
            .WithName("QueryEvents");

        return endpoints;
    }

    private static async Task<IResult> QueryEventsAsync(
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

        if (!TryParseRequest(context.Request.Query, scope, context, out var request, out var errorResult))
        {
            return errorResult!;
        }

        var reader = context.RequestServices.GetService<IEventQueryReader>();
        if (reader is null)
        {
            return ApiProblem.Problem(
                StatusCodes.Status503ServiceUnavailable,
                ApiProblem.PrecommitUnavailable,
                "Service unavailable",
                "Event query reader is not configured.",
                BasePath,
                context);
        }

        try
        {
            EventQueryResponse response = await reader
                .ReadAsync(request!, cancellationToken)
                .ConfigureAwait(false);

            return Results.Ok(response);
        }
        catch (InvalidOperationException)
        {
            return ApiProblem.Problem(
                StatusCodes.Status503ServiceUnavailable,
                ApiProblem.PrecommitUnavailable,
                "Service unavailable",
                "Event query reader is not configured.",
                BasePath,
                context);
        }
        catch (ArgumentException)
        {
            return ApiProblem.Problem(
                StatusCodes.Status400BadRequest,
                ApiProblem.InvalidRequest,
                "Bad request",
                "The event query parameters are invalid.",
                BasePath,
                context);
        }
    }

    private static bool TryParseRequest(
        IQueryCollection query,
        Scope callerScope,
        HttpContext context,
        out EventQueryRequest? request,
        out IResult? errorResult)
    {
        request = null;
        errorResult = null;

        var requestedTenant = FirstNonEmpty(query["tenantId"].ToString(), query["tenant"].ToString());
        var requestedApp = FirstNonEmpty(query["appId"].ToString(), query["app"].ToString());
        var requestedStream = FirstNonEmpty(query["streamId"].ToString(), query["stream"].ToString());

        if ((requestedTenant is not null && !string.Equals(requestedTenant, callerScope.Tenant.Value, StringComparison.Ordinal)) ||
            (requestedApp is not null && !string.Equals(requestedApp, callerScope.App.Value, StringComparison.Ordinal)) ||
            (requestedStream is not null && !string.Equals(requestedStream, callerScope.Stream.Value, StringComparison.Ordinal)))
        {
            errorResult = ApiProblem.Problem(
                StatusCodes.Status403Forbidden,
                ForbiddenScopeProblemType,
                "Forbidden",
                "Requested scope filter exceeds the credential's authorized scope.",
                BasePath,
                context);
            return false;
        }

        if (!TryParseOptionalGuid(query, "messageId", context, out var messageId, out errorResult) ||
            !TryParseOptionalGuid(query, "recipientId", context, out var recipientId, out errorResult))
        {
            return false;
        }

        int limit = DefaultPageSize;
        if (query.ContainsKey("limit"))
        {
            var limitText = query["limit"].ToString();
            if (!int.TryParse(limitText, NumberStyles.Integer, CultureInfo.InvariantCulture, out limit) ||
                limit < 1 ||
                limit > MaxPageSize)
            {
                errorResult = ApiProblem.Problem(
                    StatusCodes.Status400BadRequest,
                    ApiProblem.InvalidRequest,
                    "Bad request",
                    $"Page limit must be between 1 and {MaxPageSize}.",
                    BasePath,
                    context);
                return false;
            }
        }

        string? cursor = null;
        if (query.ContainsKey("cursor"))
        {
            var cursorText = query["cursor"].ToString();
            if (string.IsNullOrWhiteSpace(cursorText) || !EventPageCursor.TryParse(cursorText, out _))
            {
                errorResult = ApiProblem.Problem(
                    StatusCodes.Status400BadRequest,
                    ApiProblem.InvalidRequest,
                    "Bad request",
                    "The event query cursor is malformed.",
                    BasePath,
                    context);
                return false;
            }

            cursor = cursorText;
        }

        request = new EventQueryRequest(
            callerScope.Tenant,
            callerScope.App,
            messageId,
            recipientId,
            cursor,
            limit);
        return true;
    }

    private static bool TryParseOptionalGuid(
        IQueryCollection query,
        string key,
        HttpContext context,
        out Guid? value,
        out IResult? errorResult)
    {
        value = null;
        errorResult = null;

        if (!query.ContainsKey(key))
        {
            return true;
        }

        var raw = query[key].ToString();
        if (!Guid.TryParse(raw, out var parsed) || parsed == Guid.Empty)
        {
            errorResult = ApiProblem.Problem(
                StatusCodes.Status400BadRequest,
                ApiProblem.InvalidRequest,
                "Bad request",
                $"Parameter '{key}' must be a valid non-empty GUID.",
                BasePath,
                context);
            return false;
        }

        value = parsed;
        return true;
    }

    private static string? FirstNonEmpty(string first, string second)
    {
        if (!string.IsNullOrWhiteSpace(first))
        {
            return first.Trim();
        }

        return string.IsNullOrWhiteSpace(second) ? null : second.Trim();
    }

    private static bool TryResolveScope(ClaimsPrincipal principal, out Scope scope)
    {
        scope = default;

        string? tenant = principal.FindFirst(ApiKeyAuthenticationHandler.TenantClaimType)?.Value;
        string? app = principal.FindFirst(ApiKeyAuthenticationHandler.AppClaimType)?.Value;
        string? stream = principal.FindFirst(ApiKeyAuthenticationHandler.StreamClaimType)?.Value;

        if (string.IsNullOrWhiteSpace(tenant) || string.IsNullOrWhiteSpace(app) || string.IsNullOrWhiteSpace(stream))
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
