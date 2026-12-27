using System;
using System.Globalization;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Api.Security;
using Mailer.Application.Suppression;
using Mailer.Domain.Suppression;
using Mailer.Domain.Tenancy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Mailer.Api.Endpoints;

/// <summary>
/// Maps the scoped suppression search, CSV export, and override-guard endpoints:
/// <list type="bullet">
/// <item><description><c>GET /v1/suppressions</c> — scoped search returning masked recipient entries.</description></item>
/// <item><description><c>GET /v1/suppressions/export</c> — scoped CSV export with masked recipients and formula-safe escaping.</description></item>
/// <item><description><c>POST /v1/suppressions/{id}/override</c> — scoped override check that refuses confirmed complaints.</description></item>
/// </list>
/// Caller scope is derived strictly from the authenticated API credential claims; any query
/// parameter attempting to widen or cross tenant/app/stream scope is rejected with 403.
/// </summary>
public static class SuppressionEndpoints
{
    public const string BasePath = "/v1/suppressions";
    public const string ExportPath = "/v1/suppressions/export";
    public const string OverridePath = "/v1/suppressions/{id}/override";

    public const string ForbiddenScopeProblemType = "urn:mailer:problem:forbidden-scope";
    public const string ComplaintOverrideForbiddenProblemType = "urn:mailer:problem:complaint-override-forbidden";
    public const string NotFoundProblemType = "urn:mailer:problem:not-found";

    /// <summary>
    /// Outcome returned when a non-complaint suppression override is evaluated and permitted.
    /// </summary>
    public sealed record SuppressionOverrideResponse(
        Guid Id,
        string Status,
        string Detail);

    /// <summary>
    /// Maps <c>GET /v1/suppressions</c>, <c>GET /v1/suppressions/export</c>, and
    /// <c>POST /v1/suppressions/{id}/override</c> behind authorization.
    /// </summary>
    public static IEndpointRouteBuilder MapSuppressionEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var group = endpoints
            .MapGroup(BasePath)
            .RequireAuthorization();

        group.MapGet(string.Empty, SearchAsync).WithName("SearchSuppressions");
        group.MapGet("/export", ExportAsync).WithName("ExportSuppressions");
        group.MapPost("/{id}/override", OverrideAsync).WithName("OverrideSuppression");

