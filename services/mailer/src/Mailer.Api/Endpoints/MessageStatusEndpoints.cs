using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Security;
using Mailer.Application.Status;
using Mailer.Api.Security;
using Mailer.Contracts;
using Mailer.Domain.Tenancy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Mailer.Api.Endpoints;

/// <summary>
/// Maps the scoped status read: <c>GET /v1/messages/{messageId}</c>.
///
/// The endpoint is the HTTP face of <see cref="IMessageStatusReader"/>. The tenant/app scope is
/// never taken from the route, query string or body: it is reconstructed from the credential
/// grant the authentication handler verified, so a caller cannot widen its own read. The reader
/// resolves the message inside that scope and reports a foreign or missing id as not found; this
/// endpoint maps that single null to one typed 404 that does not distinguish foreign from missing
/// and never carries a provider value, transport receipt or diagnostic text. The body carries the
/// opaque message id, one projection per recipient in the reader's order, and nothing else.
///
/// The message is mapped by the composition root: registration is
/// <c>app.MapMessageStatusEndpoints()</c> after <c>IMessageStatusReader</c> and the API key
/// authentication scheme are registered, and the default authentication scheme is that scheme so
/// the credential is challenged with 401 before this handler runs.
/// </summary>
public static class MessageStatusEndpoints
{
    private const string NotFoundDetail =
        "The message does not exist or is not visible to this credential.";

    private const string UnauthenticatedDetail =
        "A valid scoped credential is required.";

    /// <summary>
    /// Adds the scoped status operation to the endpoint route builder. The reader and the
    /// authentication scheme are composition-root concerns, so this method only maps the route
    /// and binds them per request.
    /// </summary>
    /// <param name="endpoints">The endpoint route builder of the API host.</param>
    /// <returns>The same route builder, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> is null.</exception>
    public static IEndpointRouteBuilder MapMessageStatusEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints
            .MapGet("/v1/messages/{messageId}", GetMessageStatusAsync)
            .RequireAuthorization()
            .WithName("GetMessageStatus");

        return endpoints;
    }

    private static async Task<IResult> GetMessageStatusAsync(
        string messageId,
        ClaimsPrincipal principal,
        IMessageStatusReader reader,
        CancellationToken cancellationToken)
    {
        if (!TryResolveScope(principal, out var scope))
        {
            return Problem(401, "urn:mailer:problem:unauthenticated", "Unauthorized", UnauthenticatedDetail, messageId);
        }

        // An unparseable id and an unknown id are the same answer: the caller learns nothing
        // about whether the well-formed id exists in this scope.
        if (!Guid.TryParse(messageId, out var id))
        {
            return Problem(404, "urn:mailer:problem:not-found", "Not found", NotFoundDetail, messageId);
        }

        MessageStatus? status;

        try
        {
            status = await reader
                .ReadAsync(MessageStatusQuery.Create(id, scope.Tenant, scope.App), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (ArgumentException)
        {
            // The query is validated here; a rejected id can only be a caller-supplied one, so
            // it is not found rather than a 500 that would echo the failure.
            return Problem(404, "urn:mailer:problem:not-found", "Not found", NotFoundDetail, messageId);
        }

        if (status is null)
        {
            return Problem(404, "urn:mailer:problem:not-found", "Not found", NotFoundDetail, messageId);
        }

        return Results.Ok(new MessageStatusResponse(
            status.MessageId.ToString("D"),
            status.Recipients.Select(ToDto).ToList()));
    }

    /// <summary>
    /// Rebuilds the request scope from the claims the authentication handler placed on the
    /// principal from the verified credential grant. There is no path that accepts tenant/app/stream
    /// from the request, and a malformed grant is treated as unauthenticated rather than as an
    /// empty scope.
    /// </summary>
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

    private static RecipientStatusDto ToDto(RecipientStatus status) => new()
    {
        RecipientId = status.RecipientId.ToString("D"),
        Status = status.WireStatus,
        UpdatedAt = status.UpdatedAt
    };

    private static IResult Problem(
        int status,
        string type,
        string title,
        string detail,
        string messageId) =>
        Results.Json(
            new ProblemResponse(type, title, status, detail, $"/v1/messages/{messageId}", DateTimeOffset.UtcNow),
            statusCode: status,
            contentType: "application/problem+json");

    /// <summary>
    /// RFC 9457 problem body for this endpoint. The shape is explicit rather than inferred so the
    /// typed identity, the status and the request instance are always present and no stack trace,
    /// provider value or diagnostic text can leak.
    /// </summary>
    private sealed record ProblemResponse(
        string Type,
        string Title,
        int Status,
        string Detail,
        string Instance,
        DateTimeOffset Timestamp);

    /// <summary>
    /// The 200 body: the scoped message id and one projection per recipient. It deliberately does
    /// not add a message-level aggregate status, template id/version or expiry: the approved read
    /// contract exposes the per-recipient projection only, and inventing an aggregate or template
    /// values would be fabrication. Callers aggregate the recipient projections themselves.
    /// </summary>
    public sealed record MessageStatusResponse(
        string MessageId,
        IReadOnlyList<RecipientStatusDto> Recipients);
}