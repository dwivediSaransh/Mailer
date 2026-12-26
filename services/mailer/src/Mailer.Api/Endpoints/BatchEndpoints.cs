using System;
using System.IO;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Api.Security;
using Mailer.Application.Intake;
using Mailer.Application.Security;
using Mailer.Contracts;
using Mailer.Domain.Tenancy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

namespace Mailer.Api.Endpoints;

/// <summary>
/// Maps POST /v1/messages/batch: the HTTP face of <see cref="BatchIntakeService"/>.
///
/// Enforces server-derived scope from the API-key principal, the actual raw UTF-8 512 KiB
/// batch byte bound (including streaming/chunked requests with unknown Content-Length), and
/// per-item sequential intake without logging payloads, recipients or secrets.
/// </summary>
public static class BatchEndpoints
{
    /// <summary>The batch intake route path.</summary>
    public const string Path = "/v1/messages/batch";

    private static readonly TimeSpan KeyRetention = TimeSpan.FromHours(24);

    private static readonly JsonSerializerOptions RequestJson = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapBatchEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints
            .MapPost(Path, AcceptBatchAsync)
            .RequireAuthorization()
            .WithName("AcceptMessageBatch");

        return endpoints;
    }

    private static async Task<IResult> AcceptBatchAsync(
        HttpContext context,
        BatchIntakeService service,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        ILogger logger = loggerFactory.CreateLogger("Mailer.Api.BatchEndpoints");

        if (!TryResolveScope(context.User, out Scope scope))
        {
            return ApiProblem.Problem(
                StatusCodes.Status401Unauthorized,
                ApiProblem.Unauthenticated,
                "Unauthorized",
                "A valid scoped credential is required.",
                Path,
                context);
        }

        if (context.Request.ContentLength is long contentLength &&
            contentLength > BatchLimits.Default.MaxBatchBytes)
        {
            return ApiProblem.Problem(
                StatusCodes.Status413PayloadTooLarge,
                ApiProblem.PayloadTooLarge,
                "Payload too large",
                $"The batch request body exceeds the {BatchLimits.Default.MaxBatchBytes}-byte limit.",
                Path,
                context);
        }

        string? body;
        try
        {
            body = await ReadBodyAsync(context, BatchLimits.Default.MaxBatchBytes, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (InvalidRequestBodyException)
        {
            return ApiProblem.Problem(
                StatusCodes.Status413PayloadTooLarge,
                ApiProblem.PayloadTooLarge,
                "Payload too large",
                $"The batch request body exceeds the {BatchLimits.Default.MaxBatchBytes}-byte limit.",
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

        BatchMessageIntakeDto? request;
        try
        {
            request = JsonSerializer.Deserialize<BatchMessageIntakeDto>(body, RequestJson);
        }
        catch (JsonException)
        {
            return ApiProblem.Problem(
                StatusCodes.Status400BadRequest,
                ApiProblem.InvalidRequest,
                "Validation failed",
                "The request body must be a valid JSON object matching the batch intake contract.",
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

        BatchIntakeOutcome outcome;
        try
        {
            outcome = await service
                .SubmitAsync(request, requestScope, now.Add(KeyRetention), now, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Batch intake failed outside the service's typed rejection path.");
            return ApiProblem.Problem(
                StatusCodes.Status503ServiceUnavailable,
                ApiProblem.PrecommitUnavailable,
                "Service unavailable",
                "The batch intake did not complete; retry with the same item keys.",
                Path,
                context,
                retryAfterSeconds: 5);
        }

        if (outcome.IsFailure)
        {
            BatchIntakeFailure failure = outcome.Failure!;
            return ApiProblem.Problem(
                failure.StatusCode,
                failure.ProblemType,
                TitleFor(failure.StatusCode),
                failure.Detail,
                Path,
                context,
                retryAfterSeconds: failure.RetryAfterSeconds > 0 ? failure.RetryAfterSeconds : null);
        }

        return Results.Json(
            outcome.Result!,
            statusCode: StatusCodes.Status202Accepted,
            contentType: "application/json");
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

    private static async Task<string?> ReadBodyAsync(
        HttpContext context,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        const int ChunkSize = 8192;
        byte[] buffer = new byte[ChunkSize];
        using var body = new MemoryStream();
        int total = 0;
        int read;

        while ((read = await context.Request.Body.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > maxBytes)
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

    private sealed class InvalidRequestBodyException : Exception
    {
        public InvalidRequestBodyException()
            : base("The batch request body exceeds the configured limit.")
        {
        }
    }
}
