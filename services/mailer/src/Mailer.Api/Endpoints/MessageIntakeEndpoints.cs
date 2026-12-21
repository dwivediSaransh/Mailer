using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Intake;
using Mailer.Application.Security;
using Mailer.Application.Status;
using Mailer.Api.Security;
using Mailer.Contracts;
using Mailer.Domain.Tenancy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

namespace Mailer.Api.Endpoints;

/// <summary>
/// Maps POST /v1/messages: the HTTP face of <see cref="MessageIntakeService"/>.
///
/// The endpoint owns only the transport mapping. It never derives the tenant/app/stream from the
/// request: the scope is rebuilt from the claims the API key authentication handler placed on the
/// principal, so a caller cannot widen its own grant. The idempotency key is a single-header,
/// single-value opaque token; the server supplies the key retention because the client contract
/// does not. The body is read and parsed here so every malformed body is one typed problem and a
/// missing/ambiguous key is a typed 400 rather than an empty framework response.
///
/// Acknowledgment happens only after the service's durable commit. The committed message is read
/// back through <see cref="IMessageStatusReader"/> so the 202 body carries the persisted recipient
/// ids (never client-supplied or regenerated ones); a read-back failure after commit is a 503 the
/// client can retry with the same key, which resolves as the original 202. No transport, relay or
/// provider is contacted in this path: the commit only writes pending outbox rows that the worker
/// dispatches later.
///
/// The endpoint is mapped by the composition root after authentication and authorization are
/// registered: <c>app.MapMessageIntakeEndpoints()</c> with <see cref="MessageIntakeService"/>,
/// <see cref="IMessageStatusReader"/> and the API key scheme registered. The default
/// authentication scheme is that scheme, so a missing key is challenged with 401 before this
/// handler runs.
/// </summary>
public static class MessageIntakeEndpoints
{
    /// <summary>The intake route path.</summary>
    public const string Path = "/v1/messages";

    /// <summary>
    /// Server-side idempotency key retention when the client sends no expiry (the contract has no
    /// key-expiry header). Must be strictly after the submission time; 24 hours matches the
    /// documented maximum intake window.
    /// </summary>
    private static readonly TimeSpan KeyRetention = TimeSpan.FromHours(24);

    /// <summary>Hard cap for the raw request body, well above the 64 KiB policy bound.</summary>
    private const int MaxRequestBytes = 1024 * 1024;

    private static readonly JsonSerializerOptions RequestJson = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Adds the intake operation to the endpoint route builder. The service, the status reader and
    /// the authentication scheme are composition-root concerns, so this method only maps the route
    /// and resolves them per request.
    /// </summary>
    /// <param name="endpoints">The endpoint route builder of the API host.</param>
    /// <returns>The same route builder, for chaining.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> is null.</exception>
    public static IEndpointRouteBuilder MapMessageIntakeEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints
            .MapPost(Path, AcceptAsync)
            .RequireAuthorization()
            .WithName("AcceptMessage");