        return endpoints;
    }

    private static async Task<IResult> SearchAsync(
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

        var reader = context.RequestServices.GetService<ISuppressionQueryReader>();
        if (reader is null)
        {
            return ApiProblem.Problem(
                StatusCodes.Status503ServiceUnavailable,
                ApiProblem.PrecommitUnavailable,
                "Service unavailable",
                "Suppression query reader is not configured.",
                BasePath,
                context);
        }

        if (!TryParseFilter(context.Request.Query, scope, BasePath, context, out var filter, out var errorResult))
        {
            return errorResult!;
        }

        var records = await reader.ListAsync(scope, cancellationToken).ConfigureAwait(false);
        var result = SuppressionQuery.Search(scope, filter, records);

        return Results.Ok(result);
    }

    private static async Task<IResult> ExportAsync(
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
                ExportPath,
                context);
        }

        var reader = context.RequestServices.GetService<ISuppressionQueryReader>();
        if (reader is null)
        {
            return ApiProblem.Problem(
                StatusCodes.Status503ServiceUnavailable,
                ApiProblem.PrecommitUnavailable,
                "Service unavailable",
                "Suppression query reader is not configured.",
                ExportPath,
                context);
        }

        if (!TryParseFilter(context.Request.Query, scope, ExportPath, context, out var filter, out var errorResult))
        {
            return errorResult!;
        }

        var records = await reader.ListAsync(scope, cancellationToken).ConfigureAwait(false);
        var csv = SuppressionQuery.ExportCsv(scope, filter, records);

        context.Response.Headers["Content-Disposition"] = "attachment; filename=\"suppressions.csv\"";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";

        return Results.Text(csv, "text/csv; charset=utf-8");
    }

    private static async Task<IResult> OverrideAsync(
        string id,
        ClaimsPrincipal principal,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var instance = $"{BasePath}/{id}/override";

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

        var reader = context.RequestServices.GetService<ISuppressionQueryReader>();
        if (reader is null)
        {
            return ApiProblem.Problem(
                StatusCodes.Status503ServiceUnavailable,
                ApiProblem.PrecommitUnavailable,
                "Service unavailable",
                "Suppression query reader is not configured.",
                instance,
                context);
        }

        if (!Guid.TryParse(id, out var suppressionId) || suppressionId == Guid.Empty)
        {
            return ApiProblem.Problem(
                StatusCodes.Status404NotFound,
                NotFoundProblemType,
                "Not found",
                "The suppression record does not exist or is not visible to this credential.",
                instance,
                context);
        }

        var record = await reader.FindByIdAsync(suppressionId, scope, cancellationToken).ConfigureAwait(false);
        if (record is null || !record.AppliesTo(scope))
        {
            return ApiProblem.Problem(
                StatusCodes.Status404NotFound,
                NotFoundProblemType,
                "Not found",
                "The suppression record does not exist or is not visible to this credential.",
                instance,
                context);
        }

        var decision = SuppressionQuery.EvaluateOverride(scope, record);
        if (!decision.Allowed)
        {
            var problemType = decision.Code == SuppressionQuery.ComplaintOverrideForbiddenCode
                ? ComplaintOverrideForbiddenProblemType
                : ForbiddenScopeProblemType;

            return ApiProblem.Problem(
                StatusCodes.Status403Forbidden,
                problemType,
                "Forbidden",
                decision.Detail,
                instance,
                context);
        }

        return Results.Ok(new SuppressionOverrideResponse(
            record.Id,
            "override_eligible",
            decision.Detail));
    }

    private static bool TryParseFilter(
        IQueryCollection query,
        Scope callerScope,
        string instance,
        HttpContext context,
        out SuppressionSearchFilter? filter,
        out IResult? errorResult)
    {
        filter = null;
        errorResult = null;

        var requestedTenant = query["tenantId"].ToString();
        var requestedApp = query["appId"].ToString();
        var requestedStream = query["streamId"].ToString();

        if ((!string.IsNullOrWhiteSpace(requestedTenant) && !string.Equals(requestedTenant.Trim(), callerScope.Tenant.Value, StringComparison.Ordinal)) ||
            (!string.IsNullOrWhiteSpace(requestedApp) && !string.Equals(requestedApp.Trim(), callerScope.App.Value, StringComparison.Ordinal)) ||
            (!string.IsNullOrWhiteSpace(requestedStream) && !string.Equals(requestedStream.Trim(), callerScope.Stream.Value, StringComparison.Ordinal)))
        {
            errorResult = ApiProblem.Problem(
                StatusCodes.Status403Forbidden,
                ForbiddenScopeProblemType,
                "Forbidden",
                "Requested scope filter exceeds the credential's authorized scope.",
                instance,
                context);
            return false;
        }

        SuppressionReason? reason = null;
        var reasonText = query["reason"].ToString();
        if (!string.IsNullOrWhiteSpace(reasonText))
        {
            if (!SuppressionRecord.TryParseReason(reasonText.Trim(), out var parsedReason))
            {
                errorResult = ApiProblem.Problem(
                    StatusCodes.Status400BadRequest,
                    ApiProblem.InvalidRequest,
                    "Bad request",
                    "Unknown suppression reason filter.",
                    instance,
                    context);
                return false;
            }

            reason = parsedReason;
        }

        SuppressionScopeKind? scopeKind = null;
        var scopeKindText = query["scopeKind"].ToString();
        if (!string.IsNullOrWhiteSpace(scopeKindText))
        {
            if (!TryParseScopeKind(scopeKindText.Trim(), out var parsedScopeKind))
            {
                errorResult = ApiProblem.Problem(
                    StatusCodes.Status400BadRequest,
                    ApiProblem.InvalidRequest,
                    "Bad request",
                    "Unknown suppression scopeKind filter.",
                    instance,
                    context);
                return false;
            }

            scopeKind = parsedScopeKind;
        }

        DateTimeOffset? createdAfter = null;
        var afterText = query["createdAfter"].ToString();
        if (!string.IsNullOrWhiteSpace(afterText))
        {
            if (!DateTimeOffset.TryParse(afterText.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedAfter))
            {
                errorResult = ApiProblem.Problem(
                    StatusCodes.Status400BadRequest,
                    ApiProblem.InvalidRequest,
                    "Bad request",
                    "Invalid createdAfter timestamp.",
                    instance,
                    context);
                return false;
            }

            createdAfter = parsedAfter;
        }

        DateTimeOffset? createdBefore = null;
        var beforeText = query["createdBefore"].ToString();
        if (!string.IsNullOrWhiteSpace(beforeText))
        {
            if (!DateTimeOffset.TryParse(beforeText.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedBefore))
            {
                errorResult = ApiProblem.Problem(
                    StatusCodes.Status400BadRequest,
                    ApiProblem.InvalidRequest,
                    "Bad request",
                    "Invalid createdBefore timestamp.",
                    instance,
                    context);
                return false;
            }

            createdBefore = parsedBefore;
        }

        var includeGlobal = true;
        var includeGlobalText = query["includeGlobal"].ToString();
        if (!string.IsNullOrWhiteSpace(includeGlobalText))
        {
            if (!bool.TryParse(includeGlobalText.Trim(), out includeGlobal))
            {
                errorResult = ApiProblem.Problem(
                    StatusCodes.Status400BadRequest,
                    ApiProblem.InvalidRequest,
                    "Bad request",
                    "Invalid includeGlobal boolean.",
                    instance,
                    context);
                return false;
            }
        }

        var recipientQuery = query["recipient"].ToString();
        filter = new SuppressionSearchFilter(
            Reason: reason,
            ScopeKind: scopeKind,
            RecipientQuery: string.IsNullOrWhiteSpace(recipientQuery) ? null : recipientQuery.Trim(),
            CreatedAfter: createdAfter,
            CreatedBefore: createdBefore,
            IncludeGlobal: includeGlobal);

        return true;
    }

    private static bool TryParseScopeKind(string text, out SuppressionScopeKind scopeKind)
    {
        switch (text.ToLowerInvariant())
        {
            case "global":
                scopeKind = SuppressionScopeKind.Global;
                return true;
            case "tenant":
                scopeKind = SuppressionScopeKind.Tenant;
                return true;
            case "app":
                scopeKind = SuppressionScopeKind.App;
                return true;
            case "stream":
                scopeKind = SuppressionScopeKind.Stream;
                return true;
            default:
                scopeKind = default;
                return false;
        }
    }

    private static bool TryResolveScope(ClaimsPrincipal principal, out Scope scope)
    {
        scope = default;

        var tenant = principal.FindFirst(ApiKeyAuthenticationHandler.TenantClaimType)?.Value;
        var app = principal.FindFirst(ApiKeyAuthenticationHandler.AppClaimType)?.Value;
        var stream = principal.FindFirst(ApiKeyAuthenticationHandler.StreamClaimType)?.Value;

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
