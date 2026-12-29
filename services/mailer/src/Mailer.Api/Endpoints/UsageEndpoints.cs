using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Api.Security;
using Mailer.Application.Usage;
using Mailer.Domain.Tenancy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Mailer.Api.Endpoints;

/// <summary>
/// Maps the scoped cursor-paginated recipient usage query endpoint: <c>GET /v1/usage</c>.
///
/// The caller's tenant, application, and stream scope are derived strictly from the authenticated
/// API credential claims. Explicit <c>tenantId</c>, <c>appId</c>, or <c>streamId</c> query filters
/// that differ from the credential scope are rejected with 403. Responses contain recipient-based
/// usage totals only—no raw message content, no raw recipient addresses, and no provider charges.
/// </summary>
public static class UsageEndpoints
{
    public const string BasePath = "/v1/usage";

    public const string ForbiddenScopeProblemType = "urn:mailer:problem:forbidden-scope";

    /// <summary>Default page size when no limit query parameter is supplied.</summary>
    public const int DefaultPageSize = UsagePageCursor.DefaultPageSize;

    /// <summary>Maximum allowed page size for a single usage query request.</summary>
    public const int MaxPageSize = UsagePageCursor.MaxPageSize;

    /// <summary>Recipient-based usage totals DTO (no provider charges or raw content).</summary>
    public sealed record UsageTotalsDto(
        long AcceptedEvents,
        long RejectedEvents,
        long SuppressedEvents,
        long TotalEvents,
        long DistinctAcceptedRecipients,
        long DistinctRejectedRecipients,
        long DistinctSuppressedRecipients,
        long DistinctRecipients,
        bool Reconciles);

    /// <summary>Masked, scope-bound daily usage bucket DTO.</summary>
    public sealed record UsageBucketDto(
        string PeriodDate,
        string TenantId,
        string AppId,
        string StreamId,
        UsageTotalsDto Totals);

    /// <summary>Cursor-paginated response for <c>GET /v1/usage</c>.</summary>
    public sealed record UsageQueryResponse(
        string TenantId,
        string AppId,
        string StreamId,
        DateTimeOffset? FromInclusive,
        DateTimeOffset? ToExclusive,
        UsageTotalsDto Totals,
        IReadOnlyList<UsageBucketDto> Items,
        string? NextCursor,
        bool HasMore,
        int Limit,
        bool TotalsReconcile);

    /// <summary>
    /// Maps <c>GET /v1/usage</c> behind API key authorization.
    /// </summary>
    public static IEndpointRouteBuilder MapUsageEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints
            .MapGet(BasePath, QueryUsageAsync)
            .RequireAuthorization()
            .WithName("QueryUsage");

        return endpoints;
    }

    private static async Task<IResult> QueryUsageAsync(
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

        if (!TryParseRequest(context.Request.Query, scope, context, out var query, out var errorResult))
        {
            return errorResult!;
        }

        var reader = context.RequestServices.GetService<IUsageQueryReader>();
        if (reader is null)
        {
            return ApiProblem.Problem(
                StatusCodes.Status503ServiceUnavailable,
                ApiProblem.PrecommitUnavailable,
                "Service unavailable",
                "Usage query reader is not configured.",
                BasePath,
                context);
        }

        try
        {
            UsageQueryResult result = await reader
                .ReadAsync(query!, cancellationToken)
                .ConfigureAwait(false);

            return Results.Ok(ToResponse(result));
        }
        catch (InvalidOperationException)
        {
            return ApiProblem.Problem(
                StatusCodes.Status503ServiceUnavailable,
                ApiProblem.PrecommitUnavailable,
                "Service unavailable",
                "Usage query reader is not configured.",
                BasePath,
                context);
        }
        catch (ArgumentException)
        {
            return ApiProblem.Problem(
                StatusCodes.Status400BadRequest,
                ApiProblem.InvalidRequest,
                "Bad request",
                "The usage query parameters are invalid.",
                BasePath,
                context);
        }
    }

    private static bool TryParseRequest(
        IQueryCollection query,
        Scope callerScope,
        HttpContext context,
        out UsageQuery? usageQuery,
        out IResult? errorResult)
    {
        usageQuery = null;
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

        if (!TryParseOptionalTimestamp(query, "from", context, out var fromInclusive, out errorResult) ||
            !TryParseOptionalTimestamp(query, "to", context, out var toExclusive, out errorResult))
        {
            return false;
        }

        int? limit = null;
        if (query.ContainsKey("limit"))
        {
            var limitText = query["limit"].ToString();
            if (!int.TryParse(limitText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedLimit) ||
                parsedLimit < 1 ||
                parsedLimit > MaxPageSize)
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

            limit = parsedLimit;
        }

        string? cursor = null;
        if (query.ContainsKey("cursor"))
        {
            var cursorText = query["cursor"].ToString();
            if (string.IsNullOrWhiteSpace(cursorText) || !UsagePageCursor.TryParse(cursorText, out _))
            {
                errorResult = ApiProblem.Problem(
                    StatusCodes.Status400BadRequest,
                    ApiProblem.InvalidRequest,
                    "Bad request",
                    "The usage query cursor is malformed.",
                    BasePath,
                    context);
                return false;
            }

            cursor = cursorText;
        }

        try
        {
            usageQuery = UsageQuery.Create(callerScope, fromInclusive, toExclusive, cursor, limit);
            return true;
        }
        catch (ArgumentException ex)
        {
            errorResult = ApiProblem.Problem(
                StatusCodes.Status400BadRequest,
                ApiProblem.InvalidRequest,
                "Bad request",
                ex.Message,
                BasePath,
                context);
            return false;
        }
    }

    private static bool TryParseOptionalTimestamp(
        IQueryCollection query,
        string key,
        HttpContext context,
        out DateTimeOffset? value,
        out IResult? errorResult)
    {
        value = null;
        errorResult = null;

        if (!query.ContainsKey(key))
        {
            return true;
        }

        var raw = query[key].ToString();
        if (string.IsNullOrWhiteSpace(raw) ||
            !DateTimeOffset.TryParse(
                raw,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed) ||
            parsed == default)
        {
            errorResult = ApiProblem.Problem(
                StatusCodes.Status400BadRequest,
                ApiProblem.InvalidRequest,
                "Bad request",
                $"Parameter '{key}' must be a valid non-default ISO-8601 timestamp.",
                BasePath,
                context);
            return false;
        }

        value = parsed;
        return true;
    }

    private static UsageQueryResponse ToResponse(UsageQueryResult result) =>
        new(
            result.Scope.Tenant.Value,
            result.Scope.App.Value,
            result.Scope.Stream.Value,
            result.FromInclusive,
            result.ToExclusive,
            ToTotalsDto(result.Totals),
            result.Items.Select(bucket => new UsageBucketDto(
                bucket.PeriodDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                bucket.TenantId,
                bucket.AppId,
                bucket.StreamId,
                ToTotalsDto(bucket.Totals))).ToList(),
            result.NextCursor,
            result.HasMore,
            result.Limit,
            result.TotalsReconcile);

    private static UsageTotalsDto ToTotalsDto(UsageTotals totals) =>
        new(
            totals.AcceptedEvents,
            totals.RejectedEvents,
            totals.SuppressedEvents,
            totals.TotalEvents,
            totals.DistinctAcceptedRecipients,
            totals.DistinctRejectedRecipients,
            totals.DistinctSuppressedRecipients,
            totals.DistinctRecipients,
            totals.Reconciles);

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