        return endpoints;
    }

    private static async Task<IResult> AcceptAsync(
        HttpContext context,
        MessageIntakeService service,
        IMessageStatusReader statusReader,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        ILogger logger = loggerFactory.CreateLogger("Mailer.Api.MessageIntakeEndpoints");

        if (!TryResolveScope(context.User, out var scope))
        {
            return ApiProblem.Problem(
                StatusCodes.Status401Unauthorized,
                ApiProblem.Unauthenticated,
                "Unauthorized",
                "A valid scoped credential is required.",
                Path,
                context);
        }

        // A missing, empty or ambiguous key is a client error before any parse, quota or commit.
        if (!context.Request.Headers.TryGetValue("Idempotency-Key", out var keyValues) ||
            keyValues.Count != 1 ||
            string.IsNullOrWhiteSpace(keyValues[0]))
        {
            return ApiProblem.Problem(
                StatusCodes.Status400BadRequest,
                ApiProblem.InvalidRequest,
                "Validation failed",
                "An Idempotency-Key header with a single non-empty value is required.",
                Path,
                context);
        }

        string idempotencyKey = keyValues[0]!;

        string? body;
        try
        {
            body = await ReadBodyAsync(context, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidRequestBodyException)
        {
            return ApiProblem.Problem(
                StatusCodes.Status413PayloadTooLarge,
                ApiProblem.PayloadTooLarge,
                "Payload too large",
                "The request body exceeds the configured intake limit.",
                Path,
                context);
        }

        if (body is null)
        {
            return ApiProblem.Problem(
                StatusCodes.Status400BadRequest,
                ApiProblem.InvalidRequest,
                "Validation failed",
                "The request body must be a JSON object.",
                Path,
                context);
        }

        MessageIntakeDto? request;
        try
        {
            request = JsonSerializer.Deserialize<MessageIntakeDto>(body, RequestJson);
        }
        catch (JsonException)
        {
            return ApiProblem.Problem(
                StatusCodes.Status400BadRequest,
                ApiProblem.InvalidRequest,
                "Validation failed",
                "The request body must be a valid JSON object matching the intake contract.",
                Path,
                context);
        }

        if (request is null)
        {
            return ApiProblem.Problem(
                StatusCodes.Status400BadRequest,
                ApiProblem.InvalidRequest,
                "Validation failed",
                "The request body must be a JSON object.",
                Path,
                context);
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        RequestScope requestScope = RequestScope.FromServerGrant(scope);

        IntakeOutcome outcome;
        try
        {
            // The durable commit is the acknowledgment point; the server owns the key retention.
            outcome = await service
                .SubmitAsync(request, requestScope, idempotencyKey, now.Add(KeyRetention), now, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Intake failed outside the service's typed rejection path.");
            return ApiProblem.Problem(
                StatusCodes.Status503ServiceUnavailable,
                ApiProblem.PrecommitUnavailable,
                "Service unavailable",
                "The intake did not complete; the request was not acknowledged.",
                Path,
                context,
                retryAfterSeconds: 5);
        }

        if (outcome.IsRejected)
        {
            return ApiProblem.Problem(
                outcome.StatusCode,
                outcome.ProblemType ?? ApiProblem.InvalidRequest,
                TitleFor(outcome.StatusCode),
                outcome.Failure!.Detail,
                Path,
                context,
                retryAfterSeconds: outcome.RetryAfterSeconds > 0 ? outcome.RetryAfterSeconds : null);
        }

        // The 202 body must name the persisted recipient ids. Read them back through the scoped
        // reader after the commit; this also proves the committed message is visible in scope.
        MessageStatus? status;
        try
        {
            status = await statusReader
                .ReadAsync(MessageStatusQuery.Create(outcome.MessageId, scope.Tenant, scope.App), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "The committed intake could not be read back for the 202 response.");
            return ApiProblem.Problem(
                StatusCodes.Status503ServiceUnavailable,
                ApiProblem.PrecommitUnavailable,
                "Service unavailable",
                "The message was committed but could not be read back for the response; retry with the same Idempotency-Key.",
                Path,
                context,
                retryAfterSeconds: 5);
        }

        if (status is null)
        {
            // The commit succeeded but the committed message is not visible in the caller's scope:
            // never acknowledge an id that cannot be read. Retry with the same key resolves as the
            // original commit.
            return ApiProblem.Problem(
                StatusCodes.Status503ServiceUnavailable,
                ApiProblem.PrecommitUnavailable,
                "Service unavailable",
                "The committed message could not be read back in the credential's scope; retry with the same Idempotency-Key.",
                Path,
                context,
                retryAfterSeconds: 5);
        }

        var recipientIds = new List<string>(status.Recipients.Count);
        foreach (RecipientStatus recipient in status.Recipients)
        {
            recipientIds.Add(recipient.RecipientId.ToString("D"));
        }

        return Results.Json(
            new MessageAcceptedDto
            {
                MessageId = outcome.MessageId.ToString("D"),
                Status = "queued",
                RecipientIds = recipientIds,
                AcceptedAt = outcome.AcceptedAt
            },
            statusCode: StatusCodes.Status202Accepted,
            contentType: "application/json");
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

    /// <summary>
    /// Reads the bounded raw body. The cap is a transport guard only; the service's 64 KiB policy
    /// still decides the canonical intake limit and returns 413 for a large canonical body.
    /// </summary>
    /// <exception cref="InvalidRequestBodyException">The body is empty or exceeds the transport cap.</exception>
    private static async Task<string?> ReadBodyAsync(HttpContext context, CancellationToken cancellationToken)
    {
        const int ChunkSize = 8192;
        byte[] buffer = new byte[ChunkSize];
        using var body = new MemoryStream();
        int total = 0;
        int read;

        while ((read = await context.Request.Body.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
        {
            total += read;

            if (total > MaxRequestBytes)
            {
                throw new InvalidRequestBodyException();
            }

            body.Write(buffer, 0, read);
        }

        return total == 0 ? null : Encoding.UTF8.GetString(body.GetBuffer(), 0, total);
    }

    private static string TitleFor(int status) => status switch
    {
        StatusCodes.Status400BadRequest => "Validation failed",
        StatusCodes.Status401Unauthorized => "Unauthorized",
        StatusCodes.Status403Forbidden => "Forbidden",
        StatusCodes.Status409Conflict => "Idempotency conflict",
        StatusCodes.Status413PayloadTooLarge => "Payload too large",
        StatusCodes.Status429TooManyRequests => "Too many requests",
        StatusCodes.Status503ServiceUnavailable => "Service unavailable",
        _ => "Request failed"
    };

    /// <summary>Raised when the raw body exceeds the transport's hard cap before any parsing.</summary>
    private sealed class InvalidRequestBodyException : Exception
    {
        public InvalidRequestBodyException()
            : base("The request body exceeds the configured transport limit.")
        {
        }
    }
}