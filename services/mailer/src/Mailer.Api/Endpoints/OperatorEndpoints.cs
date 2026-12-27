using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Operations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Mailer.Api.Endpoints;

/// <summary>
/// Maps the minimal administrative surface: tenant pause and dead-letter replay requests.
///
/// Both routes are authorization-gated and audit-recording only. They never transport, never
/// send, and never accept a window or a scope from the request: the tenant comes from the route
/// and is compared with the server-issued credential scope by <see cref="OperatorCommandPolicy"/>,
/// and a replay is eligible only when a server-side <see cref="IOperatorReplayEligibility"/>
/// proves the stored facts and an open replay window. The response is the audit outcome, not a
/// transport receipt.
///
/// Composition: register this mapping after authentication/authorization and an
/// <see cref="IOperatorPrincipalResolver"/> (which provisions the acting operator and maps the
/// credential's tenant to the tenant Guid). Without a resolver the routes refuse closed. The
/// composition root is what calls <c>app.MapOperatorEndpoints()</c>; the mapping itself is the
/// story's deliverable.
/// </summary>
public static class OperatorEndpoints
{
    /// <summary>Claim carrying the acting operator's stable identity when one is provisioned.</summary>
    public const string ActorClaimType = "mailer_operator_actor";

    /// <summary>Claim carrying the acting operator's role when one is provisioned.</summary>
    public const string RoleClaimType = "mailer_operator_role";

    /// <summary>One administrative action: the audit reason that justifies it. No message content.</summary>
    public sealed record OperatorActionRequest(string? Reason);

    /// <summary>Audit outcome of an authorized administrative action.</summary>
    public sealed record OperatorActionReceipt(
        string Action,
        Guid TenantId,
        Guid? DeadLetterId,
        string AuditRecord);

    /// <summary>
    /// Resolves the acting operator from the authenticated request. Production composes a resolver
    /// that provisions the actor/role and maps the server-issued tenant key to the tenant Guid;
    /// a missing resolver fails closed. The resolver never trusts a tenant or role from the
    /// request body, query string or route beyond the tenant the credential already scopes.
    /// </summary>
    public interface IOperatorPrincipalResolver
    {
        OperatorPrincipal? Resolve(ClaimsPrincipal principal);
    }

    /// <summary>
    /// Server-side proof that a dead letter is replayable: a proven preacceptance non-acceptance
    /// with an open replay window. The endpoint cannot treat a caller-declared window as evidence.
    /// </summary>
    public interface IOperatorReplayEligibility
    {
        Task<bool> IsReplayableAsync(
            Guid deadLetterId,
            Guid tenantId,
            CancellationToken cancellationToken);
    }

    /// <summary>
    /// Adds the two operator routes to the endpoint route builder. Authentication is the
    /// composition root's API key scheme; authorization and replay safety are enforced here.
    /// </summary>
    /// <param name="endpoints">The endpoint route builder of the API host.</param>
    /// <returns>The same route builder, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> is null.</exception>
    public static IEndpointRouteBuilder MapOperatorEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var group = endpoints
            .MapGroup("/v1/operator")
            .RequireAuthorization();

        group.MapPost("/tenants/{tenantId}/pause", PauseTenantAsync).WithName("PauseTenant");
        group.MapPost("/tenants/{tenantId}/dead-letters/{deadLetterId}/replay", ReplayDeadLetterAsync)
            .WithName("ReplayDeadLetter");

        return endpoints;
    }

    private static async Task<IResult> PauseTenantAsync(
        Guid tenantId,
        OperatorActionRequest? body,
        ClaimsPrincipal principal,
        HttpContext http,
        CancellationToken cancellationToken)
    {
        OperatorCommand command = Build(
            OperatorActionKind.PauseTenant,
            tenantId,
            deadLetterId: null,
            replayWindowOpen: false,
            reason: body?.Reason);

        OperatorCommandDecision decision = Evaluate(principal, http, command);

        return decision.IsAuthorized
            ? Results.Json(
                new OperatorActionReceipt(
                    decision.Action.ToString(),
                    decision.TargetTenantId,
                    decision.DeadLetterId,
                    decision.AuditRecord),
                statusCode: StatusCodes.Status202Accepted)
            : Denial(decision);
    }

    private static async Task<IResult> ReplayDeadLetterAsync(
        Guid tenantId,
        Guid deadLetterId,
        OperatorActionRequest? body,
        ClaimsPrincipal principal,
        HttpContext http,
        CancellationToken cancellationToken)
    {
        // Replay safety is server-proven. Without an eligibility service the window is closed,
        // so the policy refuses the replay as unsafe; a caller can never assert its own window.
        bool replayWindowOpen = false;
        if (http.RequestServices.GetService<IOperatorReplayEligibility>() is { } eligibility)
        {
            replayWindowOpen = await eligibility
                .IsReplayableAsync(deadLetterId, tenantId, cancellationToken)
                .ConfigureAwait(false);
        }

        OperatorCommand command = Build(
            OperatorActionKind.ReplayDeadLetter,
            tenantId,
            deadLetterId,
            replayWindowOpen,
            body?.Reason);

        OperatorCommandDecision decision = Evaluate(principal, http, command);

        return decision.IsAuthorized
            ? Results.Json(
                new OperatorActionReceipt(
                    decision.Action.ToString(),
                    decision.TargetTenantId,
                    decision.DeadLetterId,
                    decision.AuditRecord),
                statusCode: StatusCodes.Status202Accepted)
            : Denial(decision);
    }

    private static OperatorCommand Build(
        OperatorActionKind action,
        Guid tenantId,
        Guid? deadLetterId,
        bool replayWindowOpen,
        string? reason) =>
        new(action, tenantId, deadLetterId, replayWindowOpen, reason ?? string.Empty, DateTimeOffset.UtcNow);

    /// <summary>
    /// Resolves the operator and evaluates the fixed authorization order: identity, tenant scope,
    /// role, audit reason, then replay safety. A refusal is a recorded decision mapped to a typed
    /// 401/403/400 with its audit record; it never executes the action.
    /// </summary>
    private static OperatorCommandDecision Evaluate(
        ClaimsPrincipal principal,
        HttpContext http,
        OperatorCommand command) =>
        OperatorCommandPolicy.Evaluate(
            http.RequestServices.GetService<IOperatorPrincipalResolver>()?.Resolve(principal),
            command);

    private static IResult Denial(OperatorCommandDecision decision) => decision.Denial switch
    {
        OperatorDenialReason.Unauthenticated => Problem(
            StatusCodes.Status401Unauthorized,
            "urn:mailer:problem:unauthenticated",
            "Unauthorized",
            "A valid scoped operator credential is required.",
            decision),
        OperatorDenialReason.InsufficientRole or OperatorDenialReason.CrossTenantScopeDenied => Problem(
            StatusCodes.Status403Forbidden,
            "urn:mailer:problem:forbidden",
            "Forbidden",
            "The credential may not perform this action on this tenant.",
            decision),
        _ => Problem(
            StatusCodes.Status400BadRequest,
            "urn:mailer:problem:request-rejected",
            "Bad request",
            "The operator request was refused by policy.",
            decision)
    };

    private static IResult Problem(
        int statusCode,
        string type,
        string title,
        string detail,
        OperatorCommandDecision decision) =>
        Results.Problem(
            detail: detail,
            statusCode: statusCode,
            type: type,
            title: title,
            extensions: new Dictionary<string, object?>
            {
                ["auditRecord"] = decision.AuditRecord,
                ["denial"] = decision.Denial.ToString()
            });
}